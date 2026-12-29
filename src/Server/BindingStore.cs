using FileExport.MediaPolicy;
using Npgsql;

namespace FileExport.Server;

internal sealed class BindingStore(NpgsqlDataSource database)
{
    internal async Task<IResult> PrepareAsync(Guid stationId, string fingerprint, Guid admin, MediaPreparation input, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var station = Command(connection, tx, """
            SELECT id FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled FOR UPDATE
            """, stationId, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var actor = Command(connection, tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin);
        if (await actor.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        if (!ExportDeviceIdentity.TryParse(input.DeviceInstanceId, out _, out _, out var identity) ||
            !identity.Equals(input.HardwareSerial, StringComparison.OrdinalIgnoreCase))
            return Results.Conflict("专用盘实例与硬件序列号不一致。");
        await using var registered = Command(connection, tx, """
            SELECT 1 FROM export_device WHERE enabled
            AND upper(device_instance)=upper($1) AND upper(hardware_serial)=upper($2)
            """, input.DeviceInstanceId, input.HardwareSerial);
        if (await registered.ExecuteScalarAsync(ct) is null)
            return Results.Conflict("这只 U 盘尚未登记。请管理员先登记专用盘。");
        if (input.PreviousBindingId is Guid replacing)
        {
            var current = await ReadCurrentAsync(connection, tx, stationId, ct);
            if (current?.BindingId != replacing ||
                current is { Binding.State: not MediaState.Available } || current?.Binding.CheckoutId is not null)
                return Results.Conflict("当前介质尚不可更换。");
        }

        // 所有新绑定必须先占用配置资格；同一序列号的并发配置由唯一索引裁决。
        await using var existing = Command(connection, tx, """
            SELECT id, operator_id=$2 AND upper(device_instance)=upper($3) AND upper(hardware_serial)=upper($4) AND
                file_system=$5 AND (capacity_bytes=$6 OR capacity_bytes=0 OR $6=0) AND upper(asset_tag)=upper($7)
            FROM media_preparation WHERE station_id=$1 AND state='Pending'
            """, stationId, admin, input.DeviceInstanceId, input.HardwareSerial, input.FileSystem,
            input.CapacityBytes, input.AssetTag);
        await using (var rows = await existing.ExecuteReaderAsync(ct))
        {
            if (await rows.ReadAsync(ct))
                return rows.GetBoolean(1) ? Results.Ok(new { id = rows.GetGuid(0) }) :
                    Results.Conflict("本机存在尚未完成的介质配置，请先核对。");
        }
        await using var taken = Command(connection, tx, """
            SELECT 1 FROM media_binding WHERE (upper(hardware_serial)=upper($1) OR upper(asset_tag)=upper($2))
                AND (released_at IS NULL OR state IN ('Lost','NeedsReview'))
            """, input.HardwareSerial, input.AssetTag);
        if (await taken.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("该介质已绑定、挂失或隔离。");
        var id = Guid.NewGuid();
        await using var insert = Command(connection, tx, """
            INSERT INTO media_preparation(id,station_id,previous_binding_id,operator_id,device_instance,
                hardware_serial,asset_tag,file_system,capacity_bytes,state)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'Pending')
            """, id, stationId, input.PreviousBindingId is Guid previous ? (object)previous : DBNull.Value,
            admin, input.DeviceInstanceId, input.HardwareSerial, input.AssetTag, input.FileSystem, input.CapacityBytes);
        try
        {
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { id });
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Conflict("介质正在另一台输出机配置。");
        }
    }

    internal async Task<IResult> CancelPreparationAsync(Guid stationId, string fingerprint, Guid admin, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var station = Command(connection, tx, """
            SELECT id FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled FOR UPDATE
            """, stationId, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var actor = Command(connection, tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin);
        if (await actor.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var cancel = Command(connection, tx, """
            UPDATE media_preparation SET state='Canceled', completed_at=clock_timestamp(), finished_by=$2
            WHERE station_id=$1 AND state='Pending'
            """, stationId, admin);
        await cancel.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    internal async Task<IResult> ExecuteAsync(Guid stationId, string fingerprint, Guid? admin,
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

        await using var authorize = Command(connection, transaction, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, admin.Value);
        if (await authorize.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        if (request is not null && current?.BindingId == request.BindingId)
        {
            bool same = current.FileSystem == request.FileSystem && current.AssetTag == request.AssetTag &&
                current.Binding.HardwareSerial == request.HardwareSerial &&
                string.Equals(current.Binding.DeviceInstanceId, request.DeviceInstanceId, StringComparison.OrdinalIgnoreCase);
            return same ? Results.Ok(current) : Results.Conflict("绑定编号已用于其他介质。");
        }

        if (request is not null)
        {
            await using var prepared = Command(connection, transaction, """
                SELECT 1 FROM media_preparation
                WHERE id=$1 AND station_id=$2 AND operator_id=$3 AND upper(hardware_serial)=upper($4) AND
                    upper(device_instance)=upper($5) AND upper(asset_tag)=upper($6) AND file_system=$7 AND state='Pending'
                    AND (capacity_bytes=0 OR capacity_bytes=$9)
                    AND previous_binding_id IS NOT DISTINCT FROM $8::uuid
                FOR UPDATE
                """, request.BindingId, stationId, admin.Value, request.HardwareSerial, request.DeviceInstanceId,
                request.AssetTag, request.FileSystem, request.PreviousBindingId is Guid previous ? (object)previous : DBNull.Value, request.CapacityBytes);
            if (await prepared.ExecuteScalarAsync(ct) is null)
                return Results.Conflict("缺少有效的介质配置资格。");
        }
        else
        {
            await using var pending = Command(connection, transaction, """
                SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending'
                """, stationId);
            if (await pending.ExecuteScalarAsync(ct) is not null)
                return Results.Conflict("介质配置尚未完成，暂不能解除绑定。");
        }

        if (releaseId.HasValue && current is null)
        {
            await using var previous = Command(connection, transaction, """
                SELECT id FROM media_binding WHERE station_id=$1 AND id=$2 AND released_at IS NOT NULL
                """, stationId, releaseId.Value);
            return await previous.ExecuteScalarAsync(ct) is null ? Results.NotFound() : Results.NoContent();
        }

        var retiring = request?.PreviousBindingId ?? releaseId;
        if (retiring is Guid && current?.BindingId != retiring)
            return Results.Conflict("绑定已变更，请刷新当前绑定。");

        try
        {
            if (retiring is Guid && current is not null)
            {
                // 将状态判断放进 UPDATE，避免与正在领取或借出的介质交错。
                await using var release = Command(connection, transaction, """
                    UPDATE media_binding SET released_at=clock_timestamp()
                    WHERE id=$1 AND released_at IS NULL AND state='Available' AND checkout_id IS NULL
                    """, current.BindingId);
                if (await release.ExecuteNonQueryAsync(ct) != 1)
                    return Results.Conflict("介质尚未处于可解绑状态。");
                await AuditAsync(connection, transaction, current.BindingId, admin.Value, "Release", ct);
            }

            if (request is null)
            {
                await transaction.CommitAsync(ct);
                return Results.NoContent();
            }

            if (!ExportDeviceIdentity.TryParse(request.DeviceInstanceId, out var vid, out var pid, out var serial) ||
                !serial.Equals(request.HardwareSerial, StringComparison.OrdinalIgnoreCase))
                return Results.Conflict("专用盘实例与硬件序列号不一致。");
            await using var insert = Command(connection, transaction, """
                INSERT INTO media_binding(id,station_id,asset_tag,device_instance,hardware_serial,state,file_system)
                VALUES ($1,$2,$3,$4,$5,'Available',$6)
                """, request.BindingId, stationId, request.AssetTag, request.DeviceInstanceId, request.HardwareSerial, request.FileSystem);
            await insert.ExecuteNonQueryAsync(ct);
            if (!await SaveExportDeviceAsync(connection, transaction, request.AssetTag, serial, request.DeviceInstanceId, vid, pid, ct))
                return Results.Conflict("这只 U 盘尚未登记。请管理员先登记专用盘。");
            await AuditAsync(connection, transaction, request.BindingId, admin.Value, "Bind", ct);
            await using var complete = Command(connection, transaction, """
                UPDATE media_preparation SET state='Complete', completed_at=clock_timestamp(), capacity_bytes=$2, finished_by=$3 WHERE id=$1
                """, request.BindingId, request.CapacityBytes, admin.Value);
            await complete.ExecuteNonQueryAsync(ct);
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

    internal async Task<IResult> FilterAvailableAsync(Guid stationId, string fingerprint, string[] serials, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var station = Command(connection, null,
            "SELECT 1 FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled", stationId, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var available = Command(connection, null, """
            SELECT ARRAY(SELECT DISTINCT serial FROM unnest($1::text[]) AS disks(serial)
                WHERE NOT EXISTS (
                    SELECT 1 FROM media_binding WHERE upper(hardware_serial)=upper(serial)
                        AND (released_at IS NULL OR state IN ('Lost','NeedsReview'))
                ) AND NOT EXISTS (SELECT 1 FROM media_preparation WHERE upper(hardware_serial)=upper(serial)
                    AND station_id<>$2 AND state='Pending'))
            """, (object)serials, stationId);
        return Results.Ok(await available.ExecuteScalarAsync(ct));
    }

    internal async Task<IResult> ReadObservedAsync(Guid stationId, HttpContext http, string? deviceInstance, string? hardwareSerial)
    {
        if (deviceInstance is not { Length: > 0 } || hardwareSerial is not { Length: > 0 })
            return Results.BadRequest();
        var ct = http.RequestAborted;
        if (!http.Request.IsHttps) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, ct);
        if (fingerprint is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var station = Command(connection, null,
            "SELECT 1 FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled", stationId, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var command = Command(connection, null, """
            SELECT id,asset_tag,station_id,device_instance,hardware_serial,state,checkout_id,file_system FROM media_binding
            WHERE released_at IS NULL AND upper(device_instance)=upper($1) AND upper(hardware_serial)=upper($2)
            """, deviceInstance, hardwareSerial);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();
        var binding = new ActiveBinding(reader.GetGuid(2), reader.GetString(3), reader.GetString(4),
            Enum.Parse<MediaState>(reader.GetString(5)), reader.IsDBNull(6) ? null : reader.GetGuid(6));
        return Results.Ok(new BindingView(reader.GetGuid(0), reader.GetString(1), binding, reader.GetString(7)));
    }

    internal async Task<IResult> ListExportDevicesAsync(Guid stationId, HttpContext http)
    {
        var ct = http.RequestAborted;
        if (!http.Request.IsHttps) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, ct);
        if (fingerprint is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var station = Command(connection, null,
            "SELECT 1 FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled", stationId, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var devices = Command(connection, null,
            "SELECT device_instance,disk_instance FROM export_device WHERE enabled ORDER BY registered_at");
        var items = new List<ExportDevicePolicy>();
        await using var reader = await devices.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return http.Request.Query["includeDisks"] == "true" ? Results.Ok(items) : Results.Ok(items.Select(item => item.Instance));
    }

    private static async Task<bool> SaveExportDeviceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string asset, string serial, string instance, string vid, string pid, CancellationToken ct)
    {
        await using var update = Command(connection, transaction, """
            UPDATE export_device SET enabled=true, asset_tag=$2, device_instance=$3, vid=$4, pid=$5
            WHERE upper(hardware_serial)=upper($1)
            """, serial, asset, instance, vid, pid);
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<BindingView?> ReadCurrentAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid stationId, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            SELECT id,asset_tag,device_instance,hardware_serial,state,checkout_id,file_system FROM media_binding
            WHERE station_id=$1 AND released_at IS NULL
            ORDER BY bound_at DESC LIMIT 1
            """, stationId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var binding = new ActiveBinding(stationId, reader.GetString(2), reader.GetString(3),
            Enum.Parse<MediaState>(reader.GetString(4)), reader.IsDBNull(5) ? null : reader.GetGuid(5));
        return new BindingView(reader.GetGuid(0), reader.GetString(1), binding, reader.GetString(6));
    }

    private static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid binding, Guid actor, string action, CancellationToken ct)
    {
        await using var command = Command(connection, transaction, """
            INSERT INTO binding_audit(binding_id,operator_id,action) VALUES ($1,$2,$3)
            """, binding, actor, action);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
