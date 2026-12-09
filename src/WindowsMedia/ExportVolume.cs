using System.Buffers.Binary;
using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Fat;

namespace FileExport.WindowsMedia;

public sealed record ApprovedPayload(Guid Id, string Name, string Path, long Length, string Sha256);
public sealed record MediaWriteResult(bool Complete, Guid[] VerifiedFiles);

internal sealed class ExportVolume
{
    private readonly BulkDisk disk;
    private readonly uint start;
    private readonly uint length;

    internal ExportVolume(BulkDisk medium)
    {
        disk = medium;
        var mbr = new byte[BulkDisk.SectorSize];
        disk.Transfer(0, mbr, true);
        var entry = mbr.AsSpan(446, 16);
        start = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
        length = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
        // 只接受一个边界明确的 FAT32 MBR 分区。GPT、扩展、多分区或活动分区进入核对。
        if (mbr[510] != 0x55 || mbr[511] != 0xaa || entry[0] != 0 || entry[4] is not (0x0b or 0x0c) ||
            mbr.AsSpan(462, 48).ContainsAnyExcept((byte)0) || start < 2048 || length < 1_048_576 ||
            (ulong)start + length > disk.Sectors)
            throw new InvalidDataException("专用盘必须含一个已初始化的 FAT32 数据分区。");
    }

    internal bool IsEmpty()
    {
        var bpb = new byte[BulkDisk.SectorSize];
        disk.Transfer(start, bpb, true);
        var root = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(44));
        var fat = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(36));
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(14));
        var total = BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(32));
        var perCluster = bpb[13];
        ulong firstData = (ulong)reserved + 2UL * fat;
        if (bpb[510] != 0x55 || bpb[511] != 0xaa || BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(11)) != 512 ||
            bpb[16] != 2 || BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(17)) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(19)) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(22)) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bpb.AsSpan(42)) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bpb.AsSpan(28)) != start ||
            total != length || perCluster == 0 || perCluster > 128 || (perCluster & (perCluster - 1)) != 0 ||
            root < 2 || reserved < 1 || fat == 0 || firstData >= total)
            return false;

        ulong rootSector = firstData + ((ulong)root - 2) * perCluster;
        if (rootSector >= total || (ulong)root * 4 + 4 > (ulong)fat * BulkDisk.SectorSize ||
            (ulong)fat * 128 < (total - firstData) / perCluster + 2)
            return false;
        var directory = new byte[BulkDisk.SectorSize];
        disk.Transfer(start + (uint)rootSector, directory, true);
        return directory[0] == 0 || (directory[11] == 8 && directory[32] == 0);
    }

    internal MediaWriteResult Write(IReadOnlyList<ApprovedPayload> files, CancellationToken cancellationToken)
    {
        if (!IsEmpty()) throw new InvalidDataException("仅可向已清理的 FAT32 数据区写入。");
        if (files.Count is < 1 or > 20 || files.Select(file => file.Id).Distinct().Count() != files.Count ||
            files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count ||
            files.Any(file => !Valid(file)))
            throw new InvalidDataException("获批清单包含重复或无效的文件。");

        var verified = new List<Guid>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string name = @"\" + file.Name;
                using (var volume = new VolumeStream(disk, start, length, true, cancellationToken))
                using (var fs = new FatFileSystem(volume))
                using (var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (source.Length != file.Length || Convert.ToHexString(SHA256.HashData(source)) != file.Sha256)
                        throw new IOException("本地暂存文件与获批清单不一致。");
                    source.Position = 0;
                    using var output = fs.OpenFile(name, FileMode.CreateNew, FileAccess.Write);
                    source.CopyTo(output);
                }
                disk.Flush();
                // 重新打开文件系统，从设备读回，避免用原写入对象的缓存作为校验结果。
                using var reread = new VolumeStream(disk, start, length, false, cancellationToken);
                using var checkedFs = new FatFileSystem(reread);
                using var written = checkedFs.OpenFile(name, FileMode.Open, FileAccess.Read);
                if (written.Length != file.Length || Convert.ToHexString(SHA256.HashData(written)) != file.Sha256)
                    throw new IOException("盘内文件读回核对失败。");
                verified.Add(file.Id);
            }
            catch (IOException)
            {
                return new(false, verified.ToArray());
            }
        }
        return new(true, verified.ToArray());
    }

    internal void Clean(CancellationToken cancellationToken)
    {
        using (var volume = new VolumeStream(disk, start, length, true, cancellationToken))
        using (FatFileSystem.FormatPartition(volume, "OUTBOUND", Geometry.FromCapacity((long)disk.Sectors * BulkDisk.SectorSize),
            (int)start, (int)length, 32)) { }
        disk.Flush();
        if (!IsEmpty()) throw new IOException("清理后未核验到空数据区。");
    }

    private static bool Valid(ApprovedPayload file) =>
        file.Id != Guid.Empty && file.Length is >= 1 and <= 52_428_800 && file.Sha256.Length == 64 &&
        Path.IsPathFullyQualified(file.Path) && file.Name.Length is >= 1 and <= 180 &&
        file.Name == file.Name.Trim() && !file.Name.EndsWith('.') &&
        !file.Name.Any(char.IsControl) && file.Name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !System.Text.RegularExpressions.Regex.IsMatch(file.Name.Split('.')[0],
            "^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
