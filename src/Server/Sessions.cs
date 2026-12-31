using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal sealed record LoginRequest(string Login, string Password);
internal sealed record PasswordChange(string CurrentPassword, string NewPassword);
internal sealed record SessionInfo(string Token, string Login, string[] Roles, DateTime ExpiresAt, bool MustChangePassword);
internal sealed record Actor(Guid Id, string Login, string[] Roles, bool MustChangePassword = false)
{
    internal bool Has(string role) => Roles.Contains(role, StringComparer.Ordinal);
}

internal sealed class Sessions(NpgsqlDataSource database, PasswordHasher<string> passwords)
{
    private readonly string dummyHash = passwords.HashPassword("", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    internal async Task<IResult> LoginAsync(LoginRequest input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Login) || input.Login.Length > 120 ||
            input.Password is not { Length: >= 1 and <= 256 }) return Results.Unauthorized();

        await using var connection = await database.OpenConnectionAsync(ct);
        await using var lookup = connection.Command(null, """
            SELECT u.id,u.password_hash,ARRAY(SELECT role FROM user_role WHERE user_id=u.id ORDER BY role)
            FROM app_user u WHERE login=$1 AND enabled
            """, input.Login);
        await using var reader = await lookup.ExecuteReaderAsync(ct);
        bool found = await reader.ReadAsync(ct);
        var passwordHash = found ? reader.GetString(1) : dummyHash;
        var verification = passwords.VerifyHashedPassword(input.Login, passwordHash, input.Password);
        if (!found || verification == PasswordVerificationResult.Failed) return Results.Unauthorized();

        var id = reader.GetGuid(0);
        var roles = reader.GetFieldValue<string[]>(2);
        await reader.DisposeAsync();
        // 仍使用初始密码时标记必须改密，已有账号下次登录也会被拦住。
        var mustChange = input.Password == PasswordPolicy.DefaultUserPassword;
        var secret = RandomNumberGenerator.GetBytes(32);
        var expiresAt = DateTime.UtcNow.AddHours(8);
        await using var insert = connection.Command(null, """
            INSERT INTO user_session(token_hash,user_id,expires_at) VALUES ($1,$2,$3)
            """, SHA256.HashData(secret), id, expiresAt);
        await insert.ExecuteNonQueryAsync(ct);
        await using var seen = connection.Command(null, """
            UPDATE app_user SET last_seen_at=clock_timestamp(), must_change_password=$2 WHERE id=$1
            """, id, mustChange);
        await seen.ExecuteNonQueryAsync(ct);
        return Results.Ok(new SessionInfo(Convert.ToHexString(secret), input.Login, roles, expiresAt, mustChange));
    }

    internal Task<Actor?> FindAsync(HttpContext http) => FindAsync(http, allowMustChange: false);

    internal async Task<Actor?> FindAsync(HttpContext http, bool allowMustChange)
    {
        var hash = ReadToken(http);
        if (hash is null) return null;
        await using var connection = await database.OpenConnectionAsync(http.RequestAborted);
        await using var command = connection.Command(null, """
            SELECT u.id,u.login,ARRAY(SELECT role FROM user_role WHERE user_id=u.id ORDER BY role),u.must_change_password
            FROM user_session s JOIN app_user u ON u.id=s.user_id
            WHERE s.token_hash=$1 AND s.expires_at>now() AND u.enabled
            """, hash);
        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted)) return null;
        var actor = new Actor(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<string[]>(2), reader.GetBoolean(3));
        await reader.DisposeAsync();
        if (actor.MustChangePassword && !allowMustChange) return null;
        // 在线状态按最近一次已认证请求计算，避免每次请求都写库。
        await using var seen = connection.Command(null, """
            UPDATE app_user SET last_seen_at=clock_timestamp()
            WHERE id=$1 AND (last_seen_at IS NULL OR last_seen_at < clock_timestamp()-interval '15 seconds')
            """, actor.Id);
        await seen.ExecuteNonQueryAsync(http.RequestAborted);
        return actor;
    }

    internal async Task<IResult> ChangePasswordAsync(HttpContext http, PasswordChange input, CancellationToken ct)
    {
        var actor = await FindAsync(http, allowMustChange: true);
        if (actor is null) return Results.Unauthorized();
        if (!PasswordPolicy.IsValid(input.CurrentPassword) || !PasswordPolicy.IsValid(input.NewPassword))
            return Results.BadRequest("请填写当前密码和新密码。");
        if (input.NewPassword == PasswordPolicy.DefaultUserPassword)
            return Results.BadRequest("新密码不能继续使用初始密码。");
        if (input.NewPassword == input.CurrentPassword)
            return Results.BadRequest("新密码不能与当前密码相同。");

        await using var connection = await database.OpenConnectionAsync(ct);
        await using var lookup = connection.Command(null, "SELECT password_hash FROM app_user WHERE id=$1", actor.Id);
        var passwordHash = await lookup.ExecuteScalarAsync(ct) as string;
        if (passwordHash is null || passwords.VerifyHashedPassword(actor.Login, passwordHash, input.CurrentPassword) == PasswordVerificationResult.Failed)
            return Results.BadRequest("当前密码不正确。");

        await using var save = connection.Command(null, """
            UPDATE app_user SET password_hash=$2, must_change_password=false WHERE id=$1
            """, actor.Id, passwords.HashPassword(actor.Login, input.NewPassword));
        await save.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }

    internal async Task<IResult> RevokeAsync(HttpContext http)
    {
        if (ReadToken(http) is { } hash)
        {
            await using var connection = await database.OpenConnectionAsync(http.RequestAborted);
            await using var command = connection.Command(null, "DELETE FROM user_session WHERE token_hash=$1", hash);
            await command.ExecuteNonQueryAsync(http.RequestAborted);
        }
        return Results.NoContent();
    }

    private static byte[]? ReadToken(HttpContext http)
    {
        const string prefix = "Bearer ";
        var value = http.Request.Headers.Authorization.ToString();
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || value.Length != 71) return null;
        try { return SHA256.HashData(Convert.FromHexString(value[prefix.Length..])); }
        catch (FormatException) { return null; }
    }
}
