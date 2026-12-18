using Npgsql;

namespace FileExport.Server;

// 把 0–100 的检测进度写到独立表。检测事务锁着文件行，进度不能写回那一行。
internal delegate ValueTask ScanReport(int Percent, string Detail);

internal sealed class LiveProgress(NpgsqlDataSource database, Guid fileId)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int lastPercent = -1;
    private long lastWrite;

    internal async ValueTask Reset(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, "DELETE FROM scan_live_progress WHERE file_id=$1", fileId);
        await command.ExecuteNonQueryAsync(ct);
        lastPercent = -1;
    }

    internal async ValueTask Report(int percent, string detail)
    {
        percent = Math.Clamp(percent, 0, 99);
        long now = Environment.TickCount64;
        if (percent < lastPercent) return;
        if (percent == lastPercent || (percent - lastPercent < 4 && now - lastWrite < 800)) return;
        await gate.WaitAsync();
        try
        {
            if (percent < lastPercent) return;
            if (percent == lastPercent || (percent - lastPercent < 4 && now - lastWrite < 800)) return;
            string text = detail.Length <= 80 ? detail : detail[..80];
            await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
            await using var command = connection.Command(null, """
                INSERT INTO scan_live_progress(file_id, percent, detail) VALUES ($1,$2,$3)
                ON CONFLICT (file_id) DO UPDATE
                SET percent=GREATEST(scan_live_progress.percent, EXCLUDED.percent),
                    detail=CASE WHEN EXCLUDED.percent>=scan_live_progress.percent THEN EXCLUDED.detail
                                ELSE scan_live_progress.detail END
                """, fileId, percent, text);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
            lastPercent = Math.Max(lastPercent, percent);
            lastWrite = now;
        }
        finally { gate.Release(); }
    }

    internal async ValueTask Clear()
    {
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.Command(null, "DELETE FROM scan_live_progress WHERE file_id=$1", fileId);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

// 多个成员或页面各自推进，对外只发布它们的平均进度。
internal sealed class PortionProgress
{
    private readonly int[] slots;
    private readonly ScanReport? outer;
    private readonly object gate = new();

    internal PortionProgress(int count, ScanReport? outer)
    {
        slots = new int[Math.Max(count, 1)];
        this.outer = outer;
    }

    internal ScanReport For(int index, string name)
    {
        int slot = Math.Clamp(index, 0, slots.Length - 1);
        return async (percent, detail) =>
        {
            if (outer is null) return;
            int overall;
            lock (gate)
            {
                slots[slot] = Math.Clamp(Math.Max(slots[slot], percent), 0, 100);
                overall = slots.Sum() / slots.Length;
            }
            await outer(overall, string.IsNullOrWhiteSpace(detail) ? name : detail);
        };
    }
}
