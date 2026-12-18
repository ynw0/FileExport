using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;

namespace FileExport.Server;

internal static class StationCertificate
{
    // 输出机本机生成密钥，TLS 校验私钥持有证明。业务授权另行逐次匹配已登记的证书指纹。
    internal static bool ValidateClient(X509Certificate2 cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors || cert.Issuer != cert.Subject ||
            !cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e =>
                e.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.2"))) return false;
        using var local = new X509Chain();
        local.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        local.ChainPolicy.CustomTrustStore.Add(cert);
        local.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        local.ChainPolicy.DisableCertificateDownloads = true;
        return local.Build(cert);
    }

    internal static async Task<string?> GetFingerprintAsync(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.IsHttps) return null;
        // Kestrel retains and reuses the peer certificate for the TLS connection.
        // It is borrowed, not owned by the request. Never dispose it here.
        var certificate = await http.Connection.GetClientCertificateAsync(ct);
        return certificate?.GetCertHashString(HashAlgorithmName.SHA256);
    }
}
