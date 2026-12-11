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
}
