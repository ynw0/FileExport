using System.Security.Principal;
using System.Text.RegularExpressions;
using FileExport.MediaPolicy;

namespace FileExport.WindowsMedia;

public sealed record UsbOpenAttempt(string Interface, string Access, string Stage, int WindowsError)
{
    public string Result => WindowsError switch
    {
        0 => "Opened",
        5 => "AccessDenied",
        _ => "Inconclusive"
    };
}

public sealed record UsbAccessReport(string InstanceId, string AccountSid, bool TransportProbed,
    IReadOnlyList<UsbOpenAttempt> Attempts)
{
    public bool AllProbesDenied => Attempts.Count > 0 && Attempts.All(attempt => attempt.WindowsError == 5);
}

public static class UsbAccessAudit
{
    public static UsbAccessReport ProbeUnauthorizedAccount(string deviceInstanceId, bool includeTransport)
    {
        if (!Regex.IsMatch(deviceInstanceId, @"\AUSB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}\\[A-Z0-9_-]{1,100}\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new ArgumentException("请提供专用盘完整的 Windows 设备实例 ID。");

        using var identity = WindowsIdentity.GetCurrent();
        var actor = identity.User ?? throw new InvalidOperationException("无法确认当前 Windows 身份。");
        var serviceSid = new NTAccount(StationSecurity.AccountName).Translate(typeof(SecurityIdentifier));
        if (actor.Equals(serviceSid) || new WindowsPrincipal(identity).IsInRole((SecurityIdentifier)serviceSid))
            throw new InvalidOperationException("拒绝项诊断必须在输出服务之外的 Windows 账号下运行。");

        var attempts = new List<UsbOpenAttempt>();
        foreach (var (kind, path) in DeviceDiscovery.AuditInterfaces(deviceInstanceId))
        {
            // 请求读写权限并立即关闭句柄。任何时候都不向设备发送读取、写入或配置命令。
            attempts.Add(new(kind, "Read", "Open", DeviceDiscovery.ProbeOpen(path, 0x80000000)));
            attempts.Add(new(kind, "Write", "Open", DeviceDiscovery.ProbeOpen(path, 0x40000000)));
            attempts.Add(new(kind, "ReadWrite", "Open", DeviceDiscovery.ProbeOpen(path, 0xc0000000)));
            if (includeTransport)
            {
                var zero = DeviceDiscovery.ProbeTransport(path, 0);
                attempts.Add(new(kind, "ZeroAccess", zero.Stage, zero.Error));
                var synchronize = DeviceDiscovery.ProbeTransport(path, 0x00100000);
                attempts.Add(new(kind, "Synchronize", synchronize.Stage, synchronize.Error));
            }
        }
        return new(deviceInstanceId, actor.Value, includeTransport, attempts);
    }
}
