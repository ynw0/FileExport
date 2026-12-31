using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace FileExport.Server;

internal sealed class ScanWorker(NpgsqlDataSource database, RequestFiles files, DocumentTools tools, ILogger<ScanWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount / 2, 1, 3)).Select(_ => RunQueueAsync(ct)));

    private async Task RunQueueAsync(CancellationToken ct)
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

    internal async Task<bool> ProcessAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // 只锁定待检文件，同一申请可以由多个工作线程分担。
        (Guid File, Guid Version)? obsolete = null;
        await using var lookup = connection.Command(transaction, """
            SELECT f.id,f.storage_id,f.file_name,f.sha256,f.preview_key,r.id
            FROM request_file f JOIN export_request r ON f.request_id=r.id
            WHERE r.status='Scanning' AND f.scan_status='Pending'
            ORDER BY r.created_at,f.id LIMIT 1 FOR UPDATE OF f SKIP LOCKED
            """);
        Guid request;
        LiveProgress? live = null;
        await using var reader = await lookup.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return false;
        request = reader.GetGuid(5);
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
            var names = new FindingCollector(options.Keywords);
            ContentInspection.AddMatches(fileName, "文件名", names);
            int fileTimeout = options.FileTimeoutSeconds;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(fileTimeout));
            live = new LiveProgress(database, file);
            await live.Reset(deadline.Token);
            try
            {
                if (!File.Exists(original))
                    scan = new("", names, "原件不存在，请联系管理员核对文件库。");
                else
                {
                    await using var payload = File.OpenRead(original);
                    await live.Report(2, "正在校验原件");
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(payload, deadline.Token));
                    await live.Report(6, "正在解析文件内容");
                    // 预留校验与结果落库阶段，文件事务提交后才显示 100%。
                    scan = actual == digest ? await ContentInspection.ScanAsync(original, fileName, directory, activeTools, deadline.Token,
                        report: (percent, detail) => live.Report(6 + percent * 92 / 100, detail))
                        : new("", names, "原件完整性核验失败。");
                }
                deadline.Token.ThrowIfCancellationRequested();
                await live.Report(99, "正在保存检测结果");
                if (scan.IncompleteReason is null || scan.Pages > 0 || scan.HasArchive || scan.Preview.Length > 0)
                    await File.WriteAllTextAsync(files.Preview(file, key), scan.Preview, deadline.Token);
                else
                    RemoveUncommittedPreview(file, key, directory);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                logger.LogWarning("文件检测超过整体时限。申请 {RequestId}，文件 {FileId}", request, file);
                scan = new("", names, $"文件检测超过整体时限（{fileTimeout} 秒），请联系管理员检查检测组件或调整检测设置后重试。");
                RemoveUncommittedPreview(file, key, directory);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                logger.LogError("文件检测失败。申请 {RequestId}，文件 {FileId}，异常类型：{ErrorType}", request, file, error.GetType().Name);
                scan = new("", names, "文件检测或预览保存失败，请联系管理员查看检测服务日志后重试。");
                RemoveUncommittedPreview(file, key, directory);
            }
            await using var update = connection.Command(transaction, """
                UPDATE request_file SET scan_status=$2, findings=$3::jsonb,
                scan_message=NULLIF($4,''),preview_key=CASE WHEN $8 THEN $5 ELSE NULL END,
                preview_pages=$6,rule_version=$7 WHERE id=$1
                """, file, scan.IncompleteReason is null ? "Complete" : "Incomplete",
                JsonSerializer.Serialize(scan.Findings), string.Join("\n", new[] { scan.IncompleteReason, scan.Advisory }.Where(message => !string.IsNullOrWhiteSpace(message))), key, scan.Pages,
                options.RuleVersion, scan.HasArchive || scan.Preview.Length > 0 || scan.Pages > 0 || scan.IncompleteReason is null);
            await update.ExecuteNonQueryAsync(ct);
            logger.LogInformation("检测结果已写入事务。申请 {RequestId}，文件 {FileId}，状态 {Status}，预览页数 {Pages}",
                request, file, scan.IncompleteReason is null ? "Complete" : "Incomplete", scan.Pages);
        }

        await reader.DisposeAsync();
        // 先串行取得申请锁，再用新快照判断是否为最后一个完成的文件。
        await using var gate = connection.Command(transaction,
            "SELECT id FROM export_request WHERE id=$1 FOR UPDATE", request);
        await gate.ExecuteScalarAsync(ct);
        await using var finish = connection.Command(transaction, """
            WITH changed AS (
                UPDATE export_request r SET status='Review'
                WHERE r.id=$1 AND r.status='Scanning' AND NOT EXISTS (
                    SELECT 1 FROM request_file f WHERE f.request_id=r.id AND f.scan_status='Pending')
                RETURNING id,status,reviewer_id
            ), notices AS (
                INSERT INTO approval_notification(request_id,user_id,kind)
                SELECT id,reviewer_id,status FROM changed
            )
            INSERT INTO workflow_audit(request_id,action) SELECT id,status FROM changed
            """, request);
        await finish.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        if (live is not null) await live.Clear();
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
