using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text.Json;
using FileExport.MediaPolicy;
using FileExport.Diagnostics;
using FileExport.StationService;
using FileExport.WindowsMedia;

if (args is ["--check-site"])
{
    var address = ClientSite.Load()!.Address;
    using var client = new HttpClient(ClientSite.Handler(address)) { Timeout = TimeSpan.FromSeconds(15) };
    using var result = await client.GetAsync(new Uri(address, "health/ready"));
    result.EnsureSuccessStatusCode();
    return;
}

if (args is ["--usb-provisioner"])
{
    var provisioner = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = [], ContentRootPath = AppContext.BaseDirectory
    });
    provisioner.Services.AddWindowsService(options => options.ServiceName = UsbProvisioningWorker.ServiceName);
    DiagnosticLogProvider.Add(provisioner.Logging, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "FileExportDiagnostics","UsbProvisioner"));
    provisioner.Services.AddHostedService<UsbProvisioningWorker>();
    await provisioner.Build().RunAsync();
    return;
}

if (args.FirstOrDefault() == "audit-usb-access")
{
    // 诊断不读取站点密钥和业务配置，可由现场测试身份直接调用。
    if (args is not ([_, _] or [_, _, "--with-transport"]))
    {
        Console.Error.WriteLine("用法：StationService.exe audit-usb-access <设备实例ID> [--with-transport]");
        Environment.ExitCode = 64;
        return;
    }
    try
    {
        using var serviceStatus = new ServiceController(StationSecurity.ServiceName);
        var initialState = serviceStatus.Status;
        var includeTransport = args.Length == 3;
        if (includeTransport && initialState != ServiceControllerStatus.Stopped)
            throw new InvalidOperationException("低权限传输层核验须在输出服务已停止时进行。");
        var report = UsbAccessAudit.ProbeUnauthorizedAccount(args[1], includeTransport);
        serviceStatus.Refresh();
        if (serviceStatus.Status != initialState)
            throw new InvalidOperationException("核验期间输出服务状态发生变化，请重新检查。");
        Console.WriteLine(JsonSerializer.Serialize(new { ServiceStatus = initialState.ToString(), Access = report }));
        Environment.ExitCode = report.AllProbesDenied ? 0 :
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
DiagnosticLogProvider.Add(builder.Logging, configuration["DiagnosticsDirectory"]);
var station = Guid.Parse(configuration["StationId"] ?? "");
var url = ClientSite.Load()?.Address ?? new Uri(configuration["ServerUrl"] ?? "");
if (station == Guid.Empty || url.Scheme != Uri.UriSchemeHttps)
    throw new InvalidOperationException("输出服务必须配置已登记的输出机编号和 HTTPS 地址。");
using var certStore = new X509Store(StoreName.My, StoreLocation.LocalMachine);
certStore.Open(OpenFlags.ReadOnly);
var certificates = certStore.Certificates.Find(X509FindType.FindByThumbprint, configuration["CertificateThumbprint"] ?? "", false);
if (certificates.Count != 1 || !certificates[0].HasPrivateKey)
    throw new InvalidOperationException("找不到唯一的输出机证书及私钥。");
using var cert = certificates[0];
using var handler = ClientSite.Handler(url);
handler.ClientCertificates.Add(cert);
using var api = new HttpClient(handler) { BaseAddress = url, Timeout = TimeSpan.FromMinutes(3) };

// 卸载时使用现有站点信任和终端证书，不启动后台任务或访问介质。
if (args is ["--deactivate"])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    try
    {
        using var reply = await api.PostAsync($"stations/{station:D}/deactivate", null, timeout.Token);
        Environment.ExitCode = reply.IsSuccessStatusCode ? 0 : (int)reply.StatusCode;
    }
    catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
    {
        Environment.ExitCode = 1;
    }
    return;
}

string data = configuration["StationData"] ?? "";
using var media = new MediaBridge(data);
builder.Services.AddSingleton(services => new StationCoordinator(api, station, media, data,
    services.GetRequiredService<ILogger<StationCoordinator>>()));
builder.Services.AddHostedService<StationWorker>();
await builder.Build().RunAsync();
