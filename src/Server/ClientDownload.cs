using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.Server;

internal static class ClientDownload
{
    internal static async Task SendAsync(HttpContext http, string edition, X509Certificate2 certificate)
    {
        var response = http.Response;
        if (edition is not ("office" or "output")) { response.StatusCode = 404; return; }
        var host = http.Request.Host.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
            host = Environment.MachineName;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) host = Environment.MachineName;
        if (!certificate.MatchesHostname(host, allowWildcards: false, allowCommonName: false))
        {
            response.StatusCode = 400;
            await response.WriteAsync("请通过服务器计算机名或证书中的局域网 IP 下载。");
            return;
        }
        var address = new UriBuilder("https", host, http.Connection.LocalPort).Uri;
        var path = Path.Combine(AppContext.BaseDirectory, "Downloads", edition + ".exe");
        if (!File.Exists(path)) { response.StatusCode = 404; return; }
        var caPath = Path.Combine(AppContext.BaseDirectory, "..", "FileExport-Root.cer");
        using var ca = X509CertificateLoader.LoadCertificateFromFile(caPath);
        var profile = JsonSerializer.SerializeToUtf8Bytes(new ClientSite(address, Convert.ToBase64String(ca.RawData)));
        // 只追加公开站点信息。尾部长度和标识让安装器在文件被重命名后也能读取。
        var trailer = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(trailer, profile.Length);
        "FXSITE01"u8.CopyTo(trailer.AsSpan(4));
        await using var input = File.OpenRead(path);
        response.ContentType = "application/octet-stream";
        response.Headers.ContentDisposition = $"attachment; filename=\"FileExport-{edition}.exe\"";
        response.ContentLength = input.Length + profile.Length + trailer.Length;
        await input.CopyToAsync(response.Body, http.RequestAborted);
        await response.Body.WriteAsync(profile, http.RequestAborted);
        await response.Body.WriteAsync(trailer, http.RequestAborted);
    }
}
