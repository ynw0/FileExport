using Npgsql;

namespace FileExport.Server;

internal static class AuditApi
{
    internal static void Map(WebApplication app)
    {
        var routes = RequestApi.UserRoutes(app, "/audit");
        routes.MapGet("/events", QueryAsync);
    }

    private static async Task<IResult> QueryAsync(HttpContext http, NpgsqlDataSource database,
        DateTimeOffset? since, string? person, string? asset, string? file, CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Auditor")) return Results.StatusCode(403);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = connection.Command(null, """
            SELECT e.occurred_at,e.action,e.request_id,COALESCE(u.login,''),d.station_id,b.asset_tag,
                ARRAY(SELECT f.file_name FROM delivery_item i JOIN request_file f ON f.id=i.file_id
                      WHERE i.delivery_id=d.id AND i.verified_at<=e.occurred_at ORDER BY f.file_name)
            FROM workflow_audit e LEFT JOIN app_user u ON u.id=e.actor_id
              LEFT JOIN delivery d ON d.id=e.delivery_id LEFT JOIN media_binding b ON b.id=d.binding_id
            WHERE e.occurred_at >= $1 AND ($2='' OR u.login=$2) AND ($3='' OR b.asset_tag=$3)
              AND ($4='' OR EXISTS (SELECT 1 FROM delivery_item i JOIN request_file f ON f.id=i.file_id
                  WHERE i.delivery_id=d.id AND i.verified_at<=e.occurred_at AND f.file_name=$4))
            ORDER BY e.occurred_at DESC,e.id DESC LIMIT 500
            """, since?.UtcDateTime ?? DateTime.UnixEpoch, person ?? "", asset ?? "", file ?? "");
        var events = new List<AuditView>();
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            events.Add(new(rows.GetDateTime(0), rows.GetString(1), rows.GetGuid(2), rows.GetString(3),
                rows.IsDBNull(4) ? null : rows.GetGuid(4), rows.IsDBNull(5) ? null : rows.GetString(5),
                rows.GetFieldValue<string[]>(6)));
        return Results.Ok(events);
    }

    private sealed record AuditView(DateTime Time, string Action, Guid Request, string User,
        Guid? Station, string? Asset, string[] Files);
}
