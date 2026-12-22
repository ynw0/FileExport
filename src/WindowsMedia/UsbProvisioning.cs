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
    private const uint AllowExcluded = 0x800, DeviceStarted = 8, DisabledProblem = 22, DisablePersist = 0x8;
    private const uint CompatibleIds = 2, Capabilities = 0x0f, Service = 4, Description = 0, FriendlyName = 12;
    private const uint SecuritySddl = 0x18, Characteristics = 0x1b, SecureOpen = 0x100;
    private const int NoMoreItems = 259;
    private static readonly string[] InterfaceIds = ["{6F4E4C50-1A60-4C67-A5EB-40FE2143CB40}"];

    public static void Eject(string instance, string hub, uint port, System.Security.Principal.SecurityIdentifier station)
    {
        // 两个进程通过设备实例、集线器和物理端口核对同一只盘，节点句柄在调用进程内获取。
        for (int attempt = 0; ; attempt++)
        {
            var device = DeviceDiscovery.FindPrivate(instance, station)
                ?? throw new IOException("未找到专用盘的受控接口。");
            if (device.Port != port || !DeviceDiscovery.HubInstance(device.Parent).Equals(hub, StringComparison.OrdinalIgnoreCase))
                throw new IOException("专用盘连接端口已变化。");
            if (DeviceDiscovery.TryEject(device.DevNode, attempt < 3)) return;
            Thread.Sleep(250 * (attempt + 1));
        }
    }

    public static IReadOnlyList<BindingCandidate> ListCandidates(Action<string>? diagnostic = null)
    {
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
        return new(instance, serial, $"USB-{hardware[4..8]}-{hardware[13..17]}-{serial}", model, 0, true, DeviceDiscovery.DiskChild(data.DevInst));
    }

    // 旧版登记后 USB 父节点已使用 WinUSB。只接受系统记录中父实例、序列号都吻合的唯一磁盘。
    public static string? HistoricalDisk(string instance)
    {
        const uint allClasses = 4, stringType = 18;
        using var set = SetupDiGetClassDevsW(0, "USBSTOR", 0, allClasses);
        Require(!set.IsInvalid);
        var parentKey = new PropertyKey { Format = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), Id = 8 };
        var policy = new ExportDevicePolicy(instance, null);
        string? match = null;
        for (uint i = 0; ; i++)
        {
            var data = NewDevice();
            if (!SetupDiEnumDeviceInfo(set, i, ref data))
            {
                if (Marshal.GetLastWin32Error() == NoMoreItems) return match;
                throw new Win32Exception();
            }
            var id = new StringBuilder(200);
            if (!SetupDiGetDeviceInstanceIdW(set, ref data, id, (uint)id.Capacity, out _) ||
                !policy.MatchesDisk(id.ToString())) continue;
            var bytes = new byte[400];
            if (!SetupDiGetDevicePropertyW(set, ref data, ref parentKey, out var type, bytes, (uint)bytes.Length, out var size, 0) ||
                type != stringType || !Encoding.Unicode.GetString(bytes, 0, (int)size).TrimEnd('\0')
                    .Equals(instance, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return null;
            match = id.ToString();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { internal Guid Format; internal uint Id; }

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(DeviceSet set, ref DeviceInfo data, ref PropertyKey property,
        out uint type, [Out] byte[] buffer, uint capacity, out uint needed, uint flags);

    public static void Configure(string instance, bool automatic = false)
    {
        string stage = "核对设备和防护策略";
        try
        {
            ConfigureCore(instance, automatic, value => stage = value);
        }
        catch (Exception error)
        {
            string code = error is Win32Exception native ? $"Windows 错误 {native.NativeErrorCode} (0x{native.NativeErrorCode:X8})" :
                $"{error.GetType().Name} (0x{error.HResult:X8})";
            // This method only handles local device configuration; retain its actual error.
            throw new UsbConfigurationException($"{stage}：{error.Message}（{code}）", error);
        }
    }

    // The inbox package is selected by its actual INF and compatible model ID,
    // not localized display text, ordinal, or a device-specific driver match.
    private static string InboxInf => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "winusb.inf");

    private static string DriverStoreInf(string inf)
    {
        var path = new StringBuilder(32768);
        Require(SetupGetInfDriverStoreLocationW(inf, 0, 0, path, (uint)path.Capacity, out _));
        return Path.GetFullPath(path.ToString());
    }

    private static DriverIdentity DescribeDriver(DeviceSet set, DeviceInfo? device, ref DriverInfo driver)
    {
        const int capacity = 65536;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            Marshal.WriteInt32(buffer, Marshal.SizeOf<DriverDetail>());
            uint required;
            bool ok;
            if (device is DeviceInfo data)
                ok = SetupDiGetDriverInfoDetailW(set, ref data, ref driver, buffer, capacity, out required);
            else
                ok = SetupDiGetDriverInfoDetailW(set, 0, ref driver, buffer, capacity, out required);
            Require(ok);
            var detail = Marshal.PtrToStructure<DriverDetail>(buffer);
            int offset = Marshal.OffsetOf<DriverDetail>(nameof(DriverDetail.FirstHardwareId)).ToInt32();
            if (required <= offset || required > capacity || (required - offset) % 2 != 0)
                throw new IOException("系统返回的驱动标识信息无效。");
            string ids = Marshal.PtrToStringUni(IntPtr.Add(buffer, offset), ((int)required - offset) / 2) ?? "";
            string hardware = ids.Split('\0')[0];
            return new(Path.GetFullPath(detail.InfFileName), detail.SectionName, hardware, driver.Version);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private sealed record DriverIdentity(string Inf, string Section, string HardwareId, ulong Version);
    private static bool IsInboxWinUsb(DriverIdentity identity, string inf, string storedInf) =>
        (identity.Inf.Equals(inf, StringComparison.OrdinalIgnoreCase) ||
         identity.Inf.Equals(storedInf, StringComparison.OrdinalIgnoreCase)) &&
        identity.HardwareId.Equals(@"USB\MS_COMP_WINUSB", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(identity.Section);

    private static bool SameInstall(DriverIdentity a, DriverIdentity b) =>
        a.Section.Equals(b.Section, StringComparison.OrdinalIgnoreCase) && a.Version == b.Version &&
        a.HardwareId.Equals(b.HardwareId, StringComparison.OrdinalIgnoreCase);

    private static DriverIdentity SelectInboxDriver(DeviceSet set)
    {
        string inf = InboxInf;
        if (!File.Exists(inf)) throw new IOException("当前 Windows 缺少系统 WinUSB 驱动包。");
        string stored = DriverStoreInf(inf);
        var global = NewParams();
        Require(SetupDiGetDeviceInstallParamsW(set, 0, ref global));
        global.Flags |= QuietInstall | SingleInf;
        global.FlagsEx |= AllowExcluded;
        global.DriverPath = inf;
        Require(SetupDiSetDeviceInstallParamsW(set, 0, ref global));
        Require(SetupDiBuildDriverInfoList(set, 0, ClassDriver));

        DriverIdentity? selectedIdentity = null;
        DriverInfo selected = default;
        for (uint index = 0; ; index++)
        {
            var driver = NewDriver();
            if (!SetupDiEnumDriverInfoW(set, 0, ClassDriver, index, ref driver))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == NoMoreItems) break;
                throw new Win32Exception(error);
            }
            var identity = DescribeDriver(set, null, ref driver);
            if (!IsInboxWinUsb(identity, inf, stored)) continue;
            if (selectedIdentity is not null && !SameInstall(selectedIdentity, identity))
                throw new InvalidOperationException("系统 WinUSB 存在不同安装段或版本，停止安装。");
            if (selectedIdentity is null) { selectedIdentity = identity; selected = driver; }
        }
        if (selectedIdentity is null)
            throw new InvalidOperationException("系统 WinUSB 驱动列表没有可核验的通用安装项。");
        Require(SetupDiSetSelectedDriverW(set, 0, ref selected));
        return selectedIdentity;
    }

    // Read-only native API smoke test: no USB device is opened or changed.
    internal static void VerifyInboxDriverSelection()
    {
        using var set = SetupDiCreateDeviceInfoList(0, 0);
        Require(!set.IsInvalid);
        _ = SelectInboxDriver(set);
    }

    // 设备不在本机时预写该实例的 WinUSB 节点，使用户第一次插入就已经受控。
    public static void StageRegistered(ExportDevicePolicy policy)
    {
        RequireSystem();
        DiskInstallPolicy.Apply(policy);
    }

    public static bool DeviceIsPresent(string instance) =>
        CM_Locate_DevNodeW(out _, instance, 0) == 0;

    private static void ConfigureCore(string instance, bool automatic, Action<string> stage)
    {
        RequireSystem();
        var policy = DiskInstallPolicy.RequireApplied(instance);
        var candidate = ListCandidates().SingleOrDefault(x => x.DeviceInstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到具有唯一硬件序列号的 USB BOT 存储设备。");
        if (candidate.DiskInstanceId is not null &&
            !string.Equals(candidate.DiskInstanceId, policy.DiskInstanceId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("磁盘子实例与登记记录不符。");
        if (automatic)
        {
            // 后台不强拆已挂载的普通磁盘，只有子设备已被策略隔离时才切换。
            if (candidate.DiskInstanceId is null) throw new IOException("尚未确认磁盘子实例。");
            DeviceDiscovery.EnsureExportDeviceIsolated(instance);
        }
        stage("打开所选设备实例");
        using var set = SetupDiCreateDeviceInfoList(0, 0);
        Require(!set.IsInvalid);
        var data = NewDevice();
        Require(SetupDiOpenDeviceInfoW(set, candidate.DeviceInstanceId, 0, 0, ref data));
        if (Candidate(set, ref data) is not { } present || present.HardwareSerial != candidate.HardwareSerial)
            throw new IOException("所选设备已变化。");
        string? installed = null;
        try { installed = ReadText(set, ref data, Service); }
        catch (IOException) { }

        bool needsDriver = !string.Equals(installed, "WinUSB", StringComparison.OrdinalIgnoreCase);
        DriverInfo driver = default;
        if (needsDriver)
        {
            stage("查找并核验系统 WinUSB 安装项");
            var selected = SelectInboxDriver(set);
            // A class-specific list on USBSTOR would exclude USBDevice drivers.
            // Inherit the selected global list into this exact device instead.
            data = NewDevice();
            Require(SetupDiOpenDeviceInfoW(set, candidate.DeviceInstanceId, 0, InheritClassDrivers, ref data));
            if (Candidate(set, ref data) is not { } current || current.HardwareSerial != candidate.HardwareSerial)
                throw new IOException("所选设备已变化。");
            driver = NewDriver();
            Require(SetupDiGetSelectedDriverW(set, ref data, ref driver));
            var actual = DescribeDriver(set, data, ref driver);
            if (!IsInboxWinUsb(actual, InboxInf, DriverStoreInf(InboxInf)) || !SameInstall(actual, selected))
                throw new InvalidOperationException("设备继承的驱动安装项与已核验的 WinUSB 不一致。");
        }

        // Record the exact instance before changing its driver or access policy, including partial failures.
        using (var owned = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\FileExport\ProvisionedDevices"))
            owned.SetValue(candidate.DeviceInstanceId, 1, RegistryValueKind.DWord);
        var node = data.DevInst;
        try
        {
            if (automatic) DeviceDiscovery.EnsureExportDeviceIsolated(instance);
            stage("隔离所选设备");
            Disable(node, requireDisabledProblem: needsDriver);
            stage("配置设备访问权限");
            WriteSecurity(set, ref data);
            if (needsDriver)
            {
                stage("安装系统 WinUSB 驱动");
                var parameters = NewParams();
                Require(SetupDiGetDeviceInstallParamsW(set, ref data, ref parameters));
                // Do not let the default installer start the device before the
                // private interface and its access policy have been verified.
                parameters.Flags |= QuietInstall | InstallDisabled;
                Require(SetupDiSetDeviceInstallParamsW(set, ref data, ref parameters));
                Require(SetupDiSetSelectedDriverW(set, ref data, ref driver));
                Require(DiInstallDevice(0, set, ref data, ref driver, 0, out var restart));
                if (restart)
                    throw new IOException("Windows 要求重启才能完成 WinUSB 驱动切换。重启后请重新配置该介质。");
                // Installation can replace a devnode; refresh its identity
                // before writing device-specific properties.
                data = NewDevice();
                Require(SetupDiOpenDeviceInfoW(set, candidate.DeviceInstanceId, 0, 0, ref data));
                node = data.DevInst;
                if (Candidate(set, ref data) is not { } current || current.HardwareSerial != candidate.HardwareSerial)
                    throw new IOException("所选设备已变化。");
                stage("检查驱动安装后的设备状态");
                // DI_INSTALLDISABLED already requests a stopped device. A stopped
                // devnode need not report CM_PROB_DISABLED immediately after installation.
                Disable(node, requireDisabledProblem: false);
            }
            stage("验证 WinUSB 驱动");
            if (!ReadText(set, ref data, Service).Equals("WinUSB", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows 未确认目标设备使用 WinUSB。");
            stage("配置私有接口和复核访问权限");
            WriteSecurity(set, ref data);
            WriteInterface(set, ref data);
            stage("启用受保护设备");
            uint enabled = CM_Enable_DevNode(node, 0);
            if (enabled != 0)
                throw new IOException($"Windows 未能启用受保护的设备，PnP 返回 0x{enabled:X}。");
            DeviceDiscovery.EnsureExportDeviceIsolated(instance);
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

    private static void WriteInterface(DeviceSet set, ref DeviceInfo data)
    {
        using (var handle = SetupDiOpenDevRegKey(set, ref data, 1, 0, 1, 2))
        {
            Require(!handle.IsInvalid);
            using var key = RegistryKey.FromHandle(handle);
            key.SetValue("DeviceInterfaceGUIDs", InterfaceIds, RegistryValueKind.MultiString);
        }
    }

    private static void WriteSecurity(DeviceSet set, ref DeviceInfo data)
    {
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

    private static void Disable(uint node, bool requireDisabledProblem = true)
    {
        uint result = CM_Get_DevNode_Status(out var status, out var problem, node, 0);
        if (result != 0) throw new IOException($"读取设备状态失败，CM_Get_DevNode_Status 返回 0x{result:X}。");
        if ((status & DeviceStarted) == 0 && (!requireDisabledProblem || problem == DisabledProblem))
            return;
        result = CM_Disable_DevNode(node, DisablePersist);
        if (result != 0) throw new IOException($"禁用设备失败，CM_Disable_DevNode 返回 0x{result:X}，原设备问题码 {problem}。");
        result = CM_Get_DevNode_Status(out status, out problem, node, 0);
        if (result != 0 || (status & DeviceStarted) != 0 || (requireDisabledProblem && problem != DisabledProblem))
            throw new IOException($"未确认设备已停止，CM_Get_DevNode_Status 返回 0x{result:X}，设备状态 0x{status:X}，问题码 {problem}。");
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DriverDetail
    {
        internal uint Size;
        internal System.Runtime.InteropServices.ComTypes.FILETIME InfDate;
        internal uint CompatIdsOffset, CompatIdsLength;
        internal nint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string SectionName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string InfFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Description;
        internal ushort FirstHardwareId;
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
    [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupGetInfDriverStoreLocationW(string file, nint platform, nint locale, StringBuilder path, uint size, out uint required);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiEnumDriverInfoW(DeviceSet set, nint data, uint type, uint index, ref DriverInfo driver);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiGetDriverInfoDetailW(DeviceSet set, nint data, ref DriverInfo driver, nint detail, uint size, out uint required);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiGetDriverInfoDetailW(DeviceSet set, ref DeviceInfo data, ref DriverInfo driver, nint detail, uint size, out uint required);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiSetSelectedDriverW(DeviceSet set, nint data, ref DriverInfo driver);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetupDiGetSelectedDriverW(DeviceSet set, ref DeviceInfo data, ref DriverInfo driver);
    [DllImport("newdev.dll", ExactSpelling = true, SetLastError = true)] private static extern bool DiInstallDevice(nint window, DeviceSet set, ref DeviceInfo data, ref DriverInfo driver, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Disable_DevNode(uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)] private static extern uint CM_Enable_DevNode(uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
}
