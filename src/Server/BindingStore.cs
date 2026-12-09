using FileExport.MediaPolicy;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal sealed class BindingStore(NpgsqlDataSource database, PasswordHasher<string> passwords)
{
    internal async Task<IResult> ExecuteAsync(Guid stationId, string fingerprint, AdminCredentials? admin,
        BindRequest? request, Guid? releaseId, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // 同一台机器的变更依次执行；不同机器抢同一只盘由唯一索引裁决。
        await using var station = Command(connection, transaction, """
            SELECT id FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled
            """, stationId, fingerprint);
        station.CommandText += admin is null ? " FOR SHARE" : " FOR UPDATE";
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);

        var current = await ReadCurrentAsync(connection, transaction, stationId, ct);
        if (admin is null)
            return current is null ? Results.NotFound() : Results.Ok(current);

        var actor = await AuthenticateAsync(connection, transaction, admin, ct);
        if (actor is null) return Results.Unauthorized();
        if (request is not null && current?.BindingId == request.BindingId)
        {
            bool same = current.AssetTag == request.AssetTag &&
                current.Binding.HardwareSerial == request.HardwareSerial &&
                string.Equals(current.Binding.DeviceInstanceId, request.DeviceInstanceId, StringComparison.OrdinalIgnoreCase);
            return same ? Results.Ok(current) : Results.Conflict("绑定编号已用于其他介质。");
        }

        if (releaseId.HasValue && current is null)
        {
            await using var previous = Command(connection, transaction, """
                SELECT id FROM media_binding WHERE station_id=$1 AND id=$2 AND released_at IS NOT NULL
                """, stationId, releaseId.Value);
            return await previous.ExecuteScalarAsync(ct) is null ? Results.NotFound() : Results.NoContent();
        }

        if (current?.BindingId != (request?.PreviousBindingId ?? releaseId))
            return Results.Conflict("绑定已变更，请刷新当前绑定。");

        try
        {
            if (current is not null)
            {
                // 将状态判断放进 UPDATE，避免与正在领取或借出的介质交错。
                await using var release = Command(connection, transaction, """
                    UPDATE media_binding SET released_at=clock_timestamp()
                    WHERE id=$1 AND released_at IS NULL AND state='Available' AND checkout_id IS NULL
                    """, current.BindingId);
                if (await release.ExecuteNonQueryAsync(ct) != 1)
                    return Results.Conflict("介质尚未处于可解绑状态。");
                await AuditAsync(connection, transaction, current.BindingId, actor.Value, "Release", ct);
            }

            if (request is null)
            {
                await transaction.CommitAsync(ct);
                return Results.NoContent();
            }

            await using var insert = Command(connection, transaction, """
                INSERT INTO media_binding(id,station_id,asset_tag,device_instance,hardware_serial,state)
                VALUES ($1,$2,$3,$4,$5,'Available')
                """, request.BindingId, stationId, request.AssetTag, request.DeviceInstanceId, request.HardwareSerial);
            await insert.ExecuteNonQueryAsync(ct);
            await AuditAsync(connection, transaction, request.BindingId, actor.Value, "Bind", ct);
            var bound = await ReadCurrentAsync(connection, transaction, stationId, ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(bound);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // 事务整体回滚，更换失败时旧绑定仍然有效。
            return Results.Conflict("盘号、资产号或绑定编号已被使用。");
        }
    }

    private async Task<Guid?> AuthenticateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AdminCredentials admin, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            SELECT u.id,u.password_hash FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.login=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin.Login);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return passwords.VerifyHashedPassword(admin.Login, reader.GetString(1), admin.Password) ==
            PasswordVerificationResult.Failed ? null : reader.GetGuid(0);
    }

    private static async Task<BindingView?> ReadCurrentAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid stationId, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            SELECT id,asset_tag,device_instance,hardware_serial,state,checkout_id FROM media_binding
            WHERE station_id=$1 AND released_at IS NULL
            """, stationId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var binding = new ActiveBinding(stationId, reader.GetString(2), reader.GetString(3),
            Enum.Parse<MediaState>(reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetGuid(5));
        return new BindingView(reader.GetGuid(0), reader.GetString(1), binding);
    }

    private static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid binding, Guid actor, string action, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            INSERT INTO binding_audit(binding_id,operator_id,action) VALUES ($1,$2,$3)
            """, binding, actor, action);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
