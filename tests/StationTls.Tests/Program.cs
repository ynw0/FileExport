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

if (Environment.GetEnvironmentVariable("FILEEXPORT_TEST_DOCUMENT_TOOLS") is { Length: > 0 } toolsRoot)
{
    var fixtureRoot = Environment.GetEnvironmentVariable("FILEEXPORT_TEST_DOCUMENT_FIXTURES")
        ?? throw new InvalidOperationException("Missing document fixtures.");
    var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder();
    Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(configuration,
        new Dictionary<string, string?>
        {
            ["ScanTools:OfficeConvert"] = Path.Combine(toolsRoot,"LibreOffice","program","soffice.exe"),
            ["ScanTools:PdfRaster"] = Path.Combine(toolsRoot,"Poppler","Library","bin","pdftoppm.exe"),
            ["ScanTools:Ocr"] = Path.Combine(toolsRoot,"Tesseract","tesseract.exe")
        });
    var tools = new DocumentTools(configuration.Build());
    foreach (var extension in new[] { ".docx", ".xlsx", ".pptx", ".pdf", ".png", ".jpg", ".jpeg" })
    {
        var source = Path.Combine(fixtureRoot, "preview" + extension);
        var preview = Path.Combine(fixtureRoot, "rendered-" + extension[1..]);
        Directory.CreateDirectory(preview);
        var inspection = await ContentInspection.ScanAsync(source, Path.GetFileName(source), preview, tools, CancellationToken.None);
        if (inspection.IncompleteReason is not null || inspection.Pages < 1 ||
            !File.Exists(Path.Combine(preview,"1.image")))
            throw new Exception($"Bundled preview {extension}: {inspection.IncompleteReason ?? "no page"}");
        if (extension is ".docx" or ".xlsx" or ".pptx" &&
            !inspection.Findings.Any(f => f.Marker == "内部"))
            throw new Exception("Missing keyword from Office document: " + extension);
        Console.WriteLine($"Bundled preview {extension}: PASS ({inspection.Pages} pages)");
    }
    foreach (var name in new[] { "picture.docx", "picture.xlsx", "picture.pptx", "review.pdf" })
    {
        var output = Path.Combine(fixtureRoot, "rendered-" + name);
        var scan = await ContentInspection.ScanAsync(Path.Combine(fixtureRoot, name), name, output, tools, CancellationToken.None);
        if (scan.Pages < 1 || !File.Exists(Path.Combine(output, "1.image")))
            throw new Exception($"Missing pages for {name}: {scan.IncompleteReason}");
        if (name == "review.pdf" && (!scan.Preview.Contains("Review note") || !scan.Preview.Contains("Engineering")))
            throw new Exception("PDF preview missing note or saved field value.");
    }
    var archiveRoot = Path.Combine(fixtureRoot, "rendered-archive");
    var archiveScan = await ContentInspection.ScanAsync(Path.Combine(fixtureRoot, "members.zip"), "members.zip",
        archiveRoot, tools, CancellationToken.None);
    if (!archiveScan.HasMembers || archiveScan.IncompleteReason is null ||
        !archiveScan.Findings.Any(f => f.Marker == "机密" && f.Location == "压缩包成员名") ||
        !archiveScan.Findings.Any(f => f.Marker == "工作秘密" && f.Location.Contains("机密.txt")))
        throw new Exception("Archive scan did not preserve member names, findings or incomplete status.");
    var members = System.Text.Json.JsonSerializer.Deserialize<ArchiveMember[]>(
        await File.ReadAllTextAsync(Path.Combine(archiveRoot, ArchivePreview.Manifest)))!;
    var pdf = members.Single(m => m.Name == "材料/表单.pdf");
    if (!pdf.HasPreview || pdf.Pages == 0 ||
        !File.Exists(Path.Combine(ArchivePreview.MemberDirectory(archiveRoot, pdf.Id), "1.image")) ||
        members.Single(m => m.Name.EndsWith(".bin")).HasPreview)
        throw new Exception("Archive member preview did not match the original document type.");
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
