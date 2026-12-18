using FileExport.MediaPolicy;
using Npgsql;

namespace FileExport.Server;

internal sealed class DeliveryStore(NpgsqlDataSource database, RequestFiles files)
{
    internal async Task<IResult> MineAsync(Actor actor, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT id,recipient,purpose,created_at,request_number FROM export_request
            WHERE requester_id=$1 AND status='Approved' ORDER BY created_at DESC LIMIT 100
            """, actor.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<ExportSummary>();
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetDateTime(3),reader.GetString(4)));
        return Results.Ok(items);
    }

    internal async Task<IResult> ClaimAsync(StationIdentity station, Actor actor, ClaimRequest input, CancellationToken ct)
    {
        if (input.JobId == Guid.Empty || input.RequestId == Guid.Empty || input.BindingId == Guid.Empty)
            return Results.BadRequest();
        if (input.RequestIds is { Length: > 1 })
            return await ClaimBatchAsync(station, actor, input, ct);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await LockStationAsync(connection, tx, station, ct)) return Results.StatusCode(403);

        await using var preparing = connection.Command(tx, """
            SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending'
            """, station.Id);
        if (await preparing.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("输出机正在配置介质，暂不能领取。");

        await using var current = connection.Command(tx, """
            SELECT b.station_id,b.device_instance,b.hardware_serial,b.state,b.checkout_id FROM media_binding b
            WHERE b.id=$1 AND b.released_at IS NULL
            AND EXISTS (
                SELECT 1 FROM export_device d WHERE d.enabled
                AND upper(d.device_instance)=upper(b.device_instance)
                AND upper(d.hardware_serial)=upper(b.hardware_serial))
            FOR UPDATE
            """, input.BindingId);
        await using var reader = await current.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.Conflict("未找到有效绑定。");
        var binding = new ActiveBinding(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            Enum.Parse<MediaState>(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetGuid(4));
        await reader.DisposeAsync();
        if (MediaInsertionPolicy.Evaluate(station.Id, binding,
            new(input.DeviceInstanceId, input.HardwareSerial, true, null)) != InsertionDecision.AwaitApprovedClaim)
            return Results.Conflict("绑定介质不可用。");

        // 首次领取即保留申请和介质。丢失回执时由原任务核对，避免再次写盘。
        await using var reserve = connection.Command(tx, """
            UPDATE export_request SET status='Exporting'
            WHERE id=$1 AND requester_id=$2 AND status='Approved'
            """, input.RequestId, actor.Id);
        if (await reserve.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("申请已撤销、已领取或不属于当前用户。");

        await using var create = connection.Command(tx, """
            INSERT INTO delivery(id,request_id,binding_id,station_id,actor_id,state) VALUES ($1,$2,$3,$4,$5,'Writing')
            ON CONFLICT(id) DO NOTHING
            """, input.JobId, input.RequestId, input.BindingId, station.Id, actor.Id);
        if (await create.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("领取任务编号已被使用。");
        await using var update = connection.Command(tx,
            "UPDATE media_binding SET state='Writing', station_id=$2 WHERE id=$1", input.BindingId, station.Id);
        await update.ExecuteNonQueryAsync(ct);
        await AuditAsync(connection, tx, input.JobId, "Writing", ct);
        await using var manifest = connection.Command(tx, """
            SELECT id,file_name,length,sha256 FROM request_file WHERE request_id=$1 ORDER BY file_name
            """, input.RequestId);
        var items = new List<DeliveryFile>();
        await using (var rows = await manifest.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) items.Add(new(rows.GetGuid(0),rows.GetString(1),rows.GetInt64(2),rows.GetString(3)));
        await tx.CommitAsync(ct);
        return Results.Ok(items);
    }

    // 多项申请一次领取。每项单独建交付记录，介质只进入一次写入状态。
    private async Task<IResult> ClaimBatchAsync(StationIdentity station, Actor actor, ClaimRequest input, CancellationToken ct)
    {
        if (input.JobIds is not { Length: > 1 and <= 20 } jobs || input.RequestIds is not { Length: > 1 and <= 20 } requests ||
            jobs.Length != requests.Length || jobs[0] != input.JobId || requests[0] != input.RequestId ||
            jobs.Distinct().Count() != jobs.Length || requests.Distinct().Count() != requests.Length ||
            jobs.Contains(Guid.Empty) || requests.Contains(Guid.Empty))
            return Results.BadRequest("请一次选择 2 至 20 项不同的已批准申请。");
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await LockStationAsync(connection, tx, station, ct)) return Results.StatusCode(403);
        await using var preparing = connection.Command(tx, """
            SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending'
            """, station.Id);
        if (await preparing.ExecuteScalarAsync(ct) is not null)
            return Results.Conflict("输出机正在配置介质，暂不能领取。");
        await using var current = connection.Command(tx, """
            SELECT device_instance,hardware_serial,state,checkout_id FROM media_binding
            WHERE id=$1 AND station_id=$2 AND released_at IS NULL FOR UPDATE
            """, input.BindingId, station.Id);
        await using var reader = await current.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.Conflict("未找到有效绑定。");
        var binding = new ActiveBinding(station.Id, reader.GetString(0), reader.GetString(1),
            Enum.Parse<MediaState>(reader.GetString(2)), reader.IsDBNull(3) ? null : reader.GetGuid(3));
        await reader.DisposeAsync();
        if (MediaInsertionPolicy.Evaluate(station.Id, binding,
            new(input.DeviceInstanceId, input.HardwareSerial, true, null)) != InsertionDecision.AwaitApprovedClaim)
            return Results.Conflict("绑定介质不可用。");

        await using var locked = connection.Command(tx, """
            SELECT id,request_number FROM export_request
            WHERE id = ANY($1) AND requester_id=$2 AND status='Approved'
            FOR UPDATE
            """, requests, actor.Id);
        var numbers = new Dictionary<Guid, string>();
        await using (var rows = await locked.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) numbers[rows.GetGuid(0)] = rows.GetString(1);
        if (numbers.Count != requests.Length) return Results.Conflict("申请已撤销、已领取或不属于当前用户。");

        var jobsOut = new List<BatchJob>();
        for (int index = 0; index < requests.Length; index++)
        {
            await using var create = connection.Command(tx, """
                INSERT INTO delivery(id,request_id,binding_id,station_id,actor_id,state) VALUES ($1,$2,$3,$4,$5,'Writing')
                ON CONFLICT(id) DO NOTHING
                """, jobs[index], requests[index], input.BindingId, station.Id, actor.Id);
            if (await create.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("领取任务编号已被使用。");
            await using var reserve = connection.Command(tx, """
                UPDATE export_request SET status='Exporting' WHERE id=$1 AND requester_id=$2 AND status='Approved'
                """, requests[index], actor.Id);
            if (await reserve.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("申请已撤销、已领取或不属于当前用户。");
            await AuditAsync(connection, tx, jobs[index], "Writing", ct);
            await using var manifest = connection.Command(tx, """
                SELECT id,file_name,length,sha256 FROM request_file WHERE request_id=$1 ORDER BY file_name
                """, requests[index]);
            var items = new List<DeliveryFile>();
            await using (var files = await manifest.ExecuteReaderAsync(ct))
                while (await files.ReadAsync(ct))
                    items.Add(new(files.GetGuid(0), files.GetString(1), files.GetInt64(2), files.GetString(3)));
            if (items.Count == 0) return Results.Conflict("领取清单为空。");
            jobsOut.Add(new(jobs[index], requests[index], numbers[requests[index]], items));
        }
        await using var mark = connection.Command(tx,
            "UPDATE media_binding SET state='Writing' WHERE id=$1 AND state='Available'", input.BindingId);
        if (await mark.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("绑定介质不可用。");
        await tx.CommitAsync(ct);
        return Results.Ok(new { jobs = jobsOut });
    }

    private static async Task<IResult> CancelUnwrittenAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        DeliveryRow delivery, Guid job, CancellationToken ct)
    {
        if (delivery.State == "Canceled")
        {
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        if (delivery.State != "Writing" || delivery.PhysicalWriteStarted) return Results.Conflict();
        await using var command = connection.Command(tx, """
            WITH closed AS (
                UPDATE delivery SET state='Canceled'
                WHERE id=$1 AND state='Writing' AND physical_write_started_at IS NULL
                RETURNING binding_id, request_id
            ), reverted AS (
                UPDATE export_request SET status='Approved'
                WHERE id=(SELECT request_id FROM closed) AND status='Exporting'
                RETURNING id
            ), freed AS (
                UPDATE media_binding SET state='Available'
                WHERE id=(SELECT binding_id FROM closed) AND state='Writing'
                  AND NOT EXISTS (
                      SELECT 1 FROM delivery d
                      WHERE d.binding_id=media_binding.id AND d.state='Writing' AND d.physical_write_started_at IS NOT NULL)
                RETURNING id
            )
            SELECT count(*) FROM closed
            """, job);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct) ?? 0) != 1) return Results.Conflict();
        await AuditAsync(connection, tx, job, "ReleasedBeforeWrite", ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // 同批其余申请只登记交付。介质借出仍由主作业在写入完成时登记。
    private static async Task<IResult> BatchDeliveredAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        DeliveryRow delivery, Guid job, CancellationToken ct)
    {
        if (delivery.State == "Delivered")
        {
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        if (delivery.State != "Writing" || !delivery.PhysicalWriteStarted) return Results.Conflict();
        await using var command = connection.Command(tx, """
            WITH ready AS (
                SELECT 1 WHERE NOT EXISTS (
                    SELECT 1 FROM request_file f WHERE f.request_id=$2 AND NOT EXISTS (
                        SELECT 1 FROM delivery_item i WHERE i.delivery_id=$1 AND i.file_id=f.id))
            ), changed AS (
                UPDATE delivery SET state='Delivered'
                WHERE id=$1 AND state='Writing' AND physical_write_started_at IS NOT NULL
                  AND EXISTS (SELECT 1 FROM ready)
                RETURNING request_id
            )
            UPDATE export_request SET status='Delivered'
            WHERE id=(SELECT request_id FROM changed) AND status='Exporting'
            """, job, delivery.RequestId);
        if (await command.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("存在尚未核验的文件。");
        await AuditAsync(connection, tx, job, "Delivered", ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    internal async Task<IResult> ContentAsync(StationIdentity station, Guid jobId, Guid fileId, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT f.storage_id FROM delivery d JOIN station s ON s.id=d.station_id
              JOIN export_request r ON r.id=d.request_id
              JOIN app_user u ON u.id=d.actor_id
              JOIN request_file f ON f.request_id=d.request_id
            WHERE d.id=$1 AND f.id=$2 AND s.id=$3 AND s.certificate_sha256=$4 AND s.enabled AND d.state='Writing'
              AND r.cancel_requested_at IS NULL AND d.physical_write_started_at IS NULL
              AND u.enabled AND EXISTS (SELECT 1 FROM user_role WHERE user_id=u.id AND role='Applicant')
            """, jobId, fileId, station.Id, station.Fingerprint);
        return await command.ExecuteScalarAsync(ct) is Guid id
            ? Results.File(files.Original(id), "application/octet-stream") : Results.NotFound();
    }

    internal async Task<IResult> EventAsync(StationIdentity station, Guid job, DeliveryEvent input, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await LockStationAsync(connection, tx, station, ct)) return Results.StatusCode(403);
        var delivery = await ReadDeliveryAsync(connection, tx, station, job, ct);
        if (delivery is null) return Results.NotFound();
        // 写入完成与 Windows 弹出是两个独立事实。按作业锁保证重发只登记一次。
        if (input.Action == "CancelUnwritten")
            return await CancelUnwrittenAsync(connection, tx, delivery, job, ct);
        if (input.Action == "BatchDelivered")
            return await BatchDeliveredAsync(connection, tx, delivery, job, ct);
        if (input.Action == "Ejected" && delivery.State == "Delivered")
        {
            await using var record = connection.Command(tx, """
                INSERT INTO workflow_audit(request_id,actor_id,delivery_id,action)
                SELECT request_id,actor_id,id,'Ejected' FROM delivery WHERE id=$1
                AND NOT EXISTS (SELECT 1 FROM workflow_audit WHERE delivery_id=$1 AND action='Ejected')
                """, job);
            await record.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        if (input.Action is "BeginWrite" or "AuthorizeEject" or "Uncertain")
        {
            // 授权物理操作或释放介质前，和申请人撤销使用同一申请行锁。
            await using var cancellation = connection.Command(tx, """
                SELECT r.cancel_requested_at IS NOT NULL OR NOT u.enabled OR NOT EXISTS (
                    SELECT 1 FROM user_role WHERE user_id=u.id AND role='Applicant')
                FROM export_request r JOIN app_user u ON u.id=r.requester_id
                WHERE r.id=$1 FOR UPDATE OF r FOR SHARE OF u
                """, delivery.RequestId);
            var canceled = await cancellation.ExecuteScalarAsync(ct) is true;
            if (input.Action is "BeginWrite" or "AuthorizeEject")
            {
                var grant = await AuthorizeOperationAsync(connection, tx, delivery, job, input.Action, canceled, ct);
                if (grant) await tx.CommitAsync(ct);
                return grant ? Results.NoContent() : Results.Conflict("原申请已撤销或设备操作状态已变化。");
            }
            if (delivery.State == "Canceled") return Results.NoContent();
            if (delivery.State == "Writing" && !delivery.PhysicalWriteStarted)
            {
                await ReleaseBeforeWriteAsync(connection, tx, delivery, job, canceled, ct);
                await tx.CommitAsync(ct);
                return Results.NoContent();
            }
        }

        if (input.Action == "FileVerified")
        {
            if (delivery.State != "Writing" || !delivery.PhysicalWriteStarted || input.FileId is null)
                return Results.Conflict();
            await using var file = connection.Command(tx, """
                INSERT INTO delivery_item(delivery_id,file_id)
                SELECT $1,id FROM request_file WHERE id=$2 AND request_id=$3
                ON CONFLICT DO NOTHING
                """, job, input.FileId.Value, delivery.RequestId);
            await file.ExecuteNonQueryAsync(ct);
            await using var confirmed = connection.Command(tx,
                "SELECT 1 FROM delivery_item WHERE delivery_id=$1 AND file_id=$2", job, input.FileId.Value);
            if (await confirmed.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        }
        else
        {
            string? state = input.Action switch
            {
                "ReadyToEject" => "ReadyToEject",
                "Ejected" or "WriteComplete" => "Delivered",
                "Uncertain" => "NeedsReview",
                _ => null
            };
            if (state is null) return Results.BadRequest();
            if (delivery.State == state) return Results.NoContent();

            if ((state == "ReadyToEject" && delivery.State == "Writing" ||
                input.Action == "WriteComplete" && delivery.State is ("Writing" or "ReadyToEject")) && delivery.PhysicalWriteStarted)
            {
                await using var missing = connection.Command(tx, """
                    SELECT 1 FROM request_file f WHERE f.request_id=$1 AND NOT EXISTS (
                        SELECT 1 FROM delivery_item i WHERE i.delivery_id=$2 AND i.file_id=f.id)
                    LIMIT 1
                    """, delivery.RequestId, job);
                if (await missing.ExecuteScalarAsync(ct) is not null) return Results.Conflict("存在尚未核验的文件。");
            }
            else if (!(state == "Delivered" && delivery.State == "ReadyToEject" && delivery.EjectAuthorized) &&
                     !(state == "NeedsReview" && delivery.State is ("Writing" or "ReadyToEject")))
                return Results.Conflict();

            await using var update = connection.Command(tx, "UPDATE delivery SET state=$2 WHERE id=$1", job, state);
            await update.ExecuteNonQueryAsync(ct);
            if (state is "Delivered" or "NeedsReview")
            {
                await using var apply = connection.Command(tx, """
                    WITH media AS (
                        UPDATE media_binding SET state=$2,checkout_id=$1 WHERE id=$3 RETURNING id
                    )
                    UPDATE export_request SET status=$4 WHERE id=$5 AND EXISTS (SELECT 1 FROM media)
                    """, job, state == "Delivered" ? "CheckedOut" : "NeedsReview",
                    delivery.BindingId, state, delivery.RequestId);
                await apply.ExecuteNonQueryAsync(ct);
            }
            await AuditAsync(connection, tx, job, state, ct);
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<bool> AuthorizeOperationAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        DeliveryRow delivery, Guid job, string action, bool canceled, CancellationToken ct)
    {
        var write = action == "BeginWrite";
        if (delivery.State != (write ? "Writing" : "ReadyToEject")) return false;
        // 写入授权只颁发一次。弹出授权允许重试，由介质组件根据同一任务返回实际结果。
        if (write && delivery.PhysicalWriteStarted) return false;
        if (!write && delivery.EjectAuthorized) return true;
        if (canceled) return false;

        await using var grant = connection.Command(tx, write
            ? "UPDATE delivery SET physical_write_started_at=clock_timestamp() WHERE id=$1"
            : "UPDATE delivery SET eject_authorized_at=clock_timestamp() WHERE id=$1", job);
        await grant.ExecuteNonQueryAsync(ct);
        await AuditAsync(connection, tx, job, action, ct);
        return true;
    }

    private static async Task ReleaseBeforeWriteAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        DeliveryRow delivery, Guid job, bool canceled, CancellationToken ct)
    {
        await using var release = connection.Command(tx, """
            WITH closed AS (
                UPDATE delivery SET state='Canceled' WHERE id=$1 RETURNING id
            ), freed AS (
                UPDATE media_binding SET state='Available' WHERE id=$2 AND state='Writing'
                RETURNING id
            )
            UPDATE export_request SET status=$3 WHERE id=$4 AND status='Exporting'
                AND EXISTS (SELECT 1 FROM closed) AND EXISTS (SELECT 1 FROM freed)
            """, job, delivery.BindingId, canceled ? "Canceled" : "Approved", delivery.RequestId);
        if (await release.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("写入前释放的作业状态不一致。");
        await AuditAsync(connection, tx, job, canceled ? "Cancel" : "ReleasedBeforeWrite", ct);
    }

    internal async Task<IResult> ReturnAsync(StationIdentity station, Guid job, ReturnEvent input, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (!await LockStationAsync(connection, tx, station, ct)) return Results.StatusCode(403);
        var delivery = await ReadDeliveryForReturnAsync(connection, tx, job, ct);
        if (delivery is not { State: "Delivered" } || delivery.BindingId != input.BindingId)
            return Results.NotFound();

        if (input.Action == "Begin")
        {
            await using var begin = connection.Command(tx, """
                WITH changed AS (
                    UPDATE media_binding SET state='Cleaning', station_id=$5 WHERE id=$1 AND checkout_id=$2 AND state='CheckedOut'
                    AND upper(device_instance COLLATE "C")=upper($3 COLLATE "C") AND hardware_serial=$4
                    RETURNING id
                )
                INSERT INTO media_return(id) SELECT $2 FROM changed
                """, input.BindingId, job, input.DeviceInstanceId, input.HardwareSerial, station.Id);
            if (await begin.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("当前盘或借出周期无法进入清理。");
        }
        else if (input.Action is "Cleaned" or "Failed")
        {
            bool success = input.Action == "Cleaned";
            await using var finish = connection.Command(tx, """
                WITH changed AS (
                    UPDATE media_return SET completed_at=clock_timestamp(),succeeded=$3
                    WHERE id=$2 AND completed_at IS NULL RETURNING id
                )
                UPDATE media_binding SET state=CASE WHEN $3 THEN 'Available' ELSE 'NeedsReview' END,
                    checkout_id=CASE WHEN $3 THEN NULL ELSE $2 END
                WHERE id=$1 AND checkout_id=$2 AND state='Cleaning' AND EXISTS (SELECT 1 FROM changed)
                """, input.BindingId, job, success);
            if (await finish.ExecuteNonQueryAsync(ct) != 1)
            {
                await using var completed = connection.Command(tx, "SELECT succeeded FROM media_return WHERE id=$1", job);
                return await completed.ExecuteScalarAsync(ct) is bool previous && previous == success
                    ? Results.NoContent() : Results.Conflict();
            }
        }
        else return Results.BadRequest();

        await AuditAsync(connection, tx, job, "Return" + input.Action, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<bool> LockStationAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        StationIdentity station, CancellationToken ct)
    {
        await using var command = connection.Command(tx,
            "SELECT 1 FROM station WHERE id=$1 AND certificate_sha256=$2 AND enabled FOR UPDATE", station.Id, station.Fingerprint);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<DeliveryRow?> ReadDeliveryForReturnAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid job, CancellationToken ct)
    {
        await using var command = connection.Command(tx,
            """
            SELECT request_id,binding_id,state,physical_write_started_at IS NOT NULL,eject_authorized_at IS NOT NULL
            FROM delivery WHERE id=$1 FOR UPDATE
            """, job);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4))
            : null;
    }

    private static async Task<DeliveryRow?> ReadDeliveryAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        StationIdentity station, Guid job, CancellationToken ct)
    {
        await using var command = connection.Command(tx,
            """
            SELECT request_id,binding_id,state,physical_write_started_at IS NOT NULL,eject_authorized_at IS NOT NULL
            FROM delivery WHERE id=$1 AND station_id=$2 FOR UPDATE
            """, job, station.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetBoolean(3), reader.GetBoolean(4))
            : null;
    }

    private static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid job, string action, CancellationToken ct)
    {
        await using var command = connection.Command(tx, """
            INSERT INTO workflow_audit(request_id,actor_id,delivery_id,action)
            SELECT request_id,actor_id,id,$2 FROM delivery WHERE id=$1
            """, job, action);
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record DeliveryRow(Guid RequestId, Guid BindingId, string State, bool PhysicalWriteStarted, bool EjectAuthorized);
    private sealed record BatchJob(Guid JobId, Guid RequestId, string Number, IReadOnlyList<DeliveryFile> Files);
}
