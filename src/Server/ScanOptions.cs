using System.Text;
using Npgsql;

namespace FileExport.Server;

internal sealed record ScanOptions(int TimeoutSeconds, int MaxPages, int MaxArchiveMembers, int MaxArchiveMiB,
    string[] Keywords, int RuleVersion, int FileTimeoutSeconds = 900, int MaxArchiveDepth = 4, int OcrMinConfidence = 55)
{
    internal static ScanOptions Default { get; } = new(45,128,200,512,
        ["绝密★","机密★","秘密★","工作秘密","绝密","机密","秘密","内部"],1);

    internal static string[] NormalizeKeywords(IEnumerable<string> words) =>
        words.Select(w=>w.Trim().Normalize(NormalizationForm.FormKC)).Where(w=>w.Length>0)
            .Distinct(StringComparer.Ordinal).OrderByDescending(w=>w.Length).ThenBy(w=>w,StringComparer.Ordinal).ToArray();

    internal static async Task<ScanOptions> ReadAsync(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var query=connection.Command(tx,"""
            SELECT scan_timeout_seconds,preview_max_pages,archive_max_members,archive_max_mib,scan_keywords,rule_version,
                   scan_file_timeout_seconds,archive_max_depth,ocr_min_confidence
            FROM system_settings WHERE id=1
            """);
        await using var reader=await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidDataException("缺少系统检测设置。");
        return new(reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2),reader.GetInt32(3),
            NormalizeKeywords(reader.GetFieldValue<string[]>(4)),reader.GetInt32(5),
            reader.GetInt32(6),reader.GetInt32(7),reader.GetInt32(8));
    }
}

internal sealed class FindingCollector(string[] keywords) : List<Finding>
{
    internal string[] Keywords { get; } = ScanOptions.NormalizeKeywords(keywords);
    private readonly Dictionary<(string Scope, string Marker, string Context), Dictionary<string, int>> occurrences = [];

    internal bool IsRepeatedSource(string text, string marker, string location, int offset)
    {
        // 只合并不同提取通道中上下文相同的命中，同一通道重复出现仍逐次保留。
        if (location == "文件名" || location.EndsWith("压缩包成员名", StringComparison.Ordinal) || location.Contains("批注") || location.Contains("表单"))
            return false;
        var channel = location switch
        {
            "HTML 源代码" or "HTML 解码后的源代码" or "HTML 正文" => location,
            _ when location.EndsWith(" OCR", StringComparison.Ordinal) => "OCR",
            _ when location.StartsWith("Office 内嵌图片", StringComparison.Ordinal) => "内嵌图片",
            _ when location.Contains("解码") => "解码",
            _ => "原文"
        };
        var pageEnd = location.IndexOf(" 页", StringComparison.Ordinal);
        var page = pageEnd > 0 && location.StartsWith("第 ", StringComparison.Ordinal) ? location[..pageEnd] : "";
        var scope = location.EndsWith("（原文）", StringComparison.Ordinal) ? page : "";
        var context = text[Math.Max(0,offset-6)..Math.Min(text.Length,offset+marker.Length+6)];
        if (channel.StartsWith("HTML") || channel == "解码" || location == "正文") context = marker;
        context = string.Concat(context.Where(c => !char.IsWhiteSpace(c)));
        if (channel == "OCR")
        {
            if (occurrences.ContainsKey((page, marker, context))) scope = page;
            else if (occurrences.ContainsKey(("", marker, marker)) && occurrences[("", marker, marker)].ContainsKey("HTML 正文"))
                context = marker;
        }
        var key = (scope, marker, context);
        if (!occurrences.TryGetValue(key, out var counts)) occurrences[key] = counts = [];
        var occurrence = counts.GetValueOrDefault(channel) + 1;
        counts[channel] = occurrence;
        return counts.Any(pair => pair.Key != channel && pair.Value >= occurrence);
    }
}
