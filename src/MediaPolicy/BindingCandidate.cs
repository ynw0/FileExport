namespace FileExport.MediaPolicy;

public sealed record BindingCandidate(string DeviceInstanceId, string HardwareSerial,
    string AssetTag, string Model, long CapacityBytes, bool NeedsConfiguration = false, string? DiskInstanceId = null);

public sealed record BindingCandidatesReply(IReadOnlyList<BindingCandidate> Devices, string? Message = null);

public sealed record RegisteredDevice(string AssetTag, string HardwareSerial, DateTime RegisteredAt, string? DiskInstanceId);

public sealed record ExportDevicePolicy(string Instance, string? DiskInstanceId)
{
    // 仅对具有唯一序列号的单 LUN 存储设备下发完整实例，禁止型号和通配符规则。
    public bool MatchesDisk(string? disk)
    {
        if (!ExportDeviceIdentity.TryParse(Instance, out _, out _, out var serial) ||
            disk is not { Length: > 0 and < 200 } || disk.Any(c => char.IsControl(c) || c is '*' or '?' or '/')) return false;
        var parts = disk.Split('\\');
        return parts.Length == 3 && parts[0].Equals("USBSTOR", StringComparison.OrdinalIgnoreCase) &&
            parts[1].StartsWith("Disk&", StringComparison.OrdinalIgnoreCase) &&
            parts[2].Equals(serial + "&0", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record OutputMediaStatus(string Detail, string? Device = null, string? Stage = null);
