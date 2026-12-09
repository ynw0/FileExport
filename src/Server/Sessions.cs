using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal sealed record LoginRequest(string Login, string Password);
internal sealed record SessionInfo(string Token, string Login, string[] Roles, DateTime ExpiresAt);
internal sealed record Actor(Guid Id, string Login, string[] Roles)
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
        var secret = RandomNumberGenerator.GetBytes(32);
        var expiresAt = DateTime.UtcNow.AddHours(8);
        await using var insert = connection.Command(null, """
            INSERT INTO user_session(token_hash,user_id,expires_at) VALUES ($1,$2,$3)
            """, SHA256.HashData(secret), id, expiresAt);
        await insert.ExecuteNonQueryAsync(ct);
        return Results.Ok(new SessionInfo(Convert.ToHexString(secret), input.Login, roles, expiresAt));
    }

    internal async Task<Actor?> FindAsync(HttpContext http)
    {
        var hash = ReadToken(http);
        if (hash is null) return null;
        await using var connection = await database.OpenConnectionAsync(http.RequestAborted);
        await using var command = connection.Command(null, """
            SELECT u.id,u.login,ARRAY(SELECT role FROM user_role WHERE user_id=u.id ORDER BY role)
            FROM user_session s JOIN app_user u ON u.id=s.user_id
            WHERE s.token_hash=$1 AND s.expires_at>now() AND u.enabled
            """, hash);
        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);
        return await reader.ReadAsync(http.RequestAborted)
            ? new Actor(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<string[]>(2))
            : null;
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
