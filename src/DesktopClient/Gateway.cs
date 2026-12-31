using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.DesktopClient;

internal sealed class Gateway(Uri address) : IDisposable
{
    private readonly HttpClient http = new(ClientSite.Handler(address))
        { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };

    internal Uri ServerAddress => http.BaseAddress!;
    internal string? Token { get; set; }
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim StationGate = new(1, 1);

    internal async Task<T> GetAsync<T>(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);
        return await response.Content.ReadFromJsonAsync<T>(Json) ?? throw new InvalidDataException("服务器返回空数据。");
    }

    internal async Task<string> GetTextAsync(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);
        return await response.Content.ReadAsStringAsync();
    }

    internal async Task<byte[]> GetImageAsync(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path);
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal async Task<Session> LoginAsync(string login, string password)
    {
        using var response = await SendAsync(HttpMethod.Post, "session", JsonContent.Create(new { login, password }));
        return await response.Content.ReadFromJsonAsync<Session>(Json) ?? throw new InvalidDataException("登录响应为空。");
    }

    internal async Task PostAsync(string path, object? payload = null)
    {
        using var response = await SendAsync(HttpMethod.Post, path, payload is null ? null : JsonContent.Create(payload));
    }

    internal async Task PutAsync(string path, object payload)
    {
        using var response = await SendAsync(HttpMethod.Put, path, JsonContent.Create(payload));
    }

    internal async Task<AccountImportReply> ImportAccountsAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        using var response = await SendAsync(HttpMethod.Post, "accounts/import", content);
        return await response.Content.ReadFromJsonAsync<AccountImportReply>(Json) ?? throw new InvalidDataException("服务器未返回导入结果。");
    }

    internal async Task LogoutAsync()
    {
        try { using var response = await SendAsync(HttpMethod.Delete, "session"); }
        finally { Token = null; }
    }

    internal async Task UploadAsync(Guid request, string file)
    {
        await using var source = File.OpenRead(file);
        using var body = new StreamContent(source);
        using var message = new HttpRequestMessage(HttpMethod.Put, $"requests/{request:D}/files/{Guid.NewGuid():D}");
        message.Content = body;
        message.Headers.Add("X-File-Name", Uri.EscapeDataString(Path.GetFileName(file)));
        using var response = await SendAsync(message, streamingUpload: true);
    }

    internal static async Task<string> StationAsync(object request, Action<int, string>? progress = null,bool cancelChannel=false)
    {
        if (!cancelChannel) await StationGate.WaitAsync();
        try { return await SendStationAsync(request, progress, cancelChannel); }
        finally { if (!cancelChannel) StationGate.Release(); }
    }

    private static async Task<string> SendStationAsync(object request, Action<int,string>? progress,bool cancelChannel)
    {
        var command = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        using var document = JsonDocument.Parse(command);
        string action = document.RootElement.GetProperty("action").GetString() ?? "Unknown";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var deadline = action is "Status" or "Binding" or "CancelExport" or "Enroll"
            ? new CancellationTokenSource(TimeSpan.FromSeconds(20)) : null;
        CancellationToken ct = deadline?.Token ?? CancellationToken.None;
        using var pipe = new NamedPipeClientStream(".", cancelChannel?"FileExportStationCancel":"FileExportStation",
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(3000);
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        var expected = new NTAccount(StationSecurity.AccountName).Translate(typeof(SecurityIdentifier));
        if (!expected.Equals(owner))
            throw new IOException("无法确认本机输出服务身份。");
        pipe.ReadMode = PipeTransmissionMode.Message;
        await pipe.WriteAsync(command.AsMemory(), ct);
        var bytes = new byte[8192];
        while (true)
        {
            using var response = new MemoryStream();
            do
            {
                int length = await pipe.ReadAsync(bytes.AsMemory(), ct);
                if (length == 0) throw new IOException("输出服务未返回完整结果。");
                response.Write(bytes, 0, length);
            } while (!pipe.IsMessageComplete);
            var result = Encoding.UTF8.GetString(response.ToArray());
            if (progress is not null && result.StartsWith('\u001e'))
            {
                using var frame = JsonDocument.Parse(result[1..]);
                progress(frame.RootElement.GetProperty("completed").GetInt32(),
                    frame.RootElement.GetProperty("message").GetString() ?? "");
                continue;
            }
            ClientDiagnostics.Write("输出服务响应", $"{action}，{clock.ElapsedMilliseconds} ms，{response.Length} bytes");
            if (action is "Export" or "Eject" && result.Contains("弹出未完成", StringComparison.Ordinal))
                ClientDiagnostics.Write("安全弹出未完成", result);
            return result;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        return await SendAsync(message);
    }

    internal async Task DownloadAsync(Guid request, FileRow file, string target)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"reviews/{request:D}/files/{file.Id:D}/download");
        using var response = await SendAsync(message, streamResponse: true);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await response.Content.CopyToAsync(output);
                if (output.Length != file.Length) throw new IOException("下载不完整，请重试。");
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, bool streamingUpload = false, bool streamResponse = false)
    {
        if (Token is not null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var deadline = streamingUpload ? null : new CancellationTokenSource(TimeSpan.FromMinutes(5));
        HttpResponseMessage response;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var completion = streamResponse ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            response = await http.SendAsync(message, completion, deadline?.Token ?? CancellationToken.None);
            ClientDiagnostics.Write("API 响应", $"{message.Method} {message.RequestUri?.OriginalString.Split('?')[0]} {(int)response.StatusCode}，{clock.ElapsedMilliseconds} ms");
        }
        catch (Exception error) { ClientDiagnostics.Write("API 连接失败", error.GetType().Name); throw; }
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            string reason = (int)response.StatusCode switch
            {
                401 => "账号、口令或会话无效。",
                403 => "当前账号无权执行此操作。",
                404 => "找不到所选记录。",
                409 => "记录状态已变化，请刷新后重试。",
                410 => "该申请的预览已到期清理。",
                413 => "文件超过上传大小限制。",
                429 => "操作过于频繁，请稍后再试。",
                _ => $"服务器返回 HTTP {(int)response.StatusCode}。"
            };
            if ((int)response.StatusCode is 400 or 403)
            {
                try { reason = await response.Content.ReadFromJsonAsync<string>(Json) ?? reason; }
                catch (JsonException) { }
                catch (NotSupportedException) { }
            }
            throw new IOException(reason);
        }
    }

    public void Dispose() => http.Dispose();
}

internal sealed record Session(string Token, string Login, string[] Roles, bool MustChangePassword = false);
internal sealed record Reviewer(Guid Id, string Login, string FullName, bool Online = false)
{
    public string DisplayName => (Login == FullName ? Login : $"{FullName}（{Login}）") + (Online ? "  · 在线" : "  · 离线");
}
internal sealed record FileRow(Guid Id, string Name, long Length, string ScanStatus, string? ScanMessage, string? Findings, int PreviewPages, bool HasPreview = false, int Progress = 0, string? ProgressDetail = null)
{
    public string SizeText => Length < 1024 ? $"{Length} B" : Length < 1048576 ? $"{Length / 1024d:0.##} KiB" : Length < 1073741824 ? $"{Length / 1048576d:0.##} MiB" : $"{Length / 1073741824d:0.##} GiB";
    internal Match[] Matches { get; } = JsonSerializer.Deserialize<Match[]>(Findings ?? "[]", Gateway.Json) ?? [];
    public int ScanPercent => ScanStatus is "Complete" or "Incomplete" ? 100 : Progress;
    public string Result
    {
        get
        {
            if (ScanStatus == "Pending")
                return Progress <= 0 && string.IsNullOrEmpty(ProgressDetail) ? "待检测" :
                    "检测中" + (Progress > 0 ? $" {Progress}%" : "") + (string.IsNullOrEmpty(ProgressDetail) ? "" : $" · {ProgressDetail}");
            var summary = Matches.Length == 0 ? "未发现关键词" :
                string.Join("、", Matches.Select(m => m.Marker).Distinct().Take(4)) + $" · {Matches.Length} 处";
            if (Matches.Any(m => m.Note is not null || m.Location.Contains("批注"))) summary = "批注命中 · " + summary;
            if (Matches.Any(m => m.Location == "文件名")) summary = "文件名命中 · " + summary;
            if (ScanStatus == "Incomplete") return Matches.Length == 0 ? "检测不完整" : summary + " · 检测不完整";
            return string.IsNullOrWhiteSpace(ScanMessage) ? summary : summary + " · OCR 质量提示";
        }
    }
}
internal sealed record Match(string Marker, string Location, string? Note = null);
internal sealed record RequestRow(Guid Id, string Requester, string Reviewer, string Recipient, string Purpose,
    string Status, string? Decision, DateTime CreatedAt, FileRow[] Files, Guid? SupersedesId, DateTime? CancelRequestedAt, string Number = "", string? Signer = null, DateTime? DecidedAt = null)
{
    public string FileCount => $"{Files.Length} 个";
    public string TotalSize { get { long size=Files.Sum(file=>file.Length); return size<1024?$"{size} B":size<1048576?$"{size/1024d:0.##} KiB":$"{size/1048576d:0.##} MiB"; } }
    public string DisplayState => Status=="Approved"?"审批通过":State;
    public string ScanSummary => Files.Length==0?"未添加文件":Files.Any(file=>file.ScanStatus=="Pending")?(Status=="Scanning"?"检测中":"待检测"):Files.Any(file=>file.ScanStatus=="Incomplete")?"检测不完整":Files.Any(file=>!string.IsNullOrWhiteSpace(file.ScanMessage))?"检测完成 · 有质量提示":"检测完成";
    public string State => Status switch
    {
        "Draft" => "草稿", "Scanning" => "检测中", "Review" => "待审批",
        "Approved" => "审批已通过，请前往输出机", "Rejected" => "已驳回", "Canceled" => "已撤销",
        "Exporting" when CancelRequestedAt.HasValue => "已请求撤销，等待输出结果",
        "Exporting" => "正在导出", "Delivered" => "已导出", "NeedsReview" => "待核对", _ => Status
    };
}
internal sealed record ExportRow(Guid Id, string Recipient, string Purpose, DateTime CreatedAt, string Number = "");
internal sealed record AuditRow(DateTime Time, string Action, Guid? Request, string User, Guid? Station, string? Asset,
    string? Reason, string[] Files, string? Number = null)
{
    public DateTime LocalTime => Time.ToLocalTime();
    public string FileNames => string.Join("、", Files);
    public string Description => Action switch
    {
        "ReviewDownload" => "审批人请求下载原件",
        "Bind" => "绑定专用盘", "Release" => "解除绑定", "ReportLost" => "挂失",
        "Quarantine" => "隔离退役", "Restore" => "恢复待核对", "FileContentPurged" => "清理到期内容", _ => Action
    };
}

internal sealed record AuditPage(AuditRecordRow[] Records,bool HasMore);
internal sealed record AuditRecordRow(Guid? Request,string Number,DateTime Time,string Person,string Recipient,string Asset,
    int FileCount,long TotalSize,int Verified,string Category,string Stage,DateTime Activity,string Reason,long EventId)
{
    public DateTime LocalTime=>Time.ToLocalTime();
    public string DisplayNumber=>Request.HasValue?Number:"介质操作";
    public string FileSummary=>Request.HasValue?$"{FileCount} 个 · {AuditFileRow.FormatSize(TotalSize)}":"—";
    public string StatusText=>Category=="介质操作"?Stage:Category+" · "+Stage;
}
internal sealed record AuditDetailRow(string Number,string Requester,string Reviewer,string Recipient,string Purpose,
    string Decision,string Signer,DateTime? DecidedAt,AuditFileRow[] Files,AuditEventRow[] Events);
internal sealed record AuditFileRow(string Name,long Length,string ScanResult,string ScanMessage,string Findings,int[] VerifiedAttempts)
{
    internal static string FormatSize(long n)=>n<1024?$"{n} B":n<1048576?$"{n/1024d:0.##} KB":n<1073741824?$"{n/1048576d:0.##} MB":$"{n/1073741824d:0.##} GB";
    public string SizeText=>FormatSize(Length);
    public string OutputState=>VerifiedAttempts.Length==0?"未确认写入":$"第 {string.Join("、",VerifiedAttempts)} 次已核验";
    public string Evidence
    {
        get
        {
            var matches=JsonSerializer.Deserialize<Match[]>(Findings,Gateway.Json)??[];
            return string.Join("\n",new[]{ScanMessage}.Where(s=>!string.IsNullOrWhiteSpace(s)).Concat(
                matches.GroupBy(m=>new{m.Marker,m.Location,m.Note}).Select(g=>$"{g.Key.Marker} · {g.Key.Location} · {g.Count()} 处"+(g.Key.Note is null?"":" · "+g.Key.Note))));
        }
    }
}
internal sealed record AuditEventRow(DateTime Time,string Action,string User,string Asset,int Attempt,string File)
{
    public DateTime LocalTime=>Time.ToLocalTime();
    public string AttemptText=>Attempt==0?"":$"第 {Attempt} 次";
}

internal sealed record AccountImportReply(int Imported, int Skipped, int Failed, AccountImportRow[] Rows);
internal sealed record AccountImportRow(int Row, string Login, string Status, string Message);
