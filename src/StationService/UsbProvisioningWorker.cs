using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FileExport.MediaPolicy;
using FileExport.WindowsMedia;
using FileExport.Diagnostics;

namespace FileExport.StationService;

internal sealed record UsbProvisioningRequest(string Action, string DeviceInstanceId, string? Hub = null, uint Port = 0,
    string? DiskInstanceId = null);
internal sealed record UsbProvisioningReply(bool Ok, string? Error = null);
internal sealed class UsbProvisioningException(string message) : IOException(message);

// 由设备服务执行需要系统权限的驱动配置和安全弹出。
internal sealed class UsbProvisioningWorker(ILogger<UsbProvisioningWorker> logger) : BackgroundService
{
    internal const string ServiceName = "FileExportUsbProvisioner";
    internal const string PipeName = "FileExportUsbProvisioner";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (!system.Equals(identity.User)) throw new UnauthorizedAccessException("设备配置服务必须使用 LocalSystem。");
        var station = (SecurityIdentifier)new NTAccount(StationSecurity.AccountName).Translate(typeof(SecurityIdentifier));
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(system);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(station,
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize, AccessControlType.Allow));
        while (!stoppingToken.IsCancellationRequested)
        {
            using var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Message,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, acl);
            await pipe.WaitForConnectionAsync(stoppingToken);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[4096];
                var length = await pipe.ReadAsync(bytes, deadline.Token);
                if (length == 0 || !pipe.IsMessageComplete) continue;
                bool authorized = false;
                pipe.RunAsClient(() =>
                {
                    using var caller = WindowsIdentity.GetCurrent(true);
                    authorized = station.Equals(caller?.User);
                });
                if (!authorized) continue;
                var request = JsonSerializer.Deserialize<UsbProvisioningRequest>(bytes.AsSpan(0, length));
                UsbProvisioningReply result;
                try
                {
                    if (request?.Action == "Configure") UsbProvisioning.Configure(request.DeviceInstanceId);
                    else if (request?.Action == "AutoConfigure") UsbProvisioning.Configure(request.DeviceInstanceId, automatic: true);
                    else if (request?.Action == "Stage")
                    {
                        if (UsbProvisioning.StageRegistered(new(request.DeviceInstanceId, request.DiskInstanceId)))
                            logger.LogInformation("专用盘限制已写入，已清理匹配的离线 USBSTOR 磁盘记录。");
                    }
                    else if (request?.Action == "Quarantine") UsbProvisioning.Quarantine(request.DeviceInstanceId);
                    else if (request is { Action: "Eject", Hub: { Length: > 0 } hub, Port: > 0 })
                        UsbProvisioning.Eject(request.DeviceInstanceId, hub, request.Port, station);
                    else throw new InvalidOperationException("无效的设备配置操作。");
                    result = new(true);
                }
                catch (Exception error)
                {
                    logger.LogWarning("USB 设备配置未完成：{Diagnostic}", DiagnosticLogProvider.DescribeException(error));
                    result = new(false, error is IOException ? error.Message :
                        error is System.ComponentModel.Win32Exception native ? $"Windows 错误 {native.NativeErrorCode}" :
                        $"{error.GetType().Name} (0x{error.HResult:X8})");
                }
                await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(result), stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("设备配置通信中断：{Diagnostic}", DiagnosticLogProvider.DescribeException(error));
            }
        }
    }
}

internal static class UsbProvisioningClient
{
    internal static Task ConfigureAsync(string instance, CancellationToken ct) => SendAsync("Configure", instance, ct);
    internal static Task StageAsync(ExportDevicePolicy policy, CancellationToken ct) =>
        SendAsync("Stage", policy.Instance, ct, disk: policy.DiskInstanceId);
    internal static Task AutoConfigureAsync(string instance, CancellationToken ct) => SendAsync("AutoConfigure", instance, ct);
    internal static Task QuarantineAsync(string instance, CancellationToken ct) => SendAsync("Quarantine", instance, ct);

    internal static Task EjectAsync(string instance, string hub, uint port, CancellationToken ct) =>
        SendAsync("Eject", instance, ct, hub, port);

    private static async Task SendAsync(string action, string instance, CancellationToken ct, string? hub = null, uint port = 0, string? disk = null)
    {
        using var pipe = new NamedPipeClientStream(".", UsbProvisioningWorker.PipeName,
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(3000, ct);
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (owner is not SecurityIdentifier sid || !sid.IsWellKnown(WellKnownSidType.LocalSystemSid))
            throw new IOException("无法验证设备配置服务身份。");
        pipe.ReadMode = PipeTransmissionMode.Message;
        await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new UsbProvisioningRequest(action, instance, hub, port, disk)), ct);
        var buffer = new byte[8192];
        var length = await pipe.ReadAsync(buffer, ct);
        if (length == 0 || !pipe.IsMessageComplete) throw new IOException("设备配置服务未返回完整结果。");
        var result = JsonSerializer.Deserialize<UsbProvisioningReply>(buffer.AsSpan(0, length));
        if (result is not { Ok: true }) throw new UsbProvisioningException(result?.Error ?? "设备配置未完成。");
    }
}
