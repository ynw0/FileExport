using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace FileExport.Server;

internal sealed record Finding(string Marker, string Location, int Offset);
internal sealed record Inspection(string Preview, IReadOnlyList<Finding> Findings, string? IncompleteReason, int Pages = 0);

internal static class ContentInspection
{
    internal const int RuleVersion = 2;
    private static readonly string[] Markers = ["绝密★", "机密★", "秘密★", "工作秘密", "绝密", "机密", "秘密", "内部"];
    private static readonly HashSet<string> TextFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".md", ".log", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".sql", ".json", ".xml"
    };
    private const int MaxText = 2_000_000;
    private const int MaxFindings = 20_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static List<Finding> InspectFileName(string name)
    {
        var evidence = new List<Finding>();
        AddMatches(name, "文件名", evidence);
        return evidence;
    }

    internal static async Task<Inspection> ScanAsync(string source, string name, string previewDirectory,
        DocumentTools tools, CancellationToken ct)
    {
        // 文件名取自申请记录，始终先于原件内容处理。
        var evidence = InspectFileName(name);
        var preview = new StringBuilder();
        try
        {
            string extension = Path.GetExtension(name).ToLowerInvariant();
            int pages = 0;
            string? incomplete = null;
            switch (extension)
            {
                case ".html":
                case ".htm":
                    InspectHtml(source, preview, evidence);
                    break;
                case var textFormat when TextFormats.Contains(textFormat):
                    using (var input = File.OpenRead(source)) InspectText(input, extension, "正文", preview, evidence);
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
                            AddMatches(entry.FullName, "压缩包成员名", evidence);
                            if (!TextFormats.Contains(memberExtension))
                            {
                                incomplete = "ZIP 含尚未识别内容的成员。";
                                continue;
                            }
                            using var member = entry.Open();
                            InspectText(member, memberExtension, entry.FullName, preview, evidence);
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
                    if (DocumentTools.IsOffice(extension))
                        DocumentTools.InspectOffice(source, extension, (content, location) => Append(content, location, preview, evidence));
                    if (!tools.CanRender(extension))
                        return new(preview.ToString(), evidence, DocumentTools.Supports(extension)
                            ? "服务器缺少此格式所需的检测组件。" : "当前不支持检测此文件格式。");
                    (pages, incomplete) = await tools.RenderAsync(source, extension, previewDirectory,
                        (content, location) => Append(content, location, preview, evidence), ct);
                    break;
            }

            return new(preview.ToString(), evidence, incomplete, pages);
        }
        catch (InvalidDataException error) { return new(preview.ToString(), evidence, error.Message); }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return new(preview.ToString(), evidence, "文件无法完整读取，可能已加密、损坏或编码不受支持。");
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

    private static void InspectText(Stream input, string extension, string location, StringBuilder preview, List<Finding> evidence)
    {
        using var reader = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var buffer = new char[MaxText + 1 - preview.Length];
        int read = reader.ReadBlock(buffer);
        // 按全文预算读取，多出一个字符即可识别超限。UTF-8 BOM 只在文件开头剔除。
        var text = new string(buffer, 0, read).TrimStart('\uFEFF');
        if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new InvalidDataException("文本包含无法预览的控制字符。");
        Append(text, location, preview, evidence);
        if (extension == ".json")
        {
            using var json = JsonDocument.Parse(text);
            InspectJson(json.RootElement, location, evidence);
        }
        if (extension == ".xml")
        {
            var decodedLocation = location + "（XML 解码）";
            using var xml = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.Element && xml.MoveToFirstAttribute())
                {
                    do { AddMatches(xml.Value, decodedLocation, evidence); } while (xml.MoveToNextAttribute());
                    xml.MoveToElement();
                }
                if (xml.NodeType == XmlNodeType.Text) AddMatches(xml.Value, decodedLocation, evidence);
            }
        }
    }

    private static void InspectJson(JsonElement element, string location, List<Finding> evidence)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    AddMatches(property.Name, location + "（JSON 字段名）", evidence);
                    InspectJson(property.Value, location, evidence);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray()) InspectJson(child, location, evidence);
                break;
            case JsonValueKind.String:
                if (element.GetRawText().Contains('\\')) AddMatches(element.GetString()!, location + "（JSON 解码）", evidence);
                break;
        }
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
