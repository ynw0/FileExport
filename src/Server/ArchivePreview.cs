using System.Text.Json;
using System.IO.Compression;
using System.Text;
using SharpCompress.Archives;
using SharpCompress.Archives.Tar;

namespace FileExport.Server;

internal sealed record ArchiveMember(int Id, string Name, long Length, bool IsDirectory, bool HasPreview,
    bool IsArchive, int Pages, string? IncompleteReason, int? FindingCount = null, string[]? Markers = null, Finding[]? Comments = null, string? Advisory = null);

internal sealed class ArchiveBudget(ScanOptions options)
{
    internal int Entries;
    internal long Expanded;
    internal int MaxEntries => options.MaxArchiveMembers;
    internal long MaxExpanded => (long)options.MaxArchiveMiB * 1024 * 1024;
}

internal static class ArchivePreview
{
    internal static bool Supports(string extension) => extension is ".zip" or ".rar" or ".7z" or ".tar" or ".gz"
        or ".tgz" or ".bz2" or ".tbz" or ".tbz2" or ".xz" or ".txz";

    internal static string CatalogPath(string directory) => Path.Combine(directory, "archive.json");
    internal static string MemberPath(string directory, int id) => Path.Combine(directory, "members", id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static async Task<Inspection> ScanAsync(string source, string name, string directory,
        DocumentTools tools, FindingCollector evidence, ArchiveBudget budget, int depth, CancellationToken ct, ScanReport? report = null)
    {
        if (depth >= tools.Options.MaxArchiveDepth) return new("", evidence, $"嵌套压缩包超过 {tools.Options.MaxArchiveDepth} 层检测上限。");
        Directory.CreateDirectory(directory);
        var members = new List<ArchiveMember>();
        string? incomplete = null;
        var advisories = new List<string>();
        var pending = new List<Task<(int Id, Inspection Result)>>();
        async Task FinishBatch()
        {
            if (pending.Count == 0) return;
            var batch = pending.ToArray();
            pending.Clear();
            // 按目录顺序汇总证据，成员间独立写入预览。
            foreach (var (id, result) in await Task.WhenAll(batch))
            {
                var member = members[id];
                foreach (var finding in result.Findings.Where(f => f.Location != "文件名"))
                {
                    if (evidence.Count >= 20_000) throw new InvalidDataException("命中数量超过检测预算。");
                    evidence.Add(finding with { Location = member.Name + " / " + finding.Location });
                }
                if (result.IncompleteReason is not null) incomplete ??= $"{member.Name}：{result.IncompleteReason}";
                if (result.Advisory is not null) advisories.Add($"{member.Name}：{result.Advisory}");
                members[id] = member with
                {
                    HasPreview = result.IncompleteReason is null || result.Pages > 0 || result.HasArchive || result.Preview.Length > 0,
                    IsArchive = result.HasArchive, Pages = result.Pages, IncompleteReason = result.IncompleteReason,
                    FindingCount = result.Findings.Count,
                    Markers = result.Findings.Where(f => f.Location != "文件名" && f.Note is null).Select(f => f.Marker).Distinct().ToArray(),
                    Comments = result.Findings.Where(f => f.Note is not null).ToArray(),
                    Advisory = result.Advisory
                };
            }
        }
        async Task<(int, Inspection)> InspectMember(int id, string entryName, string child, string raw, ScanReport? memberReport)
        {
            try
            {
                var result = await ContentInspection.ScanAsync(raw, entryName, child, tools, ct, budget, depth + 1, memberReport);
                if (result.IncompleteReason is null || result.Pages > 0 || result.HasArchive || result.Preview.Length > 0)
                    await File.WriteAllTextAsync(Path.Combine(child, "text.txt"), result.Preview, ct);
                return (id, result);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                return (id, new("", [], "成员预览生成失败。"));
            }
            finally { File.Delete(raw); }
        }
        var unwrapped = Path.Combine(directory, "gzip-input");
        try
        {
            using var original = File.OpenRead(source);
            var signature = new byte[6];
            int signatureSize = original.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false);
            bool gzip = signatureSize >= 2 && signature[0] == 0x1f && signature[1] == 0x8b;
            bool bzip = signatureSize >= 3 && signature.AsSpan(0,3).SequenceEqual("BZh"u8);
            bool xz = signatureSize == 6 && signature.AsSpan().SequenceEqual(new byte[]{0xFD,0x37,0x7A,0x58,0x5A,0});
            original.Position = 0;
            string archiveSource = source;
            if (gzip || bzip || xz)
            {
                string? storedName = gzip ? ReadGzipName(original) : null;
                original.Position = 0;
                // A gzip stream may wrap a TAR archive or one ordinary file.
                // Unwrap it once, then use the same member preview pipeline.
                long remaining = budget.MaxExpanded - budget.Expanded;
                await using (var output = File.Create(unwrapped))
                using (Stream decoded = gzip ? new GZipStream(original, CompressionMode.Decompress, leaveOpen: true) :
                    bzip ? SharpCompress.Compressors.BZip2.BZip2Stream.Create(original, SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true, leaveOpen: true) :
                    new SharpCompress.Compressors.Xz.XZStream(original))
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await decoded.ReadAsync(buffer, ct)) != 0)
                    {
                        if (output.Length + read > remaining)
                            throw new InvalidDataException("压缩包累计解压量超过检测上限。");
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                }
                using var probe = File.OpenRead(unwrapped);
                if (TarArchive.IsTarFile(probe))
                {
                    archiveSource = unwrapped;
                }
                else
                {
                    if (++budget.Entries > budget.MaxEntries)
                        throw new InvalidDataException("压缩包累计成员数量超过检测上限。");
                    long length = probe.Length;
                    budget.Expanded += length;
                    var entryName = string.IsNullOrWhiteSpace(storedName) ? Path.GetFileNameWithoutExtension(name) : storedName;
                    ContentInspection.AddMatches(entryName, entryName + " / 压缩包成员名", evidence);
                    string child = MemberPath(directory, 0);
                    Directory.CreateDirectory(child);
                    var result = await ContentInspection.ScanAsync(unwrapped, entryName, child, tools, ct, budget, depth + 1, report);
                    bool hasPreview = result.IncompleteReason is null || result.Pages > 0 || result.HasArchive || result.Preview.Length > 0;
                    if (hasPreview) await File.WriteAllTextAsync(Path.Combine(child, "text.txt"), result.Preview, ct);
                    foreach (var finding in result.Findings.Where(f => f.Location != "文件名"))
                    {
                        if (evidence.Count >= 20_000) throw new InvalidDataException("命中数量超过检测预算。");
                        evidence.Add(finding with { Location = entryName + " / " + finding.Location });
                    }
                    members.Add(new(0, entryName, length, false, hasPreview, result.HasArchive, result.Pages, result.IncompleteReason, result.Findings.Count,
                        result.Findings.Where(f => f.Location != "文件名" && f.Note is null).Select(f => f.Marker).Distinct().ToArray(),
                        result.Findings.Where(f => f.Note is not null).ToArray(), result.Advisory));
                    if (result.IncompleteReason is not null) incomplete = $"{entryName}：{result.IncompleteReason}";
                    await File.WriteAllTextAsync(CatalogPath(directory), JsonSerializer.Serialize(members), ct);
                    return new(entryName, evidence, incomplete, 0, true,
                        result.Advisory is null ? null : $"{entryName}：{result.Advisory}");
                }
            }
            int archiveFiles;
            using (var counter = File.OpenRead(archiveSource))
            using (var counted = ArchiveFactory.OpenArchive(counter))
                archiveFiles = counted.Entries.Count(entry => !entry.IsDirectory);
            var portions = new PortionProgress(Math.Max(archiveFiles, 1), report);
            int fileIndex = 0;
            using var stream = File.OpenRead(archiveSource);
            using var archive = ArchiveFactory.OpenArchive(stream);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (++budget.Entries > budget.MaxEntries)
                { incomplete ??= "压缩包累计成员数量超过检测上限。"; break; }
                var entryName = entry.Key ?? $"未命名文件 {members.Count + 1}";
                int id = members.Count;
                ContentInspection.AddMatches(entryName, entryName + " / 压缩包成员名", evidence);
                if (entry.IsDirectory)
                {
                    members.Add(new(id, entryName, 0, true, false, false, 0, null));
                    continue;
                }
                string child = MemberPath(directory, id);
                var raw = Path.Combine(child, "member-input");
                var nested = Supports(Path.GetExtension(entryName).ToLowerInvariant());
                if (nested) await FinishBatch();
                int slot = Math.Min(fileIndex, Math.Max(archiveFiles - 1, 0));
                if (fileIndex < archiveFiles) fileIndex++;
                var memberReport = portions.For(slot, $"第 {slot + 1}/{Math.Max(archiveFiles, 1)} 个 · {Path.GetFileName(entryName)}");
                members.Add(new(id, entryName, entry.Size, false, false, false, 0, null));
                try
                {
                    if (entry.IsEncrypted || entry.LinkTarget is not null || !entry.IsComplete)
                        throw new InvalidDataException("成员已加密、为链接或缺少分卷，无法读取。");
                    if (entry.Size < 0 || entry.Size > budget.MaxExpanded - budget.Expanded)
                        throw new InvalidDataException("压缩包累计解压量超过检测上限。");
                    Directory.CreateDirectory(child);
                    // Never use archive entry names as local filesystem paths.
                    using (var input = entry.OpenEntryStream())
                    await using (var output = File.Create(raw))
                    {
                        var buffer = new byte[64 * 1024];
                        int read;
                        while ((read = await input.ReadAsync(buffer, ct)) != 0)
                        {
                            budget.Expanded += read;
                            if (budget.Expanded > budget.MaxExpanded)
                                throw new InvalidDataException("压缩包累计解压量超过检测上限。");
                            await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        }
                        if (output.Length != entry.Size)
                            throw new InvalidDataException("压缩包成员长度不符。");
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
                {
                    if (File.Exists(raw)) File.Delete(raw);
                    var reason = error is InvalidDataException ? error.Message : "压缩包成员无法读取。";
                    members[id] = members[id] with { IncompleteReason = reason };
                    incomplete ??= $"{entryName}：{reason}";
                    await memberReport(100, "");
                    continue;
                }
                // 顺序读压缩流，最多两个普通成员同时转换。嵌套压缩包独占展开预算。
                pending.Add(InspectMember(id, entryName, child, raw, memberReport));
                if (nested || pending.Count == 2) await FinishBatch();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            incomplete ??= error is InvalidDataException ? error.Message : "压缩包目录无法完整读取。";
        }
        finally
        {
            if (File.Exists(unwrapped)) File.Delete(unwrapped);
            await FinishBatch();
        }
        if (members.Count == 0 && incomplete is not null) return new("", evidence, incomplete);
        await File.WriteAllTextAsync(CatalogPath(directory), JsonSerializer.Serialize(members), ct);
        string summary = string.Join("\n", members.Select(m => m.Name + (m.IsDirectory ? "（目录）" : $"（{m.Length:N0} 字节）") +
            (m.IncompleteReason is null ? "" : "：" + m.IncompleteReason)));
        return new(summary, evidence, incomplete, 0, true, ContentInspection.SummarizeAdvisories(advisories));
    }

    // Read the optional RFC 1952 original filename, not a filesystem path.
    private static string? ReadGzipName(Stream source)
    {
        Span<byte> header = stackalloc byte[10];
        source.ReadExactly(header);
        int flags = header[3];
        if ((flags & 4) != 0)
        {
            int lo = source.ReadByte(), hi = source.ReadByte();
            if (lo < 0 || hi < 0) throw new InvalidDataException("GZIP 文件头不完整。");
            source.Seek(lo | hi << 8, SeekOrigin.Current);
        }
        if ((flags & 8) == 0) return null;
        using var bytes = new MemoryStream();
        int value;
        while ((value = source.ReadByte()) > 0)
        {
            if (bytes.Length >= 4096) throw new InvalidDataException("GZIP 成员名称过长。");
            bytes.WriteByte((byte)value);
        }
        if (value < 0) throw new InvalidDataException("GZIP 文件头不完整。");
        var data = bytes.ToArray();
        try { return new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }

    // Resolve only generated numeric member IDs against the stored catalog.
    internal static (string Directory, ArchiveMember Member)? Resolve(string directory, string member)
    {
        var parts = member.Split('.');
        if (parts.Length > 8) return null;
        ArchiveMember? selected = null;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out int id) || id < 0 || id >= 2000 ||
                !File.Exists(CatalogPath(directory))) return null;
            var entries = JsonSerializer.Deserialize<ArchiveMember[]>(File.ReadAllText(CatalogPath(directory))) ?? [];
            selected = entries.FirstOrDefault(e => e.Id == id && !e.IsDirectory && e.HasPreview);
            if (selected is null) return null;
            directory = MemberPath(directory, id);
        }
        return selected is null ? null : (directory, selected);
    }
}
