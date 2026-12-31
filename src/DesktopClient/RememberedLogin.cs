using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FileExport.DesktopClient;

internal sealed record RememberedLogin(string Login, string Password)
{
    private static string PathFor(Uri server) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FileExport", "login-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.AbsoluteUri))) + ".dat");

    internal static byte[] Protect(RememberedLogin value) =>
        ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser);

    internal static RememberedLogin? Unprotect(byte[] value) =>
        JsonSerializer.Deserialize<RememberedLogin>(ProtectedData.Unprotect(value, null, DataProtectionScope.CurrentUser));

    internal static RememberedLogin? Load(Uri server)
    {
        try
        {
            var path = PathFor(server);
            return File.Exists(path) ? Unprotect(File.ReadAllBytes(path)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            ClientDiagnostics.Write("读取保存的登录信息失败", error.GetType().Name);
            return null;
        }
    }

    internal static void Save(Uri server, RememberedLogin? value)
    {
        var path = PathFor(server);
        if (value is null) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Protect(value));
    }
}
