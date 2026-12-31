using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using ImageMagick.Drawing;

namespace FileExport.Server;

internal sealed class DocumentTools(IConfiguration configuration, ScanOptions? options = null)
{
    private static readonly SemaphoreSlim OcrSlots = new(Math.Clamp(Environment.ProcessorCount, 1, 4));
    internal ScanOptions Options { get; } = options ?? ScanOptions.Default;
    internal DocumentTools WithOptions(ScanOptions value) => new(configuration,value);
    internal object ComponentStatus() => new { office=HasTool("OfficeConvert"), pdf=HasTool("PdfRaster"), ocr=HasTool("Ocr"), browser=BrowserExecutable() is not null };
    private static readonly Dictionary<string, string> OpenDocumentTypes = new(StringComparer.Ordinal)
    {
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation"
    };

    internal static bool IsOffice(string extension) =>
        extension is ".docx" or ".xlsx" or ".pptx" || OpenDocumentTypes.ContainsKey(extension);
    internal static bool IsImage(string extension) => extension is ".png" or ".jpeg" or ".jpg" or ".bmp" or
        ".gif" or ".tif" or ".tiff" or ".webp" or ".ico";
    private static bool IsExtraImage(string extension) => extension is ".gif" or ".tif" or ".tiff" or ".webp" or ".ico";
    internal static bool IsLegacyOffice(string extension) => extension is ".doc" or ".xls" or ".ppt" or ".rtf" or ".wps" or ".et" or ".dps";
    internal static bool IsDrawing(string extension) => extension is ".svg" or ".dxf";

    internal bool CanRender(string extension) => extension switch
    {
        ".pdf" => HasTool("PdfRaster"),
        ".html" or ".htm" => HasTool("PdfRaster") && BrowserExecutable() is not null,
        _ when IsImage(extension) => true,
        _ when IsOffice(extension) || IsLegacyOffice(extension) || IsDrawing(extension) => HasTool("OfficeConvert") && HasTool("PdfRaster"),
        _ => false
    };

    internal async Task<int> RenderAsync(string original, string extension, string previewDirectory,
        Action<string,string> evidence, Action<string> incomplete, CancellationToken ct, ScanReport? report = null, Action<string>? advisory = null)
    {
        string work = Path.Combine(previewDirectory, "work");
        Directory.CreateDirectory(work);
        try
        {
            string source = Path.Combine(work, "source" + extension);
            File.Copy(original, source);
            var embeddedImages = new List<(string Path, string Location)>();
            if (extension is ".html" or ".htm")
            {
                if (report is not null) await report(18, "正在转换网页");
                string pdf=Path.Combine(work,"source.pdf");
                await RenderHtmlAsync(source,pdf,ct);
                source=pdf;
            }
            else if (IsOffice(extension) || IsLegacyOffice(extension) || IsDrawing(extension))
            {
                if (report is not null) await report(10, "正在提取文档内容");
                if (IsOffice(extension)) InspectOffice(source, extension, work, evidence, incomplete, embeddedImages);
                else
                {
                    incomplete("此格式已提供页面预览，但原文件的隐藏内容及嵌入对象尚不能完整检测。");
                    if (extension == ".svg") InspectSvg(source, evidence);
                }
                string profileDirectory = Path.Combine(work, "profile");
                Directory.CreateDirectory(Path.Combine(profileDirectory, "user"));
                File.WriteAllText(Path.Combine(profileDirectory, "user", "registrymodifications.xcu"),
                    """<?xml version="1.0" encoding="UTF-8"?><oor:items xmlns:oor="http://openoffice.org/2001/registry"><item oor:path="/org.openoffice.Office.Common/Security/Scripting"><prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop></item><item oor:path="/org.openoffice.Office.Calc/Content/Update"><prop oor:name="Link" oor:op="fuse"><value>2</value></prop></item></oor:items>""");
                var profile = new Uri(profileDirectory + Path.DirectorySeparatorChar).AbsoluteUri;
                if (report is not null) await report(18, "正在转换文档");
                await RunAsync("OfficeConvert", [
                    "-env:UserInstallation=" + profile, "--headless", "--norestore",
                    "--convert-to", "pdf", "--outdir", work, source
                ], ct);
                if (extension is ".xlsx" or ".ods" or ".xls" or ".et")
                {
                    try
                    {
                        string workbook=source;
                        if (extension!=".xlsx")
                        {
                            await RunAsync("OfficeConvert",["-env:UserInstallation="+profile,"--headless","--norestore",
                                "--convert-to","xlsx","--outdir",work,source],ct);
                            workbook=Path.Combine(work,"source.xlsx");
                        }
                        WorkbookPreview.WriteExcel(workbook,previewDirectory);
                    }
                    catch(Exception error) when(error is not OutOfMemoryException && !ct.IsCancellationRequested)
                    {
                        // Grid preview is optional; rendered pages remain available.
                    }
                }
                source = Path.Combine(work, "source.pdf");
                if (IsLegacyOffice(extension) || IsDrawing(extension))
                {
                    using var converted=UglyToad.PdfPig.PdfDocument.Open(source);
                    foreach(var page in converted.GetPages().Take(Options.MaxPages))
                        evidence(UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page),
                            $"转换后第 {page.Number} 页原文");
                }
            }

            string[] images;
            if (Path.GetExtension(source) == ".pdf")
            {
                if (report is not null) await report(30, "正在渲染页面");
                await RunAsync("PdfRaster", ["-r", "160", "-scale-to", "2600", "-l", (Options.MaxPages+1).ToString(CultureInfo.InvariantCulture), "-png",
                    source, Path.Combine(work, "page")], ct);
                images = Directory.GetFiles(work, "page-*.png").OrderBy(PageNumber).ToArray();
            }
            else if (IsExtraImage(extension))
            {
                images = RenderImageFrames(source, extension, work, "frame", incomplete, evidence);
            }
            else
            {
                ValidateImage(source, extension);
                images = [source];
            }
            if (images.Length == 0) throw new InvalidDataException("未生成可预览页面。");
            if (images.Length > Options.MaxPages)
            {
                incomplete($"文件超过 {Options.MaxPages} 页，仅预览并识别前 {Options.MaxPages} 页。");
                images=images.Take(Options.MaxPages).ToArray();
            }
            // Preserve rendered pages if OCR cannot complete, without granting approval.
            for (int page = 0; page < images.Length; page++)
            {
                var target = Path.Combine(previewDirectory, $"{page + 1}.image");
                File.Move(images[page], target);
                images[page] = target;
            }
            if (!HasTool("Ocr"))
            {
                incomplete("服务器未配置图像文字识别组件。");
                return images.Length;
            }
            int sequence = 0;
            var sync = new object();
            int minimum = Options.OcrMinConfidence;
            async Task<OcrReading> Recognize(string path, bool retry)
            {
                var output = Path.Combine(work, $"ocr-{Interlocked.Increment(ref sequence)}");
                await OcrSlots.WaitAsync(ct);
                try
                {
                    // 仅对质量明显不足或没有文字的图片复识一次，改用稀疏文字模式。
                    await RunAsync("Ocr", retry
                        ? [path, output, "-l", "chi_sim+eng", "--psm", "11", "tsv"]
                        : [path, output, "-l", "chi_sim+eng", "tsv"], ct);
                    return ReadOcr(output + ".tsv", minimum);
                }
                finally { OcrSlots.Release(); }
            }
            async Task InspectImage(string path, string location, bool markPage = false)
            {
                try
                {
                    var first = await Recognize(path, false);
                    var best = first;
                    OcrReading? other = null;
                    bool retryFailed = false;
                    if (first.Quality.NeedsRetry(minimum))
                    {
                        try
                        {
                            var second = await Recognize(path, true);
                            other = second;
                            // 避免稀疏模式只识别出少量高置信度文字便掩盖原有质量问题。
                            if (!second.Quality.Empty && (first.Quality.Empty ||
                                (second.Text.Length * 2L >= first.Text.Length &&
                                 second.Quality.LowRatio < first.Quality.LowRatio &&
                                 second.Quality.Mean >= first.Quality.Mean)))
                            { best = second; other = first; }
                        }
                        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
                        { retryFailed = true; }
                    }
                    if (best.Quality.Empty)
                    {
                        // OCR 成功退出但无文字，不等同于识别过程失败；不能断言图片确实没有文字。
                        lock (sync) advisory?.Invoke($"{location}：未识别到文字，可能为无文字图片或空白页，请核对原页面。" +
                            (retryFailed ? "补充识别未完成。" : ""));
                        return;
                    }
                    if (best.Quality.Severe(minimum))
                        lock (sync) incomplete($"{location}：OCR 识别质量明显不足（{best.Quality.LowTokens}/{best.Quality.Tokens} 个词低于阈值），请核对原页面。");
                    else if (best.Quality.LowTokens > 0 || first.Quality.NeedsRetry(minimum))
                        lock (sync) advisory?.Invoke($"{location}：OCR 识别质量提示，请人工核对原页面。" +
                            (retryFailed ? "补充识别未完成。" : ""));

                    lock (sync) evidence(best.Text, location);
                    if (markPage) MarkPage(path, best.Text, best.Words);
                    if (other is not null && other.Text != best.Text)
                    {
                        // 两次结果中识别出的关键词都应保留；只补充主结果中没有的关键词，
                        // 避免把同一文字在两次识别中的命中简单累加。
                        var mainHits = new FindingCollector(Options.Keywords);
                        var extraHits = new FindingCollector(Options.Keywords);
                        ContentInspection.AddMatches(best.Text, location, mainHits);
                        ContentInspection.AddMatches(other.Text, location, extraHits);
                        var known = mainHits.Select(hit => hit.Marker).ToHashSet(StringComparer.Ordinal);
                        var extra = extraHits.Where(hit => !known.Contains(hit.Marker)).Select(hit => hit.Marker).Distinct().ToArray();
                        foreach (var marker in extra)
                            lock (sync) evidence(marker, location + "（补充识别）");
                        if (markPage && extra.Length > 0) MarkPage(path, other.Text, other.Words);
                    }
                }
                catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
                {
                    lock (sync) incomplete($"{location}：OCR 检测未完成。");
                }
            }
            // 页面与内嵌图片共用并发上限，避免大量 OCR 进程同时启动。
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(2, Environment.ProcessorCount), CancellationToken = ct };
            int steps = images.Length + embeddedImages.Count;
            // 前半段按实际完成的处理阶段推进，OCR 区间按页面和内嵌图片分摊。
            int start = IsImage(extension) ? 15 : 40;
            if (report is not null) await report(start, $"正在识别文字，共 {steps} 项");
            var pages = new PortionProgress(steps, report is null ? null :
                (percent, detail) => report(start + (97 - start) * percent / 100, detail));
            await Parallel.ForEachAsync(Enumerable.Range(0, images.Length), parallel, async (page, _) =>
            {
                await InspectImage(images[page], $"第 {page + 1} 页 OCR", markPage: true);
                await pages.For(page, $"第 {page + 1}/{images.Length} 页")(100, "");
            });
            await Parallel.ForEachAsync(Enumerable.Range(0, embeddedImages.Count), parallel, async (index, _) =>
            {
                var item = embeddedImages[index];
                await InspectImage(item.Path, $"Office 内嵌图片：{item.Location}");
                await pages.For(images.Length + index, $"内嵌图片 {index + 1}/{embeddedImages.Count}")(100, "");
            });
            return images.Length;
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private string? BrowserExecutable()
    {
        string root=configuration["ScanTools:BrowserPath"] ?? Path.Combine(AppContext.BaseDirectory,"Tools","Browser");
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) return null;
        return Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories).FirstOrDefault(file=>
            Path.GetFileName(file) is "chrome-headless-shell.exe" or "headless_shell.exe" or "chrome-headless-shell" or "headless_shell");
    }

    private async Task RenderHtmlAsync(string source,string target,CancellationToken ct)
    {
        using var input=File.OpenRead(source);
        var document=new HtmlAgilityPack.HtmlDocument();
        document.LoadHtml(ContentInspection.ReadText(input,32*1024*1024));
        foreach(var node in document.DocumentNode.SelectNodes("//script|//iframe|//frame|//object|//embed|//base|//meta[@http-equiv]")?.ToArray()??[])
            node.Remove();
        var csp=HtmlAgilityPack.HtmlNode.CreateNode("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:\">");
        (document.DocumentNode.SelectSingleNode("//head")??document.DocumentNode).PrependChild(csp);
        using var playwright=await Microsoft.Playwright.Playwright.CreateAsync();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Options.TimeoutSeconds));
        await using var browser=await playwright.Chromium.LaunchAsync(new Microsoft.Playwright.BrowserTypeLaunchOptions
        {
            ExecutablePath=BrowserExecutable(),Headless=true,ChromiumSandbox=true,Timeout=Options.TimeoutSeconds*1000f
        }).WaitAsync(deadline.Token);
        await using var context=await browser.NewContextAsync(new Microsoft.Playwright.BrowserNewContextOptions
        {
            JavaScriptEnabled=false,AcceptDownloads=false,Offline=true,
            ServiceWorkers=Microsoft.Playwright.ServiceWorkerPolicy.Block,
            ViewportSize=new Microsoft.Playwright.ViewportSize { Width=1280,Height=900 }
        }).WaitAsync(deadline.Token);
        await using var routing=await context.RouteAsync("**/*",(Microsoft.Playwright.IRoute route)=>route.AbortAsync()).WaitAsync(deadline.Token);
        var page=await context.NewPageAsync().WaitAsync(deadline.Token);
        page.SetDefaultTimeout(Options.TimeoutSeconds*1000);
        await page.SetContentAsync(document.DocumentNode.OuterHtml,new Microsoft.Playwright.PageSetContentOptions
            { WaitUntil=Microsoft.Playwright.WaitUntilState.Load }).WaitAsync(deadline.Token);
        await page.EmulateMediaAsync(new Microsoft.Playwright.PageEmulateMediaOptions { Media=Microsoft.Playwright.Media.Screen }).WaitAsync(deadline.Token);
        await page.PdfAsync(new Microsoft.Playwright.PagePdfOptions { Path=target,PrintBackground=true,Width="1280px",Height="900px" }).WaitAsync(deadline.Token);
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
            start.Environment["OMP_THREAD_LIMIT"] = "1";
            start.Environment["TESSDATA_PREFIX"] = Path.Combine(directory, "tessdata");
        }
        foreach (var item in args) start.ArgumentList.Add(item);
        using var process = Process.Start(start) ?? throw new IOException("无法启动离线检测组件。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Options.TimeoutSeconds));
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

    private static void InspectSvg(string source, Action<string,string> evidence)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var xml = XDocument.Load(reader);
        if (xml.Root?.Name.LocalName != "svg") throw new InvalidDataException("SVG 文件结构无效。");
        foreach (var element in xml.Descendants())
        {
            if (element.Name.LocalName is "script" or "foreignObject" ||
                element.Attributes().Any(a => a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                    (a.Name.LocalName == "href" && !a.Value.StartsWith('#')) ||
                    a.Value.Contains("url(", StringComparison.OrdinalIgnoreCase) && !a.Value.Contains("url(#", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("SVG 含活动内容或外部资源。");
            if (element.Name.LocalName == "style" && (element.Value.Contains("@import", StringComparison.OrdinalIgnoreCase) ||
                element.Value.Contains("url(", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("SVG 含外部样式资源。");
        }
        evidence(xml.ToString(SaveOptions.DisableFormatting), "SVG 原文");
    }

    private string[] RenderImageFrames(string source, string extension, string work, string prefix,
        Action<string> incomplete, Action<string,string> evidence)
    {
        var format = extension switch
        {
            ".gif" => MagickFormat.Gif, ".tif" or ".tiff" => MagickFormat.Tiff,
            ".webp" => MagickFormat.WebP, ".ico" => MagickFormat.Ico,
            _ => throw new InvalidDataException("图像类型不受支持。")
        };
        ResourceLimits.Width = 20000;
        ResourceLimits.Height = 20000;
        ResourceLimits.ListLength = (ulong)Options.MaxPages + 1;
        ResourceLimits.Memory = 512UL * 1024 * 1024;
        ResourceLimits.Disk = 512UL * 1024 * 1024;
        var settings = new MagickReadSettings { Format = format };
        using var collection = new MagickImageCollection();
        collection.Ping(source, settings);
        if (collection.Count < 1 || collection.Count > Options.MaxPages || collection.Sum(frame => (long)frame.Width * frame.Height) > 120_000_000)
            throw new InvalidDataException("图像帧数或像素总量超过预览限制。");
        collection.Clear();
        collection.Read(source, settings);
        if (extension is ".gif" or ".webp" && collection.Count > 1) collection.Coalesce();
        var output = new List<string>();
        foreach (var frame in collection)
        {
            if (frame.Comment is { Length: > 0 } comment) evidence(comment, "图像备注");
            frame.AutoOrient();
            frame.BackgroundColor = MagickColors.White;
            frame.Alpha(AlphaAction.Remove);
            string target = Path.Combine(work, $"{prefix}-{output.Count+1}.png");
            frame.Write(target, MagickFormat.Png);
            output.Add(target);
        }
        return output.ToArray();
    }

    private static void ValidateImage(string path, string extension)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        if (input.ReadAtLeast(header, 8, throwOnEndOfStream: false) != 8 ||
            !MatchesImageHeader(extension, header))
            throw new InvalidDataException("图像内容与支持的文件类型不符。");
    }

    private static bool MatchesImageHeader(string extension, ReadOnlySpan<byte> header) => extension switch
    {
        ".png" => header.SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }),
        ".bmp" => header[..2].SequenceEqual("BM"u8),
        ".jpg" or ".jpeg" => header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff,
        _ => false
    };

    private sealed record WordBox(int Start, int End, int X, int Y, int Width, int Height);

    private void MarkPage(string path, string recognized, List<WordBox> words)
    {
        var hits = new FindingCollector(Options.Keywords);
        ContentInspection.AddMatches(recognized, "OCR", hits);
        if (hits.Count == 0) return;
        using var image = new MagickImage(path);
        var marks = new Drawables().StrokeColor(MagickColors.Red).StrokeWidth(2).FillColor(MagickColors.Transparent);
        int first = 0;
        foreach (var hit in hits)
        {
            while (first < words.Count && words[first].End <= hit.Offset) first++;
            for (int i = first; i < words.Count && words[i].Start < hit.Offset + hit.Marker.Length; i++)
            {
                var word = words[i];
                marks.Rectangle(word.X, word.Y, word.X + word.Width, word.Y + word.Height);
            }
        }
        // 只标记发布的预览副本，原件和用于检测的内嵌图片保持原样。
        marks.Draw(image);
        var marked = path + ".marked";
        try
        {
            image.Write(marked, image.Format);
            File.Move(marked, path, overwrite: true);
        }
        finally { File.Delete(marked); }
    }

    private sealed record OcrReading(string Text, List<WordBox> Words, OcrQuality Quality);

    private static OcrReading ReadOcr(string path, int minimumConfidence)
    {
        var words = new List<WordBox>();
        var scores = new List<double>();
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("OCR 结果超限。");
        var text = new StringBuilder();
        using var lines = File.ReadLines(path, Encoding.UTF8).GetEnumerator();
        if (!lines.MoveNext() || !lines.Current.StartsWith("level\t", StringComparison.Ordinal))
            throw new InvalidDataException("OCR 结果格式无效。");
        while (lines.MoveNext())
        {
            var fields = lines.Current.Split('\t', 12);
            if (fields.Length != 12)
            {
                if (string.IsNullOrWhiteSpace(lines.Current)) continue;
                throw new InvalidDataException("OCR 结果格式无效。");
            }
            if (fields[0] != "5" || string.IsNullOrWhiteSpace(fields[11])) continue;
            if (!double.TryParse(fields[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence))
                throw new InvalidDataException("OCR 置信度格式无效。");
            scores.Add(confidence);
            // 低置信度文字仍参与关键词检测。
            var token = fields[11].Normalize(NormalizationForm.FormKC);
            if (int.TryParse(fields[6], out int x) && int.TryParse(fields[7], out int y) &&
                int.TryParse(fields[8], out int width) && int.TryParse(fields[9], out int height))
                words.Add(new(text.Length, text.Length + token.Length, x, y, width, height));
            text.Append(token);
        }
        return new(text.ToString(), words, OcrQuality.Assess(scores, minimumConfidence));
    }

    private void InspectOffice(string source, string extension, string work, Action<string,string> evidence,
        Action<string> incomplete, List<(string Path, string Location)> images)
    {
        using var zip = ZipFile.OpenRead(source);
        if (zip.Entries.Count is 0 or > 1500 || zip.Entries.Sum(entry => entry.Length) > 80 * 1024 * 1024)
            throw new InvalidDataException("Office 文档包展开量超限。");
        bool openDocument = OpenDocumentTypes.TryGetValue(extension, out var mimeType);
        XDocument? types = null;
        if (openDocument)
        {
            var mime = zip.GetEntry("mimetype");
            if (mime is null || mime.Length != mimeType!.Length || zip.GetEntry("content.xml") is null)
                throw new InvalidDataException("OpenDocument 文档包结构不符。");
            using var mimeReader = new StreamReader(mime.Open(), Encoding.ASCII);
            if (mimeReader.ReadToEnd() != mimeType)
                throw new InvalidDataException("OpenDocument 文件类型与扩展名不符。");
        }
        else
        {
            var typesEntry = zip.GetEntry("[Content_Types].xml") ?? throw new InvalidDataException("缺少 Office 文档包类型信息。");
            using var typesInput = typesEntry.Open();
            using var typesReader = XmlReader.Create(typesInput, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000
            });
            types = XDocument.Load(typesReader);
        }
        string? ContentType(string name) =>
            (string?)types?.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Override" &&
                (string?)e.Attribute("PartName") == "/" + name)?.Attribute("ContentType") ??
            (string?)types?.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Default" &&
                string.Equals((string?)e.Attribute("Extension"), Path.GetExtension(name).TrimStart('.'), StringComparison.OrdinalIgnoreCase))?.Attribute("ContentType");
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
                if (name.Contains("/media/", StringComparison.OrdinalIgnoreCase) ||
                    (openDocument && name.StartsWith("Pictures/", StringComparison.Ordinal)))
                {
                    var imageExtension = Path.GetExtension(name).ToLowerInvariant();
                    if (IsImage(imageExtension))
                    {
                        var image = Path.Combine(work, $"embedded-{images.Count}{imageExtension}");
                        entry.ExtractToFile(image);
                        if (IsExtraImage(imageExtension))
                        {
                            foreach (var frame in RenderImageFrames(image, imageExtension, work, $"embedded-frame-{images.Count}", incomplete, evidence))
                                images.Add((frame, name));
                        }
                        else
                        {
                            ValidateImage(image, imageExtension);
                            images.Add((image, name));
                        }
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
            if (openDocument && xml.Descendants().Any(node => node.Name.LocalName == "encryption-data" ||
                node.Attributes(XName.Get("href", "http://www.w3.org/1999/xlink")).Any(link =>
                    !link.Value.StartsWith('#') && zip.GetEntry(link.Value) is null)))
                throw new InvalidDataException("OpenDocument 文档含加密内容或外部链接资源。");
            if (name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            // 批注独立提取，避免与正文拼接后把相邻段落误认成命中位置。
            var comments = xml.Descendants().Where(node => node.Name.LocalName is
                "comment" or "cm" or "threadedComment" or "annotation").ToArray();
            int index = 0;
            foreach (var comment in comments)
            {
                var reference = (string?)comment.Attribute("ref");
                string position = reference is null ? $"第 {++index} 条" : $"单元格 {reference}";
                var note = string.Concat(comment.DescendantNodes().OfType<XText>().Select(t => t.Value));
                if (!string.IsNullOrWhiteSpace(note)) evidence(note, $"批注 · {name} · {position}");
                comment.Remove();
            }
            var body = string.Concat(xml.DescendantNodes().OfType<XText>().Select(node => node.Value));
            if (!string.IsNullOrWhiteSpace(body)) evidence(body, name);
        }
    }
}
