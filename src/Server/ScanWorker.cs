using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace FileExport.Server;

internal sealed class ScanWorker(NpgsqlDataSource database, RequestFiles files, DocumentTools tools,
    ILogger<ScanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!await ProcessAsync(ct)) await Task.Delay(TimeSpan.FromSeconds(2), ct);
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
        await using var lookup = connection.Command(transaction, """
            SELECT id,storage_id,file_name,sha256 FROM request_file
            WHERE request_id=$1 AND scan_status='Pending' ORDER BY id LIMIT 1
            """, request);
        await using var reader = await lookup.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var file = reader.GetGuid(0);
            var original = files.Original(reader.GetGuid(1));
            var fileName = reader.GetString(2);
            var digest = reader.GetString(3);
            await reader.DisposeAsync();
            var key = Guid.NewGuid();
            var directory = files.PreviewPages(file, key);
            var textPath = files.Preview(file, key);
            var scan = await InspectAsync(original, fileName, digest, directory, ct);
            bool hasPreview = scan.Preview.Length > 0 || scan.Pages > 0;
            if (hasPreview)
            {
                try { await File.WriteAllTextAsync(textPath, scan.Preview, ct); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    hasPreview = false;
                    scan = scan with { Pages = 0, IncompleteReason = scan.IncompleteReason ?? "无法保存检测预览。" };
                }
            }
            try
            {
                if (!hasPreview) File.Delete(textPath);
                if (scan.Pages == 0 && (!scan.HasMembers || !hasPreview) && Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("文件 {FileId} 的未发布预览清理失败。异常类型 {ErrorType}", file, error.GetType().Name);
            }
            await using var update = connection.Command(transaction, """
                UPDATE request_file SET scan_status=$2, findings=$3::jsonb,
                scan_message=NULLIF($4,''),preview_key=CASE WHEN $8 THEN $5 ELSE NULL END,
                preview_pages=$6,rule_version=$7 WHERE id=$1
                """, file, scan.IncompleteReason is null ? "Complete" : "Incomplete",
                JsonSerializer.Serialize(scan.Findings), scan.IncompleteReason ?? "", key, scan.Pages,
                ContentInspection.RuleVersion, hasPreview);
            await update.ExecuteNonQueryAsync(ct);
        }

        await reader.DisposeAsync();
        await using var finish = connection.Command(transaction, """
            WITH changed AS (
                UPDATE export_request r SET status='Review'
                WHERE r.id=$1 AND NOT EXISTS (
                    SELECT 1 FROM request_file f WHERE f.request_id=r.id AND f.scan_status='Pending')
                RETURNING id,status
            )
            INSERT INTO workflow_audit(request_id,action) SELECT id,status FROM changed
            """, request);
        await finish.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task<Inspection> InspectAsync(string original, string name, string digest, string directory, CancellationToken ct)
    {
        try
        {
            await using var payload = File.OpenRead(original);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(payload, ct));
            if (actual != digest) return new("", ContentInspection.InspectFileName(name), "原件完整性核验失败。");
            return await ContentInspection.ScanAsync(original, name, directory, tools, ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new("", ContentInspection.InspectFileName(name), "检测服务无法读取原件。");
        }
    }
}
