using FileExport.MediaPolicy;
using Microsoft.Win32;

namespace FileExport.WindowsMedia;

// 对应 DeviceInstallation.admx 的“阻止安装与这些设备实例 ID 匹配的设备”。
internal static class DiskInstallPolicy
{
    private const string Restrictions = @"SOFTWARE\Policies\Microsoft\Windows\DeviceInstall\Restrictions";
    private const string Owned = @"SOFTWARE\FileExport\DiskPolicy";
    private const string Deny = "DenyInstanceIDs";
    private const string Retroactive = "DenyInstanceIDsRetroactive";

    internal static void Apply(ExportDevicePolicy policy)
    {
        if (!policy.MatchesDisk(policy.DiskInstanceId)) throw new IOException("缺少有效的磁盘子实例，请管理员补采。");
        var disk = policy.DiskInstanceId!;
        using var settings = Registry.LocalMachine.CreateSubKey(Restrictions);
        using var list = settings.CreateSubKey(Deny);
        using var owned = Registry.LocalMachine.CreateSubKey(Owned);
        var names = list.GetValueNames();
        // 不替其他管理软件打开已禁用的规则，也不扩大其现有规则的适用范围。
        if (settings.GetValue(Deny) is 0 || settings.GetValue(Retroactive) is 0 ||
            (names.Length != 0 && (settings.GetValue(Deny) is not 1 || settings.GetValue(Retroactive) is not 1)))
            throw new IOException("现有设备安装限制与专用盘策略冲突，未修改原策略。");
        if (settings.GetValue(Deny) is null)
        {
            owned.SetValue(Deny, 1);
            settings.SetValue(Deny, 1);
        }
        if (settings.GetValue(Retroactive) is null)
        {
            owned.SetValue(Retroactive, 1);
            settings.SetValue(Retroactive, 1);
        }
        if (!Contains(list, disk))
        {
            int index = 1;
            while (list.GetValue(index.ToString()) is not null) index++;
            var name = index.ToString();
            using var entries = owned.CreateSubKey("Entries");
            entries.SetValue(name, disk);
            list.SetValue(name, disk);
        }
        using var devices = owned.CreateSubKey("Devices");
        if (!Equals(devices.GetValue(policy.Instance), disk)) devices.SetValue(policy.Instance, disk);
        RequireApplied(policy.Instance);
    }

    private static bool Contains(RegistryKey list, string disk) =>
        list.GetValueNames().Any(name => string.Equals(list.GetValue(name) as string, disk, StringComparison.OrdinalIgnoreCase));

    internal static ExportDevicePolicy RequireApplied(string instance)
    {
        using var devices = Registry.LocalMachine.OpenSubKey(Owned + @"\Devices");
        var policy = new ExportDevicePolicy(instance, devices?.GetValue(instance) as string);
        using var settings = Registry.LocalMachine.OpenSubKey(Restrictions);
        using var list = settings?.OpenSubKey(Deny);
        if (!policy.MatchesDisk(policy.DiskInstanceId) || settings?.GetValue(Deny) is not 1 ||
            settings.GetValue(Retroactive) is not 1 || list is null || !Contains(list, policy.DiskInstanceId!))
            throw new IOException("专用盘安装限制尚未写入或已被其他策略覆盖。");
        return policy;
    }
}
