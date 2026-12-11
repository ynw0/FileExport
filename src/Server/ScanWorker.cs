using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace FileExport.Server;

internal sealed class ScanWorker(NpgsqlDataSource database, RequestFiles files, DocumentTools tools, ILogger<ScanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await ProcessAsync(ct)) await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (PostgresException error) when (!ct.IsCancellationRequested)
            {
                // SQLSTATE is safe diagnostic metadata. Do not log database error detail,
                // which can contain filenames, extracted text or query parameters.
                logger.LogError("文件检测数据库事务失败，将重试。SQLSTATE：{SqlState}", error.SqlState);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                logger.LogError("文件检测事务失败，将重试。异常类型：{ErrorType}", error.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private void RemoveUncommittedPreview(Guid file, Guid key, string directory)
    {
        try
        {
            File.Delete(files.Preview(file, key));
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("未能清理未提交的预览。文件 {FileId}，异常类型：{ErrorType}", file, error.GetType().Name);
        }
    }

    private async Task<bool> ProcessAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // 每次独占一个申请并扫描一个文件，进程退出时事务回滚，文件仍可重试。
        await using var next = connection.Command(transaction, """
            SELECT id FROM export_request WHERE status='Scanning' ORDER BY created_at
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """);
        if (await next.ExecuteScalarAsync(ct) is not Guid request) return false;
        (Guid File, Guid Version)? obsolete = null;
        await using var lookup = connection.Command(transaction, """
            SELECT id,storage_id,file_name,sha256,preview_key FROM request_file
            WHERE request_id=$1 AND scan_status='Pending' ORDER BY id LIMIT 1
            """, request);
        await using var reader = await lookup.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var file = reader.GetGuid(0);
            var original = files.Original(reader.GetGuid(1));
            var fileName = reader.GetString(2);
            var digest = reader.GetString(3);
            if (!reader.IsDBNull(4)) obsolete=(file,reader.GetGuid(4));
            await reader.DisposeAsync();
            var options = await ScanOptions.ReadAsync(connection,transaction,ct);
            var activeTools = tools.WithOptions(options);
            var key = Guid.NewGuid();
            var directory = files.PreviewPages(file, key);
            logger.LogInformation("开始检测。申请 {RequestId}，文件 {FileId}", request, file);
            Inspection scan;
            int fileTimeout = Math.Clamp(options.TimeoutSeconds * 20, 300, 3600);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(fileTimeout));
            try
            {
                if (!File.Exists(original))
                    scan = new("", [], "原件不存在，请联系管理员核对文件库。");
                else
                {
                    await using var payload = File.OpenRead(original);
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(payload, deadline.Token));
                    scan = actual == digest ? await ContentInspection.ScanAsync(original, fileName, directory, activeTools, deadline.Token)
                        : new("", [], "原件完整性核验失败。");
                }
                deadline.Token.ThrowIfCancellationRequested();
                if (scan.IncompleteReason is null || scan.Pages > 0 || scan.HasArchive || scan.Preview.Length > 0)
                    await File.WriteAllTextAsync(files.Preview(file, key), scan.Preview, deadline.Token);
                else
                    RemoveUncommittedPreview(file, key, directory);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                logger.LogWarning("文件检测超过整体时限。申请 {RequestId}，文件 {FileId}", request, file);
                scan = new("", [], $"文件检测超过整体时限（{fileTimeout} 秒），请联系管理员检查检测组件或调整检测设置后重试。");
                RemoveUncommittedPreview(file, key, directory);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                logger.LogError("文件检测失败。申请 {RequestId}，文件 {FileId}，异常类型：{ErrorType}", request, file, error.GetType().Name);
                scan = new("", [], "文件检测或预览保存失败，请联系管理员查看检测服务日志后重试。");
                RemoveUncommittedPreview(file, key, directory);
            }
            await using var update = connection.Command(transaction, """
                UPDATE request_file SET scan_status=$2, findings=$3::jsonb,
                scan_message=NULLIF($4,''),preview_key=CASE WHEN $2='Complete' OR $6>0 OR $8 THEN $5 ELSE NULL END,
                preview_pages=$6,rule_version=$7 WHERE id=$1
                """, file, scan.IncompleteReason is null ? "Complete" : "Incomplete",
                JsonSerializer.Serialize(scan.Findings), scan.IncompleteReason ?? "", key, scan.Pages,
                options.RuleVersion, scan.HasArchive || scan.Preview.Length > 0);
            await update.ExecuteNonQueryAsync(ct);
            logger.LogInformation("检测结果已写入事务。申请 {RequestId}，文件 {FileId}，状态 {Status}，预览页数 {Pages}",
                request, file, scan.IncompleteReason is null ? "Complete" : "Incomplete", scan.Pages);
        }

        await reader.DisposeAsync();
        // Submit removes the previous ScanBlocked notification in the same
        // transaction that changes the request to Scanning. This transaction
        // exclusively locks the request and creates a new notice only once.
        // A plain INSERT needs no additional scanner privileges on notifications.
        await using var finish = connection.Command(transaction, """
            WITH changed AS (
                UPDATE export_request r SET status=CASE WHEN EXISTS (
                    SELECT 1 FROM request_file f WHERE f.request_id=r.id AND f.scan_status='Incomplete'
                ) THEN 'ScanBlocked' ELSE 'Review' END
                WHERE r.id=$1 AND NOT EXISTS (
                    SELECT 1 FROM request_file f WHERE f.request_id=r.id AND f.scan_status='Pending')
                RETURNING id,status,requester_id
            ), notices AS (
                INSERT INTO approval_notification(request_id,user_id,kind)
                SELECT id,requester_id,status FROM changed WHERE status='ScanBlocked'
 
            )
            INSERT INTO workflow_audit(request_id,action) SELECT id,status FROM changed
            """, request);
        await finish.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation("检测事务已提交。申请 {RequestId}", request);
        if (obsolete is { } old)
        {
            try
            {
                File.Delete(files.Preview(old.File,old.Version));
                var oldDirectory=files.PreviewPages(old.File,old.Version);
                if (Directory.Exists(oldDirectory)) Directory.Delete(oldDirectory,recursive:true);
            }
            catch (IOException) { /* New preview is committed; old files can be cleaned later. */ }
            catch (UnauthorizedAccessException) { }
        }
        return true;
    }
}
