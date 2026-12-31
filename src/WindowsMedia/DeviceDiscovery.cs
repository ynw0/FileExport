using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using FileExport.MediaPolicy;

namespace FileExport.WindowsMedia;

internal sealed record PrivateInterface(string Path, string InstanceId, uint DevNode, uint Parent, uint Port);
internal enum PortPresence { Unknown, Empty, Connected }

internal static class DeviceDiscovery
{
    internal static readonly Guid PrivateClass = new("6f4e4c50-1a60-4c67-a5eb-40fe2143cb40");
    internal static readonly Guid HubClass = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");
    private static readonly Guid StandardUsbClass = new("a5dcbf10-6530-11d2-901f-00c04fb951ed");
    private static readonly Guid DiskClass = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    private const uint PresentInterfaces = 0x12;
    private const uint ServiceProperty = 0x04;
    private const uint PhysicalDeviceNameProperty = 0x0e;
    private const uint SecurityProperty = 0x17;
    private const uint CharacteristicsProperty = 0x1b;
    private const uint AddressProperty = 0x1c;
    private const uint SecureOpen = 0x100;
    private const int GenericReadWrite = unchecked((int)0xc0000000u);
    private const int MappedReadWrite = 0x0012019f;
    private static readonly SecurityIdentifier DeviceOwner = new(WellKnownSidType.LocalSystemSid, null);
    private const int NoMoreItems = 259;
    private const int InsufficientBuffer = 122;
    private const uint NoSuchDevNode = 0x0d;

    internal static IReadOnlyList<PrivateInterface> ListPrivate(SecurityIdentifier serviceSid)
    {
        var candidates = Enumerate(PrivateClass, (info, data, path) =>
        {
            try
            {
                var instanceId = InstanceId(info, data);
                if (!IsPrivateUsbInstance(instanceId) ||
                    !string.Equals(ReadString(info, data, ServiceProperty), "WinUSB", StringComparison.OrdinalIgnoreCase) ||
                    !IsServiceOnly(ReadSecurity(info, data), serviceSid) ||
                    (ReadDword(info, data, CharacteristicsProperty) & SecureOpen) == 0 ||
                    CM_Get_Child(out _, data.DevInst, 0) != NoSuchDevNode ||
                    CM_Get_Parent(out var parent, data.DevInst, 0) != 0)
                    return null;
                var port = ReadDword(info, data, AddressProperty);
                return port is > 0 and <= 255 ? new PrivateInterface(path, instanceId, data.DevInst, parent, port) : null;
            }
            catch (Exception error) when (error is IOException or Win32Exception or ArgumentException)
            {
                // 插拔或单个设备校验失败时，该设备不进入候选列表。
                return null;
            }
        });
        return candidates.OfType<PrivateInterface>()
            .GroupBy(device => device.InstanceId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    internal static PrivateInterface? FindPrivate(string instanceId, SecurityIdentifier serviceSid) =>
        ListPrivate(serviceSid).SingleOrDefault(device =>
            device.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<(string InstanceId, string Path)> ListStorageInterfaces() =>
        Enumerate(DiskClass, (info, data, path) => (InstanceId(info, data), path));

    internal static bool IsPrivateUsbInstance(string instanceId) =>
        ExportDeviceIdentity.TryParse(instanceId, out _, out _, out _);

    internal static IReadOnlyList<(string Kind, string Path)> AuditInterfaces(string instanceId)
    {
        EnsureExportDeviceIsolated(instanceId);
        var devices = Enumerate(PrivateClass, (info, data, path) =>
            InstanceId(info, data).Equals(instanceId, StringComparison.OrdinalIgnoreCase)
                ? (Path: path, PhysicalName: ReadString(info, data, PhysicalDeviceNameProperty))
                : ((string Path, string PhysicalName)?)null);
        var privatePaths = devices.Where(device => device.HasValue).Select(device => device.GetValueOrDefault()).ToArray();
        if (privatePaths.Length != 1)
            throw new InvalidOperationException("目标设备须恰好公开一个私有接口，才能核验权限。");
        var selected = privatePaths[0];
        if (!selected.PhysicalName.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ||
            selected.PhysicalName.AsSpan(@"\Device\".Length).Contains('\\'))
            throw new InvalidDataException("Windows 返回的物理设备名称不符合验收路径要求。");
        // 用 Windows 为同一设备返回的名称交叉核验，避免只检查私有接口。
        var paths = new List<(string Kind, string Path)>
        {
            ("Private", selected.Path),
            ("PhysicalDevice", @"\\?\GLOBALROOT" + selected.PhysicalName)
        };
        foreach (var alias in MatchingInterfaces(StandardUsbClass, instanceId))
            if (!paths.Any(entry => entry.Path.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                paths.Add(("StandardUsb", alias));
        return paths;
    }

    private static List<string> MatchingInterfaces(Guid interfaceClass, string deviceInstance) =>
        Enumerate(interfaceClass, (info, data, path) => (Instance: InstanceId(info, data), Path: path))
            .Where(item => item.Instance.Equals(deviceInstance, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Path).ToList();

    internal static int ProbeOpen(string path, uint desiredAccess)
    {
        using var handle = CreateFileW(path, desiredAccess, 3, 0, 3, 0x40000000, 0);
        return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    }

    internal static (string Stage, int Error) ProbeTransport(string path, uint desiredAccess)
    {
        using var file = CreateFileW(path, desiredAccess, 3, 0, 3, 0x40000000, 0);
        if (file.IsInvalid) return ("Open", Marshal.GetLastWin32Error());
        // 只尝试初始化 USB 接口。成功也只释放接口，不向介质发送任何数据命令。
        return ("InitializeWinUsb", BulkDisk.ProbeInterfaceAccess(file));
    }

    // 读取 USB 父节点的真实子实例。被安装策略拦截的子节点可能没有磁盘接口。
    internal static string? DiskChild(uint usbNode)
    {
        if (CM_Get_Child(out var child, usbNode, 0) != 0 ||
            CM_Get_Sibling(out _, child, 0) != NoSuchDevNode) return null;
        var id = new StringBuilder(200);
        return CM_Get_Device_IDW(child, id, (uint)id.Capacity, 0) == 0 ? id.ToString() : null;
    }

    // 只拒绝目标专用盘自己的普通磁盘。其他 USB 磁盘继续由系统存储驱动使用。
    internal static void EnsureExportDeviceIsolated(string instanceId)
    {
        var ancestors = Enumerate(DiskClass, (_, data, _) => UsbAncestorInstance(data.DevInst))
            .Where(ancestor => ancestor is not null).Cast<string>();
        if (ExportDeviceIdentity.TargetExposesOrdinaryDisk(instanceId, ancestors))
            throw new InvalidOperationException("Windows 已挂载普通磁盘。请安全弹出并拔下专用盘，等待自动清理旧设备记录后再插入。");
    }

    private static string? UsbAncestorInstance(uint node)
    {
        for (int depth = 0; depth < 64; depth++)
        {
            var name = new StringBuilder(512);
            var idResult = CM_Get_Device_IDW(node, name, (uint)name.Capacity, 0);
            if (idResult != 0)
                throw new IOException($"无法确认普通磁盘的连接拓扑，PnP 返回 0x{idResult:X}。");
            var id = name.ToString();
            if (id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)) return id;
            var result = CM_Get_Parent(out uint parent, node, 0);
            if (result == NoSuchDevNode) return null;
            if (result != 0 || parent == node) throw new IOException($"无法确认磁盘设备父节点，PnP 返回 0x{result:X}。");
            node = parent;
        }
        throw new IOException("磁盘设备拓扑超过核验范围。");
    }

    private static bool IsServiceOnly(RawSecurityDescriptor descriptor, SecurityIdentifier sid)
    {
        // 所有者也能改 DACL，故必须是系统。服务只持有设备读写，不持有更改权限或所有者的权利。
        return DeviceOwner.Equals(descriptor.Owner) &&
            descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) &&
            descriptor.DiscretionaryAcl is { Count: 1 } acl &&
            acl[0] is CommonAce { AceQualifier: AceQualifier.AccessAllowed, AceFlags: AceFlags.None, IsCallback: false } ace &&
            ace.SecurityIdentifier.Equals(sid) && ace.AccessMask is GenericReadWrite or MappedReadWrite;
    }

    internal static string HubInstance(uint devNode)
    {
        var hub = Enumerate(HubClass, (info, data, _) => (data.DevInst, Instance: InstanceId(info, data)))
            .SingleOrDefault(entry => entry.DevInst == devNode);
        return hub.Instance ?? throw new IOException("无法定位专用盘所在的 USB 集线器。");
    }

    internal static PortPresence PortStatus(string hubInstance, uint port)
    {
        var hub = Enumerate(HubClass, (info, data, path) => (Instance: InstanceId(info, data), Path: path))
            .SingleOrDefault(entry => string.Equals(entry.Instance, hubInstance, StringComparison.OrdinalIgnoreCase));
        if (hub.Path is null) return PortPresence.Unknown;
        using var file = OpenDevice(hub.Path, 0, 3, 0);
        // WDK 将该 IOCTL 的结构体按字节打包，连接状态的偏移为 31。
        var response = new byte[4096];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(response, port);
        const uint queryPort = (0x22u << 16) | (274u << 2);
        if (!DeviceIoControl(file, queryPort, response, (uint)response.Length,
            response, (uint)response.Length, out var returned, 0) || returned < 35)
            throw new IOException("无法确认 USB 端口是否已物理断开。", new Win32Exception());
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(31)) switch
        {
            0 => PortPresence.Empty,
            1 => PortPresence.Connected,
            _ => PortPresence.Unknown
        };
    }

    // Read the USB parent node's persisted arrival/removal timestamps, not disk child or
    // application interface notifications. Missing properties never imply a return.
    internal static DateTime? ConnectionDate(uint devNode, uint property)
    {
        var key = new DevicePropertyKey { Format = new Guid("83da6326-97a6-4088-9453-a1923f573b29"), Id = property };
        var bytes = new byte[8];
        uint size = (uint)bytes.Length;
        if (CM_Get_DevNode_PropertyW(devNode, ref key, out var type, bytes, ref size, 0) != 0 ||
            type != 0x10 || size != bytes.Length) return null; // DEVPROP_TYPE_FILETIME
        long value = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (value <= 0) return null;
        try { return DateTime.FromFileTimeUtc(value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static bool TryEject(uint devNode, bool retryBusy)
    {
        // 用系统安全弹出接口，拒绝或占用时保留原任务并等待重试。
        using var privilege = new EjectPrivilege();
        var name = new StringBuilder(260);
        var result = CM_Request_Device_EjectW(devNode, out var veto, name, (uint)name.Capacity, 0);
        if (retryBusy && result == 0x17 && veto is 2 or 3 or 4 or 5) return false;
        if (result != 0)
        {
            string reason = veto switch { 2 => "设备句柄正在关闭", 3 => "应用程序正在使用", 4 => "服务正在使用",
                5 => "设备仍有打开的句柄", 6 => "设备拒绝弹出", 7 => "驱动程序拒绝", 8 => "设备不支持当前弹出请求",
                9 => "电源不足", 10 => "设备不能停用", 12 => "权限不足", 13 => "设备已移除", _ => $"拒绝类型 {veto}" };
            throw new IOException($"Windows 无法安全弹出 U 盘：{reason}（PnP 0x{result:X}，{name}）。");
        }
        return true;
    }

    internal static SafeFileHandle OpenDevice(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFileW(path, access, share, 0, 3, flags, 0);
        if (!handle.IsInvalid) return handle;
        var error = new Win32Exception();
        handle.Dispose();
        throw new IOException("无法独占打开所需的设备接口。", error);
    }

    private static List<T> Enumerate<T>(Guid guid, Func<SafeDeviceInfo, DeviceInfo, string, T> read)
    {
        using var info = SetupDiGetClassDevsW(ref guid, 0, 0, PresentInterfaces);
        if (info.IsInvalid) throw new Win32Exception();
        var result = new List<T>();
        for (uint index = 0; ; index++)
        {
            var iface = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
            if (!SetupDiEnumDeviceInterfaces(info, 0, ref guid, index, ref iface))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == NoMoreItems) return result;
                throw new Win32Exception(error);
            }
            _ = SetupDiGetDeviceInterfaceDetailW(info, ref iface, 0, 0, out var needed, 0);
            if (Marshal.GetLastWin32Error() != InsufficientBuffer || needed is < 8 or > 65536)
                throw new Win32Exception();
            nint buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                var data = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
                if (!SetupDiGetDeviceInterfaceDetailW(info, ref iface, buffer, needed, out _, ref data))
                    throw new Win32Exception();
                var path = Marshal.PtrToStringUni(buffer + sizeof(uint))
                    ?? throw new InvalidDataException("Windows 返回了空设备接口。");
                result.Add(read(info, data, path));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static string InstanceId(SafeDeviceInfo info, DeviceInfo data)
    {
        var text = new StringBuilder(512);
        if (!SetupDiGetDeviceInstanceIdW(info, ref data, text, (uint)text.Capacity, out _))
            throw new Win32Exception();
        return text.ToString();
    }

    private static string ReadString(SafeDeviceInfo info, DeviceInfo data, uint property)
    {
        var bytes = new byte[8192];
        if (!SetupDiGetDeviceRegistryPropertyW(info, ref data, property, out var type, bytes, (uint)bytes.Length, out var size) ||
            type != 1 || size is < 2 or > 8192)
            throw new IOException("所需的设备属性缺失或无效。");
        return Encoding.Unicode.GetString(bytes, 0, (int)size).TrimEnd('\0');
    }

    private static uint ReadDword(SafeDeviceInfo info, DeviceInfo data, uint property)
    {
        var bytes = new byte[4];
        if (!SetupDiGetDeviceRegistryPropertyW(info, ref data, property, out var type, bytes, 4, out var size) ||
            type != 4 || size != 4)
            throw new IOException("设备端口属性无效。");
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    private static RawSecurityDescriptor ReadSecurity(SafeDeviceInfo info, DeviceInfo data)
    {
        var bytes = new byte[8192];
        if (!SetupDiGetDeviceRegistryPropertyW(info, ref data, SecurityProperty, out var type, bytes,
            (uint)bytes.Length, out var size) || type != 3 || size is < 20 or > 8192)
            throw new IOException("无法读取专用设备的二进制安全描述符。");
        return new RawSecurityDescriptor(bytes[..(int)size], 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevicePropertyKey { public Guid Format; public uint Id; }

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint node, ref DevicePropertyKey property,
        out uint type, [Out] byte[] buffer, ref uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData { public int Size; public Guid InterfaceClassGuid; public uint Flags; public nint Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public int Size; public Guid ClassGuid; public uint DevInst; public nint Reserved; }

    private sealed class SafeDeviceInfo : SafeHandleMinusOneIsInvalid
    {
        private SafeDeviceInfo() : base(true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeDeviceInfo SetupDiGetClassDevsW(ref Guid guid, nint enumerator, nint window, uint flags);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(SafeDeviceInfo info, nint device, ref Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(SafeDeviceInfo info, ref InterfaceData iface, nint buffer,
        uint capacity, out uint needed, nint data);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(SafeDeviceInfo info, ref InterfaceData iface, nint buffer,
        uint capacity, out uint needed, ref DeviceInfo data);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(SafeDeviceInfo info, ref DeviceInfo data, StringBuilder instanceId,
        uint capacity, out uint needed);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(SafeDeviceInfo info, ref DeviceInfo data, uint property,
        out uint type, [Out] byte[] buffer, uint capacity, out uint needed);
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint info);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Parent(out uint parent, uint child, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Child(out uint child, uint parent, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint device, StringBuilder instanceId, uint bufferLength, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint CM_Request_Device_EjectW(uint device, out uint vetoType, StringBuilder vetoName, uint nameLength, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern bool DeviceIoControl(SafeFileHandle file, uint controlCode, byte[] input, uint inputLength,
        [Out] byte[] output, uint outputLength, out uint returned, nint overlapped);
}
