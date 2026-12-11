using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FileExport.WindowsMedia;

internal sealed class BulkDisk : IDisposable, IBlockDisk
{
    internal const int SectorSize = 512;
    private readonly SafeFileHandle device;
    private readonly nint usb;
    private readonly byte bulkIn;
    private readonly byte bulkOut;
    private uint tag;
    private bool disposed;

    internal uint Sectors { get; }
    uint IBlockDisk.Sectors => Sectors;
    void IBlockDisk.Transfer(uint first, byte[] data, bool read) => Transfer(first, data, read);
    void IBlockDisk.Flush() => Flush();
    internal string Serial { get; }
    internal string Model { get; }

    internal BulkDisk(PrivateInterface info,CancellationToken ct=default)
    {
        device = DeviceDiscovery.OpenDevice(info.Path, 0xc0000000, 0, 0x40000000);
        try
        {
            Require(WinUsb_Initialize(device, out usb));
            var descriptor = ReadDescriptor(1, 0, 0, 18);
            var config = ReadDescriptor(2, 0, 0, 9);
            if (descriptor.Length != 18 || descriptor[1] != 1 || descriptor[4] != 0 ||
                descriptor[16] == 0 || descriptor[17] != 1 || config.Length != 9 ||
                config[1] != 2 || config[4] != 1)
                throw new InvalidDataException("仅支持有序列号的单接口专用盘。");
            // 核对全配置树，拒绝存在其他设置或非数据端点的设备。
            var fullConfiguration = ReadDescriptor(2, 0, 0, BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(2)));
            var endpoints = ValidateConfiguration(config, fullConfiguration);
            var languages = ReadDescriptor(3, 0, 0, 255);
            if (languages.Length < 4 || languages[1] != 3) throw new InvalidDataException("设备序列号语言表无效。");
            var serial = ReadDescriptor(3, descriptor[16], BinaryPrimitives.ReadUInt16LittleEndian(languages.AsSpan(2)), 255);
            if (serial.Length < 4 || serial[1] != 3 || serial[0] != serial.Length || serial.Length % 2 != 0)
                throw new InvalidDataException("设备没有有效的硬件序列号。");
            Serial = new UnicodeEncoding(false, false, true).GetString(serial, 2, serial.Length - 2);
            if (Serial.Length > 100 || !Serial.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !string.Equals(info.InstanceId.Split('\\')[^1], Serial, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("USB 序列号与 Windows 设备实例不一致。");

            Require(WinUsb_QueryPipe(usb, 0, 0, out var first));
            Require(WinUsb_QueryPipe(usb, 0, 1, out var second));
            if (first.Type != 2 || second.Type != 2 ||
                !((first.Id == endpoints.In && second.Id == endpoints.Out) ||
                  (first.Id == endpoints.Out && second.Id == endpoints.In)))
                throw new InvalidDataException("WinUSB 提供的批量端点与设备描述符不一致。");
            (bulkIn, bulkOut) = (endpoints.In, endpoints.Out);
            using var cancellation=RegisterCancellation(ct);
            ct.ThrowIfCancellationRequested();
            // Bound each USB transfer, not the total file duration. A stalled device
            // must release the station gate so recovery and other operations can resume.
            uint timeout = 60000;
            Require(WinUsb_SetPipePolicy(usb, bulkIn, 3, 4, ref timeout));
            Require(WinUsb_SetPipePolicy(usb, bulkOut, 3, 4, ref timeout));
            var lun = new byte[1];
            var getMaxLun = new SetupPacket { RequestType = 0xa1, Request = 0xfe, Index = endpoints.InterfaceNumber, Length = 1 };
            Require(WinUsb_ControlTransfer(usb, getMaxLun, lun, 1, out var lunLength, 0));
            if (lunLength != 1 || lun[0] != 0)
                throw new InvalidDataException("专用盘必须只有一个可用的逻辑设备。");

            var inquiry = new byte[36];
            Command([0x12, 0, 0, 0, 36, 0], inquiry, true);
            if ((inquiry[0] & 0x1f) != 0 || (inquiry[1] & 0x80) == 0)
                throw new InvalidDataException("设备没有报告可移动数据介质。");
            Model = string.Concat(Encoding.ASCII.GetString(inquiry, 8, 24)
                .Where(character => character is >= ' ' and <= '~')).Trim();
            VerifyReady();
            var capacity = new byte[8];
            Command([0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0], capacity, true);
            uint last = BinaryPrimitives.ReadUInt32BigEndian(capacity);
            // 限制首版可选介质和寻址范围，拒绝非 512 字节逻辑扇区及容量不明确的盘。
            if (last < 1_048_575 || last >= 0x80000000u ||
                BinaryPrimitives.ReadUInt32BigEndian(capacity.AsSpan(4)) != SectorSize)
                throw new InvalidDataException("专用盘容量或扇区大小超出当前支持范围。");
            Sectors = last + 1;
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static (byte InterfaceNumber, byte In, byte Out) ValidateConfiguration(
        ReadOnlySpan<byte> header, ReadOnlySpan<byte> configuration)
    {
        if (configuration.Length < 32 || configuration[0] != 9 ||
            !configuration[..9].SequenceEqual(header) ||
            BinaryPrimitives.ReadUInt16LittleEndian(configuration[2..]) != configuration.Length ||
            configuration[9] != 9 || configuration[10] != 4 || configuration[12] != 0 ||
            configuration[13] != 2 || configuration[14] != 8 || configuration[15] != 6 || configuration[16] != 0x50)
            throw new InvalidDataException("专用盘未使用单接口 USB BOT。");

        int offset = 18;
        var first = ReadBulkEndpoint(configuration, ref offset);
        var second = ReadBulkEndpoint(configuration, ref offset);
        if (offset != configuration.Length || first.HasCompanion != second.HasCompanion ||
            ((first.Id ^ second.Id) & 0x80) == 0)
            throw new InvalidDataException("配置必须只含一对相反方向的批量端点。");
        return (first.Id & 0x80) != 0
            ? (configuration[11], first.Id, second.Id)
            : (configuration[11], second.Id, first.Id);
    }

    private static (byte Id, bool HasCompanion) ReadBulkEndpoint(ReadOnlySpan<byte> configuration, ref int offset)
    {
        if (configuration.Length - offset < 7 || configuration[offset] != 7 ||
            configuration[offset + 1] != 5 || configuration[offset + 3] != 2)
            throw new InvalidDataException("专用盘端点描述符无效。");
        var id = configuration[offset + 2];
        var maxPacketSize = BinaryPrimitives.ReadUInt16LittleEndian(configuration[(offset + 4)..]);
        if ((id & 0x70) != 0 || (id & 0x0f) == 0 || maxPacketSize is not (8 or 16 or 32 or 64 or 512 or 1024))
            throw new InvalidDataException("专用盘批量端点参数无效。");
        offset += 7;

        // USB 3 可在批量端点后附伴随描述符。BOT 仅接受不启用 streams 的伴随描述符。
        bool hasCompanion = configuration.Length - offset >= 2 && configuration[offset + 1] == 0x30;
        if (hasCompanion)
        {
            if (configuration.Length - offset < 6 || configuration[offset] != 6 ||
                configuration[offset + 2] > 15 || configuration[offset + 3] != 0 ||
                configuration[offset + 4] != 0 || configuration[offset + 5] != 0 || maxPacketSize != 1024)
                throw new InvalidDataException("专用盘的 SuperSpeed 批量端点描述符无效。");
            offset += 6;
        }
        else if (maxPacketSize == 1024)
            throw new InvalidDataException("SuperSpeed 批量端点缺少伴随描述符。");
        return (id, hasCompanion);
    }

    internal void Transfer(uint first, byte[] data, bool read)
    {
        int sectors = data.Length / SectorSize;
        if (sectors < 1 || sectors > 128 || data.Length % SectorSize != 0 ||
            (ulong)first + (uint)sectors > Sectors)
            throw new IOException("扇区操作超出专用盘范围。");
        var command = new byte[10];
        command[0] = read ? (byte)0x28 : (byte)0x2a;
        BinaryPrimitives.WriteUInt32BigEndian(command.AsSpan(2), first);
        BinaryPrimitives.WriteUInt16BigEndian(command.AsSpan(7), (ushort)sectors);
        Command(command, data, read);
    }

    internal CancellationTokenRegistration RegisterCancellation(CancellationToken ct) =>
        ct.Register(() => { if (!disposed) { _ = WinUsb_AbortPipe(usb, bulkIn); _ = WinUsb_AbortPipe(usb, bulkOut); } });

    internal void Flush() => Command([0x35, 0, 0, 0, 0, 0, 0, 0, 0, 0], [], false);

    private void VerifyReady()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Command([0, 0, 0, 0, 0, 0], [], false);
                return;
            }
            catch (CommandRejected)
            {
                var sense = new byte[18];
                Command([3, 0, 0, 0, 18, 0], sense, true);
                if ((sense[0] & 0x7f) is not (0x70 or 0x71) ||
                    !((sense[2] & 0x0f) == 6 || ((sense[2] & 0x0f) == 2 && sense[12] == 4 && sense[13] == 1)))
                    throw;
                // 初次插入可能报告介质变更或正在就绪。只会重复无写入的就绪检查。
                Thread.Sleep(100);
            }
        }
        throw new IOException("专用介质在初始化窗口内未就绪。");
    }

    internal bool CheckHandle()
    {
        var descriptor = new byte[18];
        return !disposed && WinUsb_GetDescriptor(usb, 1, 0, 0, descriptor, 18, out var size) && size == 18;
    }

    internal static int ProbeInterfaceAccess(SafeFileHandle file)
    {
        if (!WinUsb_Initialize(file, out var handle)) return Marshal.GetLastWin32Error();
        _ = WinUsb_Free(handle);
        return 0;
    }

    private byte[] ReadDescriptor(byte type, byte index, ushort lang, int limit)
    {
        if (limit is < 2 or > 255) throw new InvalidDataException("USB 描述符长度超限。");
        var data = new byte[limit];
        Require(WinUsb_GetDescriptor(usb, type, index, lang, data, (uint)limit, out var count));
        if (count > limit) throw new InvalidDataException("USB 描述符长度不符。");
        return data[..(int)count];
    }

    private void Command(byte[] cdb, byte[] data, bool dataIn)
    {
        // 每条 BOT 命令完整经过命令、数据和状态三个阶段。
        uint sequence = ++tag;
        var request = new byte[31];
        BinaryPrimitives.WriteUInt32LittleEndian(request, 0x43425355);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), (uint)data.Length);
        request[12] = dataIn ? (byte)0x80 : (byte)0;
        request[14] = (byte)cdb.Length;
        cdb.CopyTo(request, 15);
        var status = new byte[13];
        string operation = $"SCSI 0x{cdb[0]:X2}";
        if (cdb[0] is 0x28 or 0x2a)
            operation += $"，起始扇区 {BinaryPrimitives.ReadUInt32BigEndian(cdb.AsSpan(2))}";
        string phase = "发送命令";
        try
        {
            Send(request, false);
            if (data.Length > 0)
            {
                phase = dataIn ? $"读取 {data.Length} 字节" : $"写入 {data.Length} 字节";
                Send(data, dataIn);
            }
            phase = "读取设备执行结果";
            Send(status, true);
        }
        catch (IOException error)
        {
            // A timed-out write may already have reached the device. Do not replay it.
            throw new IOException($"{operation}，{phase}：{error.Message}", error);
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(status) != 0x53425355 ||
            BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(4)) != sequence ||
            BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(8)) != 0 || status[12] > 1)
            throw new IOException($"{operation}：设备未确认完整的存储命令（状态 {status[12]}，剩余字节 {BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(8))}）。");
        if (status[12] == 1) throw new CommandRejected(operation);
    }

    private void Send(byte[] bytes, bool read)
    {
        uint length;
        var ok = read ? WinUsb_ReadPipe(usb, bulkIn, bytes, (uint)bytes.Length, out length, 0)
            : WinUsb_WritePipe(usb, bulkOut, bytes, (uint)bytes.Length, out length, 0);
        if (!ok)
        {
            int error = Marshal.GetLastWin32Error();
            throw new IOException(error == 121 ? "Windows 报告 USB 传输超时。" : "Windows USB 操作未完成。",
                new Win32Exception(error));
        }
        if (length != bytes.Length) throw new IOException("USB 返回的传输长度与命令不符。");
    }

    private static void Require(bool result)
    {
        if (!result) throw new IOException("Windows USB 操作未完成。", new Win32Exception());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (usb != 0) _ = WinUsb_Free(usb);
        device.Dispose();
    }

    private sealed class CommandRejected(string operation) : IOException($"{operation}：专用盘拒绝存储命令。")
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PipeInfo { public uint Type; public byte Id; public ushort PacketSize; public byte Interval; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SetupPacket { public byte RequestType; public byte Request; public ushort Value; public ushort Index; public ushort Length; }

    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_Initialize(SafeFileHandle file, out nint handle);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_Free(nint handle);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_GetDescriptor(nint handle, byte type,
        byte index, ushort language, [Out] byte[] data, uint length, out uint read);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_QueryPipe(nint handle, byte alternate, byte index, out PipeInfo info);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_SetPipePolicy(nint handle, byte pipe, uint policy, uint length, ref uint value);
    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ControlTransfer(nint handle, SetupPacket setup, [Out] byte[] buffer, uint length,
        out uint read, nint overlapped);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_AbortPipe(nint handle, byte pipe);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_ReadPipe(nint handle, byte pipe, [Out] byte[] buffer,
        uint length, out uint read, nint overlapped);
    [DllImport("winusb.dll", SetLastError = true)] private static extern bool WinUsb_WritePipe(nint handle, byte pipe, byte[] buffer,
        uint length, out uint written, nint overlapped);
}
