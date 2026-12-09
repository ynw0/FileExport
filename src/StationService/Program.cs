using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FileExport.MediaPolicy;
using FileExport.StationService;
using FileExport.WindowsMedia;

if (args.FirstOrDefault() == "audit-usb-access")
{
    // 诊断不读取站点密钥和业务配置，可由现场测试身份直接调用。
    if (args is not [_, var deviceInstanceId])
    {
        Console.Error.WriteLine("用法：StationService.exe audit-usb-access <设备实例ID>");
        Environment.ExitCode = 64;
        return;
    }
    try
    {
        var report = UsbAccessAudit.ProbeUnauthorizedAccount(deviceInstanceId);
        Console.WriteLine(JsonSerializer.Serialize(report));
        Environment.ExitCode = report.AllDataOpensDenied ? 0 :
            report.Attempts.Any(attempt => attempt.WindowsError == 0) ? 2 : 3;
    }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
                                  System.Security.Principal.IdentityNotMappedException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 3;
    }
    return;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = StationSecurity.ServiceName);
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

string data = configuration["StationData"] ?? "";
using var media = new MediaBridge(configuration["ProtectedUsbHardwareId"] ?? "", data);
builder.Services.AddSingleton(new StationCoordinator(api, station, media, data));
builder.Services.AddHostedService<StationWorker>();
await builder.Build().RunAsync();
