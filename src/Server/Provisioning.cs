using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal static class Provisioning
{
    // 仅供持有数据库部署凭据的本机管理员初始化，口令不进入命令行历史。
    internal static async Task RunAsync(string[] args, NpgsqlDataSource database, PasswordHasher<string> passwords)
    {
        if (args is ["station", var stationText, var certificatePath] &&
            Guid.TryParse(stationText, out var station) && station != Guid.Empty)
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(certificatePath);
            await using var command = database.CreateCommand(
                "INSERT INTO station(id, certificate_sha256, station_number) VALUES ($1, $2, to_char(now() AT TIME ZONE 'Asia/Shanghai','YYYYMMDD')||'-'||$3||'-'||to_char(nextval('station_serial'),'FM000000000'))");
            command.Parameters.Add(new NpgsqlParameter { Value = station });
            command.Parameters.Add(new NpgsqlParameter { Value = certificate.GetCertHashString(HashAlgorithmName.SHA256) });
            command.Parameters.Add(new NpgsqlParameter { Value = Environment.UserName });
            await command.ExecuteNonQueryAsync();
            return;
        }

        var login = args.ElementAtOrDefault(1) ?? "";
        var roles = args is ["admin", _] ? new[] { "Admin" } : args.Skip(2).Distinct().ToArray();
        if (args.FirstOrDefault() is not ("admin" or "user") || roles.Length == 0 ||
            roles.Any(role => role is not ("Applicant" or "Approver" or "Admin" or "Auditor")) ||
            string.IsNullOrWhiteSpace(login) ||
            login.Length > 120 || login.Contains(':') || login != login.Trim())
            throw new ArgumentException("用法：provision user <账号> <Applicant|Approver|Admin|Auditor> [其他角色] 或 provision station <机器UUID> <公钥证书文件>");

        var secret = new StringBuilder();
        if (Console.IsInputRedirected)
        {
            secret.Append(await Console.In.ReadLineAsync());
        }
        else
        {
            Console.Write("新账号口令：");
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace && secret.Length > 0) secret.Length--;
                else if (!char.IsControl(key.KeyChar)) secret.Append(key.KeyChar);
            }
            Console.WriteLine();
        }
        // 与 PasswordPolicy 一致：不要求复杂度和最短长度，但不能为空，最多 256 个字符。
        if (!PasswordPolicy.IsValid(secret.ToString()))
            throw new ArgumentException("密码不能为空，最多 256 个字符。");

        // 账号与角色在同一条语句中建立，已有账号不能被隐式覆盖或提权。
        await using var create = database.CreateCommand("""
            WITH created AS (
                INSERT INTO app_user(id, login, password_hash) VALUES ($1,$2,$3) RETURNING id
            )
            INSERT INTO user_role(user_id, role) SELECT id, unnest($4::text[]) FROM created
            """);
        create.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
        create.Parameters.Add(new NpgsqlParameter { Value = login });
        create.Parameters.Add(new NpgsqlParameter { Value = passwords.HashPassword(login, secret.ToString()) });
        create.Parameters.Add(new NpgsqlParameter { Value = roles });
        secret.Clear();
        await create.ExecuteNonQueryAsync();
    }
}
