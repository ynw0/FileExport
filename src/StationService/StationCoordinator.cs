using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.StationService;

internal sealed class StationCoordinator
{
    private readonly HttpClient api;
    private readonly Guid station;
    private readonly MediaBridge bridge;
    private readonly string root;
    private readonly SemaphoreSlim gate = new(1);
    private string JournalPath => Path.Combine(root, "operation.json");
    private string StationPath => $"stations/{station:D}";

    internal StationCoordinator(HttpClient client, Guid stationId, string executable, string data)
    {
        if (!Path.IsPathFullyQualified(data)) throw new ArgumentException("输出服务数据目录必须为绝对路径。");
        api = client;
        station = stationId;
        bridge = new MediaBridge(executable);
        root = data;
        Directory.CreateDirectory(root);
    }

    internal async Task<string> HandleAsync(StationCommand input, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (input.Action == "Binding")
            {
                var binding = await CurrentAsync(ct);
                return binding is null ? "none" : $"{binding.BindingId:D}|{binding.AssetTag}";
            }
            if (input.Action == "Status")
            {
                var result = await RecoverAsync(ct);
                if (result is not null) return result;
                var current = await CurrentAsync(ct);
                if (current is null) return "输出机未绑定专用 U 盘。";
                var detected = await bridge.ExecuteAsync(new("Observe", current.Binding.CheckoutId), ct);
                var decision = MediaInsertionPolicy.Evaluate(station, current.Binding, detected.Observation);
                return decision == InsertionDecision.AwaitApprovedClaim ? "绑定盘已就绪。" : "请插入本机绑定的可用 U 盘。";
            }

            if (File.Exists(JournalPath)) return "上次作业尚待对账，请先刷新输出机状态。";
            return input.Action switch
            {
                "Bind" or "Release" => await ChangeBindingAsync(input, ct),
                "Export" when input.RequestId is Guid request && !string.IsNullOrEmpty(input.Token) =>
                    await ExportAsync(request, input.Token, ct),
                _ => "无法识别操作或缺少授权。"
            };
        }
        finally { gate.Release(); }
    }

    internal async Task PollAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(JournalPath))
            {
                await RecoverAsync(ct);
                return;
            }
            var current = await CurrentAsync(ct);
            if (current?.Binding.CheckoutId is not Guid job || current.Binding.State != MediaState.CheckedOut) return;
            var connected = await bridge.ExecuteAsync(new("Observe", job), ct);
            if (MediaInsertionPolicy.Evaluate(station, current.Binding, connected.Observation)
                != InsertionDecision.RequestReturnCleaning || string.IsNullOrWhiteSpace(connected.Attachment)) return;

            var pending = new Journal(job, current, connected.Attachment, "StartingReturn");
            Save(pending);
            var input = ReturnData(pending, "Begin");
            using var begin = await api.PostAsJsonAsync($"{StationPath}/returns/{job:D}", input, ct);
            if (!begin.IsSuccessStatusCode)
            {
                if ((int)begin.StatusCode < 500) Finish(pending);
                begin.EnsureSuccessStatusCode();
            }
            Save(pending with { Phase = "Cleaning" });
            await bridge.ExecuteAsync(Operation(pending, "Clean"), ct);
            Save(pending with { Phase = "Cleaned" });
            await RecoverAsync(ct);
        }
        finally { gate.Release(); }
    }

    private async Task<string> ExportAsync(Guid requestId, string token, CancellationToken ct)
    {
        var current = await CurrentAsync(ct);
        if (current is null) return "输出机未绑定专用 U 盘。";
        var observed = await bridge.ExecuteAsync(new("Observe"), ct);
        if (string.IsNullOrWhiteSpace(observed.Attachment) ||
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
        foreach (var file in files)
            staged.Add(await DownloadAsync(pending.Id, file, ct));
        if (!await SendDeliveryAsync(pending.Id, "BeginWrite", null, ct))
        {
            await SendDeliveryAsync(pending.Id, "Uncertain", null, ct);
            Finish(pending);
            return "写入授权已失效，本次作业未开始写盘。";
        }
        var result = await bridge.ExecuteAsync(Operation(pending, "Write") with { Files = staged }, ct);
        var verified = result.VerifiedFiles?.ToHashSet() ?? [];
        if (!verified.IsSubsetOf(staged.Select(file => file.Id)))
            throw new InvalidDataException("介质组件回执不属于获批文件清单。");
        // 在网络回执前保存组件结果，断网后只重发已经取得的逐件回执。
        Save(pending with { Phase = "WriteReported", VerifiedFiles = verified.ToArray(),
            WriteComplete = result.Ok && verified.Count == staged.Count });
        return await RecoverAsync(ct) ?? "请刷新输出状态。";
    }

    private async Task<StagedFile> DownloadAsync(Guid job, DeliveryFile file, CancellationToken ct)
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
        while ((count = await content.ReadAsync(bytes, ct)) != 0)
        {
            length += count;
            if (length > file.Length) throw new IOException("实际文件超出审批清单。");
            hash.AppendData(bytes, 0, count);
            await output.WriteAsync(bytes.AsMemory(0, count), ct);
        }
        if (length != file.Length || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
            throw new IOException("下载文件内容与审批清单不符。");
        output.Flush(flushToDisk: true);
        return new(file.Id, file.Name, path, file.Length, file.Sha256);
    }

    private async Task<string?> RecoverAsync(CancellationToken ct)
    {
        if (!File.Exists(JournalPath)) return null;
        var pending = JsonSerializer.Deserialize<Journal>(await File.ReadAllTextAsync(JournalPath, ct), StationWorker.Json)
            ?? throw new InvalidDataException("本地待核对记录无效。");
        switch (pending.Phase)
        {
            case "Writing":
                using (var response = await api.PostAsJsonAsync($"{StationPath}/exports/{pending.Id:D}/events",
                    new { action = "Uncertain" }, ct))
                    if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
                Finish(pending);
                return "上次作业已完成状态核对，请刷新领取任务。";
            case "WriteReported":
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
                await SendDeliveryAsync(pending.Id, "ReadyToEject", null, ct);
                if (!await SendDeliveryAsync(pending.Id, "AuthorizeEject", null, ct))
                {
                    pending = pending with { Phase = "PartialReported" };
                    Save(pending);
                    goto case "PartialReported";
                }
                await bridge.ExecuteAsync(Operation(pending, "Eject"), ct);
                pending = pending with { Phase = "Ejected" };
                Save(pending);
                goto case "Ejected";
            case "Ejected":
                await SendDeliveryAsync(pending.Id, "Ejected", null, ct);
                Finish(pending);
                return "文件外发已完成，请使用完成后及时归还该 U 盘。";
            case "PartialReported":
                await SendDeliveryAsync(pending.Id, "Uncertain", null, ct);
                Finish(pending);
                return "专用盘暂停使用并等待核对，已取得的文件回执已登记。";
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

    private async Task<string> ChangeBindingAsync(StationCommand input, CancellationToken ct)
    {
        if (input.Login is not { Length: > 0 } login || input.Password is not { Length: > 0 } password)
            return "请输入管理员账号及口令。";
        var current = await CurrentAsync(ct);
        if (input.BindingId != current?.BindingId) return "绑定已变更，请刷新后重试。";
        if (input.Action == "Release" && current is null) return "当前没有绑定。";
        using var request = new HttpRequestMessage(input.Action == "Bind" ? HttpMethod.Post : HttpMethod.Delete,
            input.Action == "Bind" ? $"{StationPath}/bindings" : $"{StationPath}/bindings/{current!.BindingId:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login}:{password}")));
        if (input.Action == "Bind")
        {
            if (string.IsNullOrWhiteSpace(input.AssetTag)) return "请输入资产号。";
            var observed = await bridge.ExecuteAsync(new("Observe"), ct);
            if (!observed.InitializedEmpty || observed.Observation is not { VerifiedExportDisk: true } disk)
                return "请插入已受控初始化的空白专用盘。";
            request.Content = JsonContent.Create(new { bindingId = Guid.NewGuid(), previousBindingId = current?.BindingId,
                assetTag = input.AssetTag.Trim(), disk.DeviceInstanceId, disk.HardwareSerial, verifiedInitializedEmptyDisk = true });
        }
        using var response = await api.SendAsync(request, ct);
        return response.IsSuccessStatusCode ? "绑定设置已保存。" : $"绑定设置失败（HTTP {(int)response.StatusCode}）。";
    }

    private async Task<BindingView?> CurrentAsync(CancellationToken ct)
    {
        using var result = await api.GetAsync($"{StationPath}/bindings/current", ct);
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
        string directory = Path.Combine(root, completed.Id.ToString("N"));
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
        File.Delete(JournalPath);
    }

    private sealed record Journal(Guid Id, BindingView Binding, string Attachment, string Phase,
        Guid[]? VerifiedFiles = null, bool WriteComplete = false);
    private sealed record BindingView(Guid BindingId, string AssetTag, ActiveBinding Binding);
    private sealed record DeliveryFile(Guid Id, string Name, long Length, string Sha256);
}
