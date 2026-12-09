using System.Security.Cryptography.X509Certificates;
using FileExport.StationService;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = "FileExportStation");
var configuration = builder.Configuration;
var station = Guid.Parse(configuration["StationId"] ?? "");
var url = new Uri(configuration["ServerUrl"] ?? "");
if (station == Guid.Empty || url.Scheme != Uri.UriSchemeHttps)
    throw new InvalidOperationException("输出服务必须配置已登记的输出机编号和 HTTPS 地址。");
using var certStore = new X509Store(StoreName.My, StoreLocation.LocalMachine);
certStore.Open(OpenFlags.ReadOnly);
var certificates = certStore.Certificates.Find(X509FindType.FindByThumbprint, configuration["CertificateThumbprint"] ?? "", false);
if (certificates.Count != 1 || !certificates[0].HasPrivateKey)
    throw new InvalidOperationException("找不到唯一的输出机证书及私钥。");
using var cert = certificates[0];
using var handler = new HttpClientHandler { AllowAutoRedirect = false };
handler.ClientCertificates.Add(cert);
using var api = new HttpClient(handler) { BaseAddress = url, Timeout = TimeSpan.FromMinutes(3) };

builder.Services.AddSingleton(new StationCoordinator(api, station, configuration["MediaBridge"] ?? "",
    configuration["StationData"] ?? ""));
builder.Services.AddHostedService<StationWorker>();
await builder.Build().RunAsync();
