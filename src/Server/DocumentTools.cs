using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FileExport.Server;

internal sealed class DocumentTools(IConfiguration configuration)
{
    private static readonly Dictionary<string, string> OpenDocumentTypes = new(StringComparer.Ordinal)
    {
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation"
    };

    internal static bool IsOffice(string extension) =>
        extension is ".docx" or ".xlsx" or ".pptx" || OpenDocumentTypes.ContainsKey(extension);

    internal static bool IsImage(string extension) => extension is ".png" or ".jpeg" or ".jpg" or ".bmp";

    internal static bool Supports(string extension) => extension == ".pdf" || IsImage(extension) || IsOffice(extension);

    internal bool CanRender(string extension) => extension switch
    {
        ".pdf" => HasTool("PdfRaster"),
        _ when IsImage(extension) => true,
        _ when IsOffice(extension) => HasTool("OfficeConvert") && HasTool("PdfRaster"),
        _ => false
    };

    internal async Task<(int Pages, string? IncompleteReason)> RenderAsync(string original, string extension, string previewDirectory,
        Action<string,string> evidence, CancellationToken ct, int pageLimit)
    {
        string work = Path.Combine(previewDirectory, "work");
        Directory.CreateDirectory(work);
        try
        {
            string source = Path.Combine(work, "source" + extension);
            File.Copy(original, source);
            if (IsOffice(extension))
            {
                var profile = new Uri(Path.Combine(work, "profile") + Path.DirectorySeparatorChar).AbsoluteUri;
                await RunAsync("OfficeConvert", [
                    "-env:UserInstallation=" + profile, "--headless", "--norestore",
                    "--convert-to", "pdf", "--outdir", work, source
                ], ct);
                source = Path.Combine(work, "source.pdf");
            }

            string[] images;
            if (Path.GetExtension(source) == ".pdf")
            {
                await RunAsync("PdfRaster", ["-r", "160", "-scale-to", "2200", "-l", (pageLimit + 1).ToString(CultureInfo.InvariantCulture), "-png",
                    source, Path.Combine(work, "page")], ct);
                images = Directory.GetFiles(work, "page-*.png").OrderBy(PageNumber).ToArray();
            }
            else
            {
                ValidateImage(source, extension);
                images = [source];
            }
            if (images.Length == 0 || images.Length > pageLimit) throw new InvalidDataException("预览页数为空或超过上限。");
            // 先发布可查看的页面，再识别文字。识别未完成时仍可打开已生成的页面。
            var previewPaths = new string[images.Length];
            for (int page = 0; page < images.Length; page++)
            {
                previewPaths[page] = Path.Combine(previewDirectory, $"{page + 1}.image");
                File.Move(images[page], previewPaths[page]);
            }
            if (!HasTool("Ocr")) return (images.Length, "服务器未配置图像文字识别组件。");

            string? incomplete = null;
            for (int page = 0; page < previewPaths.Length; page++)
            {
                try
                {
                    var output = Path.Combine(work, $"ocr-{page}");
                    await RunAsync("Ocr", [previewPaths[page], output, "-l", "chi_sim+eng", "tsv"], ct);
                    string recognized = ReadOcr(output + ".tsv");
                    if (string.IsNullOrWhiteSpace(recognized) && IsImage(extension))
                        throw new InvalidDataException("图像中未取得可供核验的文字。");
                    if (recognized.Length > 0) evidence(recognized, $"第 {page + 1} 页 OCR");
                }
                catch (InvalidDataException error)
                {
                    incomplete ??= $"第 {page + 1} 页：{error.Message}";
                }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
                {
                    incomplete ??= $"第 {page + 1} 页文字识别失败。";
                }
            }
            return (images.Length, incomplete);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private string? ToolPath(string key)
    {
        if (configuration["ScanTools:" + key] is { Length: > 0 } configured)
            return configured;
        // A Windows server published with the bundled tools needs no machine-wide installation.
        if (!OperatingSystem.IsWindows()) return null;
        var relative = key switch
        {
            "OfficeConvert" => "LibreOffice/program/soffice.exe",
            "PdfRaster" => "Poppler/Library/bin/pdftoppm.exe",
            "Ocr" => "Tesseract/tesseract.exe",
            _ => null
        };
        return relative is null ? null : Path.Combine(AppContext.BaseDirectory, "Tools", relative);
    }

    private bool HasTool(string key) => ToolPath(key) is { } path &&
        Path.IsPathFullyQualified(path) && File.Exists(path);

    private async Task RunAsync(string key, string[] args, CancellationToken ct)
    {
        if (!HasTool(key)) throw new InvalidDataException("服务器缺少离线文档检测组件。");
        var start = new ProcessStartInfo(ToolPath(key)!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (key == "Ocr" && Path.GetDirectoryName(start.FileName) is { } directory &&
            Directory.Exists(Path.Combine(directory, "tessdata")))
        {
            // Keep language lookup local to this deployment, independent of TESSDATA_PREFIX.
            start.Environment["TESSDATA_PREFIX"] = Path.Combine(directory, "tessdata");
        }
        foreach (var item in args) start.ArgumentList.Add(item);
        using var process = Process.Start(start) ?? throw new IOException("无法启动离线检测组件。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, errors);
            if (process.ExitCode != 0) throw new InvalidDataException("离线检测组件未能处理原件。");
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    private static int PageNumber(string path) =>
        int.Parse(Path.GetFileNameWithoutExtension(path).Split('-')[^1], CultureInfo.InvariantCulture);

    private static void ValidateImage(string path, string extension)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        if (input.ReadAtLeast(header, 8, throwOnEndOfStream: false) != 8 || !MatchesImageHeader(extension, header))
            throw new InvalidDataException("图像内容与支持的文件类型不符。");
    }

    private static bool MatchesImageHeader(string extension, ReadOnlySpan<byte> header) => extension switch
    {
        ".png" => header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        ".bmp" => header[..2].SequenceEqual("BM"u8),
        ".jpg" or ".jpeg" => header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff,
        _ => false
    };

    private static string ReadOcr(string path)
    {
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("OCR 结果超限。");
        var text = new StringBuilder();
        foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
        {
            var fields = line.Split('\t', 12);
            if (fields.Length != 12 || fields[11].Length == 0) continue;
            if (!double.TryParse(fields[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) ||
                confidence < 55)
                throw new InvalidDataException("存在无法可靠识别的图像内容。");
            // OCR 会将相邻中文拆分成多个词，连续拼接以覆盖跨词的密级标记。
            text.Append(fields[11]);
        }
        return text.ToString();
    }

    internal static string? InspectOffice(string source, string extension, Action<string,string> evidence)
    {
        using var zip = ZipFile.OpenRead(source);
        if (zip.Entries.Count is 0 or > 1500 || zip.Entries.Sum(entry => entry.Length) > 80 * 1024 * 1024)
            throw new InvalidDataException("Office 文档包展开量超限。");
        bool openDocument = OpenDocumentTypes.TryGetValue(extension, out var mimeType);
        if (openDocument) ValidateOpenDocument(zip, mimeType!);
        else if (zip.GetEntry("[Content_Types].xml") is null)
            throw new InvalidDataException("缺少 Office 文档包类型信息。");
        bool hasPictures = false;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (entry.Name.Length == 0) continue;
            if (name.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("vba", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("/activex/", StringComparison.OrdinalIgnoreCase) ||
                (openDocument && (name.StartsWith("Scripts/", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Basic/", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("文档含宏、嵌入文件或活动组件。");
            if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                if (openDocument && name is ("mimetype" or "Thumbnails/thumbnail.png")) continue;
                if (IsEmbeddedPicture(name, openDocument))
                {
                    hasPictures = true;
                    continue;
                }
                if (name.Contains("/media/", StringComparison.OrdinalIgnoreCase) ||
                    !name.StartsWith("docProps/", StringComparison.Ordinal))
                    throw new InvalidDataException("文档含不能逐项核实的内嵌资源。");
                continue;
            }
            using var input = entry.Open();
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000
            });
            var xml = XDocument.Load(reader);
            if (xml.Descendants().Any(node => (string?)node.Attribute("TargetMode") == "External"))
                throw new InvalidDataException("文档引用外部资源。");
            if (openDocument && xml.Descendants().Any(node => node.Name.LocalName == "encryption-data" ||
                node.Attributes(XName.Get("href", "http://www.w3.org/1999/xlink")).Any(link =>
                    !link.Value.StartsWith('#') && !(IsEmbeddedPicture(link.Value, true) && zip.GetEntry(link.Value) is not null))))
                throw new InvalidDataException("OpenDocument 文档含加密内容或链接资源。");
            if (name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            // 保留每一个 XML 部件的文本与位置，包括可能未呈现在打印预览中的批注和隐藏表。
            var body = string.Concat(xml.DescendantNodes().OfType<XText>().Select(node => node.Value));
            if (!string.IsNullOrWhiteSpace(body)) evidence(body, name);
        }
        return hasPictures ? "内嵌图片按页面可见区域检测，裁剪和隐藏部分未检查。" : null;
    }

    private static bool IsEmbeddedPicture(string path, bool openDocument)
    {
        bool media = openDocument ? path.StartsWith("Pictures/", StringComparison.Ordinal) :
            path.StartsWith("word/media/", StringComparison.Ordinal) || path.StartsWith("xl/media/", StringComparison.Ordinal) ||
            path.StartsWith("ppt/media/", StringComparison.Ordinal);
        return media && !path.Contains("..", StringComparison.Ordinal) &&
            Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff";
    }

    private static void ValidateOpenDocument(ZipArchive zip, string mimeType)
    {
        var entry = zip.GetEntry("mimetype");
        if (entry is null || entry.Length != mimeType.Length || zip.GetEntry("content.xml") is null)
            throw new InvalidDataException("OpenDocument 文档包结构不符。");
        using var reader = new StreamReader(entry.Open(), Encoding.ASCII);
        if (reader.ReadToEnd() != mimeType) throw new InvalidDataException("OpenDocument 文件类型与扩展名不符。");
    }
}
