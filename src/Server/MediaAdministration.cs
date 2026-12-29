using FileExport.MediaPolicy;
using Npgsql;

namespace FileExport.Server;

internal static class MediaAdministration
{
    internal static void Map(WebApplication app)
    {
        var routes = RequestApi.UserRoutes(app, "/media-management");
        routes.MapGet("/", ListAsync);
        routes.MapGet("/devices", ListDevicesAsync);
        routes.MapPost("/devices", RegisterDeviceAsync);
        routes.MapPost("/{stationId:guid}/{bindingId:guid}/retire", RetireAsync);
        routes.MapPost("/{stationId:guid}/{bindingId:guid}/restore", RestoreAsync);
    }

    private static async Task<IResult> ListAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Admin")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT b.station_id,b.id,b.asset_tag,b.state,b.released_at,
                d.id,d.request_id,d.state,u.login,a.reason,r.request_number,s.station_number
            FROM media_binding b JOIN station s ON s.id=b.station_id
            LEFT JOIN LATERAL (
                SELECT id,request_id,state,actor_id FROM delivery WHERE binding_id=b.id
                ORDER BY started_at DESC,id DESC LIMIT 1
            ) d ON true
            LEFT JOIN export_request r ON r.id=d.request_id
            LEFT JOIN app_user u ON u.id=d.actor_id
            LEFT JOIN binding_audit a ON a.binding_id=b.id AND a.action IN ('ReportLost','Quarantine','Restore')
            WHERE b.released_at IS NULL OR b.state IN ('Lost','NeedsReview')
            ORDER BY b.released_at IS NOT NULL,coalesce(b.released_at,b.bound_at) DESC,b.id LIMIT 200
            """);
        var result = new List<MediaView>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new MediaView(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11)));
        }
        return Results.Ok(result);
    }

    // 登记不要求已有绑定，清单直接读取设备台账。
    private static async Task<IResult> ListDevicesAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Admin")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT asset_tag, hardware_serial, registered_at, disk_instance FROM export_device
            WHERE enabled ORDER BY registered_at DESC, id
            """);
        var devices = new List<RegisteredDevice>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            devices.Add(new(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return Results.Ok(devices);
    }

    // 管理员只登记身份。各办公电脑随后自行拉取这份清单并配置对应实例的驱动。
    private static async Task<IResult> RegisterDeviceAsync(HttpContext http, ExportDeviceRegistration input,
        NpgsqlDataSource database, CancellationToken ct)
    {
        var actor = RequestApi.User(http);
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        if (!ExportDeviceIdentity.TryParse(input.DeviceInstanceId, out var vid, out var pid, out var serial) ||
            !serial.Equals(input.HardwareSerial, StringComparison.OrdinalIgnoreCase) ||
            !BindRequest.ValidText(input.AssetTag, 120))
            return Results.BadRequest();
        await using var connection = await database.OpenConnectionAsync(ct);
        var policy = new ExportDevicePolicy(input.DeviceInstanceId, input.DiskInstanceId);
        if (!policy.MatchesDisk(input.DiskInstanceId))
            return Results.BadRequest("未取得匹配的 USBSTOR 磁盘实例，请在能识别原始磁盘的终端补采。");
        await using var update = connection.Command(null, """
            UPDATE export_device SET enabled=true, asset_tag=$2, disk_instance=$4
            WHERE upper(hardware_serial)=upper($1) AND upper(device_instance)=upper($3)
              AND (disk_instance IS NULL OR upper(disk_instance)=upper($4))
            """, serial, input.AssetTag, input.DeviceInstanceId, input.DiskInstanceId!);
        if (await update.ExecuteNonQueryAsync(ct) > 0) return Results.NoContent();
        await using var insert = connection.Command(null, """
            INSERT INTO export_device(id,asset_tag,hardware_serial,device_instance,vid,pid,disk_instance)
            VALUES ($1,$2,$3,$4,$5,$6,$7)
            """, Guid.NewGuid(), input.AssetTag, serial, input.DeviceInstanceId, vid, pid, input.DiskInstanceId!);
        try
        {
            await insert.ExecuteNonQueryAsync(ct);
            return Results.NoContent();
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Conflict("序列号已登记，请核对 USB 和磁盘实例是否与原登记一致。");
        }
    }

    private static async Task<IResult> RetireAsync(HttpContext http, Guid stationId, Guid bindingId,
        RetireMedia input, NpgsqlDataSource database, CancellationToken ct)
    {
        var actor = RequestApi.User(http);
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        if (input.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 500 ||
            !Allowed(input.Action, input.ExpectedState))
            return Results.BadRequest("请选择可处理的介质状态并填写处置原因。");

        var reason = input.Reason.Trim();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // 和领取、清理、绑定使用同一机器行锁，不与活动作业交错变更。
        await using var station = connection.Command(tx, "SELECT id FROM station WHERE id=$1 FOR UPDATE", stationId);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        await using var authorized = connection.Command(tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, actor.Id);
        if (await authorized.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);

        await using var preparing = connection.Command(tx, """
            SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending'
            """, stationId);
        if (await preparing.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("介质配置尚未完成，请先核对。");

        await using var previous = connection.Command(tx, """
            SELECT binding_id=$2 AND operator_id=$3 AND action=$4 AND reason=$5
            FROM binding_audit a JOIN media_binding b ON a.binding_id=b.id
            WHERE a.operation_id=$1 AND b.station_id=$6
            """, input.OperationId, bindingId, actor.Id, input.Action, reason, stationId);
        if (await previous.ExecuteScalarAsync(ct) is bool same)
            return same ? Results.NoContent() : Results.Conflict("操作编号已用于其他处置。");

        await using var update = connection.Command(tx, """
            UPDATE media_binding SET state=$4,released_at=clock_timestamp()
            WHERE id=$1 AND station_id=$2 AND state=$3 AND released_at IS NULL
            """, bindingId, stationId, input.ExpectedState, input.Action == "ReportLost" ? "Lost" : "NeedsReview");
        if (await update.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("盘状态已变化，请刷新后重试。");

        // 保留借出周期与交付结论。退役仅释放输出机绑定，旧盘身份由数据库永久隔离。
        await using var audit = connection.Command(tx, """
            INSERT INTO binding_audit(binding_id,operator_id,action,operation_id,reason) VALUES ($1,$2,$3,$4,$5)
            ON CONFLICT(operation_id) DO NOTHING
            """, bindingId, actor.Id, input.Action, input.OperationId, reason);
        if (await audit.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("操作编号已用于其他处置。");
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // 待核对且尚未退役的盘恢复为可用，未交付的申请恢复为可再次导出。
    private static async Task<IResult> RestoreAsync(HttpContext http, Guid stationId, Guid bindingId,
        RetireMedia input, NpgsqlDataSource database, CancellationToken ct)
    {
        var actor = RequestApi.User(http);
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        if (input.OperationId == Guid.Empty || input.Action != "Restore" || input.ExpectedState != "NeedsReview" ||
            string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 500)
            return Results.BadRequest("请填写恢复原因。");

        var reason = input.Reason.Trim();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var station = connection.Command(tx, "SELECT id FROM station WHERE id=$1 FOR UPDATE", stationId);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        await using var authorized = connection.Command(tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """, actor.Id);
        if (await authorized.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var preparing = connection.Command(tx, """
            SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending'
            """, stationId);
        if (await preparing.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("介质配置尚未完成，请先核对。");

        await using var previous = connection.Command(tx, """
            SELECT binding_id=$2 AND operator_id=$3 AND action='Restore' AND reason=$4
            FROM binding_audit a JOIN media_binding b ON a.binding_id=b.id
            WHERE a.operation_id=$1 AND b.station_id=$5
            """, input.OperationId, bindingId, actor.Id, reason, stationId);
        if (await previous.ExecuteScalarAsync(ct) is bool same)
            return same ? Results.NoContent() : Results.Conflict("操作编号已用于其他处置。");

        await using var active = connection.Command(tx, """
            SELECT 1 FROM delivery WHERE binding_id=$1 AND state IN ('Writing','ReadyToEject')
            """, bindingId);
        if (await active.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("仍有进行中的交付，不能恢复。");

        await using var closed = connection.Command(tx, """
            WITH closed AS (
                UPDATE delivery SET state='Canceled'
                WHERE binding_id=$1 AND state='NeedsReview'
                RETURNING id, request_id
            ), restored AS (
                UPDATE export_request SET status='Approved'
                WHERE id IN (SELECT request_id FROM closed) AND status='NeedsReview'
                RETURNING id
            )
            INSERT INTO workflow_audit(request_id,actor_id,delivery_id,action)
            SELECT request_id,$2,id,'Restore' FROM closed
            """, bindingId, actor.Id);
        await closed.ExecuteNonQueryAsync(ct);

        await using var update = connection.Command(tx, """
            UPDATE media_binding SET state='Available', checkout_id=NULL
            WHERE id=$1 AND station_id=$2 AND state='NeedsReview' AND released_at IS NULL
            """, bindingId, stationId);
        if (await update.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("盘状态已变化，请刷新后重试。");

        await using var audit = connection.Command(tx, """
            INSERT INTO binding_audit(binding_id,operator_id,action,operation_id,reason) VALUES ($1,$2,'Restore',$3,$4)
            ON CONFLICT(operation_id) DO NOTHING
            """, bindingId, actor.Id, input.OperationId, reason);
        if (await audit.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("操作编号已用于其他处置。");
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static bool Allowed(string action, string state) =>
        (action, state) is ("ReportLost", "Available" or "CheckedOut" or "NeedsReview") or
            ("Quarantine", "NeedsReview");

    private sealed record ExportDeviceRegistration(string AssetTag, string DeviceInstanceId, string HardwareSerial, string? DiskInstanceId);
    private sealed record RetireMedia(Guid OperationId, string Action, string ExpectedState, string Reason);
    private sealed record MediaView(Guid StationId, Guid BindingId, string AssetTag, string State, DateTime? ReleasedAt,
        Guid? LastJob, Guid? LastRequest, string? DeliveryState, string? LastOperator, string? Reason, string? Number, string StationNumber);
}
