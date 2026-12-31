using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.StationService;

internal sealed partial class StationCoordinator
{
    private readonly HttpClient api;
    private readonly Guid station;
    private readonly MediaBridge bridge;
    private readonly string root;
    private readonly ILogger<StationCoordinator> logger;
    private readonly SemaphoreSlim gate = new(1);
    private sealed record CleaningStatus(BindingView Binding, string Detail);
    private volatile CleaningStatus? cleaning;
    // 仅用于页面提示，所有输出操作仍由服务端逐次授权。
    private volatile string? enrollmentNotice;
    private static string BindingDescription(BindingView binding) =>
        $"{binding.BindingId:D}|{binding.AssetTag} · {binding.FileSystem}";
    private readonly object exportLock = new();
    private CancellationTokenSource? activeExport;
    private Guid activeRequest;
    private Guid[] activeBatch = [];
    private string? activeToken;
    private string JournalPath => Path.Combine(root, "operation.json");
    private string StationPath => $"stations/{station:D}";

    internal StationCoordinator(HttpClient client, Guid stationId, MediaBridge media, string data, ILogger<StationCoordinator> diagnostics)
    {
        if (!Path.IsPathFullyQualified(data)) throw new ArgumentException("输出服务数据目录必须为绝对路径。");
        api = client;
        station = stationId;
        bridge = media;
        root = data;
        logger = diagnostics;
        Directory.CreateDirectory(root);
    }

    internal async Task<string> HandleAsync(StationCommand input, CancellationToken ct, Action<int, string>? progress = null)
    {
        if (input.Action == "Enroll" && !string.IsNullOrWhiteSpace(input.Token))
        {
            using var check = await api.PostAsync($"{StationPath}/heartbeat", null, ct);
            if (check.IsSuccessStatusCode) { enrollmentNotice = null; return "ok"; }
            if (check.StatusCode != HttpStatusCode.Forbidden) return $"终端连接失败（HTTP {(int)check.StatusCode}）。";
            using var enrollment = new HttpRequestMessage(HttpMethod.Post, $"management/stations/{station:D}/enroll");
            enrollment.Headers.Authorization = new AuthenticationHeaderValue("Bearer", input.Token);
            using var reply = await api.SendAsync(enrollment, ct);
            enrollmentNotice = reply.IsSuccessStatusCode ? null : $"本机未获输出授权，请联系管理员（HTTP {(int)reply.StatusCode}）。";
            return enrollmentNotice ?? "ok";
        }
        // 归还格式化独占介质。只读查询直接返回进度，不排在长时间写盘操作之后。
        string Status(string detail, BindingView? disk = null, string? stage = null) =>
            input.IncludeMedia ? JsonSerializer.Serialize(new OutputMediaStatus(detail,
                disk is null ? null : $"{disk.AssetTag} · {disk.FileSystem}", stage), StationWorker.Json) : detail;
        if (input.Action is "Binding" or "Status")
        {
            while (true)
            {
                if (configuringDevice && input.Action == "Status")
                    return Status("正在核验 WinUSB 接口，请勿拔盘。", stage: "正在配置专用盘");
                if (cleaning is { } progressState)
                    return input.Action == "Binding" ? BindingDescription(progressState.Binding) : Status(progressState.Detail, progressState.Binding);
                if (await gate.WaitAsync(150, ct)) break;
            }
        }
        else await gate.WaitAsync(ct);
        try
        {
            if (input.Action == "Binding")
            {
                var binding = await CurrentAsync(ct);
                return binding is null ? "none" : BindingDescription(binding);
            }
            if (input.Action == "Eject")
            {
                if (File.Exists(JournalPath))
                {
                    var result = await RecoverAsync(ct);
                    return result ?? "请刷新 U 盘状态。";
                }
                var current = await OperatingBindingAsync(null, ct);
                if (current is null) return "输出机未绑定专用 U 盘。";
                if (current.Binding.State == MediaState.CheckedOut && current.Binding.CheckoutId is Guid job &&
                    bridge.PendingEject(job, current.Binding.DeviceInstanceId) is string attachment)
                {
                    var retry = new Journal(job, current, attachment, "EjectPending");
                    Save(retry);
                    return await RecoverAsync(ct) ?? "请刷新 U 盘状态。";
                }
                if (current.Binding.State != MediaState.Available) return "当前 U 盘有未完成的任务，不能弹出。";
                try
                {
                    await bridge.EjectIdleAsync(current.Binding.DeviceInstanceId, current.Binding.HardwareSerial, ct);
                    return "已安全弹出 U 盘，可以拔出。";
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or UnauthorizedAccessException)
                { return error.Message; }
            }
            if (input.Action == "Status")
            {
                if (enrollmentNotice is { } notice) return Status(notice, stage: "输出未启用");
                var result = await RecoverAsync(ct, allowEject: false);
                if (result is not null) return Status(result);
                // 输出工作台只展示实际插入的盘，不能用这台电脑的历史绑定代替。
                var current = await OperatingBindingAsync(MediaState.Available, ct, connectedOnly: input.IncludeMedia);
                if (current is null)
                {
                    if (!input.IncludeMedia) return "输出机未绑定专用 U 盘。";
                    var registered = await api.GetFromJsonAsync<string[]>($"{StationPath}/export-devices", ct)
                        ?? throw new IOException("服务端未返回专用盘清单。");
                    var controlled = bridge.ConnectedExportDisks();
                    if (controlled.Any(d => registered.Contains(d.InstanceId, StringComparer.OrdinalIgnoreCase)))
                        return Status("请管理员在“专用 U 盘”中点击“绑定介质”。绑定会格式化所选 U 盘。", stage: "已登记，待绑定");
                    return JsonSerializer.Serialize(UnboundDeviceStatus(registered), StationWorker.Json);
                }
                try
                {
                    if (current.Binding.State == MediaState.Cleaning) return Status("归还清理中，正在确认清理结果。", current);
                    if (current.Binding.State == MediaState.NeedsReview) return Status("介质待核对，请联系管理员。", current);
                    if (current.Binding.State == MediaState.CheckedOut && current.Binding.CheckoutId is Guid job &&
                        bridge.PendingEject(job, current.Binding.DeviceInstanceId) is not null)
                        return Status("文件已导出，等待安全弹出。可重试弹出或使用 Windows 安全删除硬件。", current);
                    var detected = await bridge.ExecuteAsync(new("Observe", current.Binding.CheckoutId,
                        current.Binding.DeviceInstanceId), ct);
                    var decision = MediaInsertionPolicy.Evaluate(station, current.Binding, detected.Observation);
                    if (decision == InsertionDecision.AwaitApprovedClaim)
                        return Status(detected.InitializedEmpty && detected.FileSystem == current.FileSystem
                            ? "绑定盘已就绪。" : "绑定盘已插入，当前不能领取文件，可以安全弹出。", current);
                    if (decision == InsertionDecision.RequestReturnCleaning)
                        return Status("已识别归还的 U 盘，正在等待后台清理，请勿拔出。", current, "准备清理");
                    if (current.Binding.State == MediaState.CheckedOut)
                        return Status("U 盘已借出，尚未确认本次归还，请稍候或查看输出服务日志。", current, "等待归还确认");
                    return Status("请插入已绑定的可用 U 盘。", current);
                }
                finally
                {
                    bridge.ReleaseIdleHandle();
                }
            }

            if (input.Action is "BindingCandidates" or "RegistrationCandidates")
            {
                var available = File.Exists(JournalPath)
                    ? new BindingCandidatesReply([], "上次作业尚待对账，请先刷新输出机状态。")
                    : await ListBindingCandidatesAsync(input.Token, ct, input.Action == "RegistrationCandidates");
                return JsonSerializer.Serialize(available, StationWorker.Json);
            }

            if (File.Exists(JournalPath)) return "上次作业尚待对账，请先刷新输出机状态。";
            return input.Action switch
            {
                "Bind" or "Release" => await ChangeBindingAsync(input, ct, progress),
                "ApplyRegisteredDevice" => await ApplyRegisteredDeviceAsync(input, ct),
                "CancelPreparation" => await CancelPreparationAsync(input.Token, ct),
                "Export" when !string.IsNullOrEmpty(input.Token) && RequestList(input) is { Length: > 0 } requests =>
                    await ExportWithCancellationAsync(requests, input.Token, ct, progress),
                _ => "无法识别操作或缺少授权。"
            };
        }
        finally { try { bridge.ReleaseIdleHandle(); } finally { gate.Release(); } }
    }

    internal string CancelExport(StationCommand input)
    {
        lock(exportLock)
        {
            if (activeExport is null || input.RequestId is not Guid request || input.Token is null ||
                !string.Equals(input.Token, activeToken, StringComparison.Ordinal) ||
                (request != activeRequest && !activeBatch.Contains(request)))
                return "没有可取消的当前外发任务。";
            activeExport.Cancel();
            return "已请求取消，正在停止写入并登记实际结果。";
        }
    }

    private static Guid[] RequestList(StationCommand input)
    {
        if (input.RequestIds is { Length: > 0 } ids) return ids;
        return input.RequestId is Guid one ? [one] : [];
    }

    private async Task<string> ExportWithCancellationAsync(Guid[] requests,string token,CancellationToken serviceToken,Action<int,string>? progress)
    {
        if (requests.Length is < 1 or > 20 || requests.Distinct().Count() != requests.Length)
            return "请选择 1 至 20 项已批准的申请。";
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        lock(exportLock){activeExport=cancel;activeRequest=requests[0];activeBatch=requests;activeToken=token;}
        try
        {
            return requests.Length==1
                ? await ExportAsync(requests[0],token,cancel.Token,progress)
                : await ExportBatchAsync(requests,token,cancel.Token,progress);
        }
        catch(Exception error) when(cancel.IsCancellationRequested&&!serviceToken.IsCancellationRequested&&error is not OutOfMemoryException)
        {
            bridge.ReleaseIdleHandle();
            try
            {
                if(File.Exists(JournalPath))
                {
                    var recovered=await RecoverAsync(serviceToken,allowEject:false);
                    return "已停止外发。"+(recovered??"请刷新任务状态。");
                }
                return "已取消本次外发。";
            }
            catch(Exception recovery) when(!serviceToken.IsCancellationRequested)
            {
                logger.LogWarning("取消后的外发结果等待核对：{Reason}",recovery.GetType().Name);
                return "已停止外发，结果尚待核对。请刷新任务状态。";
            }
        }
        finally{lock(exportLock){activeExport=null;activeToken=null;activeRequest=Guid.Empty;activeBatch=[];}}
    }

    internal bool SamplePhysicalRemoval() => bridge.SamplePhysicalRemoval();

    internal async Task HeartbeatAsync(CancellationToken ct)
    {
        using var response = await api.PostAsync($"{StationPath}/heartbeat", null, ct);
        response.EnsureSuccessStatusCode();
        enrollmentNotice = null;
    }

    internal async Task PollAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(JournalPath))
            {
                await RecoverAsync(ct, allowEject: false);
                return;
            }
            await ConfigureArrivalsAsync(ct);
            foreach (var disk in bridge.ConnectedExportDisks())
            {
                var current = await CurrentForDeviceAsync(disk.InstanceId, disk.Serial, ct);
                if (current?.Binding.CheckoutId is not Guid job || current.Binding.State != MediaState.CheckedOut) continue;
                BridgeReply connected;
                try { connected = await bridge.ExecuteAsync(new("Observe", job, current.Binding.DeviceInstanceId), ct); }
                catch (Exception error) when (!ct.IsCancellationRequested && error is
                    (IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException))
                {
                    logger.LogWarning("专用盘归还核验未完成：{Reason}", error.Message);
                    bridge.ReleaseIdleHandle();
                    continue;
                }
                if (MediaInsertionPolicy.Evaluate(station, current.Binding, connected.Observation)
                    != InsertionDecision.RequestReturnCleaning || string.IsNullOrWhiteSpace(connected.Attachment))
                {
                    bridge.ReleaseIdleHandle();
                    continue;
                }

                var pending = new Journal(job, current, connected.Attachment, "StartingReturn");
                logger.LogInformation("已核验归还专用盘身份及借出周期 {Job}，正在请求清理授权。", job);
                cleaning = new(current, "归还清理中，正在确认归还记录。");
                Save(pending);
                var input = ReturnData(pending, "Begin");
                using var begin = await api.PostAsJsonAsync($"{StationPath}/returns/{job:D}", input, ct);
                if (begin.StatusCode == HttpStatusCode.Conflict || begin.StatusCode == HttpStatusCode.NotFound)
                {
                    Finish(pending);
                    cleaning = null;
                    bridge.ReleaseIdleHandle();
                    continue;
                }
                if (!begin.IsSuccessStatusCode)
                {
                    if ((int)begin.StatusCode < 500) Finish(pending);
                    begin.EnsureSuccessStatusCode();
                }
                Save(pending with { Phase = "Cleaning" });
                await bridge.ExecuteAsync(Operation(pending, "Clean"), ct,
                    (_, detail) => cleaning = new(current, $"归还清理中，{detail}。请勿拔出 U 盘。"));
                cleaning = new(current, "归还清理中，正在提交清理结果。");
                Save(pending with { Phase = "Cleaned" });
                await RecoverAsync(ct);
                cleaning = null;
                bridge.ReleaseIdleHandle();
            }
        }
        finally
        {
            cleaning = null;
            try { bridge.ReleaseIdleHandle(); } finally { gate.Release(); }
        }
    }

    private async Task<string> ExportAsync(Guid requestId, string token, CancellationToken ct, Action<int,string>? progress)
    {
        var current = await OperatingBindingAsync(MediaState.Available, ct, connectedOnly: true);
        if (current is null) return "请插入已绑定的专用 U 盘。";
        var observed = await bridge.ExecuteAsync(new("Observe", DeviceInstanceId: current.Binding.DeviceInstanceId), ct);
        if (!observed.InitializedEmpty || observed.FileSystem != current.FileSystem || string.IsNullOrWhiteSpace(observed.Attachment) ||
            MediaInsertionPolicy.Evaluate(station, current.Binding, observed.Observation) != InsertionDecision.AwaitApprovedClaim)
            return "请插入本机绑定的可用 U 盘。";

        var pending = new Journal(Guid.NewGuid(), current, observed.Attachment, "Writing");
        Save(pending);
        using var claim = new HttpRequestMessage(HttpMethod.Post, $"{StationPath}/exports");
        claim.Headers.Authorization = new("Bearer", token);
        claim.Content = JsonContent.Create(new { jobId = pending.Id, requestId, bindingId = current.BindingId,
            current.Binding.DeviceInstanceId, current.Binding.HardwareSerial });
        using var response = await api.SendAsync(claim, ct);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode < 500) Finish(pending);
            return $"领取请求未能确认（HTTP {(int)response.StatusCode}）。";
        }
        var files = await response.Content.ReadFromJsonAsync<DeliveryFile[]>(ct)
            ?? throw new IOException("领取响应没有文件清单。");
        if (files.Length == 0) throw new IOException("领取清单为空。");
        var staged = new List<StagedFile>();
        long downloaded = 0, total = files.Sum(file => file.Length);
        var downloadClock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var file in files)
        {
            void Report(long current) => progress?.Invoke(0,
                $"正在下载 {file.Name}，已下载 {(downloaded + current) / 1048576d:0.0}/{total / 1048576d:0.0} MiB，平均速度 {(downloaded + current) / 1048576d / Math.Max(0.1, downloadClock.Elapsed.TotalSeconds):0.0} MiB/s");
            Report(0);
            staged.Add(await DownloadAsync(pending.Id, file, ct, Report));
            downloaded += file.Length;
        }
        if (!await SendDeliveryAsync(pending.Id, "BeginWrite", null, ct))
        {
            await SendDeliveryAsync(pending.Id, "Uncertain", null, ct);
            Finish(pending);
            return "写入授权已失效，本次作业未开始写盘。";
        }
        ct.ThrowIfCancellationRequested();
        var result = await bridge.ExecuteAsync(Operation(pending, "Write") with { Files = staged }, ct, progress);
        var verified = result.VerifiedFiles?.ToHashSet() ?? [];
        if (!verified.IsSubsetOf(staged.Select(file => file.Id)))
            throw new InvalidDataException("介质组件回执不属于获批文件清单。");
        // 在网络回执前保存组件结果，断网后只重发已经取得的逐件回执。
        if (!result.Ok) logger.LogWarning("写入未完成：{Reason}", result.Failure ?? "未返回原因");
        Save(pending with { Phase = "WriteReported", VerifiedFiles = verified.ToArray(),
            WriteComplete = result.Ok && verified.Count == staged.Count, Failure = result.Failure });
        return await RecoverAsync(ct) ?? "请刷新输出状态。";
    }

    private async Task<StagedFile> DownloadAsync(Guid job, DeliveryFile file, CancellationToken ct, Action<long>? progress = null)
    {
        string directory = Path.Combine(root, job.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, file.Id.ToString("N"));
        using var response = await api.GetAsync($"{StationPath}/exports/{job:D}/files/{file.Id:D}",
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] bytes = new byte[64 * 1024];
        long length = 0;
        int count;
        var lastReport = System.Diagnostics.Stopwatch.StartNew();
        while ((count = await content.ReadAsync(bytes, ct)) != 0)
        {
            length += count;
            if (length > file.Length) throw new IOException("实际文件超出审批清单。");
            hash.AppendData(bytes, 0, count);
            await output.WriteAsync(bytes.AsMemory(0, count), ct);
            if (lastReport.ElapsedMilliseconds >= 500)
            { progress?.Invoke(length); lastReport.Restart(); }
        }
        progress?.Invoke(length);
        if (length != file.Length || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
            throw new IOException("下载文件内容与审批清单不符。");
        output.Flush(flushToDisk: true);
        return new(file.Id, file.Name, path, file.Length, file.Sha256);
    }

    // 多项申请共用一次插盘、一次写盘和一次弹出。每项仍单独领取并登记。
    private async Task<string> ExportBatchAsync(Guid[] requestIds, string token, CancellationToken ct, Action<int,string>? progress)
    {
        var current = await OperatingBindingAsync(MediaState.Available, ct, connectedOnly: true);
        if (current is null) return "请插入已绑定的专用 U 盘。";
        var observed = await bridge.ExecuteAsync(new("Observe", DeviceInstanceId: current.Binding.DeviceInstanceId), ct);
        if (!observed.InitializedEmpty || observed.FileSystem != current.FileSystem || string.IsNullOrWhiteSpace(observed.Attachment) ||
            MediaInsertionPolicy.Evaluate(station, current.Binding, observed.Observation) != InsertionDecision.AwaitApprovedClaim)
            return "请插入本机绑定的可用 U 盘。";

        var members = requestIds.Select(id => new BatchMember(Guid.NewGuid(), id, "", [])).ToArray();
        var pending = new Journal(members[0].JobId, current, observed.Attachment, "Writing", Batch: members);
        Save(pending);
        using var claim = new HttpRequestMessage(HttpMethod.Post, $"{StationPath}/exports");
        claim.Headers.Authorization = new("Bearer", token);
        claim.Content = JsonContent.Create(new { jobId = pending.Id, requestId = requestIds[0], bindingId = current.BindingId,
            current.Binding.DeviceInstanceId, current.Binding.HardwareSerial, requestIds,
            jobIds = members.Select(member => member.JobId).ToArray() });
        using var response = await api.SendAsync(claim, ct);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode < 500) Finish(pending);
            return $"领取请求未能确认（HTTP {(int)response.StatusCode}）。";
        }
        var claimed = await response.Content.ReadFromJsonAsync<BatchClaim>(ct) ?? throw new IOException("领取响应没有文件清单。");
        if (claimed.Jobs.Length != members.Length || claimed.Jobs.Any(job => job.Files.Length == 0))
            throw new IOException("领取清单为空。");
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staged = new List<StagedFile>();
        var updated = new BatchMember[members.Length];
        long downloaded = 0, total = claimed.Jobs.Sum(job => job.Files.Sum(file => file.Length));
        var downloadClock = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 0; index < claimed.Jobs.Length; index++)
        {
            var job = claimed.Jobs[index];
            if (job.JobId != members[index].JobId || job.RequestId != members[index].RequestId)
                throw new InvalidDataException("领取清单与所选申请不一致。");
            foreach (var file in job.Files)
            {
                var diskName = UniqueDiskName(file.Name, usedNames);
                void Report(long currentLength) => progress?.Invoke(0,
                    $"正在下载 {diskName}，已下载 {(downloaded + currentLength) / 1048576d:0.0}/{total / 1048576d:0.0} MiB，平均速度 {(downloaded + currentLength) / 1048576d / Math.Max(0.1, downloadClock.Elapsed.TotalSeconds):0.0} MiB/s");
                Report(0);
                staged.Add((await DownloadAsync(job.JobId, file, ct, Report)) with { Name = diskName });
                downloaded += file.Length;
            }
            updated[index] = new(job.JobId, job.RequestId, "", job.Files.Select(file => file.Id).ToArray());
        }
        pending = pending with { Batch = updated };
        Save(pending);
        foreach (var member in updated)
        {
            if (await SendDeliveryAsync(member.JobId, "BeginWrite", null, ct)) continue;
            await SettleOpenBatchAsync(updated, ct);
            Finish(pending);
            return "写入授权已失效，本次批量作业未开始写盘。";
        }
        ct.ThrowIfCancellationRequested();
        var result = await bridge.ExecuteAsync(Operation(pending, "Write") with { Files = staged }, ct, progress);
        var verified = result.VerifiedFiles?.ToHashSet() ?? [];
        if (!verified.IsSubsetOf(staged.Select(file => file.Id)))
            throw new InvalidDataException("介质组件回执不属于获批文件清单。");
        if (!result.Ok) logger.LogWarning("批量写入未完成：{Reason}", result.Failure ?? "未返回原因");
        Save(pending with { Phase = "WriteReported", VerifiedFiles = verified.ToArray(),
            WriteComplete = result.Ok && verified.Count == staged.Count, Failure = result.Failure });
        return await RecoverAsync(ct) ?? "请刷新输出状态。";
    }

    private async Task<string?> FinishBatchReportsAsync(Journal pending, CancellationToken ct)
    {
        var batch = pending.Batch ?? throw new InvalidDataException("批量作业缺少申请清单。");
        if (!pending.WriteComplete)
        {
            await SettleOpenBatchAsync(batch, ct);
            Finish(pending);
            return ReviewMessage(pending.Failure);
        }
        var verified = pending.VerifiedFiles?.ToHashSet() ?? [];
        foreach (var member in batch)
        {
            if (member.FileIds.Length == 0 || member.FileIds.Any(id => !verified.Contains(id)))
                throw new InvalidDataException("批量回执缺少已核验文件。");
            foreach (var fileId in member.FileIds)
                await SendDeliveryAsync(member.JobId, "FileVerified", fileId, ct);
            if (member.JobId != pending.Id)
                await SendDeliveryAsync(member.JobId, "BatchDelivered", null, ct);
        }
        Save(pending with { Phase = "ReadyToEject" });
        return null;
    }

    private async Task SettleOpenBatchAsync(BatchMember[] batch, CancellationToken ct)
    {
        foreach (var member in batch)
        {
            using var response = await api.PostAsJsonAsync($"{StationPath}/exports/{member.JobId:D}/events",
                new { action = "CancelUnwritten" }, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                await SendDeliveryAsync(member.JobId, "Uncertain", null, ct);
                continue;
            }
            response.EnsureSuccessStatusCode();
        }
    }

    // 多项申请的文件都写在盘根目录。同名文件追加序号，不建申请子目录。
    private static string UniqueDiskName(string name, HashSet<string> used)
    {
        var candidate = name;
        for (int suffix = 2; !used.Add(candidate); suffix++)
        {
            int dot = name.LastIndexOf('.');
            string stem = dot > 0 ? name[..dot] : name;
            string extension = dot > 0 ? name[dot..] : "";
            string tail = "-" + suffix.ToString();
            if (stem.Length + tail.Length + extension.Length > 180)
                stem = stem[..Math.Max(1, 180 - tail.Length - extension.Length)];
            candidate = stem + tail + extension;
        }
        return candidate;
    }

    private static string ReviewMessage(string? failure) =>
        string.IsNullOrWhiteSpace(failure) ? "专用盘暂停使用并等待核对，已取得的文件回执已登记。"
            : "专用盘暂停使用并等待核对。" + failure;

    private async Task<string?> RecoverAsync(CancellationToken ct, bool allowEject = true)
    {
        if (!File.Exists(JournalPath)) return null;
        var pending = JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(JournalPath, ct), StationWorker.Json)
            ?? throw new InvalidDataException("本地待核对记录无效。");
        switch (pending.Phase)
        {
            case "Writing":
                if (pending.Batch is { Length: > 0 } openBatch)
                {
                    await SettleOpenBatchAsync(openBatch, ct);
                    Finish(pending);
                    return "上次批量作业已取消，请刷新领取任务。";
                }
                using (var response = await api.PostAsJsonAsync($"{StationPath}/exports/{pending.Id:D}/events",
                    new { action = "Uncertain" }, ct))
                    if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
                Finish(pending);
                return "上次作业已完成状态核对，请刷新领取任务。";
            case "WriteReported":
                if (pending.Batch is { Length: > 0 })
                {
                    var batchMessage = await FinishBatchReportsAsync(pending, ct);
                    if (batchMessage is not null) return batchMessage;
                    pending = JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(JournalPath, ct), StationWorker.Json)
                        ?? throw new InvalidDataException("本地待核对记录无效。");
                    goto case "ReadyToEject";
                }
                foreach (var fileId in pending.VerifiedFiles ?? [])
                    await SendDeliveryAsync(pending.Id, "FileVerified", fileId, ct);
                if (!pending.WriteComplete)
                {
                    pending = pending with { Phase = "PartialReported" };
                    Save(pending);
                    goto case "PartialReported";
                }
                pending = pending with { Phase = "ReadyToEject" };
                Save(pending);
                goto case "ReadyToEject";
            case "ReadyToEject":
                await SendDeliveryAsync(pending.Id, "WriteComplete", null, ct);
                pending = pending with { Phase = "EjectPending" };
                Save(pending);
                allowEject = true;
                goto case "EjectPending";
            case "EjectPending":
                if (bridge.EjectWasConfirmed(pending.Id, pending.Binding.Binding.DeviceInstanceId,
                    pending.Binding.Binding.HardwareSerial, pending.Attachment))
                {
                    // Windows already confirmed eject before a service interruption.
                    // Send the durable result, rather than asking for another eject.
                    pending = pending with { Phase = "Ejected" };
                    Save(pending);
                    goto case "Ejected";
                }
                try
                {
                    if (!allowEject || !bridge.EjectDevicePresent(pending.Id, pending.Binding.Binding.DeviceInstanceId,
                        pending.Binding.Binding.HardwareSerial, pending.Attachment))
                    {
                        Finish(pending);
                        return "文件已导出，请核对 U 盘连接状态。";
                    }
                    await bridge.ExecuteAsync(Operation(pending, "Eject"), ct);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or UnauthorizedAccessException)
                {
                    logger.LogWarning("作业 {Job} 已交付，Windows 弹出未完成：{Reason}", pending.Id, error.Message);
                    Finish(pending);
                    return $"文件外发已完成，安全弹出未完成。{error.Message} 可重试或使用 Windows 安全删除硬件。";
                }
                pending = pending with { Phase = "Ejected" };
                Save(pending);
                goto case "Ejected";
            case "Ejected":
                await SendDeliveryAsync(pending.Id, "Ejected", null, ct);
                Finish(pending);
                return "文件外发已完成，U 盘已安全弹出。请使用完成后及时归还该 U 盘。";
            case "PartialReported":
                await SendDeliveryAsync(pending.Id, "Uncertain", null, ct);
                Finish(pending);
                return ReviewMessage(pending.Failure);
            case "StartingReturn":
            case "Cleaning":
            case "Cleaned":
                using (var returned = await api.PostAsJsonAsync($"{StationPath}/returns/{pending.Id:D}",
                    ReturnData(pending, pending.Phase == "Cleaned" ? "Cleaned" : "Failed"), ct))
                {
                    if (!(pending.Phase == "StartingReturn" && returned.StatusCode == HttpStatusCode.Conflict))
                        returned.EnsureSuccessStatusCode();
                }
                Finish(pending);
                return pending.Phase == "Cleaned" ? "归还清理完成。" : "归还操作结果待核对。";
            default:
                throw new InvalidDataException("无法核对本地作业状态。");
        }
    }

    private async Task<BindingCandidatesReply> ListBindingCandidatesAsync(string? token, CancellationToken ct, bool registering)
    {
        if (string.IsNullOrEmpty(token)) return new([], "请重新登录管理员账号。");
        string stage = "查询本机绑定";
        try
        {
            stage = "检查本机 USB 防护及枚举设备";
            var reasons = new List<string>();
            var candidates = bridge.ListEligibleMedia(ct, reason =>
            {
                if (reasons.Count < 12 && !reasons.Contains(reason)) reasons.Add(reason);
            });
            if (registering)
            {
                // 已绑定的旧盘也可补采子实例，不允许通过补采重新绑定或格式化。
                if (!await CanRegisterAsync(token, ct)) return new([], "请使用管理员账号登记。");
                var devicesForRegistration = candidates.Select(device => device.NeedsConfiguration ? device :
                    device with { DiskInstanceId = FileExport.WindowsMedia.UsbProvisioning.HistoricalDisk(device.DeviceInstanceId) }).ToArray();
                return new(devicesForRegistration, reasons.Count == 0 ? null : string.Join("；", reasons));
            }
            stage = "查询服务器允许绑定的介质";
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{StationPath}/bindings/available");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = JsonContent.Create(candidates.Select(candidate => candidate.HardwareSerial).ToArray());
            using var response = await api.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("介质查询失败：{Stage}，HTTP {Code}", stage, (int)response.StatusCode);
                return new([], $"{stage}失败：{BindingError(response.StatusCode)}");
            }
            var available = await response.Content.ReadFromJsonAsync<string[]>(ct)
                ?? throw new IOException("服务端未返回可绑定盘。");
            var devices = candidates.Where(candidate => available.Contains(candidate.HardwareSerial, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (devices.Length > 0) return new(devices, reasons.Count == 0 ? null : string.Join("；", reasons));
            if (candidates.Count > 0)
                return new([], "检测到移动存储设备，但当前设备已被绑定、挂失或正在其他输出机配置。");
            if (reasons.Count > 0)
                return new([], "已检测到 USB 存储设备，但未满足当前绑定条件：" + string.Join("；", reasons));
            return new([], "未检测到符合条件的 USB 存储设备。请插入专用 U 盘；虚拟机请确认设备已连接至虚拟机。");
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            var cause = error;
            while (cause.InnerException is { } inner) cause = inner;
            string code = error is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" :
                cause is System.ComponentModel.Win32Exception native ? $"Windows 错误 {native.NativeErrorCode}" :
                $"{cause.GetType().Name}，0x{cause.HResult:X8}";
            // 不将证书、连接字符串、会话或其他异常原文写入诊断日志。
            logger.LogWarning("介质查询失败：{Stage}，{Code}", stage, code);
            string detail = stage == "检查本机 USB 防护及枚举设备" && error is InvalidOperationException &&
                (error.Message.StartsWith("必须先在输出机禁用", StringComparison.Ordinal) ||
                 error.Message.StartsWith("Windows 仍公开", StringComparison.Ordinal))
                ? error.Message : code;
            return new([], $"{stage}失败：{detail}。请查看输出服务诊断日志。");
        }
    }

    private async Task<bool> CanRegisterAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "media-management/devices");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await api.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    private async Task<string> ApplyRegisteredDeviceAsync(StationCommand input, CancellationToken ct)
    {
        if (input.DeviceInstanceId is not { Length: > 0 } instance || input.HardwareSerial is not { Length: > 0 } serial)
            return "请选择要配置的专用盘。";
        if (string.IsNullOrEmpty(input.Token) || !await CanRegisterAsync(input.Token, ct)) return "请使用管理员账号登记。";
        await StageDeviceAsync(instance, ct);
        var candidate = bridge.ListEligibleMedia(ct).SingleOrDefault(device =>
            device.DeviceInstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase) &&
            device.HardwareSerial.Equals(serial, StringComparison.OrdinalIgnoreCase));
        if (candidate is null) return "本机未检测到所选设备，请重新插入并检查驱动状态。";
        // 配置流程会预置驱动，并在设备重新枚举后核验私有接口。
        await bridge.ConfigureSelectedMediaAsync(candidate, ct);
        return "本机驱动已就绪。已有绑定的盘无需重新绑定。";
    }

    private async Task<string> CancelPreparationAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return "请重新登录管理员账号。";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{StationPath}/bindings/prepare/cancel");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await api.SendAsync(request, ct);
        return response.IsSuccessStatusCode ? "未完成的介质配置已取消，原绑定保持不变。" : BindingError(response.StatusCode);
    }

    private async Task<string> ChangeBindingAsync(StationCommand input, CancellationToken ct, Action<int, string>? progress = null)
    {
        if (string.IsNullOrEmpty(input.Token)) return "请重新登录管理员账号。";
        string stage = "查询当前绑定";
        try
        {
        progress?.Invoke(0, "正在核对所选设备及绑定权限");
        var current = await CurrentAsync(ct);
        if (input.Action == "Release")
        {
            if (current is null || input.BindingId != current.BindingId) return "绑定已变更，请刷新后重试。";
        }
        else if (input.BindingId is Guid previous && previous != current?.BindingId)
            return "绑定已变更，请刷新后重试。";
        using var request = new HttpRequestMessage(input.Action == "Bind" ? HttpMethod.Post : HttpMethod.Delete,
            input.Action == "Bind" ? $"{StationPath}/bindings" : $"{StationPath}/bindings/{current!.BindingId:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", input.Token);
        if (input.Action == "Bind")
        {
            if (input.DeviceInstanceId is not { Length: > 0 } instance ||
                input.HardwareSerial is not { Length: > 0 } serial)
                return "请选择可绑定的 U 盘。";
            if (!input.ConfirmFormat || input.FileSystem is not ("NTFS" or "exFAT" or "FAT32") || input.CapacityBytes is null or < 0)
                return "请确认文件系统，并明确确认格式化所选 U 盘。";
            stage = "核对所选设备";
            var disk = bridge.ListEligibleMedia(ct).SingleOrDefault(candidate =>
                candidate.DeviceInstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase) &&
                candidate.HardwareSerial.Equals(serial, StringComparison.OrdinalIgnoreCase));
            if (disk is null || disk.CapacityBytes != input.CapacityBytes)
                return "所选 U 盘已拔出或状态已变化，请刷新列表。";
            // 先取得目标介质的排他配置资格；列表查询不能替代破坏性操作授权。
            stage = "获取服务器绑定授权";
            using var reserve = new HttpRequestMessage(HttpMethod.Post, $"{StationPath}/bindings/prepare");
            reserve.Headers.Authorization = new AuthenticationHeaderValue("Bearer", input.Token);
            reserve.Content = JsonContent.Create(new { previousBindingId = input.BindingId,
                disk.AssetTag, disk.DeviceInstanceId, disk.HardwareSerial, disk.CapacityBytes, input.FileSystem });
            using var reserved = await api.SendAsync(reserve, ct);
            if (!reserved.IsSuccessStatusCode)
            {
                var body = (await reserved.Content.ReadAsStringAsync(ct)).Trim().Trim('"');
                var detail = body is { Length: > 0 and <= 200 } && !body.Contains('\n') && !body.Contains('<')
                    ? body : BindingError(reserved.StatusCode);
                return $"{stage}失败：{detail}";
            }
            var reservation = await reserved.Content.ReadFromJsonAsync<BindingPreparation>(ct)
                ?? throw new IOException("服务端未返回介质配置资格。");
            if (reservation.Id == Guid.Empty)
                throw new IOException("服务端介质配置编号无效。");
            // 失败时保留配置资格与旧绑定，不会让其他站点抢占该盘。相同确认可以重试。
            stage = "配置 WinUSB 驱动及设备权限";
            progress?.Invoke(1, "正在配置 WinUSB 驱动及设备权限");
            logger.LogInformation("介质绑定：{Stage}", stage);
            await StageDeviceAsync(instance, ct);
            disk = await bridge.ConfigureSelectedMediaAsync(disk, ct);
            stage = "初始化并验证文件系统";
            logger.LogInformation("介质绑定：{Stage}", stage);
            bridge.InitializeSelectedMedia(disk.DeviceInstanceId, disk.HardwareSerial, disk.CapacityBytes, input.FileSystem!, ct, progress);
            request.Content = JsonContent.Create(new { bindingId = reservation.Id, previousBindingId = input.BindingId,
                disk.AssetTag, disk.DeviceInstanceId, disk.HardwareSerial, disk.CapacityBytes, input.FileSystem, verifiedInitializedEmptyDisk = true });
        }
        stage = "保存服务器绑定记录";
        progress?.Invoke(5, "正在保存绑定记录");
        using var response = await api.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return $"{stage}失败：{BindingError(response.StatusCode)}";
        progress?.Invoke(6, "介质绑定完成");
        return "绑定设置已保存。";
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            var detail = FileExport.Diagnostics.DiagnosticLogProvider.DescribeException(error);
            logger.LogWarning("介质绑定失败：{Stage}；{Diagnostic}", stage, detail);
            // Local media I/O errors describe the device operation, not credentials or HTTP payloads.
            string reason = stage == "初始化并验证文件系统" && error is IOException or InvalidDataException or System.ComponentModel.Win32Exception
                ? error.GetBaseException() is System.ComponentModel.Win32Exception usbError
                    ? $"{error.Message}（Windows 错误 {usbError.NativeErrorCode}）"
                    : error.Message
                : error is UsbProvisioningException ? error.Message :
                error is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" :
                error is System.ComponentModel.Win32Exception native ? $"Windows 错误 {native.NativeErrorCode}" :
                $"{error.GetType().Name} (0x{error.HResult:X8})";
            if (stage == "初始化并验证文件系统") logger.LogWarning("介质初始化失败原因：{Reason}", reason);
            return $"{stage}失败：{reason}。请查看输出服务诊断日志。";
        }
    }

    private static string BindingError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "登录已失效，请重新登录。",
        HttpStatusCode.Forbidden => "当前账号或输出机无权管理绑定。",
        HttpStatusCode.Conflict => "绑定状态已变化，或此盘已被使用，请刷新后重试。",
        _ => $"无法读取或更新介质绑定（HTTP {(int)status}）。"
    };

    private async Task<BindingView?> CurrentAsync(CancellationToken ct) => await ReadBindingAsync(null, null, ct);

    private async Task<BindingView?> CurrentForDeviceAsync(string instance, string serial, CancellationToken ct) =>
        await ReadBindingAsync(instance, serial, ct);

    // 优先使用当前插在本机、且状态符合操作的专用盘，使另一台电脑登记的盘也能在这里领取或归还。
    private async Task<BindingView?> OperatingBindingAsync(MediaState? prefer, CancellationToken ct, bool connectedOnly = false)
    {
        BindingView? connected = null;
        foreach (var disk in bridge.ConnectedExportDisks())
        {
            var match = await CurrentForDeviceAsync(disk.InstanceId, disk.Serial, ct);
            if (match is null) continue;
            if (prefer is MediaState wanted && match.Binding.State == wanted) return match;
            connected ??= match;
        }
        return connectedOnly ? connected : connected ?? await CurrentAsync(ct);
    }

    private async Task<BindingView?> ReadBindingAsync(string? instance, string? serial, CancellationToken ct)
    {
        var path = $"{StationPath}/bindings/current";
        if (instance is not null && serial is not null)
            path += $"?deviceInstance={Uri.EscapeDataString(instance)}&hardwareSerial={Uri.EscapeDataString(serial)}";
        using var result = await api.GetAsync(path, ct);
        if (result.StatusCode == HttpStatusCode.NotFound) return null;
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<BindingView>(ct) ?? throw new IOException("绑定响应为空。");
    }

    private async Task<bool> SendDeliveryAsync(Guid id, string action, Guid? fileId, CancellationToken ct)
    {
        using var result = await api.PostAsJsonAsync($"{StationPath}/exports/{id:D}/events", new { action, fileId }, ct);
        if (result.StatusCode == HttpStatusCode.Conflict && action is ("BeginWrite" or "AuthorizeEject"))
            return false;
        result.EnsureSuccessStatusCode();
        return true;
    }

    private static object ReturnData(Journal pending, string action) => new { pending.Binding.BindingId,
        pending.Binding.Binding.DeviceInstanceId, pending.Binding.Binding.HardwareSerial, action };

    private static BridgeOperation Operation(Journal pending, string action) =>
        new(action, pending.Id, pending.Binding.Binding.DeviceInstanceId,
            pending.Binding.Binding.HardwareSerial, pending.Attachment);

    private void Save(Journal pending)
    {
        string temporary = JournalPath + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, pending, StationWorker.Json);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, JournalPath, overwrite: true);
    }

    private void Finish(Journal completed)
    {
        var ids = new HashSet<Guid> { completed.Id };
        if (completed.Batch is not null)
            foreach (var member in completed.Batch) ids.Add(member.JobId);
        foreach (var id in ids)
        {
            string directory = Path.Combine(root, id.ToString("N"));
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
        File.Delete(JournalPath);
    }

    private sealed record Journal(Guid Id, BindingView Binding, string Attachment, string Phase,
        Guid[]? VerifiedFiles = null, bool WriteComplete = false, BatchMember[]? Batch = null, string? Failure = null);
    private sealed record BatchMember(Guid JobId, Guid RequestId, string Folder, Guid[] FileIds);
    private sealed record BatchClaim(BatchJob[] Jobs);
    private sealed record BatchJob(Guid JobId, Guid RequestId, string Number, DeliveryFile[] Files);
    private sealed record BindingView(Guid BindingId, string AssetTag, ActiveBinding Binding, string FileSystem = "FAT32");
    private sealed record DeliveryFile(Guid Id, string Name, long Length, string Sha256);
    private sealed record BindingPreparation(Guid Id);
}
