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
        routes.MapGet("/import-template", (HttpContext http) => RequestApi.User(http).Has("Admin")
            ? Results.File(AccountImport.Template(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "FileExport-账号导入模板.xlsx")
            : Results.StatusCode(403));
        routes.MapPost("/import", ImportAsync);
    }

    private static async Task<IResult> ListAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Admin")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT u.login,u.enabled,ARRAY(SELECT role FROM user_role WHERE user_id=u.id ORDER BY role),COALESCE(u.full_name,u.login)
            FROM app_user u ORDER BY u.login
            """);
        var result = new List<AccountView>();
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) result.Add(new(rows.GetString(0), rows.GetBoolean(1), rows.GetFieldValue<string[]>(2), rows.GetString(3)));
        return Results.Ok(result);
    }

    private static async Task<IResult> SaveAsync(HttpContext http, NpgsqlDataSource database,
        PasswordHasher<string> passwords, ChangeAccount input, CancellationToken ct)
    {
        var admin = RequestApi.User(http);
        if (!admin.Has("Admin")) return Results.StatusCode(403);
        if (input.FullName is { Length: > 80 } || input.FullName?.Any(char.IsControl) == true ||
            string.IsNullOrWhiteSpace(input.Login) || input.Login.Length > 120 || input.Login.Contains(':') ||
            input.Login.Any(char.IsControl) || input.Login.Trim() != input.Login ||
            (input.Login.Equals("admin", StringComparison.OrdinalIgnoreCase) && input.Login != "admin") ||
            (input.Login == admin.Login && (!input.Enabled || input.Password != "" || input.Roles is null ||
                !input.Roles.ToHashSet().SetEquals(admin.Roles))) ||
            (input.Login == "admin" && (!input.Enabled || input.Roles is null || !input.Roles.Contains("Admin"))) ||
            !PasswordPolicy.IsValid(input.Password, allowEmpty: true) ||
            input.Roles is not { Length: >= 1 and <= 4 } ||
            input.Roles.Distinct().Count() != input.Roles.Length || input.Roles.Any(role => !Roles.Contains(role)))
            return Results.BadRequest("账号、口令或角色无效。");

        string hash = passwords.HashPassword(input.Login, PasswordPolicy.ForNewAccount(input.Password));
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await AuthorizeChangeAsync(connection, tx, admin, ct)) return Results.StatusCode(403);
        if (admin.Login == input.Login)
        {
            await using var rename = connection.Command(tx, "UPDATE app_user SET full_name=NULLIF($2, '') WHERE id=$1",
                admin.Id, input.FullName?.Trim() ?? "");
            await rename.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        // A blank password sets the initial default only when inserting a new account.
        // For an existing account the stored password hash is left unchanged.
        var initialPassword = PasswordPolicy.ForNewAccount(input.Password) == PasswordPolicy.DefaultUserPassword;
        await using var save = connection.Command(tx, """
            INSERT INTO app_user(id,login,password_hash,enabled,full_name,must_change_password) VALUES ($1,$2,$3,$4,NULLIF($5,''),$7)
            ON CONFLICT(login) DO UPDATE SET
                full_name=excluded.full_name,password_hash=CASE WHEN $6 THEN excluded.password_hash ELSE app_user.password_hash END,
                enabled=excluded.enabled,
                must_change_password=CASE WHEN $6 THEN excluded.must_change_password ELSE app_user.must_change_password END
            RETURNING id
            """, Guid.NewGuid(), input.Login, hash, input.Enabled, input.FullName?.Trim() ?? "", input.Password.Length > 0, initialPassword);
        var target = (Guid)(await save.ExecuteScalarAsync(ct))!;
        await AssignRolesAsync(connection, tx, target, input.Roles, admin.Id, input.Enabled, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ImportAsync(HttpContext http, NpgsqlDataSource database,
        PasswordHasher<string> passwords, CancellationToken ct)
    {
        var admin = RequestApi.User(http);
        if (!admin.Has("Admin")) return Results.StatusCode(403);
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = 10 * 1024 * 1024;
        List<ImportAccount> rows;
        try
        {
            using var workbook = new MemoryStream();
            await http.Request.Body.CopyToAsync(workbook, ct);
            workbook.Position = 0;
            rows = AccountImport.Read(workbook);
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return Results.BadRequest(error is InvalidDataException ? error.Message : "无法读取 Excel 文件，请使用 .xlsx 格式。");
        }
        var results = new List<ImportAccountResult>();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await AuthorizeChangeAsync(connection, tx, admin, ct)) return Results.StatusCode(403);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var query = connection.Command(tx, "SELECT login FROM app_user"))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(0));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Error is not null)
            {
                results.Add(new(row.Row, row.Login, "Invalid", row.Error));
                continue;
            }
            if (existing.Contains(row.Login) || row.Login.Equals("admin", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new(row.Row, row.Login, "Skipped", "账号已存在或为系统管理员，未修改。"));
                continue;
            }
            var assigned = PasswordPolicy.ForNewAccount(row.Password);
            var hash = passwords.HashPassword(row.Login, assigned);
            await using var insert = connection.Command(tx, """
                INSERT INTO app_user(id,login,password_hash,enabled,full_name,must_change_password) VALUES ($1,$2,$3,$4,NULLIF($5,''),$6)
                ON CONFLICT(login) DO NOTHING RETURNING id
                """, Guid.NewGuid(), row.Login, hash, row.Enabled, row.FullName, assigned == PasswordPolicy.DefaultUserPassword);
            if (await insert.ExecuteScalarAsync(ct) is not Guid target)
            {
                results.Add(new(row.Row, row.Login, "Skipped", "账号已存在，未修改。"));
                continue;
            }
            await AssignRolesAsync(connection, tx, target, row.Roles, admin.Id, row.Enabled, ct);
            existing.Add(row.Login);
            results.Add(new(row.Row, row.Login, "Imported", "已导入"));
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { imported = results.Count(r => r.Status == "Imported"),
            skipped = results.Count(r => r.Status == "Skipped"), failed = results.Count(r => r.Status == "Invalid"), rows = results });
    }

    private static async Task<bool> AuthorizeChangeAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Actor admin, CancellationToken ct)
    {
        await using var serialize = connection.Command(tx, "LOCK TABLE app_user IN SHARE ROW EXCLUSIVE MODE");
        await serialize.ExecuteNonQueryAsync(ct);
        await using var check = connection.Command(tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin.Id);
        return await check.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task AssignRolesAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid target, string[] roles, Guid admin, bool enabled, CancellationToken ct)
    {
        await using var clear = connection.Command(tx, "DELETE FROM user_role WHERE user_id=$1", target);
        await clear.ExecuteNonQueryAsync(ct);
        await using var finish = connection.Command(tx, """
            WITH assigned AS (
                INSERT INTO user_role(user_id,role) SELECT $1, unnest($2::text[]) RETURNING role
            ), revoked AS (
                DELETE FROM user_session WHERE user_id=$1 RETURNING user_id
            )
            INSERT INTO account_audit(actor_id,target_id,enabled,roles) VALUES ($3,$1,$4,$2)
            """, target, roles, admin, enabled);
        await finish.ExecuteNonQueryAsync(ct);
    }

    private sealed record AccountView(string Login, bool Enabled, string[] Roles,string? FullName = null);
    private sealed record ChangeAccount(string Login, bool Enabled, string Password, string[] Roles,string? FullName = null);
}
