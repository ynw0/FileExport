using System.Text.Json;
using SharpCompress.Archives;

namespace FileExport.Server;

internal sealed record ArchiveMember(int Id, string Name, long Length, bool IsDirectory, bool HasPreview,
    bool IsArchive, int Pages, string? IncompleteReason);

internal sealed class ArchiveBudget
{
    internal int Entries;
    internal long Expanded;
    internal const int MaxEntries = 200;
    internal const long MaxExpanded = 512L * 1024 * 1024;
}

internal static class ArchivePreview
{
    internal static string CatalogPath(string directory) => Path.Combine(directory, "archive.json");
    internal static string MemberPath(string directory, int id) => Path.Combine(directory, "members", id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static async Task<Inspection> ScanAsync(string source, string name, string directory,
        DocumentTools tools, List<Finding> evidence, ArchiveBudget budget, int depth, CancellationToken ct)
    {
        if (depth >= 4) return new("", evidence, "嵌套压缩包超过当前检测层数。");
        Directory.CreateDirectory(directory);
        var members = new List<ArchiveMember>();
        string? incomplete = null;
        var raw = Path.Combine(directory, "archive-input");
        try
        {
            using var stream = File.OpenRead(source);
            using var archive = ArchiveFactory.OpenArchive(stream);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (++budget.Entries > ArchiveBudget.MaxEntries)
                { incomplete ??= "压缩包累计成员数量超过检测上限。"; break; }
                var entryName = entry.Key ?? $"未命名文件 {members.Count + 1}";
                int id = members.Count;
                ContentInspection.AddMatches(entryName, "压缩包成员名", evidence);
                if (entry.IsDirectory)
                {
                    members.Add(new(id, entryName, 0, true, false, false, 0, null));
                    continue;
                }
                string child = MemberPath(directory, id);
                Inspection result;
                try
                {
                    if (entry.IsEncrypted || entry.LinkTarget is not null || !entry.IsComplete)
                        throw new InvalidDataException("成员已加密、为链接或缺少分卷，无法读取。");
                    if (entry.Size < 0 || entry.Size > ArchiveBudget.MaxExpanded - budget.Expanded)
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
                            if (budget.Expanded > ArchiveBudget.MaxExpanded)
                                throw new InvalidDataException("压缩包累计解压量超过检测上限。");
                            await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        }
                        if (output.Length != entry.Size)
                            throw new InvalidDataException("压缩包成员长度不符。");
                    }
                    result = await ContentInspection.ScanAsync(raw, entryName, child, tools, ct, budget, depth + 1);
                    if (result.IncompleteReason is null || result.Pages > 0 || result.HasArchive)
                        await File.WriteAllTextAsync(Path.Combine(child, "text.txt"), result.Preview, ct);
                }
                catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
                {
                    result = new("", [], error is InvalidDataException ? error.Message : "压缩包成员无法读取。");
                }
                finally { if (File.Exists(raw)) File.Delete(raw); }
                foreach (var finding in result.Findings)
                {
                    if (evidence.Count >= 20_000) throw new InvalidDataException("命中数量超过检测预算。");
                    evidence.Add(finding with { Location = entryName + " / " + finding.Location });
                }
                if (result.IncompleteReason is not null) incomplete ??= $"{entryName}：{result.IncompleteReason}";
                members.Add(new(id, entryName, entry.Size, false,
                    result.IncompleteReason is null || result.Pages > 0 || result.HasArchive,
                    result.HasArchive, result.Pages, result.IncompleteReason));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            incomplete ??= error is InvalidDataException ? error.Message : "压缩包目录无法完整读取。";
        }
        if (members.Count == 0 && incomplete is not null) return new("", evidence, incomplete);
        await File.WriteAllTextAsync(CatalogPath(directory), JsonSerializer.Serialize(members), ct);
        string summary = string.Join("\n", members.Select(m => m.Name + (m.IsDirectory ? "（目录）" : $"（{m.Length:N0} 字节）") +
            (m.IncompleteReason is null ? "" : "：" + m.IncompleteReason)));
        return new(summary, evidence, incomplete, 0, true);
    }

    // Resolve only generated numeric member IDs against the stored catalog.
    internal static (string Directory, ArchiveMember Member)? Resolve(string directory, string member)
    {
        var parts = member.Split('.');
        if (parts.Length > 4) return null;
        ArchiveMember? selected = null;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out int id) || id < 0 || id >= ArchiveBudget.MaxEntries ||
                !File.Exists(CatalogPath(directory))) return null;
            var entries = JsonSerializer.Deserialize<ArchiveMember[]>(File.ReadAllText(CatalogPath(directory))) ?? [];
            selected = entries.FirstOrDefault(e => e.Id == id && !e.IsDirectory && e.HasPreview);
            if (selected is null) return null;
            directory = MemberPath(directory, id);
        }
        return selected is null ? null : (directory, selected);
    }
}
