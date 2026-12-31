using Npgsql;

namespace FileExport.Server;

internal sealed class RequestStore(NpgsqlDataSource database, RequestFiles files)
{
    internal async Task<IResult> ScanHealthAsync(Actor actor, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        await using var command = database.CreateCommand("""
            SELECT EXISTS (SELECT 1 FROM service_heartbeat WHERE name='Scan'
                AND seen_at > clock_timestamp()-interval '60 seconds')
            """);
        return Results.Ok(new { online = await command.ExecuteScalarAsync(ct) is true });
    }

    internal async Task<IResult> ReviewersAsync(Actor actor, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT u.id,u.login,COALESCE(u.full_name,u.login),
                u.last_seen_at IS NOT NULL AND u.last_seen_at > clock_timestamp()-interval '60 seconds'
            FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.enabled AND r.role='Approver' ORDER BY u.login
            """);
        var result = new List<Reviewer>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        return Results.Ok(result);
    }

    internal async Task<IResult> CreateAsync(Actor actor, NewRequest input, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        if (input.Id == Guid.Empty || input.ReviewerId == Guid.Empty ||
            input.SupersedesId == input.Id || input.SupersedesId == Guid.Empty ||
            string.IsNullOrWhiteSpace(input.Recipient) || input.Recipient.Length > 256 ||
            string.IsNullOrWhiteSpace(input.Purpose) || input.Purpose.Length > 2000)
            return Results.BadRequest("请填写接收方、用途和审批人。");

        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (input.SupersedesId is Guid previousId)
        {
            // 与提交、审批和领取竞争同一旧版本。旧审批只能在新版本创建成功后一并撤销。
            await using var previous = connection.Command(tx, """
                SELECT status FROM export_request WHERE id=$1 AND requester_id=$2 FOR UPDATE
                """, previousId, actor.Id);
            var state = await previous.ExecuteScalarAsync(ct) as string;
            if (state is null) return Results.NotFound();
            if (state is "Exporting" or "Delivered" or "NeedsReview")
                return Results.Conflict("原申请已领取或待核对，不能改版。");
        }

        await using var command = connection.Command(tx, """
            INSERT INTO export_request(id,requester_id,reviewer_id,recipient,purpose,status,supersedes_id)
            SELECT $1,$2,u.id,$4,$5,'Draft',NULLIF($6::uuid,'00000000-0000-0000-0000-000000000000')
            FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$3 AND u.enabled AND r.role='Approver'
            ON CONFLICT DO NOTHING
            """, input.Id, actor.Id, input.ReviewerId, input.Recipient.Trim(), input.Purpose.Trim(),
            input.SupersedesId ?? Guid.Empty);
        if (await command.ExecuteNonQueryAsync(ct) == 1)
        {
            if (input.SupersedesId is Guid replacedId)
            {
                await using var retire = connection.Command(tx, """
                    UPDATE export_request SET status='Canceled' WHERE id=$1
                        AND status IN ('Draft','Scanning','Review','Approved')
                    """, replacedId);
                if (await retire.ExecuteNonQueryAsync(ct) == 1)
                    await AuditAsync(connection, tx, replacedId, actor.Id, "Cancel", ct);
                await AuditAsync(connection, tx, input.Id, actor.Id, "RevisionCreated", ct);
            }
            await tx.CommitAsync(ct);
            return Results.Ok(input.Id);
        }
        await using var existing = connection.Command(tx, """
            SELECT 1 FROM export_request WHERE id=$1 AND requester_id=$2 AND reviewer_id=$3
              AND recipient=$4 AND purpose=$5 AND status='Draft'
              AND supersedes_id IS NOT DISTINCT FROM NULLIF($6::uuid,'00000000-0000-0000-0000-000000000000')
            """, input.Id, actor.Id, input.ReviewerId, input.Recipient.Trim(), input.Purpose.Trim(),
            input.SupersedesId ?? Guid.Empty);
        return await existing.ExecuteScalarAsync(ct) is null
            ? Results.Conflict("审批人不可用或申请编号已被占用。") : Results.Ok(input.Id);
    }

    internal async Task<IResult> UploadAsync(Actor actor, Guid requestId, Guid fileId, string name,
        Stream stream, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        if (fileId == Guid.Empty || !RequestFiles.ValidName(name)) return Results.BadRequest("文件名不合法。");

        await using (var connection = await database.OpenConnectionAsync(ct))
        {
            var rejection = await CheckDraftUploadAsync(connection, null, actor.Id, requestId, fileId, name, ct);
            if (rejection is not null) return rejection;
        }

        // 长时间接收文件时不占用数据库连接。提交前重新核对申请，避免和审批或撤销交叉。
        var storageId = Guid.NewGuid();
        (long Length, string Digest) saved;
        try { saved = await files.SaveAsync(storageId, stream, ct); }
        catch (InvalidDataException error) { return Results.BadRequest(error.Message); }

        var commitStarted = false;
        try
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var rejection = await CheckDraftUploadAsync(connection, transaction, actor.Id, requestId, fileId, name, ct);
            if (rejection is not null) return rejection;
            await using var insert = connection.Command(transaction, """
                INSERT INTO request_file(id,request_id,file_name,length,sha256,storage_id)
                VALUES ($1,$2,$3,$4,$5,$6)
                """, fileId, requestId, name, saved.Length, saved.Digest, storageId);
            await insert.ExecuteNonQueryAsync(ct);
            // 提交结果不明确时保留原件，按数据库记录对账。
            commitStarted = true;
            await transaction.CommitAsync(ct);
            return Results.Ok(fileId);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Conflict("文件编号或名称已被占用。");
        }
        finally
        {
            if (!commitStarted) File.Delete(files.Original(storageId));
        }
    }

    private static async Task<IResult?> CheckDraftUploadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid actorId, Guid requestId, Guid fileId, string name, CancellationToken ct)
    {
        await using var request = connection.Command(transaction, """
            SELECT 1 FROM export_request WHERE id=$1 AND requester_id=$2 AND status='Draft'
            """, requestId, actorId);
        if (transaction is not null) request.CommandText += " FOR UPDATE";
        if (await request.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        await using var existing = connection.Command(transaction, """
            SELECT id,file_name FROM request_file WHERE request_id=$1
            """, requestId);
        int count = 0;
        await using var reader = await existing.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetGuid(0) == fileId && reader.GetString(1) == name) return Results.Ok(fileId);
            if (string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase))
                return Results.Conflict("同一申请不能包含同名文件。");
            count++;
        }
        return count >= 20 ? Results.BadRequest("单次申请最多上传 20 个文件。") : null;
    }

    internal async Task<IResult> ChangeAsync(Actor actor, Guid id, string action, string? message, CancellationToken ct)
    {
        bool reviewer = action is "Approve" or "Reject";
        if (!actor.Has(reviewer ? "Approver" : "Applicant")) return Results.StatusCode(403);
        if (message?.Length > 2000)
            return Results.BadRequest("审批意见限 2000 字。");

        string sql = action switch
        {
            "Submit" => """
                UPDATE export_request SET status='Scanning' WHERE id=$1 AND requester_id=$2 AND status='Draft'
                  AND EXISTS (SELECT 1 FROM request_file WHERE request_id=$1)
                """,
            _ => """
                UPDATE export_request SET status=$3,decision_message=$4,decided_at=clock_timestamp(),
                    signer_name=(SELECT COALESCE(full_name,login) FROM app_user WHERE id=$2)
                WHERE id=$1 AND reviewer_id=$2 AND status='Review'
                """
        };
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = reviewer
            ? connection.Command(transaction, sql, id, actor.Id, action == "Approve" ? "Approved" : "Rejected", string.IsNullOrWhiteSpace(message) ? (action == "Approve" ? "同意外发" : "驳回申请") : message.Trim())
            : connection.Command(transaction, sql, id, actor.Id);
        if (await command.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict("当前用户或状态不允许此操作。");
        await AuditAsync(connection, transaction, id, actor.Id, action, ct);
        if (reviewer)
        {
            // 决定和通知同时提交，避免客户端离线期间错过审批结果。
            await using var notice = connection.Command(transaction, """
                INSERT INTO approval_notification(request_id,user_id,kind)
                SELECT id,requester_id,status FROM export_request WHERE id=$1
                ON CONFLICT(request_id) DO UPDATE SET user_id=EXCLUDED.user_id,kind=EXCLUDED.kind,created_at=clock_timestamp(),read_at=NULL
                """, id);
            await notice.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return Results.NoContent();
    }

    internal async Task<IResult> CancelAsync(Actor actor, Guid id, CancellationToken ct)
    {
        if (!actor.Has("Applicant")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var current = connection.Command(tx, """
            SELECT status,cancel_requested_at IS NOT NULL FROM export_request
            WHERE id=$1 AND requester_id=$2 FOR UPDATE
            """, id, actor.Id);
        await using var reader = await current.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();
        var state = reader.GetString(0);
        var requested = reader.GetBoolean(1);
        await reader.DisposeAsync();
        if (state == "Canceled") return Results.NoContent();
        if (state is not ("Draft" or "Scanning" or "Review" or "Approved" or "Exporting"))
            return Results.Conflict("申请已交付或进入异常核对。");

        if (!requested)
        {
            bool exporting = state == "Exporting";
            await using var update = connection.Command(tx, exporting
                ? "UPDATE export_request SET cancel_requested_at=clock_timestamp() WHERE id=$1"
                : "UPDATE export_request SET status='Canceled' WHERE id=$1", id);
            await update.ExecuteNonQueryAsync(ct);
            await AuditAsync(connection, tx, id, actor.Id, exporting ? "CancelRequested" : "Cancel", ct);
            await tx.CommitAsync(ct);
        }
        return state == "Exporting" ? Results.Accepted() : Results.NoContent();
    }

    internal async Task<IResult> ListAsync(Actor actor, bool review, CancellationToken ct)
    {
        if (!actor.Has(review ? "Approver" : "Applicant")) return Results.StatusCode(403);
        var predicate = review ? "r.reviewer_id=$1 AND r.status IN ('Review','Approved','Rejected','Exporting','Delivered','NeedsReview')"
            : "r.requester_id=$1";
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, $"""
            WITH selected AS (
                SELECT r.* FROM export_request r WHERE {predicate}
                ORDER BY CASE WHEN r.status='Review' AND {review.ToString().ToLowerInvariant()} THEN 0 ELSE 1 END,
                         r.created_at DESC, r.id LIMIT 100
            )
            SELECT r.id,owner.login,reviewer.login,r.recipient,r.purpose,r.status,r.decision_message,r.created_at,
                   f.id,f.file_name,f.length,f.scan_status,f.scan_message,f.findings::text,f.preview_pages,
                   r.supersedes_id,r.cancel_requested_at,f.preview_key,r.request_number,r.signer_name,r.decided_at,
                   coalesce(p.percent,0)::int, coalesce(p.detail,'')
            FROM selected r JOIN app_user owner ON owner.id=r.requester_id
              JOIN app_user reviewer ON reviewer.id=r.reviewer_id LEFT JOIN request_file f ON f.request_id=r.id
              LEFT JOIN scan_live_progress p ON p.file_id=f.id
            ORDER BY r.created_at DESC,r.id,f.file_name
            """, actor.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<RequestView>();
        List<RequestFileView>? items = null;
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            if (result.Count == 0 || result[^1].Id != id)
            {
                items = [];
                result.Add(new(id, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), OptionalText(reader, 6), reader.GetDateTime(7), items,
                    reader.IsDBNull(15) ? null : reader.GetGuid(15),
                    reader.IsDBNull(16) ? null : reader.GetDateTime(16), reader.GetString(18), OptionalText(reader,19),
                    reader.IsDBNull(20) ? null : reader.GetDateTime(20)));
            }
            if (!reader.IsDBNull(8)) items!.Add(new(reader.GetGuid(8), reader.GetString(9), reader.GetInt64(10),
                reader.GetString(11), OptionalText(reader, 12), OptionalText(reader, 13), reader.GetInt32(14), !reader.IsDBNull(17),
                reader.GetInt32(21), reader.GetString(22) is { Length: > 0 } detail ? detail : null));
        }
        return Results.Ok(result);
    }

    internal async Task<IResult> PreviewAsync(Actor actor, Guid id, Guid fileId, int? page, CancellationToken ct, string? member = null, bool catalog = false, bool sheets = false)
    {
        if (!actor.Has("Approver")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT f.preview_key,f.preview_pages,f.file_name,r.purge_started_at FROM request_file f
              JOIN export_request r ON r.id=f.request_id
            WHERE r.id=$1 AND f.id=$2 AND r.reviewer_id=$3 AND f.scan_status IN ('Complete','Incomplete')
              AND r.status IN ('Review','Approved','Rejected','Exporting','Delivered','NeedsReview')
            """, id, fileId, actor.Id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0)) return Results.NotFound();
        if (!reader.IsDBNull(3)) return Results.StatusCode(410);
        var key = reader.GetGuid(0);
        string directory = files.PreviewPages(fileId, key);
        string name = reader.GetString(2);
        int pages = reader.GetInt32(1);
        string text = files.Preview(fileId, key);
        if (!string.IsNullOrEmpty(member))
        {
            var resolved = ArchivePreview.Resolve(directory, member);
            if (resolved is null) return Results.NotFound();
            directory = resolved.Value.Directory;
            name = resolved.Value.Member.Name;
            pages = resolved.Value.Member.Pages;
            text = Path.Combine(directory, "text.txt");
        }
        if (catalog) return OpenPreview(ArchivePreview.CatalogPath(directory), "application/json");
        if (sheets) return OpenPreview(WorkbookPreview.PathFor(directory),"application/json");
        if (page is null) return OpenPreview(text, "text/plain; charset=utf-8");
        if (page.Value < 1 || page.Value > pages) return Results.NotFound();
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return OpenPreview(Path.Combine(directory, $"{page.Value}.image"),
            extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".bmp" => "image/bmp", _ => "image/png" });
    }

    internal async Task<IResult> DownloadAsync(Actor actor, Guid id, Guid fileId, CancellationToken ct)
    {
        if (!actor.Has("Approver")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var query = connection.Command(tx, """
            SELECT f.storage_id, f.file_name, f.length
            FROM export_request r JOIN request_file f ON f.request_id=r.id
            WHERE r.id=$1 AND f.id=$2 AND r.reviewer_id=$3 AND r.status='Review'
              AND r.purge_started_at IS NULL FOR SHARE OF r
            """, id, fileId, actor.Id);
        await using var reader = await query.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();
        var path = files.Original(reader.GetGuid(0));
        var name = reader.GetString(1);
        var length = reader.GetInt64(2);
        await reader.DisposeAsync();
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return Results.NotFound(); }
        try
        {
            if (stream.Length != length) throw new InvalidDataException("原件长度与申请记录不符。");
            // 记录下载授权，传输交给 HTTP 响应流，避免大文件占用数据库事务。
            await using var audit = connection.Command(tx, """
                INSERT INTO workflow_audit(request_id,actor_id,action,file_id) VALUES($1,$2,'ReviewDownload',$3)
                """, id, actor.Id, fileId);
            await audit.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.File(stream, "application/octet-stream", name);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static IResult OpenPreview(string path, string contentType)
    {
        // 已打开的预览可正常读完，同时允许留存任务移除过期路径。
        try { return Results.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), contentType); }
        catch (FileNotFoundException) { return Results.NotFound(); }
        catch (DirectoryNotFoundException) { return Results.NotFound(); }
    }

    internal static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid requestId, Guid actorId, string action, CancellationToken ct)
    {
        await using var audit = connection.Command(transaction, """
            INSERT INTO workflow_audit(request_id,actor_id,action) VALUES ($1,$2,$3)
            """, requestId, actorId, action);
        await audit.ExecuteNonQueryAsync(ct);
    }

    private static string? OptionalText(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetString(column);
}
