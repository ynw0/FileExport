using System.Globalization;
using System.Text.Json;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace FileExport.Server;

internal sealed record ArchiveMember(int Id, string Name, bool Directory, int Pages, bool HasPreview, string? Reason);

internal static class ArchivePreview
{
    internal const string Manifest = "members.json";
    private const int MaxEntries = 200;
    private const long ExpandedLimit = 80L * 1024 * 1024;

    internal static bool Supports(string name) => Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".rar" or ".7z";
    internal static string MemberDirectory(string root, int id) => Path.Combine(root, id.ToString(CultureInfo.InvariantCulture));

    internal static async Task<Inspection> ScanAsync(string source, string extension, string root, DocumentTools tools,
        List<Finding> findings, CancellationToken ct)
    {
        using var input = File.OpenRead(source);
        using var archive = ArchiveFactory.OpenArchive(input);
        if (archive.Type != (extension switch { ".zip" => ArchiveType.Zip, ".rar" => ArchiveType.Rar, _ => ArchiveType.SevenZip }))
            throw new InvalidDataException("压缩包格式与扩展名不符。");
        var entries = archive.Entries.Take(MaxEntries + 1).ToArray();
        if (entries.Length is 0 or > MaxEntries) throw new InvalidDataException("压缩包为空或条目数超过 200。");

        var members = new List<ArchiveMember>(entries.Length);
        // 使用服务器编号保存产物。包内名称只用于显示、匹配和识别格式。
        var positions = new Dictionary<(string Name, bool Directory), Queue<int>>();
        long expanded = 0;
        foreach (var entry in entries)
        {
            var name = entry.Key ?? "";
            var identity = (name, entry.IsDirectory);
            if (!positions.TryGetValue(identity, out var indices)) positions[identity] = indices = new();
            indices.Enqueue(members.Count);
            string? reason = entry.IsEncrypted ? "成员已加密。" :
                entry.LinkTarget is not null ? "链接成员不可预览。" :
                Supports(name) ? "嵌套压缩包未展开。" : null;
            ContentInspection.AddMatches(name, "压缩包成员名", findings);
            members.Add(new(members.Count, name, entry.IsDirectory, 0, false, reason));
            if (!entry.IsDirectory) expanded += Math.Clamp(entry.Size, 0, ExpandedLimit + 1);
        }

        Directory.CreateDirectory(root);
        var temporary = Path.Combine(root, "member.original");
        string? incomplete = null;
        int pagesLeft = 128;
        try
        {
            if (expanded > ExpandedLimit) throw new InvalidDataException("压缩包展开量超过 80 MiB。");
            using var reader = archive.ExtractAllEntries();
            long bytesLeft = ExpandedLimit;
            var buffer = new byte[65536];
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                var entry = reader.Entry;
                int id = positions[(entry.Key ?? "", entry.IsDirectory)].Dequeue();
                var member = members[id];
                if (member.Directory || member.Reason is not null) continue;
                using (var stream = reader.OpenEntryStream())
                await using (var temp = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    int count;
                    while ((count = await stream.ReadAsync(buffer, ct)) > 0)
                    {
                        bytesLeft -= count;
                        if (bytesLeft < 0)
                        {
                            reader.Cancel();
                            throw new InvalidDataException("压缩包实际展开量超过 80 MiB。");
                        }
                        await temp.WriteAsync(buffer.AsMemory(0, count), ct);
                    }
                }
                var folder = MemberDirectory(root, id);
                var result = await ContentInspection.ScanAsync(temporary, Path.GetFileName(member.Name.Replace('\\','/')),
                    folder, tools, ct, pagesLeft);
                pagesLeft -= result.Pages;
                var available = result.Pages > 0 || result.Preview.Length > 0;
                if (available)
                {
                    Directory.CreateDirectory(folder);
                    await File.WriteAllTextAsync(Path.Combine(folder, "text.txt"), result.Preview, ct);
                }
                members[id] = member with { HasPreview = available, Pages = result.Pages, Reason = result.IncompleteReason };
                foreach (var finding in result.Findings)
                {
                    if (finding.Location == "文件名") continue;
                    if (findings.Count >= ContentInspection.MaxFindings)
                        throw new InvalidDataException("命中数量超过检测预算。");
                    findings.Add(finding with { Location = member.Name + " / " + finding.Location });
                }
            }
        }
        catch (InvalidDataException error) { incomplete = error.Message; }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            incomplete = "部分成员读取失败，压缩包可能损坏、加密或使用了不支持的压缩方式。";
        }
        finally { File.Delete(temporary); }
        for (int i = 0; i < members.Count; i++)
            if (!members[i].Directory && !members[i].HasPreview && members[i].Reason is null)
                members[i] = members[i] with { Reason = incomplete ?? "没有可用预览。" };
        if (members.Any(m => m.Reason is not null)) incomplete ??= "部分成员未完整检测，详情见压缩包目录。";
        await File.WriteAllTextAsync(Path.Combine(root, Manifest), JsonSerializer.Serialize(members), ct);
        return new($"压缩包共 {members.Count} 个条目。", findings, incomplete, HasMembers: true);
    }
}
