using Npgsql;

namespace FileExport.Server;

internal static class NotificationApi
{
    internal static void Map(WebApplication app)
    {
        var routes = RequestApi.UserRoutes(app, "/notifications");
        routes.MapGet("/", ListAsync);
        routes.MapGet("/unread-count", CountAsync);
        routes.MapPut("/{requestId:guid}/read", ReadAsync);
    }

    private static async Task<IResult> ListAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT n.request_id,n.kind,r.status,n.created_at,n.read_at,r.request_number,r.decision_message,r.signer_name
            FROM approval_notification n JOIN export_request r ON r.id=n.request_id
            WHERE n.user_id=$1 AND (n.kind<>'Review' OR r.status='Review') ORDER BY n.read_at IS NOT NULL,n.created_at DESC,n.request_id LIMIT 100
            """, RequestApi.User(http).Id);
        var items = new List<NotificationView>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetDateTime(3), reader.IsDBNull(4) ? null : reader.GetDateTime(4),reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),reader.IsDBNull(7) ? null : reader.GetString(7)));
        return Results.Ok(items);
    }

    private static async Task<IResult> CountAsync(HttpContext http, NpgsqlDataSource database, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null,
            "SELECT count(*) FROM approval_notification n JOIN export_request r ON r.id=n.request_id WHERE n.user_id=$1 AND read_at IS NULL AND (kind<>'Review' OR r.status='Review')", RequestApi.User(http).Id);
        return Results.Ok((long)(await command.ExecuteScalarAsync(ct))!);
    }

    private static async Task<IResult> ReadAsync(HttpContext http, Guid requestId, NpgsqlDataSource database, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            UPDATE approval_notification SET read_at=coalesce(read_at,clock_timestamp())
            WHERE request_id=$1 AND user_id=$2
            """, requestId, RequestApi.User(http).Id);
        return await command.ExecuteNonQueryAsync(ct) == 1 ? Results.NoContent() : Results.NotFound();
    }

    private sealed record NotificationView(Guid RequestId, string Kind, string RequestState, DateTime CreatedAt, DateTime? ReadAt,string Number,string? Decision,string? Signer);
}
