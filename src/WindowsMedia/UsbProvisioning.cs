using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using FileExport.MediaPolicy;

namespace FileExport.WindowsMedia;

// 不使用盘符或按 VID/PID 批量安装；只处理有唯一硬件序列号的 USB BOT 设备实例。
public sealed class UsbConfigurationException(string message, Exception inner) : IOException(message, inner);

public static class UsbProvisioning
{
    private const uint PresentAllClasses = 6, ClassDriver = 1, InheritClassDrivers = 2;
    private const uint QuietInstall = 0x00800000, SingleInf = 0x00010000, InstallDisabled = 0x00040000;
    private const uint AllowExcluded = 0x800, DeviceStarted = 8;
    private const uint CompatibleIds = 2, Capabilities = 0x0f, Service = 4, Description = 0, FriendlyName = 12;
    private const uint SecuritySddl = 0x18, Characteristics = 0x1b, SecureOpen = 0x100;
    private const int NoMoreItems = 259;
    private static readonly string[] InterfaceIds = ["{6F4E4C50-1A60-4C67-A5EB-40FE2143CB40}"];

    public static IReadOnlyList<BindingCandidate> ListCandidates(Action<string>? diagnostic = null)
    {
        DeviceDiscovery.EnsureStandardStorageDisabled();
        using var set = SetupDiGetClassDevsW(0, "USB", 0, PresentAllClasses);
        Require(!set.IsInvalid);
        var candidates = new List<BindingCandidate>();
        for (uint index = 0; ; index++)
        {
            var data = NewDevice();
            if (!SetupDiEnumDeviceInfo(set, index, ref data))
            {
                if (Marshal.GetLastWin32Error() == NoMoreItems) break;
                throw new Win32Exception();
            }
            try
            {
                var candidate = Candidate(set, ref data, diagnostic);
                if (candidate is not null) candidates.Add(candidate);
            }
            catch (Exception error) when (error is Win32Exception or IOException or ArgumentException) { }
        }
        var groups = candidates.GroupBy(x => x.HardwareSerial, StringComparer.OrdinalIgnoreCase).ToArray();
        if (groups.Any(group => group.Count() > 1)) diagnostic?.Invoke("多个 USB 设备使用相同硬件序列号，已排除");
        return groups.Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    private static BindingCandidate? Candidate(DeviceSet set, ref DeviceInfo data, Action<string>? diagnostic = null)
    {
        var id = new StringBuilder(512);
        Require(SetupDiGetDeviceInstanceIdW(set, ref data, id, (uint)id.Capacity, out _));
        var instance = id.ToString();
        if (!instance.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase)) return null;
        var compatible = ReadProperty(set, ref data, CompatibleIds, 7);
        var ids = Encoding.Unicode.GetString(compatible).Split('\0');
        if (!ids.Contains(@"USB\Class_08&SubClass_06&Prot_50", StringComparer.OrdinalIgnoreCase))
        {
            if (ids.Any(id => id.StartsWith(@"USB\Class_08", StringComparison.OrdinalIgnoreCase)))
                diagnostic?.Invoke("设备使用当前版本不支持的 USB 存储通信协议（例如 UASP）");
            return null;
        }
        if (!DeviceDiscovery.IsPrivateUsbInstance(instance))
        {
            diagnostic?.Invoke("设备实例不含符合要求的独立硬件序列号，或属于复合设备");
            return null;
        }
        var flags = ReadProperty(set, ref data, Capabilities, 4);
        if (flags.Length != 4 || (BitConverter.ToUInt32(flags) & 0x10) == 0)
        {
            diagnostic?.Invoke("Windows 未确认该设备具有唯一硬件标识");
            return null;
        }
        var parts = instance.Split('\\');
        var hardware = parts[1].ToUpperInvariant();
        var serial = parts[2];
        var model = ReadText(set, ref data, Description);
        try
        {
            var friendly = ReadText(set, ref data, FriendlyName);
            if (!string.IsNullOrWhiteSpace(friendly)) model = friendly;
        }
        catch (IOException) { }
        return new(instance, serial, $"USB-{hardware[4..8]}-{hardware[13..17]}-{serial}", model, 0, true);
    }

    public static void Configure(string instance)
    {
        string stage = "核对设备和防护策略";
        try
        {
            ConfigureCore(instance, value => stage = value);
        }
        catch (Exception error)
        {
            string code = error is Win32Exception native ? $"Windows 错误 {native.NativeErrorCode} (0x{native.NativeErrorCode:X8})" :
                $"{error.GetType().Name} (0x{error.HResult:X8})";
            // Expose only explicitly authored device-policy and configuration messages.
            // Never return arbitrary framework exception text.
            string reason = error.Message switch
            {
                "系统 WinUSB 驱动选择不唯一，停止安装。" or
                "未找到具有唯一硬件序列号的 USB BOT 存储设备。" or
                "必须先在输出机禁用 USBSTOR 和 UASPStor 并重启。" or
                "Windows 仍公开了普通 USB 磁盘接口，停止介质操作。" or
                "当前 Windows 缺少系统 WinUSB 驱动包。" or
                "所选设备已变化。" or
                "Windows 要求重启才能完成 WinUSB 驱动切换。重启后请重新配置该介质。" or
                "Windows 未确认目标设备使用 WinUSB。" or
                "Windows 未能启用受保护的设备。" or
                "Windows 未能隔离目标设备。" or
                "目标设备仍在运行，停止设备配置。" => error.Message + " ",
                _ => ""
            };
            throw new UsbConfigurationException($"{stage}：{reason}{code}", error);
        }
    }

    private static void ConfigureCore(string instance, Action<string> stage)
    {
        RequireSystem();
        DeviceDiscovery.EnsureStandardStorageDisabled();
        var candidate = ListCandidates().SingleOrDefault(x => x.DeviceInstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到具有唯一硬件序列号的 USB BOT 存储设备。");
        stage("建立设备安装列表");
        using var set = SetupDiCreateDeviceInfoList(0, 0);
        Require(!set.IsInvalid);
        var global = NewParams();
        Require(SetupDiGetDeviceInstallParamsW(set, 0, ref global));
        global.Flags |= QuietInstall | SingleInf;
        global.FlagsEx |= AllowExcluded;
        global.DriverPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "winusb.inf");
        if (!File.Exists(global.DriverPath)) throw new IOException("当前 Windows 缺少系统 WinUSB 驱动包。");
        Require(SetupDiSetDeviceInstallParamsW(set, 0, ref global));
        stage("读取系统 WinUSB 驱动列表");
        Require(SetupDiBuildDriverInfoList(set, 0, ClassDriver));
        var data = NewDevice();
        stage("打开所选设备实例");
        Require(SetupDiOpenDeviceInfoW(set, candidate.DeviceInstanceId, 0, InheritClassDrivers, ref data));
        if (Candidate(set, ref data) is not { } present || present.HardwareSerial != candidate.HardwareSerial)
            throw new IOException("所选设备已变化。");
        var node = data.DevInst;
        try
        {
            stage("隔离所选设备");
            Disable(node);
            stage("写入私有接口和访问权限");
            WritePrivateSettings(set, ref data);
            // 已有 WinUSB 的设备仅重新配置其私有接口及 ACL，不重新安装驱动。
            string? installed = null;
            try { installed = ReadText(set, ref data, Service); }
            catch (IOException) { }
            if (!string.Equals(installed, "WinUSB", StringComparison.OrdinalIgnoreCase))
            {
                stage("选择系统 WinUSB 驱动");
                var parameters = NewParams();
                Require(SetupDiGetDeviceInstallParamsW(set, ref data, ref parameters));
                parameters.Flags |= QuietInstall | InstallDisabled;
                Require(SetupDiSetDeviceInstallParamsW(set, ref data, ref parameters));
                var driver = NewDriver();
                Require(SetupDiEnumDriverInfoW(set, ref data, ClassDriver, 0, ref driver));
                var second = NewDriver();
                if (SetupDiEnumDriverInfoW(set, ref data, ClassDriver, 1, ref second))
                    throw new InvalidOperationException("系统 WinUSB 驱动选择不唯一，停止安装。");
                int enumerationError = Marshal.GetLastWin32Error();
                if (enumerationError != NoMoreItems)
                    throw new Win32Exception(enumerationError);
                Require(SetupDiSetSelectedDriverW(set, ref data, ref driver));
                stage("安装系统 WinUSB 驱动");
                Require(DiInstallDevice(0, set, ref data, ref driver, 0, out var restart));
                if (restart) throw new IOException("Windows 要求重启才能完成 WinUSB 驱动切换。重启后请重新配置该介质。");
            }
            stage("验证 WinUSB 驱动");
            if (!ReadText(set, ref data, Service).Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows 未确认目标设备使用 WinUSB。");
            // 安装过程中如驱动包重置设备属性，在设备启用前再次写入并核对。
            stage("重新核对私有接口和访问权限");
            WritePrivateSettings(set, ref data);
            stage("启用受保护设备");
            if (CM_Enable_DevNode(node, 0) != 0)
                throw new IOException("Windows 未能启用受保护的设备。");
        }
        catch
        {
            try { Disable(node); } catch { }
            throw;
        }
    }

    public static void Quarantine(string instance)
    {
        RequireSystem();
        var candidate = ListCandidates().SingleOrDefault(x => x.DeviceInstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase));
        if (candidate is null) return; // 已拔出时不执行任何其他设备操作。
        using var set = SetupDiCreateDeviceInfoList(0, 0);
        Require(!set.IsInvalid);
        var data = NewDevice();
        Require(SetupDiOpenDeviceInfoW(set, candidate.DeviceInstanceId, 0, 0, ref data));
        if (Candidate(set, ref data) is null) throw new IOException("目标设备身份已变化。");
        Disable(data.DevInst);
    }

    private static void WritePrivateSettings(DeviceSet set, ref DeviceInfo data)
    {
        using (var handle = SetupDiOpenDevRegKey(set, ref data, 1, 0, 1, 2))
        {
            Require(!handle.IsInvalid);
            using var key = RegistryKey.FromHandle(handle);
            key.SetValue("DeviceInterfaceGUIDs", InterfaceIds, RegistryValueKind.MultiString);
        }
        var flags = new byte[4];
        if (SetupDiGetDeviceRegistryPropertyW(set, ref data, Characteristics, out var type, flags, 4, out var length))
        {
            if (type != 4 || length != 4) throw new IOException("设备安全打开属性无效。");
        }
        else if (Marshal.GetLastWin32Error() != 13) throw new Win32Exception();
        var secure = BitConverter.GetBytes(BitConverter.ToUInt32(flags) | SecureOpen);
        Require(SetupDiSetDeviceRegistryPropertyW(set, ref data, Characteristics, secure, 4));
        var sid = (SecurityIdentifier)new NTAccount(StationSecurity.AccountName).Translate(typeof(SecurityIdentifier));
        var sddl = Encoding.Unicode.GetBytes($"O:SYG:SYD:P(A;;GRGW;;;{sid.Value})\0");
        Require(SetupDiSetDeviceRegistryPropertyW(set, ref data, SecuritySddl, sddl, (uint)sddl.Length));
    }

    private static void Disable(uint node)
    {
        if (CM_Get_DevNode_Status(out var status, out _, node, 0) != 0)
            throw new IOException("无法核对设备状态。");
        if ((status & DeviceStarted) != 0 && CM_Disable_DevNode(node, 0) != 0)
            throw new IOException("Windows 未能隔离目标设备。");
        if (CM_Get_DevNode_Status(out status, out _, node, 0) != 0 || (status & DeviceStarted) != 0)
            throw new IOException("目标设备仍在运行，停止设备配置。");
    }

    private static void RequireSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) != true)
            throw new UnauthorizedAccessException("设备配置只能由受保护的系统服务执行。");
    }

    private static string ReadText(DeviceSet set, ref DeviceInfo data, uint property) =>
        Encoding.Unicode.GetString(ReadProperty(set, ref data, property, 1)).TrimEnd('\0');

    private static byte[] ReadProperty(DeviceSet set, ref DeviceInfo data, uint property, uint expectedType)
    {
        var bytes = new byte[8192];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out var type, bytes, (uint)bytes.Length, out var length) ||
            type != expectedType || length == 0 || length > bytes.Length)
            throw new IOException("设备属性缺失或无效。");
        return bytes[..(int)length];
    }

    private static DeviceInfo NewDevice() => new() { Size = Marshal.SizeOf<DeviceInfo>() };
    private static InstallParams NewParams() => new() { Size = Marshal.SizeOf<InstallParams>(), DriverPath = "" };
    private static DriverInfo NewDriver() => new() { Size = Marshal.SizeOf<DriverInfo>(), Description = "", Manufacturer = "", Provider = "" };
    private static void Require(bool success) { if (!success) throw new Win32Exception(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { internal int Size; internal Guid Class; internal uint DevInst; internal nint Reserved; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InstallParams
    {
        internal int Size;
        internal uint Flags, FlagsEx;
        internal nint Window, Callback, Context, Queue, ClassReserved;
        internal uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string DriverPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DriverInfo
    {
        internal int Size;
        internal uint Type;
        internal nint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Description;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Manufacturer;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Provider;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Date;
        internal ulong Version;
    }

    private sealed class DeviceSet : SafeHandleMinusOneIsInvalid
    {
        private DeviceSet() : base(true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern DeviceSet SetupDiGetClassDevsW(nint guid, string enumerator, nint window, uint flags);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern DeviceSet SetupDiCreateDeviceInfoList(nint guid, nint window);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiEnumDeviceInfo(DeviceSet set, uint index, ref DeviceInfo data);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiOpenDeviceInfoW(DeviceSet set, string id, nint window, uint flags, ref DeviceInfo data);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstanceIdW(DeviceSet set, ref DeviceInfo data, StringBuilder id, uint capacity, out uint length);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern SafeRegistryHandle SetupDiOpenDevRegKey(DeviceSet set, ref DeviceInfo data, uint scope, uint profile, uint type, uint access);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiGetDeviceRegistryPropertyW(DeviceSet set, ref DeviceInfo data, uint property, out uint type, [Out] byte[] buffer, uint size, out uint length);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiSetDeviceRegistryPropertyW(DeviceSet set, ref DeviceInfo data, uint property, byte[] buffer, uint size);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstallParamsW(DeviceSet set, nint data, ref InstallParams parameters);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstallParamsW(DeviceSet set, ref DeviceInfo data, ref InstallParams parameters);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetDeviceInstallParamsW(DeviceSet set, nint data, ref InstallParams parameters);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetDeviceInstallParamsW(DeviceSet set, ref DeviceInfo data, ref InstallParams parameters);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiBuildDriverInfoList(DeviceSet set, nint data, uint type);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiEnumDriverInfoW(DeviceSet set, ref DeviceInfo data, uint type, uint index, ref DriverInfo driver);
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiSetSelectedDriverW(DeviceSet set, ref DeviceInfo data, ref DriverInfo driver);
    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)] private static extern bool DiInstallDevice(nint window, DeviceSet set, ref DeviceInfo data, ref DriverInfo driver, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Disable_DevNode(uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Enable_DevNode(uint node, uint flags);
}
