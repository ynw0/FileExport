using FileExport.Server;
using FileExport.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;
using System.Threading.RateLimiting;

var standalone = args.FirstOrDefault() is "provision" or "scan";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = standalone ? [] : args,
    ContentRootPath = AppContext.BaseDirectory
});
var configurationArguments = args.FirstOrDefault() == "scan" ? args[1..] : args;
if (configurationArguments is ["--config", var configurationPath])
    builder.Configuration.AddJsonFile(Path.GetFullPath(configurationPath), optional: false, reloadOnChange: false);
if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService();
    builder.Logging.AddEventLog(options => options.SourceName = "FileExport-Api");
}
DiagnosticLogProvider.Add(builder.Logging, builder.Configuration["DiagnosticsDirectory"]);
var connection = builder.Configuration.GetConnectionString("FileExport")
    ?? throw new InvalidOperationException("缺少 ConnectionStrings__FileExport。");
await using var database = NpgsqlDataSource.Create(connection);
var passwords = new PasswordHasher<string>();

if (args.FirstOrDefault() == "provision")
{
    await Provisioning.RunAsync(args.Skip(1).ToArray(), database, passwords);
    return;
}

var files = new RequestFiles(builder.Configuration["FileLibrary"]
    ?? throw new InvalidOperationException("缺少 FileLibrary 文件库目录。"));
if (args.FirstOrDefault() == "scan")
{
    var worker = Host.CreateApplicationBuilder();
    if (OperatingSystem.IsWindows())
    {
        worker.Services.AddWindowsService();
        worker.Logging.AddEventLog(options => options.SourceName = "FileExport-Scan");
    }
    DiagnosticLogProvider.Add(worker.Logging, builder.Configuration["DiagnosticsDirectory"]);
    worker.Services.AddSingleton(database);
    worker.Services.AddSingleton(files);
    worker.Services.AddSingleton(new DocumentTools(builder.Configuration));
    worker.Services.AddHostedService<ScanWorker>();
    worker.Services.AddHostedService<ScanHeartbeat>();
    int defaultRetention = builder.Configuration.GetValue<int>("FileRetentionDays");
    if (defaultRetention is < 0 or > 36500) throw new InvalidOperationException("FileRetentionDays 无效。");
    worker.Services.AddHostedService(services => new FileRetentionWorker(database, files,
        defaultRetention, services.GetRequiredService<ILogger<FileRetentionWorker>>()));
    await worker.Build().RunAsync();
    return;
}

using var httpsCertificate = LoadHttpsCertificate(builder.Configuration);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 50L * 1024 * 1024;
    options.ConfigureHttpsDefaults(https =>
    {
        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        if (builder.Configuration.GetValue<bool>("StationEnrollment"))
            https.ClientCertificateValidation = StationCertificate.ValidateClient;
        if (httpsCertificate is not null) https.ServerCertificate = httpsCertificate;
    });
});
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(passwords);
builder.Services.AddSingleton<BindingStore>();
builder.Services.AddSingleton(files);
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<RequestStore>();
builder.Services.AddSingleton<DeliveryStore>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("credentials", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.Use(async (http, next) =>
{
    if (!http.Request.IsHttps)
    {
        http.Response.StatusCode = 403;
        return;
    }
    http.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseRateLimiter();
app.Use(async (http, next) =>
{
    http.Response.Headers["X-Content-Type-Options"] = "nosniff";
    http.Response.Headers["Referrer-Policy"] = "no-referrer";
    http.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
ManagementApi.Map(app);
if (app.Configuration.GetValue<bool>("StationEnrollment"))
{
    var siteCertificate = httpsCertificate ?? throw new InvalidOperationException("缺少站点 HTTPS 证书。");
    app.MapGet("/downloads/client", (HttpContext http) =>
        ClientDownload.SendAsync(http, siteCertificate));
}
app.MapGet("/health/ready", async (NpgsqlDataSource source, CancellationToken ct) =>
{
    await using var command = source.CreateCommand("SELECT 1");
    await command.ExecuteScalarAsync(ct);
    return Results.NoContent();
});
BindingApi.Map(app);
RequestApi.Map(app);
DeliveryApi.Map(app);
AuditApi.Map(app);
AccountApi.Map(app);
NotificationApi.Map(app);
MediaAdministration.Map(app);
app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogInformation("FileExport API started."));
await app.RunAsync();

// Windows 从本机证书库按指纹加载；Linux 与容器使用 Kestrel 配置的证书文件。
static X509Certificate2? LoadHttpsCertificate(IConfiguration configuration)
{
    if (configuration["WindowsHttpsCertificateThumbprint"] is { Length: > 0 } thumbprint)
        return LoadMachineCertificate(thumbprint);
    var path = configuration["Kestrel:Endpoints:Https:Certificate:Path"];
    if (string.IsNullOrWhiteSpace(path)) return null;
    var password = configuration["Kestrel:Endpoints:Https:Certificate:Password"];
    return string.IsNullOrEmpty(password)
        ? X509CertificateLoader.LoadPkcs12FromFile(path, null)
        : X509CertificateLoader.LoadPkcs12FromFile(path, password);
}

static X509Certificate2 LoadMachineCertificate(string thumbprint)
{
    if (!OperatingSystem.IsWindows())
        throw new InvalidOperationException("Windows HTTPS 证书指纹仅适用于 Windows 部署。");
    using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
    store.Open(OpenFlags.ReadOnly);
    var matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
    if (matches.Count != 1 || !matches[0].HasPrivateKey)
        throw new InvalidOperationException("本机证书库中没有可供输出系统使用的 HTTPS 证书与私钥。");
    return matches[0];
}
