using System.IO.Compression;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace FileExport.Server;

internal sealed record Finding(string Marker, string Location, int Offset);
internal sealed record Inspection(string Preview, IReadOnlyList<Finding> Findings, string? IncompleteReason, int Pages = 0);

internal static class ContentInspection
{
    internal const int RuleVersion = 1;
    private static readonly string[] Markers = ["绝密★", "机密★", "秘密★", "工作秘密", "绝密", "机密", "秘密", "内部"];
    private const int MaxText = 2_000_000;
    private const int MaxFindings = 20_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<Inspection> ScanAsync(string source, string name, string previewDirectory,
        DocumentTools tools, CancellationToken ct)
    {
        var evidence = new List<Finding>();
        var preview = new StringBuilder();
        try
        {
            AddMatches(name, "文件名", evidence);
            string extension = Path.GetExtension(name).ToLowerInvariant();
            int pages = 0;
            switch (extension)
            {
                case ".html":
                case ".htm":
                    InspectHtml(source, preview, evidence);
                    break;
                case ".txt":
                case ".csv":
                    using (var input = File.OpenRead(source)) AppendText(input, "正文", preview, evidence);
                    break;
                case ".zip":
                    using (var input = File.OpenRead(source))
                    using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
                    {
                        if (archive.Entries.Count is 0 or > 200) throw new InvalidDataException("ZIP 条目数超限。");
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.Name.Length == 0) continue;
                            var memberExtension = Path.GetExtension(entry.Name).ToLowerInvariant();
                            if (memberExtension is not (".txt" or ".csv"))
                                throw new InvalidDataException("ZIP 包含当前无法完整检测的成员。");
                            AddMatches(entry.FullName, "压缩包成员名", evidence);
                            using var member = entry.Open();
                            AppendText(member, entry.FullName, preview, evidence);
                        }
                    }
                    break;
                case ".pdf":
                    using (var document = PdfDocument.Open(source))
                    {
                        if (document.NumberOfPages is < 1 or > 128) throw new InvalidDataException("PDF 页数超限。");
                        var keys = document.Structure.Catalog.CatalogDictionary.Data;
                        if (document.IsEncrypted || new[] { "Names", "OpenAction", "AA", "AF", "AcroForm", "OCProperties" }
                            .Any(keys.ContainsKey))
                            throw new InvalidDataException("PDF 含加密、活动内容、附件或可选图层。");
                        var info = document.Information;
                        var metadata = string.Join("\n", info.Title, info.Author, info.Subject, info.Keywords, info.Creator, info.Producer);
                        if (!string.IsNullOrWhiteSpace(metadata)) Append(metadata, "PDF 文档属性", preview, evidence);
                        foreach (var page in document.GetPages())
                        {
                            if (page.Width is <= 0 or > 1500 || page.Height is <= 0 or > 1500 ||
                                page.Dictionary.Data.ContainsKey("AF") || page.Dictionary.Data.ContainsKey("AA") ||
                                page.GetAnnotations().Any())
                                throw new InvalidDataException("PDF 含未覆盖的页面内容或尺寸超限。");
                            var content = ContentOrderTextExtractor.GetText(page);
                            if (!string.IsNullOrWhiteSpace(content))
                                Append(content, $"第 {page.Number} 页（原文）", preview, evidence);
                        }
                    }
                    goto default;
                default:
                    if (!tools.CanRender(extension))
                        return new("", evidence, "当前部署缺少该格式的完整扫描和预览能力。");
                    pages = await tools.RenderAsync(source, extension, previewDirectory,
                        (content, location) => Append(content, location, preview, evidence), ct);
                    break;
            }

            return new(preview.ToString(), evidence, null, pages);
        }
        catch (InvalidDataException error) { return new("", evidence, error.Message); }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return new("", evidence, "文件无法完整读取，可能已加密、损坏或编码不受支持。");
        }
    }

    private static void InspectHtml(string source, StringBuilder preview, List<Finding> evidence)
    {
        // Scan static text and source without executing scripts or loading network resources.
        // The preview limit must not truncate the actual keyword scan.
        const int maxHtml = 32 * 1024 * 1024;
        using var input = File.OpenRead(source);
        if (input.Length > maxHtml) throw new InvalidDataException("HTML 文件超过 32 MiB，无法完成文本检测。");
        using var reader = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: true);
        string raw = reader.ReadToEnd();
        AddMatches(raw, "HTML 源代码", evidence);
        var document = new HtmlAgilityPack.HtmlDocument();
        document.LoadHtml(raw);
        foreach (var node in document.DocumentNode.SelectNodes("//script|//style")?.ToArray() ?? [])
            node.Remove();
        string visible = System.Net.WebUtility.HtmlDecode(document.DocumentNode.InnerText);
        AddMatches(visible, "HTML 正文", evidence);
        // Entity-encoded attributes and source text are also searchable.
        string decoded = System.Net.WebUtility.HtmlDecode(raw);
        if (decoded != raw) AddMatches(decoded, "HTML 解码后的源代码", evidence);
        preview.AppendLine("HTML 文本预览（不运行脚本，不加载外部资源，不识别嵌入图片中的文字）");
        const int previewLimit = 200_000;
        preview.AppendLine(visible[..Math.Min(visible.Length, previewLimit)]);
        if (visible.Length > previewLimit) preview.AppendLine("预览已截取；关键词检测覆盖全部正文。");
    }

    private static void AppendText(Stream input, string location, StringBuilder preview, List<Finding> evidence)
    {
        using var reader = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var buffer = new char[MaxText + 1 - preview.Length];
        int read = reader.ReadBlock(buffer);
        // 按全文预算读取，多出一个字符即可识别超限。UTF-8 BOM 只在文件开头剔除。
        var text = new string(buffer, 0, read).TrimStart('\uFEFF');
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new InvalidDataException("文本包含无法预览的控制字符。");
        Append(text, location, preview, evidence);
    }

    private static void Append(string content, string location, StringBuilder preview, List<Finding> evidence)
    {
        if (content.Length + location.Length + preview.Length + 4 > MaxText)
            throw new InvalidDataException("文件正文超过检测预算。");
        preview.Append('[').Append(location).AppendLine("]").AppendLine(content);
        AddMatches(content, location, evidence);
    }

    private static void AddMatches(string raw, string location, List<Finding> evidence)
    {
        var content = raw.Normalize(NormalizationForm.FormKC);
        for (int offset = 0; offset < content.Length;)
        {
            var marker = Markers.FirstOrDefault(word => content.AsSpan(offset).StartsWith(word, StringComparison.Ordinal));
            if (marker is null)
            {
                offset++;
                continue;
            }
            if (evidence.Count >= MaxFindings) throw new InvalidDataException("命中数量超过检测预算。");
            evidence.Add(new(marker, location, offset));
            offset += marker.Length;
        }
    }
}
