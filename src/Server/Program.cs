using FileExport.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("FileExport")
    ?? throw new InvalidOperationException("缺少 ConnectionStrings__FileExport。");
await using var database = NpgsqlDataSource.Create(connection);
var passwords = new PasswordHasher<string>();

if (args.FirstOrDefault() == "provision")
{
    await Provisioning.RunAsync(args.Skip(1).ToArray(), database, passwords);
    return;
}

builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https =>
    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate));
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(passwords);
builder.Services.AddSingleton<BindingStore>();

var app = builder.Build();
BindingApi.Map(app);
await app.RunAsync();
