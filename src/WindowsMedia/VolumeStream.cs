namespace FileExport.WindowsMedia;

// 文件系统库只接触已经验证的数据分区，不能寻址到分区外或其他设备。
internal interface IBlockDisk
{
    uint Sectors { get; }
    void Transfer(uint first, byte[] data, bool read);
    void Flush();
}

internal sealed class VolumeStream(IBlockDisk disk, uint firstSector, uint sectors, bool writable, CancellationToken cancellationToken, Action<int>? onWrite = null)
    : Stream
{
    private const int Sector = BulkDisk.SectorSize;
    private long offset;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => writable;
    public override long Length => (long)sectors * Sector;
    public override long Position
    {
        get => offset;
        set
        {
            if (value < 0 || value > Length) throw new IOException("数据分区定位越界。");
            offset = value;
        }
    }

    public override long Seek(long value, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => value,
            SeekOrigin.Current => checked(offset + value),
            SeekOrigin.End => checked(Length + value),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return offset;
    }

    public override void SetLength(long value)
    {
        if (!writable || value != Length) throw new NotSupportedException("数据分区容量固定。");
    }

    public override void Flush()
    {
        if (writable) disk.Flush();
    }

    public override int Read(byte[] buffer, int start, int count)
    {
        var destination = buffer.AsSpan(start, (int)Math.Min(count, Length - offset));
        var processed = 0;
        while (processed < destination.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (block, begin, bytes) = Next(destination.Length - processed);
            disk.Transfer(block, bytes, true);
            int size = Math.Min(bytes.Length - begin, destination.Length - processed);
            bytes.AsSpan(begin, size).CopyTo(destination[processed..]);
            processed += size;
            offset += size;
        }
        return processed;
    }

    public override void Write(byte[] buffer, int start, int count)
    {
        if (!writable) throw new NotSupportedException("该操作只允许读取。");
        var source = buffer.AsSpan(start, count);
        if (count > Length - offset) throw new IOException("写入超出数据分区范围。");
        int processed = 0;
        while (processed < source.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (block, begin, bytes) = Next(source.Length - processed);
            int size = Math.Min(bytes.Length - begin, source.Length - processed);
            if (begin != 0 || size != bytes.Length) disk.Transfer(block, bytes, true);
            source.Slice(processed, size).CopyTo(bytes.AsSpan(begin));
            disk.Transfer(block, bytes, false);
            onWrite?.Invoke(bytes.Length);
            processed += size;
            offset += size;
        }
    }

    private (uint SectorNumber, int Start, byte[] Buffer) Next(int remaining)
    {
        int start = (int)(offset % Sector);
        int length = (int)Math.Min(128 * Sector, ((long)remaining + start + Sector - 1) / Sector * Sector);
        return (firstSector + (uint)(offset / Sector), start, new byte[length]);
    }
}
