using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal static class AccountApi
{
    private static readonly string[] Roles = ["Applicant", "Approver", "Admin", "Auditor"];

    internal static void Map(WebApplication app)
    {
        var routes = RequestApi.UserRoutes(app, "/accounts");
        routes.MapGet("/", ListAsync);
        routes.MapPut("/", SaveAsync);
    }

    private static async Task<IResult> ListAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Admin")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT u.login,u.enabled,ARRAY(SELECT role FROM user_role WHERE user_id=u.id ORDER BY role)
            FROM app_user u ORDER BY u.login
            """);
        var result = new List<AccountView>();
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) result.Add(new(rows.GetString(0), rows.GetBoolean(1), rows.GetFieldValue<string[]>(2)));
        return Results.Ok(result);
    }

    private static async Task<IResult> SaveAsync(HttpContext http, NpgsqlDataSource database,
        PasswordHasher<string> passwords, ChangeAccount input, CancellationToken ct)
    {
        var admin = RequestApi.User(http);
        if (!admin.Has("Admin")) return Results.StatusCode(403);
        if (string.IsNullOrWhiteSpace(input.Login) || input.Login.Length > 120 || input.Login.Contains(':') ||
            input.Login.Any(char.IsControl) || input.Login.Trim() != input.Login ||
            (input.Login.Equals("admin", StringComparison.OrdinalIgnoreCase) && input.Login != "admin") ||
            input.Login == admin.Login ||
            (input.Login == "admin" && (!input.Enabled || input.Roles is null || !input.Roles.Contains("Admin"))) ||
            input.Password is null || input.Password.Length > 256 || input.Password.Length is > 0 and < 12 ||
            input.Roles is not { Length: >= 1 and <= 4 } ||
            input.Roles.Distinct().Count() != input.Roles.Length || input.Roles.Any(role => !Roles.Contains(role)))
            return Results.BadRequest("账号、口令或角色无效。");

        string hash = input.Password.Length > 0 ? passwords.HashPassword(input.Login, input.Password) : "";
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // 账号变更串行化，审核发起人被停用或移除管理角色后不能提交并发修改。
        await using var serialize = connection.Command(tx, "LOCK TABLE app_user IN SHARE ROW EXCLUSIVE MODE");
        await serialize.ExecuteNonQueryAsync(ct);
        await using var check = connection.Command(tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin.Id);
        if (await check.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var save = connection.Command(tx, hash.Length > 0 ? """
            INSERT INTO app_user(id,login,password_hash,enabled) VALUES ($1,$2,$3,$4)
            ON CONFLICT(login) DO UPDATE SET password_hash=excluded.password_hash,enabled=excluded.enabled
            RETURNING id
            """ : """
            UPDATE app_user SET enabled=$4 WHERE login=$2 AND $3='' AND $1 IS NOT NULL RETURNING id
            """, Guid.NewGuid(), input.Login, hash, input.Enabled);
        if (await save.ExecuteScalarAsync(ct) is not Guid target) return Results.BadRequest("新账号必须设置初始口令。");
        await using var clear = connection.Command(tx, "DELETE FROM user_role WHERE user_id=$1", target);
        await clear.ExecuteNonQueryAsync(ct);
        await using var finish = connection.Command(tx, """
            WITH assigned AS (
                INSERT INTO user_role(user_id,role) SELECT $1, unnest($2::text[]) RETURNING role
            ), revoked AS (
                DELETE FROM user_session WHERE user_id=$1 RETURNING user_id
            )
            INSERT INTO account_audit(actor_id,target_id,enabled,roles) VALUES ($3,$1,$4,$2)
            """, target, input.Roles, admin.Id, input.Enabled);
        await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private sealed record AccountView(string Login, bool Enabled, string[] Roles);
    private sealed record ChangeAccount(string Login, bool Enabled, string Password, string[] Roles);
}
