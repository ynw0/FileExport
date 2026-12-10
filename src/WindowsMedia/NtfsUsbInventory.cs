using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FileExport.WindowsMedia;

public sealed record NtfsUsbVolume(string VolumePath, string Label, long ExtentBytes);

public sealed record NtfsUsbDevice(string InstanceId, string? SerialNumber, string Model, IReadOnlyList<NtfsUsbVolume> Volumes);

// 使用 Windows 原生磁盘和卷接口只读枚举。查询结果不能代替驱动确认的访问权限。
public static class NtfsUsbInventory
{
    private const uint QueryStorageDescriptor = 0x002d1400;
    private const uint QueryStorageNumber = 0x002d1080;
    private const uint QueryVolumeExtents = 0x00560000;
    private const uint UsbBus = 7;
    private const int NoMoreFiles = 18;

    public static IReadOnlyList<NtfsUsbDevice> Read()
    {
        var windowsRoot = Path.GetPathRoot(Environment.SystemDirectory)
            ?? throw new IOException("无法确定 Windows 系统卷。");
        var windowsVolumePath = new StringBuilder(256);
        if (!GetVolumeNameForVolumeMountPointW(windowsRoot, windowsVolumePath, (uint)windowsVolumePath.Capacity))
            throw new Win32Exception();
        var systemDisk = ReadExtent(windowsVolumePath.ToString())
            ?? throw new IOException("无法核对 Windows 系统卷所在磁盘。");

        var volumeGroups = ReadNtfsVolumes().ToLookup(volume => volume.Number, volume => volume.Volume);
        var devices = new List<NtfsUsbDevice>();
        foreach (var entry in DeviceDiscovery.ListStorageInterfaces())
        {
            try
            {
                using var handle = OpenMetadata(entry.Path);
                var descriptor = Query(handle, QueryStorageDescriptor, new byte[12], 4096, 36);
                if (descriptor is null || BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(28)) != UsbBus)
                    continue;
                var number = Query(handle, QueryStorageNumber, [], 12, 12);
                if (number is null) continue;
                var disk = BinaryPrimitives.ReadUInt32LittleEndian(number.AsSpan(4));
                if (disk == systemDisk.Number) continue;
                var volumes = volumeGroups[disk].ToArray();
                if (volumes.Length == 0) continue;

                var vendor = ReadDescriptorText(descriptor, 12);
                var product = ReadDescriptorText(descriptor, 16);
                var model = string.Join(' ', new[] { vendor, product }.OfType<string>());
                devices.Add(new(entry.InstanceId, ReadDescriptorText(descriptor, 24), model, volumes));
            }
            catch (IOException)
            {
                // 打开前已拔出的盘不进入这次枚举。
            }
        }
        return devices;
    }

    private static IEnumerable<(uint Number, NtfsUsbVolume Volume)> ReadNtfsVolumes()
    {
        var buffer = new StringBuilder(256);
        using var search = FindFirstVolumeW(buffer, (uint)buffer.Capacity);
        if (search.IsInvalid) throw new Win32Exception();
        while (true)
        {
            var path = buffer.ToString();
            var label = new StringBuilder(256);
            var fileSystem = new StringBuilder(64);
            if (GetVolumeInformationW(path, label, (uint)label.Capacity, out _, out _, out _,
                    fileSystem, (uint)fileSystem.Capacity) &&
                fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
                ReadExtent(path) is { } extent)
                yield return (extent.Number, new(path, label.ToString(), extent.Bytes));

            buffer.Clear();
            if (FindNextVolumeW(search, buffer, (uint)buffer.Capacity)) continue;
            var error = Marshal.GetLastWin32Error();
            if (error != NoMoreFiles) throw new Win32Exception(error);
            yield break;
        }
    }

    private static (uint Number, long Bytes)? ReadExtent(string volumePath)
    {
        try
        {
            using var handle = OpenMetadata(volumePath.TrimEnd('\\'));
            var extents = Query(handle, QueryVolumeExtents, [], 32, 32);
            if (extents is null || BinaryPrimitives.ReadUInt32LittleEndian(extents) != 1) return null;
            var length = BinaryPrimitives.ReadInt64LittleEndian(extents.AsSpan(24));
            return length > 0
                ? (BinaryPrimitives.ReadUInt32LittleEndian(extents.AsSpan(8)), length)
                : null;
        }
        catch (IOException) { return null; }
    }

    private static SafeFileHandle OpenMetadata(string path) => DeviceDiscovery.OpenDevice(path, 0, 3, 0);

    private static byte[]? Query(SafeFileHandle handle, uint controlCode, byte[] input, int capacity, int minimum)
    {
        var bytes = new byte[capacity];
        return DeviceDiscovery.DeviceIoControl(handle, controlCode, input, (uint)input.Length,
                   bytes, (uint)bytes.Length, out var returned, 0) && returned >= minimum && returned <= bytes.Length
            ? bytes[..(int)returned] : null;
    }

    private static string? ReadDescriptorText(byte[] descriptor, int offset)
    {
        var start = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(offset));
        if (start < 36 || start >= descriptor.Length) return null;
        var end = Array.IndexOf(descriptor, (byte)0, (int)start);
        if (end < start) return null;
        var bytes = descriptor.AsSpan((int)start, end - (int)start);
        if (bytes.ContainsAnyExceptInRange((byte)0x20, (byte)0x7e)) return null;
        var value = Encoding.ASCII.GetString(bytes).Trim(' ');
        return value.Length == 0 ? null : value;
    }

    private sealed class SafeVolumeSearch : SafeHandleMinusOneIsInvalid
    {
        private SafeVolumeSearch() : base(true) { }
        protected override bool ReleaseHandle() => FindVolumeClose(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeVolumeSearch FindFirstVolumeW(StringBuilder name, uint length);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool FindNextVolumeW(SafeVolumeSearch search, StringBuilder name, uint length);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool FindVolumeClose(nint handle);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder name, uint length);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder label, uint labelLength, out uint serial,
        out uint maximumComponentLength, out uint flags, StringBuilder fileSystem, uint fileSystemLength);
}
