using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FileExport.MediaPolicy;
using FileExport.Diagnostics;

namespace FileExport.StationService;

internal sealed record StationCommand(string Action, string? Token, Guid? RequestId,
    string? DeviceInstanceId, string? HardwareSerial, Guid? BindingId, string? FileSystem = null,
    long? CapacityBytes = null, bool ConfirmFormat = false, bool ReportProgress = false, Guid[]? RequestIds = null,
    bool IncludeMedia = false);

internal sealed class StationWorker(StationCoordinator station, ILogger<StationWorker> logger) : BackgroundService
{
    internal const string PipeName = "FileExportStation";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim syncPolicy = new(0, 1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(ListenAsync(stoppingToken), ListenAsync(stoppingToken,true), PollAsync(stoppingToken), HeartbeatAsync(stoppingToken), PolicyAsync(stoppingToken), MonitorPhysicalRemovalAsync(stoppingToken));

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await station.HeartbeatAsync(timeout.Token);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("输出服务心跳未确认：{Diagnostic}", DiagnosticLogProvider.DescribeException(error));
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task PolicyAsync(CancellationToken ct)
    {
        do
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await station.ApplyExportDevicePolicyAsync(timeout.Token);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("专用盘驱动策略未确认：{Diagnostic}", DiagnosticLogProvider.DescribeException(error));
            }
            await syncPolicy.WaitAsync(TimeSpan.FromSeconds(15), ct);
        } while (!ct.IsCancellationRequested);
    }

    private async Task ListenAsync(CancellationToken ct,bool cancelOnly=false)
    {
        var acl = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        var serviceAccount = (SecurityIdentifier)new NTAccount(StationSecurity.AccountName)
            .Translate(typeof(SecurityIdentifier));
        if (!serviceAccount.Equals(identity.User))
            throw new InvalidOperationException("输出机服务必须以专用虚拟账户启动。");
        acl.SetOwner(serviceAccount);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(serviceAccount,
            PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize, AccessControlType.Allow));
        while (!ct.IsCancellationRequested)
        {
            using var pipe = NamedPipeServerStreamAcl.Create(cancelOnly?PipeName+"Cancel":PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 8192, acl);
            await pipe.WaitForConnectionAsync(ct);
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[8192];
                int count = await pipe.ReadAsync(bytes, readTimeout.Token);
                if (count == 0 || !pipe.IsMessageComplete) continue;
                var request = JsonSerializer.Deserialize<StationCommand>(bytes.AsSpan(0, count), Json);
                if (request is null) continue;
                string operation = request.Action is "Status" or "Binding" or "BindingCandidates" or "RegistrationCandidates" or "Bind" or "Release" or
                    "Enroll" or "Export" or "Eject" or "CancelPreparation" or "ApplyRegisteredDevice" or "CancelExport" ? request.Action : "Unknown";
                var clock = System.Diagnostics.Stopwatch.StartNew();
                if (operation != "Status") logger.LogInformation("收到输出端命令：{Action}", operation);
                if(cancelOnly)
                {
                    string result=request.Action=="CancelExport"?station.CancelExport(request):"无效的取消操作。";
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(result),ct);
                    continue;
                }
                Action<int, string>? progress = null;
                if (request.Action is ("Bind" or "Export") && request.ReportProgress)
                {
                    bool connected = true;
                    progress = (completed, description) =>
                    {
                        if (!connected) return;
                        try
                        {
                            // Each pipe message is framed independently; older clients do not request progress.
                            var frame = Encoding.UTF8.GetBytes("\u001e" + JsonSerializer.Serialize(new { completed, message = description }, Json));
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            deadline.CancelAfter(TimeSpan.FromSeconds(2));
                            pipe.WriteAsync(frame.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) { connected = false; }
                        catch (IOException) { connected = false; }
                        catch (ObjectDisposedException) { connected = false; }
                    };
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (operation is "Status" or "Binding" or "Enroll") deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var message = await station.HandleAsync(request, deadline.Token, progress);
                if (operation == "Enroll" && message == "ok" && syncPolicy.CurrentCount == 0) syncPolicy.Release();
                if (operation != "Status") logger.LogInformation("输出端命令处理结束：{Action}，耗时 {Milliseconds} ms", operation, clock.ElapsedMilliseconds);
                using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                replyDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(message).AsMemory(), replyDeadline.Token);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("输出端命令未完成。异常类型 {Diagnostic}", DiagnosticLogProvider.DescribeException(error));
                if (pipe.IsConnected)
                {
                    try
                    {
                        using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        replyDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                        var detail = error switch
                        {
                            OperationCanceledException => "本机输出服务等待设备或服务器响应超时。",
                            HttpRequestException { StatusCode: { } code } => $"服务器拒绝请求（HTTP {(int)code}），请核对终端登记状态。",
                            HttpRequestException => "输出服务无法连接业务服务器，请核对网络和站点证书。",
                            UsbProvisioningException => error.Message,
                            _ => "操作中断，请检查输出服务日志。"
                        };
                        await pipe.WriteAsync(Encoding.UTF8.GetBytes(detail).AsMemory(), replyDeadline.Token);
                    }
                    catch (IOException) { }
                    catch (OperationCanceledException) { }
                }
            }
        }
    }

    private async Task MonitorPhysicalRemovalAsync(CancellationToken ct)
    {
        // A second monitor samples only the recorded hub port. No database,
        // station gate, file transfer, or private disk handle is needed.
        using var wake = new FileExport.WindowsMedia.UsbChangeSignal(TimeSpan.FromMilliseconds(250));
        DateTimeOffset nextWarning = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (station.SamplePhysicalRemoval())
                    logger.LogInformation("已确认借出 U 盘物理拔出。");
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow >= nextWarning)
                {
                    logger.LogWarning("未能确认 USB 物理端口状态：{Diagnostic}", DiagnosticLogProvider.DescribeException(error));
                    nextWarning = DateTimeOffset.UtcNow.AddSeconds(30);
                }
            }
            await wake.WaitAsync(ct);
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var wake = new FileExport.WindowsMedia.UsbChangeSignal();
        while (!ct.IsCancellationRequested)
        {
            await wake.WaitAsync(ct);
            try { await station.PollAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("介质状态轮询未完成。异常类型 {Diagnostic}", DiagnosticLogProvider.DescribeException(error));
            }
        }
    }
}
