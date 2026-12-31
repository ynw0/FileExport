using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Tokens;

namespace FileExport.Server;

internal sealed record Finding(string Marker, string Location, int Offset, string? Note = null);
internal sealed record Inspection(string Preview, IReadOnlyList<Finding> Findings, string? IncompleteReason, int Pages = 0, bool HasArchive = false, string? Advisory = null);

internal static class ContentInspection
{
    internal const int RuleVersion = 1;

    private static readonly HashSet<string> TextFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".md", ".log", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".sql", ".json", ".xml",
        ".c", ".h", ".cpp", ".hpp", ".cs", ".java", ".py", ".js", ".ts", ".jsx", ".tsx", ".css",
        ".go", ".rs", ".rb", ".php", ".sh", ".bat", ".cmd", ".ps1", ".vb", ".toml", ".properties", ".srt",
        ".kt", ".kts", ".swift", ".m", ".mm", ".lua", ".dart", ".scala", ".groovy", ".gradle",
        ".pl", ".pm", ".tcl", ".asm", ".s", ".f", ".f90", ".f95", ".v", ".sv", ".vhd", ".vhdl",
        ".cmake", ".mk", ".psm1", ".psd1", ".hlsl", ".glsl", ".cu", ".cuh", ".r", ".tex", ".rst"
    };
    private const int MaxText = 2_000_000;
    private const int MaxFindings = 20_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<Inspection> ScanAsync(string source, string name, string previewDirectory,
        DocumentTools tools, CancellationToken ct, ArchiveBudget? budget = null, int depth = 0, ScanReport? report = null)
    {
        ct.ThrowIfCancellationRequested();
        var evidence = new FindingCollector(tools.Options.Keywords);
        var preview = new StringBuilder();
        try
        {
            AddMatches(name, "文件名", evidence);
            string extension = Path.GetExtension(name).ToLowerInvariant();
            int pages = 0;
            string? incomplete = null;
            void MarkIncomplete(string reason) => incomplete ??= reason;
            var advisories = new List<string>();
            void AddAdvisory(string reason) => advisories.Add(reason);
            switch (extension)
            {
                case ".html":
                case ".htm":
                    InspectHtml(source, preview, evidence, MarkIncomplete);
                    if (tools.CanRender(extension))
                    {
                        try { pages=await tools.RenderAsync(source,extension,previewDirectory,
                            (content,location)=>Append(content,location,preview,evidence),MarkIncomplete,ct,report,AddAdvisory); }
                        catch(Exception error) when(error is not OutOfMemoryException && !ct.IsCancellationRequested)
                        { MarkIncomplete("网页排版渲染未完成，仍可查看提取的文字。"); }
                    }
                    break;
                case var textFormat when TextFormats.Contains(textFormat):
                    string body;
                    using (var input = File.OpenRead(source)) body = InspectText(input, extension, "正文", preview, evidence);
                    if (SourcePreview.IsCode(extension))
                        pages = await SourcePreview.Render(body, name, previewDirectory, tools.Options.MaxPages, ct, report);
                    if(extension is ".csv" or ".tsv")
                    {
                        try { WorkbookPreview.WriteDelimited(source,extension,previewDirectory); }
                        catch(Exception error) when(error is not OutOfMemoryException && !ct.IsCancellationRequested) { }
                    }
                    break;
                case var archiveFormat when ArchivePreview.Supports(archiveFormat):
                    return await ArchivePreview.ScanAsync(source, name, previewDirectory, tools, evidence,
                        budget ?? new ArchiveBudget(tools.Options), depth, ct, report);
                case ".ofd":
                    EngineeringPreview.InspectOfd(source, (content,location) => Append(content,location,preview,evidence),
                        (content,location) => AddMatches(content,location,evidence), ct);
                    MarkIncomplete("已提取 OFD 文档包中的 XML 文字，尚不能完整核验页面排版、图片、签章及其他嵌入资源。");
                    break;
                case ".step":
                case ".stp":
                case ".iges":
                case ".igs":
                    EngineeringPreview.InspectCadText(source,extension,(content,location) => Append(content,location,preview,evidence),ct);
                    MarkIncomplete("已提取工程模型文本，尚不能完整核验几何结构及模型所包含的技术信息。");
                    break;
                case ".stl":
                    pages = EngineeringPreview.RenderStl(source,previewDirectory,tools.Options.MaxPages,
                        (content,location) => Append(content,location,preview,evidence),ct);
                    MarkIncomplete("已提供 STL 模型的正交投影和坐标范围，尚不能完整核验模型所包含的技术信息。");
                    break;
                case ".pdf":
                    using (var document = PdfDocument.Open(source))
                    {
                        if (document.NumberOfPages < 1) throw new InvalidDataException("PDF 没有页面。");
                        if (document.NumberOfPages > tools.Options.MaxPages)
                            MarkIncomplete($"PDF 超过 {tools.Options.MaxPages} 页，仅检测并预览前 {tools.Options.MaxPages} 页。");
                        var keys = document.Structure.Catalog.CatalogDictionary.Data;
                        if (document.IsEncrypted || new[] { "Names", "OpenAction", "AA", "AF", "OCProperties" }
                            .Any(keys.ContainsKey))
                            throw new InvalidDataException("PDF 含加密、活动内容、附件或可选图层。");
                        var info = document.Information;
                        var metadata = string.Join("\n", info.Title, info.Author, info.Subject, info.Keywords, info.Creator, info.Producer);
                        if (!string.IsNullOrWhiteSpace(metadata)) Append(metadata, "PDF 文档属性", preview, evidence);
                        InspectPdfForm(document, (text, location) => Append(text, location, preview, evidence));
                        foreach (var page in document.GetPages().Take(tools.Options.MaxPages))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (page.Width is <= 0 or > 1500 || page.Height is <= 0 or > 1500 ||
                                page.Dictionary.Data.ContainsKey("AF") || page.Dictionary.Data.ContainsKey("AA"))
                                throw new InvalidDataException("PDF 含未覆盖的页面内容或尺寸超限。");
                            var content = ContentOrderTextExtractor.GetText(page);
                            if (!string.IsNullOrWhiteSpace(content))
                                Append(content, $"第 {page.Number} 页（原文）", preview, evidence);
                            int index = 0;
                            if (!page.Dictionary.Data.TryGetValue("Annots", out var annots)) continue;
                            if (ResolvePdf(document, annots) is not ArrayToken annotations)
                                throw new InvalidDataException("PDF 批注列表无法读取。");
                            foreach (var annotation in annotations.Data)
                            {
                                if (ResolvePdf(document, annotation) is not DictionaryToken dictionary)
                                    throw new InvalidDataException("PDF 批注无法读取。");
                                var subtype = dictionary.Data.TryGetValue("Subtype", out var type)
                                    ? ResolvePdf(document, type) as NameToken : null;
                                if (subtype?.Data is not ("Text" or "FreeText" or "Highlight" or "Underline" or "Squiggly" or
                                    "StrikeOut" or "Stamp" or "Ink" or "Line" or "Square" or "Circle" or "Polygon" or
                                    "PolyLine" or "Popup" or "Caret" or "Widget" or "Link"))
                                    throw new InvalidDataException("PDF 含当前不支持的批注类型或嵌入对象。");
                                CheckPdfActions(dictionary);
                                AppendPdfValues(document, dictionary, ["T","Subj","Contents","RC","NM","V","DV","TU"],
                                    $"第 {page.Number} 页批注 {++index}", (text, location) => Append(text, location, preview, evidence));
                            }
                        }
                    }
                    goto default;
                default:
                    if (!tools.CanRender(extension))
                        return new(preview.ToString(), evidence, "当前部署缺少该格式的完整扫描和预览能力。");
                    pages = await tools.RenderAsync(source, extension, previewDirectory,
                        (content, location) => Append(content, location, preview, evidence), MarkIncomplete, ct, report, AddAdvisory);
                    break;
            }

            return new(preview.ToString(), evidence, incomplete, pages, Advisory: SummarizeAdvisories(advisories));
        }
        catch (InvalidDataException error) { return new(preview.ToString(), evidence, error.Message); }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return new(preview.ToString(), evidence, "文件无法完整读取，可能已加密、损坏或编码不受支持。");
        }
        finally
        {
            if (report is not null) await report(100, "");
        }
    }

    internal static string? SummarizeAdvisories(IReadOnlyList<string> messages)
    {
        if (messages.Count == 0) return null;
        const int limit = 12;
        return string.Join("\n", messages.OrderBy(message => message, StringComparer.Ordinal).Take(limit)) +
            (messages.Count > limit ? $"\n另有 {messages.Count - limit} 项 OCR 质量提示，请核对原文件。" : "");
    }

    private static void InspectPdfForm(PdfDocument document, Action<string,string> evidence)
    {
        if (!document.Structure.Catalog.CatalogDictionary.Data.TryGetValue("AcroForm", out var token)) return;
        if (ResolvePdf(document, token) is not DictionaryToken form || form.Data.ContainsKey("XFA"))
            throw new InvalidDataException("暂不支持动态 XFA 表单。");
        CheckPdfActions(form);
        if (!form.Data.TryGetValue("Fields", out var fields) || ResolvePdf(document, fields) is not ArrayToken array)
            throw new InvalidDataException("PDF 表单字段无法读取。");
        void Visit(IToken field, int depth)
        {
            if (depth > 32 || ResolvePdf(document, field) is not DictionaryToken dictionary)
                throw new InvalidDataException("PDF 表单字段结构无法读取。");
            CheckPdfActions(dictionary);
            AppendPdfValues(document, dictionary, ["T","TU","TM","V","DV","Opt","RV"], "PDF 表单字段", evidence);
            if (!dictionary.Data.TryGetValue("Kids", out var children)) return;
            if (ResolvePdf(document, children) is not ArrayToken kids)
                throw new InvalidDataException("PDF 子表单字段无法读取。");
            foreach (var child in kids.Data) Visit(child, depth + 1);
        }
        foreach (var field in array.Data) Visit(field, 0);
    }

    private static void CheckPdfActions(DictionaryToken dictionary)
    {
        if (new[] { "A", "AA", "JS", "AF", "FS", "RichMediaContent" }.Any(dictionary.Data.ContainsKey))
            throw new InvalidDataException("PDF 含交互动作、附件或活动内容。");
    }

    private static IToken ResolvePdf(PdfDocument document, IToken token)
    {
        for (int i = 0; token is IndirectReferenceToken reference; i++)
        {
            if (i >= 32) throw new InvalidDataException("PDF 对象引用无法读取。");
            token = document.Structure.GetObject(reference.Data).Data;
        }
        return token;
    }

    // PDF text strings may be literal or hexadecimal. Decode the Unicode BOM
    // directly from the stored bytes instead of relying on a token's display string.
    private static string DecodePdfText(ReadOnlySpan<byte> bytes, string fallback)
    {
        if (bytes.StartsWith(new byte[] { 0xFE, 0xFF }))
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE }))
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            return StrictUtf8.GetString(bytes[3..]);
        return fallback;
    }

    private static void AppendPdfValues(PdfDocument document, DictionaryToken dictionary, string[] keys,
        string location, Action<string,string> evidence)
    {
        void Visit(IToken token, string label, int depth)
        {
            if (depth > 32) throw new InvalidDataException("PDF 字段内容无法读取。");
            switch (ResolvePdf(document, token))
            {
                case StringToken text: evidence(DecodePdfText(text.GetBytes(), text.Data), label); break;
                case HexToken hex: evidence(DecodePdfText(hex.Bytes, hex.Data), label); break;
                case NameToken name: evidence(name.Data, label); break;
                case ArrayToken array:
                    foreach (var item in array.Data) Visit(item, label, depth + 1);
                    break;
                case NumericToken:
                case BooleanToken:
                case NullToken:
                    break;
                default: throw new InvalidDataException("PDF 含当前无法读取的复杂批注或表单字段。");
            }
        }
        foreach (var key in keys)
            if (dictionary.Data.TryGetValue(key, out var token)) Visit(token, $"{location}（{key switch {
                "T" => "名称或作者", "Subj" => "主题", "Contents" => "内容", "RC" or "RV" => "富文本",
                "V" => "当前值", "DV" => "默认值", "TU" => "说明", "TM" => "映射名称", "Opt" => "可选值",
                _ => "标识" }}）", 0);
    }

    private static void InspectHtml(string source, StringBuilder preview, FindingCollector evidence, Action<string> incomplete)
    {
        // Scan static text and source without executing scripts or loading network resources.
        // The preview limit must not truncate the actual keyword scan.
        const int maxHtml = 32 * 1024 * 1024;
        using var input = File.OpenRead(source);
        if (input.Length > maxHtml) throw new InvalidDataException("HTML 文件超过 32 MiB，无法完成文本检测。");
        string raw = ReadText(input, maxHtml);
        var document = new HtmlAgilityPack.HtmlDocument();
        document.LoadHtml(raw);
        if (document.DocumentNode.SelectSingleNode("//img|//svg|//canvas|//video|//audio|//iframe|//object|//embed") is not null)
            incomplete("网页包含图片或其他嵌入内容，静态预览不能独立核验全部原始资源。");
        // 注释与正文分开，避免把源代码里的批注标到页面正文上。
        int noteIndex = 0;
        foreach (var note in document.DocumentNode.SelectNodes("//comment()")?.ToArray() ?? [])
        {
            Append(System.Net.WebUtility.HtmlDecode(note.InnerHtml), $"HTML 批注 {++noteIndex}", preview, evidence);
            note.Remove();
        }
        raw = document.DocumentNode.OuterHtml;
        foreach (var node in document.DocumentNode.SelectNodes("//script|//style")?.ToArray() ?? [])
            node.Remove();
        string visible = System.Net.WebUtility.HtmlDecode(document.DocumentNode.InnerText);
        AddMatches(visible, "HTML 正文", evidence);
        AddMatches(raw, "HTML 源代码", evidence);
        // Entity-encoded attributes and source text are also searchable.
        string decoded = System.Net.WebUtility.HtmlDecode(raw);
        if (decoded != raw) AddMatches(decoded, "HTML 解码后的源代码", evidence);
        preview.AppendLine("HTML 正文");
        const int previewLimit = 200_000;
        preview.AppendLine(visible[..Math.Min(visible.Length, previewLimit)]);
        if (visible.Length > previewLimit) preview.AppendLine("预览已截取；关键词检测覆盖全部正文。");
    }

    internal static string ReadText(Stream input, int maxBytes)
    {
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + count > maxBytes) throw new InvalidDataException("文本超过检测预算。");
            output.Write(buffer, 0, count);
        }
        var bytes = output.ToArray().AsSpan();
        if (bytes.StartsWith(new byte[] { 0xEF,0xBB,0xBF })) return StrictUtf8.GetString(bytes[3..]);
        if (bytes.StartsWith(new byte[] { 0xFF,0xFE,0,0 })) return new UTF32Encoding(false,true,true).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0,0,0xFE,0xFF })) return new UTF32Encoding(true,true,true).GetString(bytes[4..]);
        if (bytes.StartsWith(new byte[] { 0xFF,0xFE })) return new UnicodeEncoding(false,true,true).GetString(bytes[2..]);
        if (bytes.StartsWith(new byte[] { 0xFE,0xFF })) return new UnicodeEncoding(true,true,true).GetString(bytes[2..]);
        // UTF-16 without a BOM is identifiable for ASCII-heavy source text.
        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            int even = 0, odd = 0, sample = Math.Min(bytes.Length, 4096);
            for (int i = 0; i < sample; i += 2) { if (bytes[i] == 0) even++; if (bytes[i+1] == 0) odd++; }
            if (odd > sample / 8 && even == 0) return new UnicodeEncoding(false,false,true).GetString(bytes);
            if (even > sample / 8 && odd == 0) return new UnicodeEncoding(true,false,true).GetString(bytes);
        }
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
    }

    private static string InspectText(Stream input, string extension, string location, StringBuilder preview, FindingCollector evidence)
    {
        var text = ReadText(input, MaxText * 4);
        if (text.Length > MaxText - preview.Length) throw new InvalidDataException("文件正文超过检测预算。");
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
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null
            });
            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.Element && xml.MoveToFirstAttribute())
                {
                    do { AddMatches(xml.Value, decodedLocation, evidence); } while (xml.MoveToNextAttribute());
                    xml.MoveToElement();
                }
                if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                    AddMatches(xml.Value, decodedLocation, evidence);
            }
        }
        return text;
    }

    private static void InspectJson(JsonElement element, string location, FindingCollector evidence)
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
                if (element.GetRawText().Contains('\\'))
                    AddMatches(element.GetString()!, location + "（JSON 解码）", evidence);
                break;
        }
    }

    private static void Append(string content, string location, StringBuilder preview, FindingCollector evidence)
    {
        if (content.Length + location.Length + preview.Length + 4 > MaxText)
            throw new InvalidDataException("文件正文超过检测预算。");
        preview.Append('[').Append(location).AppendLine("]").AppendLine(content);
        AddMatches(content, location, evidence);
    }

    internal static void AddMatches(string raw, string location, FindingCollector evidence)
    {
        var content = raw.Normalize(NormalizationForm.FormKC);
        for (int offset = 0; offset < content.Length;)
        {
            var marker = evidence.Keywords.FirstOrDefault(word => content.AsSpan(offset).StartsWith(word, StringComparison.Ordinal));
            if (marker is null)
            {
                offset++;
                continue;
            }
            if (evidence.Count >= MaxFindings) throw new InvalidDataException("命中数量超过检测预算。");
            if (!evidence.IsRepeatedSource(content, marker, location, offset))
            {
                string? note = null;
                if (location.Contains("批注", StringComparison.Ordinal) && !location.EndsWith("压缩包成员名", StringComparison.Ordinal))
                {
                    int first = Math.Max(0, offset - 100);
                    note = content[first..Math.Min(content.Length, offset + marker.Length + 100)];
                }
                evidence.Add(new(marker, location, offset, note));
            }
            offset += marker.Length;
        }
    }
}
