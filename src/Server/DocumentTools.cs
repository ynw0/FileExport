using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FileExport.Server;

internal sealed class DocumentTools(IConfiguration configuration)
{
    internal bool CanRender(string extension) => extension switch
    {
        ".pdf" => HasTool("PdfRaster") && HasTool("Ocr"),
        ".png" or ".jpeg" or ".jpg" => HasTool("Ocr"),
        ".docx" or ".xlsx" or ".pptx" => HasTool("OfficeConvert") && HasTool("PdfRaster") && HasTool("Ocr"),
        _ => false
    };

    internal async Task<int> RenderAsync(string original, string extension, string previewDirectory,
        Action<string,string> evidence, Action<string> incomplete, CancellationToken ct)
    {
        string work = Path.Combine(previewDirectory, "work");
        Directory.CreateDirectory(work);
        try
        {
            string source = Path.Combine(work, "source" + extension);
            File.Copy(original, source);
            var embeddedImages = new List<(string Path, string Location)>();
            if (extension is ".docx" or ".xlsx" or ".pptx")
            {
                InspectOffice(source, work, evidence, incomplete, embeddedImages);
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
                await RunAsync("PdfRaster", ["-r", "160", "-scale-to", "2200", "-l", "129", "-png",
                    source, Path.Combine(work, "page")], ct);
                images = Directory.GetFiles(work, "page-*.png").OrderBy(PageNumber).ToArray();
            }
            else
            {
                ValidateImage(source, extension);
                images = [source];
            }
            if (images.Length is 0 or > 128) throw new InvalidDataException("预览页数为空或超过上限。");
            // Preserve rendered pages if OCR cannot complete, without granting approval.
            for (int page = 0; page < images.Length; page++)
            {
                var target = Path.Combine(previewDirectory, $"{page + 1}.image");
                File.Move(images[page], target);
                images[page] = target;
            }
            int sequence = 0;
            async Task InspectImage(string path, string location, bool requireText)
            {
                var output = Path.Combine(work, $"ocr-{sequence++}");
                try
                {
                    await RunAsync("Ocr", [path, output, "-l", "chi_sim+eng", "tsv"], ct);
                    string recognized = ReadOcr(output + ".tsv", out bool uncertain);
                    if (uncertain) incomplete($"{location}：部分文字识别置信度不足。");
                    if (requireText && string.IsNullOrWhiteSpace(recognized))
                        incomplete($"{location}：未取得可供核验的 OCR 文本。");
                    if (!string.IsNullOrWhiteSpace(recognized)) evidence(recognized, location);
                }
                catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
                {
                    incomplete($"{location}：OCR 检测未完成。");
                }
            }
            for (int page = 0; page < images.Length; page++)
                await InspectImage(images[page], $"第 {page + 1} 页 OCR", extension is ".png" or ".jpg" or ".jpeg");
            // Also inspect original images, including those cropped or hidden in the printed view.
            foreach (var item in embeddedImages)
                await InspectImage(item.Path, $"Office 内嵌图片：{item.Location}", false);
            return images.Length;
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
        if (input.ReadAtLeast(header, 8, throwOnEndOfStream: false) != 8 ||
            (extension == ".png" ? !header.SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }) :
                header[0] != 0xff || header[1] != 0xd8 || header[2] != 0xff))
            throw new InvalidDataException("图像内容与支持的文件类型不符。");
    }

    private static string ReadOcr(string path, out bool uncertain)
    {
        uncertain = false;
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("OCR 结果超限。");
        var text = new StringBuilder();
        foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
        {
            var fields = line.Split('\t', 12);
            if (fields.Length != 12 || fields[11].Length == 0) continue;
            if (!double.TryParse(fields[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) ||
                confidence < 55)
                uncertain = true;
            // OCR 会将相邻中文拆分成多个词，连续拼接以覆盖跨词的密级标记。
            text.Append(fields[11]);
        }
        return text.ToString();
    }

    private static void InspectOffice(string source, string work, Action<string,string> evidence,
        Action<string> incomplete, List<(string Path, string Location)> images)
    {
        using var zip = ZipFile.OpenRead(source);
        if (zip.Entries.Count is 0 or > 1500 || zip.Entries.Sum(entry => entry.Length) > 80 * 1024 * 1024)
            throw new InvalidDataException("Office 文档包展开量超限。");
        var typesEntry = zip.GetEntry("[Content_Types].xml") ?? throw new InvalidDataException("缺少 Office 文档包类型信息。");
        using var typesInput = typesEntry.Open();
        using var typesReader = XmlReader.Create(typesInput, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000
        });
        var types = XDocument.Load(typesReader);
        string? ContentType(string name) =>
            (string?)types.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Override" &&
                (string?)e.Attribute("PartName") == "/" + name)?.Attribute("ContentType") ??
            (string?)types.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Default" &&
                string.Equals((string?)e.Attribute("Extension"), Path.GetExtension(name).TrimStart('.'), StringComparison.OrdinalIgnoreCase))?.Attribute("ContentType");
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (entry.Name.Length == 0) continue;
            if (name.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("vba", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("/activex/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文档含宏、嵌入文件或活动组件。");
            if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                if (name.Contains("/media/", StringComparison.OrdinalIgnoreCase))
                {
                    var extension = Path.GetExtension(name).ToLowerInvariant();
                    if (extension is ".png" or ".jpg" or ".jpeg")
                    {
                        var image = Path.Combine(work, $"embedded-{images.Count}{extension}");
                        entry.ExtractToFile(image);
                        ValidateImage(image, extension);
                        images.Add((image, name));
                    }
                    else incomplete($"Office 内嵌图片 {name} 尚不能独立检测。");
                    continue;
                }
                // Standard printer settings are layout metadata, not embedded documents.
                if (ContentType(name) is "application/vnd.openxmlformats-officedocument.wordprocessingml.printerSettings"
                    or "application/vnd.openxmlformats-officedocument.spreadsheetml.printerSettings"
                    or "application/vnd.openxmlformats-officedocument.presentationml.printerSettings")
                    continue;
                if (!name.StartsWith("docProps/", StringComparison.Ordinal))
                    incomplete($"Office 文档部件 {name} 尚不能独立检测。");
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
            if (name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            // 保留每一个 XML 部件的文本与位置，包括可能未呈现在打印预览中的批注和隐藏表。
            var body = string.Concat(xml.DescendantNodes().OfType<XText>().Select(node => node.Value));
            if (!string.IsNullOrWhiteSpace(body)) evidence(body, name);
        }
    }
}
