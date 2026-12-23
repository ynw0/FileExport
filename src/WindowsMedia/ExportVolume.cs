using System.Buffers.Binary;
using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Ntfs;
using DiscUtils.ExFat;
using DiscUtils.ExFat.Internal;
using DiscUtils.ExFat.Internal.Filesystem;

namespace FileExport.WindowsMedia;

public sealed record ApprovedPayload(Guid Id, string Name, string Path, long Length, string Sha256, string? Folder = null);
public sealed record MediaWriteResult(bool Complete, Guid[] VerifiedFiles, string? Failure = null);

internal sealed record VolumeLayout(uint Start, uint Length, byte PartitionType, string FileSystem);

internal sealed class ExportVolume
{
    private readonly IBlockDisk disk;
    private readonly uint start;
    private readonly uint length;
    private readonly byte partitionType;

    internal ExportVolume(IBlockDisk medium)
    {
        disk = medium;
        var mbr = new byte[BulkDisk.SectorSize];
        disk.Transfer(0, mbr, true);
        var entry = mbr.AsSpan(446, 16);
        start = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
        length = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
        partitionType = entry[4];
        // 只接受一个边界明确的数据分区。GPT、扩展、多分区或活动分区进入核对。
        if (mbr[510] != 0x55 || mbr[511] != 0xaa || entry[0] != 0 || partitionType is not (0x07 or 0x0b or 0x0c) ||
            mbr.AsSpan(462, 48).ContainsAnyExcept((byte)0) || start < 2048 || length < 1_048_576 ||
            (ulong)start + length > disk.Sectors)
            throw new InvalidDataException("专用盘必须含一个边界明确的受支持 MBR 数据分区。");
    }

    // 调用方必须已取得服务端排他配置资格，并持有核验过的目标设备独占句柄。
    // 不读取原文件系统；所有新绑定采用标准单 MBR 数据分区。
    internal static VolumeLayout Initialize(IBlockDisk disk, string format, CancellationToken ct, Action<int, string>? progress = null)
    {
        if (format is not ("NTFS" or "exFAT" or "FAT32"))
            throw new ArgumentException("不支持的文件系统。", nameof(format));
        const uint first = 2048;
        if (disk.Sectors < first + 1_048_576)
            throw new InvalidDataException("专用盘容量不足，无法建立数据分区。");
        uint count = disk.Sectors - first;
        byte type = format == "FAT32" ? (byte)0x0c : (byte)0x07;
        // 逻辑初始化同时移除旧 GPT 主表和备份表。不是物理介质净化。
        ct.ThrowIfCancellationRequested();
        progress?.Invoke(2, "正在建立数据分区");
        disk.Transfer(1, new byte[33 * BulkDisk.SectorSize], false);
        disk.Transfer(disk.Sectors - 33, new byte[33 * BulkDisk.SectorSize], false);
        var mbr = new byte[BulkDisk.SectorSize];
        var entry = mbr.AsSpan(446, 16);
        entry[1] = 0xfe; entry[2] = 0xff; entry[3] = 0xff;
        entry[4] = type;
        entry[5] = 0xfe; entry[6] = 0xff; entry[7] = 0xff;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], first);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], count);
        RandomNumberGenerator.Fill(mbr.AsSpan(440, 4));
        mbr[510] = 0x55; mbr[511] = 0xaa;
        disk.Transfer(0, mbr, false);
        disk.Flush();
        var layout = new VolumeLayout(first, count, type, format);
        new ExportVolume(disk).Clean(layout, ct, progress);
        return layout;
    }

    internal VolumeLayout InspectLayout()
    {
        var boot = new byte[BulkDisk.SectorSize];
        disk.Transfer(start, boot, true);
        if (boot[510] != 0x55 || boot[511] != 0xaa)
            throw new InvalidDataException("数据区没有有效的文件系统启动扇区。");
        string format = partitionType switch
        {
            0x07 when boot.AsSpan(3, 8).SequenceEqual("NTFS    "u8) => "NTFS",
            0x07 when boot.AsSpan(3, 8).SequenceEqual("EXFAT   "u8) => "exFAT",
            0x0b or 0x0c when boot.AsSpan(82, 8).SequenceEqual("FAT32   "u8) => "FAT32",
            _ => throw new InvalidDataException("不支持的数据区文件系统。")
        };
        return new(start, length, partitionType, format);
    }

    private static DiscFileSystem Open(Stream stream, string format) => format switch
    {
        // 只读观察、读回校验和普通写入均不隐式回放元数据。
        "NTFS" => new NtfsFileSystem(stream, NtfsJournalMode.Refuse),
        "exFAT" => new ExFatFileSystem(stream),
        "FAT32" => new FatFileSystem(stream),
        _ => throw new InvalidDataException("不支持的数据区文件系统。")
    };

    internal bool IsEmpty()
    {
        var layout = InspectLayout();
        using var volume = new VolumeStream(disk, start, length, false, CancellationToken.None);
        using var fs = Open(volume, layout.FileSystem);
        return EmptyRoot(fs);
    }

    private static bool EmptyRoot(DiscFileSystem fs) =>
        !fs.Root.GetFiles().Any() && !fs.Root.GetDirectories().Any();

    private void CloseIdleNtfsJournal(CancellationToken ct)
    {
        // 只在获批写入、独占已核验分区后处理未关闭的空日志，禁止丢弃未提交的元数据。
        using var partition = new VolumeStream(disk, start, length, true, ct);
        var info = NtfsJournal.Analyze(partition);
        if (info.Status == NtfsJournalStatus.NothingToReplay && info.CanReplayPersistently)
        {
            partition.Position = 0;
            try
            {
                NtfsJournal.Replay(partition);
                partition.Flush();
            }
            catch (IOException error)
            {
                throw new IOException($"NTFS 日志关闭失败，未写入申请文件。{error.Message}", error);
            }
        }
        else if (info.Status != NtfsJournalStatus.Clean)
            throw new IOException("NTFS 日志需要人工核对，已停止写入。");
        using var check = new VolumeStream(disk, start, length, false, ct);
        using var reopened = new NtfsFileSystem(check, NtfsJournalMode.Refuse);
        if (reopened.JournalInfo is not { Status: NtfsJournalStatus.Clean } || !EmptyRoot(reopened))
            throw new IOException("NTFS 日志处理后未能确认专用盘为空且日志已关闭，已停止写入。");
    }

    internal MediaWriteResult Write(IReadOnlyList<ApprovedPayload> files, CancellationToken cancellationToken, Action<int,string>? progress = null)
    {
        var format = InspectLayout().FileSystem;
        // 单次申请最多 20 个文件。批量导出按申请分目录，上限为 20 项申请。
        int maxFiles = files.Any(file => !string.IsNullOrEmpty(file.Folder)) ? 400 : 20;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (files.Count < 1 || files.Count > maxFiles || files.Select(file => file.Id).Distinct().Count() != files.Count ||
            files.Any(file => !names.Add((file.Folder ?? "") + "/" + file.Name)) ||
            files.Any(file => !Valid(file) || (format == "FAT32" && file.Length > uint.MaxValue)))
            throw new InvalidDataException("获批清单包含重复或无效的文件。");

        bool closeJournal;
        using (var volume = new VolumeStream(disk, start, length, false, cancellationToken))
        using (var fs = Open(volume, format))
        {
            if (!EmptyRoot(fs)) throw new InvalidDataException("仅可向已清理的数据区写入。");
            closeJournal = fs is NtfsFileSystem { JournalInfo.Status: NtfsJournalStatus.NothingToReplay };
            long required = 0;
            foreach (var file in files) required = checked(required + file.Length);
            if (required > fs.AvailableSpace)
                throw new IOException("专用盘剩余容量不足。");
        }

        var verified = new List<Guid>();
        long total = files.Sum(file => file.Length), writtenBytes = 0, checkedBytes = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = System.Diagnostics.Stopwatch.StartNew();
        void Report(string phase, bool force = false)
        {
            if (progress is null || (!force && last.ElapsedMilliseconds < 500)) return;
            int percent = total == 0 ? 0 : (int)Math.Min(99, (writtenBytes + checkedBytes) * 100d / (total * 2d));
            progress(percent, $"{phase}，写入 {writtenBytes / 1048576d:0.0}/{total / 1048576d:0.0} MiB，校验 {checkedBytes / 1048576d:0.0} MiB，平均写入 {writtenBytes / 1048576d / Math.Max(0.1, clock.Elapsed.TotalSeconds):0.0} MiB/s");
            last.Restart();
        }
        Report("开始写入", true);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string name = EntryPath(file);
                using (var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (source.Length != file.Length || Convert.ToHexString(SHA256.HashData(source)) != file.Sha256)
                        throw new IOException("本地暂存文件与获批清单不一致。");
                    source.Position = 0;
                    if (closeJournal)
                    {
                        progress?.Invoke(0, "正在关闭 NTFS 空日志并复核专用盘，请勿拔出");
                        CloseIdleNtfsJournal(cancellationToken);
                        closeJournal = false;
                    }
                    using var volume = new VolumeStream(disk, start, length, true, cancellationToken);
                    using var fs = Open(volume, format);
                    if (!string.IsNullOrEmpty(file.Folder) && !fs.DirectoryExists(@"\" + file.Folder)) fs.CreateDirectory(@"\" + file.Folder);
                    using var output = fs.OpenFile(name, FileMode.CreateNew, FileAccess.Write);
                    var buffer = new byte[128 * 1024];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                        writtenBytes += count;
                        Report("正在写入 " + file.Name);
                    }
                }
                disk.Flush();
                // 重新打开文件系统，从设备读回，避免用原写入对象的缓存作为校验结果。
                using var reread = new VolumeStream(disk, start, length, false, cancellationToken);
                using var checkedFs = Open(reread, format);
                using var written = checkedFs.OpenFile(EntryPath(file), FileMode.Open, FileAccess.Read);
                if (written.Length != file.Length) throw new IOException("盘内文件长度核对失败。");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var readBuffer = new byte[128 * 1024];
                int read;
                while ((read = written.Read(readBuffer, 0, readBuffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(readBuffer, 0, read);
                    checkedBytes += read;
                    Report("正在校验 " + file.Name);
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
                    throw new IOException("盘内文件读回核对失败。");
                verified.Add(file.Id);
            }
            catch (IOException error)
            {
                return new(false, verified.ToArray(), error.Message);
            }
        }
        progress?.Invoke(100, "全部文件已写入并通过读回校验，正在安全弹出");
        return new(true, verified.ToArray());
    }

    internal bool Verify(IReadOnlyList<ApprovedPayload> files, CancellationToken ct)
    {
        if (files.Count == 0 || files.Any(file => !Valid(file))) return false;
        using var volume = new VolumeStream(disk, start, length, false, ct);
        using var fs = Open(volume, InspectLayout().FileSystem);
        bool grouped = files.Any(file => !string.IsNullOrEmpty(file.Folder));
        if (!grouped)
        {
            if (fs.Root.GetDirectories().Any() || fs.Root.GetFiles().Count() != files.Count) return false;
        }
        else
        {
            var folders = files.Select(file => file.Folder!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var directories = fs.Root.GetDirectories().ToArray();
            if (fs.Root.GetFiles().Any() || directories.Length != folders.Length ||
                folders.Any(folder => !directories.Any(directory => directory.Name.Equals(folder, StringComparison.OrdinalIgnoreCase))))
                return false;
            foreach (var folder in folders)
            {
                var directory = directories.First(item => item.Name.Equals(folder, StringComparison.OrdinalIgnoreCase));
                int expected = files.Count(file => file.Folder!.Equals(folder, StringComparison.OrdinalIgnoreCase));
                if (directory.GetDirectories().Any() || directory.GetFiles().Count() != expected) return false;
            }
        }
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            using var input = fs.OpenFile(EntryPath(file), FileMode.Open, FileAccess.Read);
            if (input.Length != file.Length || Convert.ToHexString(SHA256.HashData(input)) != file.Sha256)
                return false;
        }
        return true;
    }

    internal void Clean(VolumeLayout expected, CancellationToken cancellationToken, Action<int, string>? progress = null)
    {
        // 归还盘内容不可信。不解析归还时的文件系统；只允许清理借出时记录的同一数据区。
        if (expected.Start != start || expected.Length != length || expected.PartitionType != partitionType)
            throw new InvalidDataException("归还盘分区与借出时不同，停止清理。");
        long written = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        progress?.Invoke(3, $"正在格式化 {expected.FileSystem}，已写入 0 MiB");
        Action<int>? onWrite = progress is null ? null : bytes =>
        {
            written += bytes;
            if (clock.ElapsedMilliseconds < 1000) return;
            progress(3, $"正在格式化 {expected.FileSystem}，已写入 {written / 1048576d:0.0} MiB");
            clock.Restart();
        };
        using (var volume = new VolumeStream(disk, start, length, true, cancellationToken, onWrite))
        {
            var geometry = Geometry.FromCapacity((long)disk.Sectors * BulkDisk.SectorSize);
            switch (expected.FileSystem)
            {
                case "NTFS" when partitionType == 0x07:
                    using (NtfsFileSystem.Format(volume, "OUTBOUND", geometry, start, length, NonBootableNtfsSector())) { }
                    break;
                case "exFAT" when partitionType == 0x07:
                    using (ExFatPathFilesystem.Format(volume, new ExFatFormatOptions
                    {
                        BytesPerSector = BulkDisk.SectorSize,
                        SectorsPerCluster = (long)length * BulkDisk.SectorSize <= 32L * 1024 * 1024 * 1024 ? 64u : 256u
                    }, "OUTBOUND")) { }
                    FixFormattedExFat(volume, start);
                    break;
                case "FAT32" when partitionType is 0x0b or 0x0c:
                    using (FatFileSystem.FormatPartition(volume, "OUTBOUND", geometry, checked((int)start), checked((int)length), 32)) { }
                    break;
                default:
                    throw new InvalidDataException("借出记录的文件系统与分区类型不一致。");
            }
        }
        disk.Flush();
        progress?.Invoke(4, $"正在验证文件系统，累计写入 {written / 1048576d:0.0} MiB");
        if (InspectLayout() != expected || !IsEmpty())
            throw new IOException("清理后未核验到原格式的空数据区。");
    }

    // The formatter writes bitmap, upcase table and volume label entries, but
    // does not terminate a reused root cluster. Clear all remaining directory entries.
    private static void FixFormattedExFat(Stream volume, uint partitionStart)
    {
        var boot = new byte[12 * BulkDisk.SectorSize];
        volume.Position = 0;
        volume.ReadExactly(boot);
        if (!boot.AsSpan(3, 8).SequenceEqual("EXFAT   "u8) || boot[108] != 9 ||
            boot[109] is < 3 or > 8 || boot[110] != 1)
            throw new InvalidDataException("exFAT 格式化参数无效。");
        uint heap = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(88));
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(92));
        uint root = BinaryPrimitives.ReadUInt32LittleEndian(boot.AsSpan(96));
        int clusterBytes = BulkDisk.SectorSize << boot[109];
        if (root < 2 || (ulong)root >= (ulong)count + 2 || heap < 24)
            throw new InvalidDataException("exFAT 根目录位置无效。");
        long offset = checked((long)heap * BulkDisk.SectorSize + (long)(root - 2) * clusterBytes);
        if (offset < 0 || offset > volume.Length - clusterBytes)
            throw new InvalidDataException("exFAT 根目录超出分区边界。");
        var directory = new byte[clusterBytes];
        volume.Position = offset;
        volume.ReadExactly(directory);
        if (directory[0] != 0x81 || directory[32] != 0x82 || directory[64] != 0x83)
            throw new InvalidDataException("exFAT 根目录系统记录不符合预期。");
        Array.Clear(directory, 96, directory.Length - 96);
        volume.Position = offset;
        volume.Write(directory);

        // Record the actual partition offset in both boot regions and recompute
        // their checksums. The volume flags and percent-in-use bytes are excluded.
        BinaryPrimitives.WriteUInt64LittleEndian(boot.AsSpan(64), partitionStart);
        uint checksum = 0;
        for (int i = 0; i < 11 * BulkDisk.SectorSize; i++)
        {
            if (i is 106 or 107 or 112) continue;
            checksum = unchecked(((checksum >> 1) | (checksum << 31)) + boot[i]);
        }
        for (int i = 11 * BulkDisk.SectorSize; i < boot.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(i), checksum);
        volume.Position = 0;
        volume.Write(boot);
        volume.Write(boot);
        volume.Flush();
    }

    // DiscUtils does not add the terminal signature without supplied boot code.
    // A data-only volume must still have a valid NTFS boot sector, with no boot loader.
    private static byte[] NonBootableNtfsSector()
    {
        var sector = new byte[BulkDisk.SectorSize];
        sector[0] = 0xeb; sector[1] = 0x52; sector[2] = 0x90;
        sector[0x54] = 0xeb; sector[0x55] = 0xfe;
        sector[510] = 0x55; sector[511] = 0xaa;
        return sector;
    }

    private static string EntryPath(ApprovedPayload file) =>
        string.IsNullOrEmpty(file.Folder) ? @"\" + file.Name : @"\" + file.Folder + @"\" + file.Name;

    private static bool Valid(ApprovedPayload file) =>
        file.Id != Guid.Empty && file.Length >= 0 && file.Sha256.Length == 64 &&
        Path.IsPathFullyQualified(file.Path) && file.Name.Length is >= 1 and <= 180 &&
        file.Name == file.Name.Trim() && !file.Name.EndsWith('.') &&
        !file.Name.Any(char.IsControl) && file.Name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        (string.IsNullOrEmpty(file.Folder) || file.Folder.Length is >= 1 and <= 40 &&
            file.Folder.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) &&
        !System.Text.RegularExpressions.Regex.IsMatch(file.Name.Split('.')[0],
            "^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
