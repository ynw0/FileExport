using Npgsql;

namespace FileExport.Server;

internal sealed class FileRetentionWorker(NpgsqlDataSource database, RequestFiles files,
    int defaultRetention, ILogger<FileRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await MarkExpiredAsync(ct);
                for (int count = 0; count < 20 && await PurgeOneAsync(ct); count++) { }
            }
            catch (PostgresException error) when (!ct.IsCancellationRequested)
            {
                logger.LogError("到期文件清理数据库操作失败，将在下一轮重试。SQLSTATE：{SqlState}", error.SqlState);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("到期文件清理未完成，将在下一轮重试。异常类型：{ErrorType}", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal async Task MarkExpiredAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var settings = connection.Command(null, "SELECT retention_days FROM system_settings WHERE id=1");
        var configured = await settings.ExecuteScalarAsync(ct);
        var days = configured is int value ? value : defaultRetention;
        if (days == 0) return;
        await using var command = connection.Command(null, """
            WITH eligible AS (
                SELECT r.id FROM export_request r JOIN LATERAL (
                    SELECT max(occurred_at) ended_at FROM workflow_audit WHERE request_id=r.id
                        AND action IN ('Cancel','Reject','Delivered')
                ) a ON true
                WHERE r.status IN ('Canceled','Rejected','Delivered') AND r.purge_started_at IS NULL
                  AND a.ended_at < clock_timestamp() - $1::interval
                  AND (r.status<>'Delivered' OR EXISTS (
                      SELECT 1 FROM delivery d JOIN media_binding b ON b.id=d.binding_id
                      LEFT JOIN media_return m ON m.id=d.id
                      WHERE d.request_id=r.id AND (m.succeeded OR b.released_at IS NOT NULL)
                  ))
                ORDER BY a.ended_at,r.id LIMIT 100 FOR UPDATE OF r SKIP LOCKED
            )
            UPDATE export_request SET purge_started_at=clock_timestamp()
            WHERE id IN (SELECT id FROM eligible)
            """, TimeSpan.FromDays(days));
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<bool> PurgeOneAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var next = connection.Command(tx, """
            SELECT id FROM export_request WHERE purge_started_at IS NOT NULL AND content_purged_at IS NULL
                AND (purge_retry_at IS NULL OR purge_retry_at<=now())
            ORDER BY purge_started_at,id LIMIT 1 FOR UPDATE SKIP LOCKED
            """);
        if (await next.ExecuteScalarAsync(ct) is not Guid requestId) return false;

        await using var query = connection.Command(tx, """
            SELECT id,storage_id,preview_key,preview_pages FROM request_file WHERE request_id=$1
            """, requestId);
        var payloads = new List<Payload>();
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                payloads.Add(new(reader.GetGuid(0), reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetInt32(3)));

        // 清理按数据库记录的键逐件执行。部分成功后可重新执行，审计和文件摘要仍保留。
        try
        {
            foreach (var file in payloads)
            {
                ct.ThrowIfCancellationRequested();
                File.Delete(files.Original(file.StorageId));
                if (file.PreviewId is not Guid preview) continue;
                File.Delete(files.Preview(file.FileId, preview));
                var directory = files.PreviewPages(file.FileId, preview);
                if (!Directory.Exists(directory)) continue;
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("申请 {RequestId} 的已到期文件清理未完成，稍后重试。异常类型 {ErrorType}",
                requestId, error.GetType().Name);
            await using var defer = connection.Command(tx, """
                UPDATE export_request SET purge_retry_at=now()+interval '15 minutes' WHERE id=$1
                """, requestId);
            await defer.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }

        await using var finish = connection.Command(tx, """
            WITH completed AS (
                UPDATE export_request SET content_purged_at=clock_timestamp(),purge_retry_at=NULL
                WHERE id=$1 RETURNING id
            )
            INSERT INTO workflow_audit(request_id,action) SELECT id,'FileContentPurged' FROM completed
            """, requestId);
        await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private sealed record Payload(Guid FileId, Guid StorageId, Guid? PreviewId, int Pages);
}
