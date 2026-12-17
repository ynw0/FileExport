namespace FileExport.MediaPolicy;

// 专用盘只按完整实例识别。VID/PID 单独匹配会把同型号的普通 U 盘一起接管。
public static class ExportDeviceIdentity
{
    public static bool TryParse(string? instanceId, out string vid, out string pid, out string serial)
    {
        vid = "";
        pid = "";
        serial = "";
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        var match = System.Text.RegularExpressions.Regex.Match(instanceId,
            @"\AUSB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\([A-Z0-9_-]{1,100})\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        vid = match.Groups[1].Value.ToUpperInvariant();
        pid = match.Groups[2].Value.ToUpperInvariant();
        serial = match.Groups[3].Value;
        return true;
    }

    // 其他 USB 磁盘可以同时在线。只有普通磁盘的 USB 祖先就是这只专用盘时，才拒绝写入。
    public static bool TargetExposesOrdinaryDisk(string exportInstanceId, IEnumerable<string> ordinaryDiskUsbAncestors) =>
        !TryParse(exportInstanceId, out _, out _, out _) ||
        ordinaryDiskUsbAncestors.Any(ancestor => ancestor.Equals(exportInstanceId, StringComparison.OrdinalIgnoreCase));
}
