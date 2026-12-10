using System.Security.Cryptography;

namespace FileExport.Server;

internal static class StationCertificate
{
    internal static async Task<string?> GetFingerprintAsync(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.IsHttps) return null;
        // Kestrel retains and reuses the peer certificate for the TLS connection.
        // It is borrowed, not owned by the request. Never dispose it here.
        var certificate = await http.Connection.GetClientCertificateAsync(ct);
        return certificate?.GetCertHashString(HashAlgorithmName.SHA256);
    }
}
