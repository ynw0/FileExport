using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

using FileExport.Server;

static void CheckPasswordPolicy()
{
    string[] accepted = ["a", "1", "!", "abc", "密码", " ", new string('x', 256)];
    foreach (var password in accepted)
        if (!PasswordPolicy.IsValid(password))
            throw new Exception($"Password policy unexpectedly rejected a non-empty password ({password.Length} chars).");
    if (PasswordPolicy.IsValid(""))
        throw new Exception("An empty password must not be accepted for a new account.");
    if (!PasswordPolicy.IsValid("", allowEmpty: true))
        throw new Exception("An empty password must be accepted only for an unchanged existing account.");
    if (PasswordPolicy.IsValid(new string('x', 257), allowEmpty: true))
        throw new Exception("Passwords longer than 256 characters must be rejected.");
    if (PasswordPolicy.IsValid(null, allowEmpty: true))
        throw new Exception("A null password must be rejected.");
    Console.WriteLine("Password policy: PASS (no minimum length or complexity; non-empty for new credentials; max 256)");
}

CheckPasswordPolicy();
var matched = new FindingCollector(["内部"]);
ContentInspection.AddMatches("内部 内部", "第 1 页（原文）", matched);
ContentInspection.AddMatches("内部 内部", "第 1 页 OCR", matched);
ContentInspection.AddMatches("内部", "第 1 页批注 1", matched);
if (matched.Count != 3 || matched[2].Note != "内部")
    throw new Exception("检测结果应合并同页 OCR 副本，保留原文重复项和独立批注。");
var customized = new DocumentTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
    ScanOptions.Default with { Keywords = ["测试标记", "测试"], MaxPages = 4 });
var customFile = Path.GetTempFileName();
try
{
    await File.WriteAllTextAsync(customFile,"内部 测试标记");
    var custom = await ContentInspection.ScanAsync(customFile,"test.txt",Path.GetTempPath(),customized,CancellationToken.None);
    if (custom.Findings.Count!=1 || custom.Findings[0].Marker!="测试标记") throw new Exception("Custom scan rules not applied.");
}
finally { File.Delete(customFile); }
Console.WriteLine("Custom scan keywords: PASS");
if (PasswordPolicy.ForNewAccount("") != "123456" || PasswordPolicy.ForNewAccount("custom") != "custom")
    throw new Exception("Default account password policy failed.");
using (var template = new MemoryStream(AccountImport.Template()))
using (var workbook = new ClosedXML.Excel.XLWorkbook(template))
{
    var sheet = workbook.Worksheet(1);
    sheet.Cell(2,1).Value = "000123";
    sheet.Cell(3,1).Value = "reviewer";
    sheet.Cell(3,2).Value = "申请人、审批人";
    sheet.Cell(3,3).Value = "否";
    sheet.Cell(3,4).Value = "000789";
    sheet.Cell(4,1).Value = "invalid";
    sheet.Cell(4,2).Value = "unknown";
    sheet.Cell(5,1).FormulaA1 = "1+1";
    using var input = new MemoryStream();
    workbook.SaveAs(input); input.Position=0;
    var rows = AccountImport.Read(input);
    if (rows.Count != 4 || rows[0].Login != "000123" || rows[0].Password != "" || !rows[0].Enabled ||
        !rows[0].Roles.SequenceEqual(new[] {"Applicant"}) || rows[0].Error is not null ||
        rows[1].Password != "000789" || rows[1].Enabled || !rows[1].Roles.SequenceEqual(new[] {"Applicant","Approver"}) ||
        rows[1].Error is not null || rows[2].Error is null || rows[3].Error is null)
        throw new Exception("Excel account import parsing failed.");
}
Console.WriteLine("Account import: PASS (default password, leading zeros, roles, enabled state, invalid rows and formulas)");

var htmlFile = Path.GetTempFileName();
try
{
    await File.WriteAllTextAsync(htmlFile, "<html><body>内部 <b>秘</b>密 &#x673A;&#x5BC6;<script>var a='绝密';</script>" + new string('x', 3_300_000) + "</body></html>");
    var html = await ContentInspection.ScanAsync(htmlFile, "report.html", Path.GetTempPath(), new DocumentTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), CancellationToken.None);
    if (html.IncompleteReason is not null || !new[] { "内部", "秘密", "机密", "绝密" }.All(marker => html.Findings.Any(finding => finding.Marker == marker)))
        throw new Exception("HTML text and source inspection failed: " + html.IncompleteReason);
    Console.WriteLine("HTML inspection: PASS (large HTML, text, entities and source)");
}
finally { File.Delete(htmlFile); }

var textDirectory = Path.Combine(Path.GetTempPath(), "fileexport-text-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(textDirectory);
try
{
    var tools = new DocumentTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    foreach (var extension in new[] { ".md", ".log", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".sql", ".tsv", ".json", ".xml", ".py", ".java", ".c", ".cs", ".cpp", ".sh", ".js", ".kt", ".swift", ".vhdl", ".cu", ".psm1", ".glsl" })
    {
        string content = extension switch
        {
            ".json" => """{"tag":"\u673A\u5BC6"}""",
            ".xml" => "<root>&#x673A;&#x5BC6;</root>",
            _ => "机密\nprint('ok')"
        };
        var textTest = Path.Combine(textDirectory, "sample" + extension);
        var preview = Path.Combine(textDirectory, extension.TrimStart('.'));
        Directory.CreateDirectory(preview);
        await File.WriteAllTextAsync(textTest, content);
        var scan = await ContentInspection.ScanAsync(textTest, "test" + extension, preview, tools, CancellationToken.None);
        if (scan.IncompleteReason is not null || !scan.Findings.Any(f => f.Marker == "机密"))
            throw new Exception("Text format detection failed: " + extension);
        if (SourcePreview.IsCode(extension) && (scan.Pages < 1 || !File.Exists(Path.Combine(preview, "1.image"))))
            throw new Exception("Code preview was not rendered: " + extension);
    }
    Console.WriteLine("Extended text formats and escaped JSON/XML: PASS");
}
finally { Directory.Delete(textDirectory, true); }
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
foreach (var encoding in new[] { System.Text.Encoding.GetEncoding("GB18030"), System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode })
{
    using var stream = new MemoryStream(encoding.GetPreamble().Concat(encoding.GetBytes("文件包含机密")).ToArray());
    if (ContentInspection.ReadText(stream,4096)!="文件包含机密") throw new Exception("Text encoding failed: "+encoding.WebName);
}
Console.WriteLine("GB18030 and UTF-16 decoding: PASS");

var engineeringDirectory=Path.Combine(Path.GetTempPath(),"fileexport-engineering-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(engineeringDirectory);
try
{
    var tools=new DocumentTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    var ofd=Path.Combine(engineeringDirectory,"test.ofd");
    using(var zip=System.IO.Compression.ZipFile.Open(ofd,System.IO.Compression.ZipArchiveMode.Create))
    {
        using(var writer=new StreamWriter(zip.CreateEntry("OFD.xml").Open()))
            writer.Write("<ofd:OFD xmlns:ofd='http://www.ofdspec.org/2016'><ofd:DocBody/></ofd:OFD>");
        using(var writer=new StreamWriter(zip.CreateEntry("Doc_0/Pages/Page_0/Content.xml").Open()))
            writer.Write("<Page><TextObject><TextCode>机</TextCode><TextCode>密</TextCode></TextObject></Page>");
    }
    var ofdScan=await ContentInspection.ScanAsync(ofd,"test.ofd",engineeringDirectory,tools,CancellationToken.None);
    if(ofdScan.IncompleteReason is null || !ofdScan.Findings.Any(f=>f.Marker=="机密"))
        throw new Exception("OFD split text inspection must retain incomplete result.");
    var cad=Path.Combine(engineeringDirectory,"test.step");
    await File.WriteAllTextAsync(cad, """ISO-10303-21; HEADER; FILE_DESCRIPTION(('\X2\673A5BC6\X0\'),'2;1'); ENDSEC; END-ISO-10303-21;""");
    var cadScan=await ContentInspection.ScanAsync(cad,"test.step",engineeringDirectory,tools,CancellationToken.None);
    if(cadScan.IncompleteReason is null || !cadScan.Findings.Any(f=>f.Marker=="机密"))
        throw new Exception("STEP Unicode inspection failed.");
    var stl=Path.Combine(engineeringDirectory,"test.stl");
    await File.WriteAllTextAsync(stl,"solid 机密\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 1 0\nendloop\nendfacet\nendsolid 机密");
    var stlDirectory=Path.Combine(engineeringDirectory,"stl-preview");
    var stlScan=await ContentInspection.ScanAsync(stl,"test.stl",stlDirectory,tools,CancellationToken.None);
    if(stlScan.IncompleteReason is null || stlScan.Pages!=3 ||
        !stlScan.Findings.Any(f=>f.Marker=="机密") || !Enumerable.Range(1,3).All(i=>File.Exists(Path.Combine(stlDirectory,$"{i}.image"))))
        throw new Exception("STL preview or fail-closed inspection failed: "+stlScan.IncompleteReason);
    Console.WriteLine("OFD, STEP and STL limited inspection / preview: PASS");
}
finally {Directory.Delete(engineeringDirectory,true);}

var archiveTest = Path.Combine(Path.GetTempPath(), "fileexport-archive-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(archiveTest);
try
{
    var path = Path.Combine(archiveTest, "test.zip");
    using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
    {
        using (var text = new StreamWriter(zip.CreateEntry("folder/readme.txt").Open())) text.Write("工作秘密");
        using (var text = new StreamWriter(zip.CreateEntry("folder/report.html").Open())) text.Write("<p>内部</p>");
        using (var text = new StreamWriter(zip.CreateEntry("unsupported.bin").Open())) text.Write("not previewable");
        using var nested = new MemoryStream();
        using (var inner = new System.IO.Compression.ZipArchive(nested, System.IO.Compression.ZipArchiveMode.Create, true))
        using (var text = new StreamWriter(inner.CreateEntry("nested.txt").Open())) text.Write("机密");
        nested.Position = 0;
        using var entry = zip.CreateEntry("nested.zip").Open();
        nested.CopyTo(entry);
    }
    var directory = Path.Combine(archiveTest, "preview");
    var tools = new DocumentTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    var scan = await ContentInspection.ScanAsync(path, "test.zip", directory, tools, CancellationToken.None);
    if (!scan.HasArchive || scan.IncompleteReason is null || !scan.Findings.Any(x => x.Marker == "机密"))
        throw new Exception("Archive preview or incomplete member detection failed.");
    var member = ArchivePreview.Resolve(directory, "3.0");
    if (member is null || !File.ReadAllText(Path.Combine(member.Value.Directory,"text.txt")).Contains("机密") ||
        ArchivePreview.Resolve(directory, "../0") is not null)
        throw new Exception("Archive member preview resolution failed.");
    Console.WriteLine("Archive preview: PASS (folders, HTML, nested ZIP, unsupported member)");
}
finally { Directory.Delete(archiveTest, true); }

if (Environment.GetEnvironmentVariable("FILEEXPORT_TEST_DOCUMENT_TOOLS") is { Length: > 0 } toolsRoot)
{
    var fixtureRoot = Environment.GetEnvironmentVariable("FILEEXPORT_TEST_DOCUMENT_FIXTURES")
        ?? throw new InvalidOperationException("Missing document fixtures.");
    var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder();
    Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(configuration,
        new Dictionary<string, string?>
        {
            ["ScanTools:OfficeConvert"] = Path.Combine(toolsRoot,"LibreOffice","program","soffice.exe"),
            ["ScanTools:BrowserPath"] = Path.Combine(toolsRoot,"Browser"),
            ["ScanTools:PdfRaster"] = Path.Combine(toolsRoot,"Poppler","Library","bin","pdftoppm.exe"),
            ["ScanTools:Ocr"] = Path.Combine(toolsRoot,"Tesseract","tesseract.exe")
        });
    var tools = new DocumentTools(configuration.Build());
    foreach (var name in new[] { "preview.docx", "preview.xlsx", "preview.pptx", "preview.pdf", "preview.png", "preview.jpg", "preview.jpeg",
        "embedded.docx", "embedded.xlsx", "embedded.pptx", "annotated.pdf", "preview.bmp", "preview.odt", "preview.ods", "preview.odp", "preview.gif", "preview.tiff", "preview.webp", "preview.ico" })
    {
        var extension = Path.GetExtension(name);
        var source = Path.Combine(fixtureRoot, name);
        var preview = Path.Combine(fixtureRoot, "rendered-" + name);
        Directory.CreateDirectory(preview);
        var inspection = await ContentInspection.ScanAsync(source, Path.GetFileName(source), preview, tools, CancellationToken.None);
        if (inspection.Pages < 1 || !File.Exists(Path.Combine(preview,"1.image")))
            throw new Exception($"Bundled preview {name}: {inspection.IncompleteReason ?? "no page"}");
        if (inspection.IncompleteReason is not null && !inspection.IncompleteReason.Contains("文字识别置信度不足"))
            throw new Exception($"Bundled detection {name}: {inspection.IncompleteReason}");
        if (name.StartsWith("embedded.") && !inspection.Preview.Contains("Office 内嵌图片："))
            throw new Exception("Embedded image OCR did not produce text: " + name);
        if (name == "annotated.pdf" && (!inspection.Findings.Any(f => f.Marker == "工作秘密" && f.Location.Contains("批注")) ||
            !inspection.Findings.Any(f => f.Marker == "机密" && f.Location.Contains("表单")) ||
            !inspection.Preview.Contains("FORM VALUE 123")))
            throw new Exception("PDF comment or form content missing. Synthetic test findings: " +
                System.Text.Json.JsonSerializer.Serialize(inspection.Findings) + "\nExtracted text:\n" + inspection.Preview);
        if (DocumentTools.IsOffice(extension) &&
            !inspection.Findings.Any(f => f.Marker == "内部"))
            throw new Exception("Missing keyword from Office document: " + extension);
        Console.WriteLine($"Bundled preview {name}: PASS ({inspection.Pages} pages; detection: {inspection.IncompleteReason ?? "complete"})");
    }
    foreach(var name in new[]{"preview.doc","preview.xls","preview.ppt","preview.rtf","preview.svg"})
    {
        var directory=Path.Combine(fixtureRoot,"rendered-"+name);
        var result=await ContentInspection.ScanAsync(Path.Combine(fixtureRoot,name),name,directory,tools,CancellationToken.None);
        if(result.Pages<1||result.IncompleteReason is null||!File.Exists(Path.Combine(directory,"1.image")))
            throw new Exception("Legacy/drawing preview failed: "+name+": "+result.IncompleteReason);
        Console.WriteLine("Legacy/drawing page preview: PASS ("+name+")");
    }
    var htmlDirectory=Path.Combine(fixtureRoot,"rendered-report.html");
    var web=await ContentInspection.ScanAsync(Path.Combine(fixtureRoot,"report.html"),"report.html",htmlDirectory,tools,CancellationToken.None);
    if(web.Pages<1||!File.Exists(Path.Combine(htmlDirectory,"1.image")))
        throw new Exception("HTML layout render failed: "+web.IncompleteReason);
    Console.WriteLine("HTML layout render: PASS");
    foreach(var name in new[]{"preview.xlsx","preview.ods","preview.xls"})
    {
        if(!File.Exists(WorkbookPreview.PathFor(Path.Combine(fixtureRoot,"rendered-"+name))))
            throw new Exception("Workbook grid missing: "+name);
    }
    Console.WriteLine("Workbook grid previews: PASS");
    var noOcr = new Microsoft.Extensions.Configuration.ConfigurationBuilder();
    Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(noOcr,
        new Dictionary<string,string?> { ["ScanTools:PdfRaster"] = Path.Combine(toolsRoot,"Poppler","Library","bin","pdftoppm.exe"),
            ["ScanTools:Ocr"] = Path.Combine(fixtureRoot,"missing-ocr.exe") });
    foreach (var name in new[] {"preview.pdf","preview.bmp"})
    {
        var preview = Path.Combine(fixtureRoot,"no-ocr-"+name);
        var result = await ContentInspection.ScanAsync(Path.Combine(fixtureRoot,name),name,preview,new DocumentTools(noOcr.Build()),CancellationToken.None);
        if (result.Pages < 1 || result.IncompleteReason is null || !File.Exists(Path.Combine(preview,"1.image")))
            throw new Exception("Preview should work without OCR: " + name);
    }
    Console.WriteLine("Rendering without OCR: PASS");
    foreach (var name in new[] { "documents.zip", "documents.7z", "documents.tar", "documents.tar.gz", "documents.tgz", "documents.tar.bz2", "documents.tar.xz" })
    {
        var directory = Path.Combine(fixtureRoot,"rendered-"+name);
        var result = await ContentInspection.ScanAsync(Path.Combine(fixtureRoot,name), name, directory, tools, CancellationToken.None);
        if (!result.HasArchive || !File.Exists(ArchivePreview.CatalogPath(directory)))
            throw new Exception($"Archive directory failed: {name}: {result.IncompleteReason}");
        var members = System.Text.Json.JsonSerializer.Deserialize<ArchiveMember[]>(File.ReadAllText(ArchivePreview.CatalogPath(directory))) ?? [];
        var document = members.FirstOrDefault(m => m.Name.EndsWith("preview.docx", StringComparison.Ordinal));
        if (!result.HasArchive || document is not { HasPreview: true, Pages: > 0 } ||
            !File.Exists(Path.Combine(ArchivePreview.MemberPath(directory,document.Id),"1.image")))
            throw new Exception($"Archive document render failed: {name}: {result.IncompleteReason}");
        Console.WriteLine("Archive document preview: PASS (" + name + ")");
    }
    foreach (var name in new[] { "readme.txt.gz", "header-name.gz", "readme.txt.bz2", "readme.txt.xz" })
    {
        var directory = Path.Combine(fixtureRoot,"rendered-"+name);
        var result = await ContentInspection.ScanAsync(Path.Combine(fixtureRoot,name), name, directory, tools, CancellationToken.None);
        var member = ArchivePreview.Resolve(directory, "0");
        if (!result.HasArchive || result.IncompleteReason is not null || member is null ||
            !File.ReadAllText(Path.Combine(member.Value.Directory,"text.txt")).Contains("内部"))
            throw new Exception($"GZIP member preview failed: {name}: {result.IncompleteReason}");
        Console.WriteLine("GZIP file preview: PASS (" + name + ")");
    }
}


using var server = MakeCertificate("localhost", false);
using var station = MakeCertificate("FileExport test station", true);
string stationHash = station.GetCertHashString(HashAlgorithmName.SHA256);
string serverHash = server.GetCertHashString(HashAlgorithmName.SHA256);
var builder = WebApplication.CreateBuilder();
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen =>
{
    listen.Protocols = HttpProtocols.Http1;
    listen.UseHttps(https =>
    {
        https.ServerCertificate = server;
        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        // Test-local certificate pin only. Production retains its normal TLS validation.
        https.ClientCertificateValidation = (certificate, _, _) =>
            certificate.GetCertHashString(HashAlgorithmName.SHA256) == stationHash;
    });
}));
await using var app = builder.Build();
app.MapGet("/probe", async (HttpContext http) =>
{
    var hash = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
    return hash == stationHash
        ? Results.Text(http.Connection.Id + "|" + hash)
        : Results.StatusCode(403);
});
await app.StartAsync();
try
{
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var handler = new HttpClientHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
    handler.ClientCertificates.Add(station);
    handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == serverHash;
    using var http = new HttpClient(handler) { BaseAddress = new Uri(address) };
    string? first = null;
    for (int i = 0; i < 20; i++)
    {
        string result = await http.GetStringAsync("/probe");
        first ??= result;
        if (result != first || !result.EndsWith("|" + stationHash, StringComparison.Ordinal))
            throw new Exception("TLS connection was not reused or station certificate changed.");
    }
    using var anonymousHandler = new HttpClientHandler { UseProxy = false };
    anonymousHandler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        certificate?.GetCertHashString(HashAlgorithmName.SHA256) == serverHash;
    using var anonymous = new HttpClient(anonymousHandler) { BaseAddress = new Uri(address) };
    using var response = await anonymous.GetAsync("/probe");
    if (response.StatusCode != HttpStatusCode.Forbidden) throw new Exception("A request without station certificate was not rejected.");
    Console.WriteLine("Station TLS: PASS (20 requests on one connection; anonymous request rejected)");
}
finally { await app.StopAsync(); }

static X509Certificate2 MakeCertificate(string name, bool client)
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509KeyUsageExtension(
        client ? X509KeyUsageFlags.DigitalSignature : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    if (!client)
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
    }
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        { new Oid(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, false));
    using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    // Schannel requires a usable key container on Windows. Round-trip the test
    // certificate into the current user's key store, rather than using an ephemeral RSA key.
    const string password = "temporary-test-certificate";
    byte[] pfx = temporary.Export(X509ContentType.Pkcs12, password);
    try { return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
    finally { CryptographicOperations.ZeroMemory(pfx); }
}
