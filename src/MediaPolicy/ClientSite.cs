using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace FileExport.MediaPolicy;

public sealed record ClientSite(Uri Address, string Root)
{
    public static ClientSite? Load()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "client-site.json"));
        if (!File.Exists(path)) return null;
        var site = JsonSerializer.Deserialize<ClientSite>(File.ReadAllText(path));
        if (site is null || !site.Address.IsAbsoluteUri || site.Address.Scheme != "https" ||
            site.Address.UserInfo.Length != 0 || site.Address.PathAndQuery != "/" || site.Address.Fragment.Length != 0)
            throw new InvalidDataException("安装包中的服务器地址无效。");
        return site;
    }

    public static HttpClientHandler Handler(Uri address)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        var site = Load();
        if (site is null) return handler;
        if (site.Address != address) throw new InvalidDataException("服务器地址与安装站点不一致。");
        var root = Convert.FromBase64String(site.Root);
        handler.ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
        {
            // 系统仍负责核对主机名。只允许本站 CA 签发的有效服务端证书。
            if (certificate is null || request.RequestUri?.Authority != address.Authority ||
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using var authority = X509CertificateLoader.LoadCertificate(root);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(authority);
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(certificate);
        };
        return handler;
    }
}
