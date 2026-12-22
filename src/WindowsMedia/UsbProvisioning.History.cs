using System.Runtime.InteropServices;
using System.Text;
using FileExport.MediaPolicy;

namespace FileExport.WindowsMedia;

public static partial class UsbProvisioning
{
    private static readonly Guid DiskDriveClass = new("4d36e967-e325-11ce-bfc1-08002be10318");

    private static bool HasUsbParent(DeviceSet set, ref DeviceInfo data, string instance)
    {
        var parent = new PropertyKey { Format = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), Id = 8 };
        var bytes = new byte[400];
        return SetupDiGetDevicePropertyW(set, ref data, ref parent, out var type, bytes, (uint)bytes.Length, out var size, 0)
            && type == 18 && Encoding.Unicode.GetString(bytes, 0, (int)size).TrimEnd('\0')
                .Equals(instance, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Offline(DeviceSet set, ref DeviceInfo data)
    {
        // DEVPKEY_Device_IsPresent。属性读取失败时不能把设备视为已拔出。
        var present = new PropertyKey { Format = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Id = 5 };
        var value = new byte[1];
        Require(SetupDiGetDevicePropertyW(set, ref data, ref present, out var type, value, 1, out var size, 0));
        if (type != 17 || size != 1) throw new IOException("无法核实设备在线状态。");
        return value[0] == 0;
    }

    // 设备配置服务串行执行。同一启动周期内，Windows 要求重启时不能在下轮同步误报成功。
    private static readonly HashSet<string> awaitingRestart = new(StringComparer.OrdinalIgnoreCase);

    private static bool RemoveOfflineStorageRecord(ExportDevicePolicy policy)
    {
        const uint locatePhantom = 1, noSuchNode = 0x0d, deviceNotThere = 0x24;
        const string restart = "Windows 要求重启才能完成旧磁盘记录清理，请保持专用盘拔出并重启电脑。";
        if (awaitingRestart.Contains(policy.Instance)) throw new IOException(restart);
        var disk = policy.DiskInstanceId!;
        if (DeviceIsPresent(policy.Instance) || DeviceIsPresent(disk)) return false;
        uint result = CM_Locate_DevNodeW(out _, disk, locatePhantom);
        if (result is noSuchNode or deviceNotThere) return false;
        if (result != 0) throw new IOException($"查询旧磁盘记录失败，PnP 返回 0x{result:X}。");

        using var set = SetupDiCreateDeviceInfoList(0, 0);
        Require(!set.IsInvalid);
        var child = NewDevice();
        Require(SetupDiOpenDeviceInfoW(set, disk, 0, 0, ref child));
        if (child.Class != DiskDriveClass) return false;
        if (!HasUsbParent(set, ref child, policy.Instance))
            throw new IOException("旧磁盘的 USB 父实例与登记不符，未清理。");
        var parent = NewDevice();
        Require(SetupDiOpenDeviceInfoW(set, policy.Instance, 0, 0, ref parent));
        if (!ReadText(set, ref parent, Service).Equals("USBSTOR", StringComparison.OrdinalIgnoreCase)) return false;
        if (!ReadText(set, ref child, Service).Equals("disk", StringComparison.OrdinalIgnoreCase)) return false;

        // 仅移除离线 USBSTOR 磁盘子节点，保留 USB 父节点和驱动仓库中的驱动包。
        if (!Offline(set, ref parent) || !Offline(set, ref child) ||
            DeviceIsPresent(policy.Instance) || DeviceIsPresent(disk)) return false;
        Require(DiUninstallDevice(0, set, ref child, 0, out var reboot));
        if (reboot)
        {
            awaitingRestart.Add(policy.Instance);
            throw new IOException(restart);
        }
        return true;
    }

    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DiUninstallDevice(nint window, DeviceSet set, ref DeviceInfo data, uint flags,
        [MarshalAs(UnmanagedType.Bool)] out bool reboot);
}
