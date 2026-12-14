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
            WITH events AS (
                SELECT e.id,0 source,e.occurred_at,e.action,e.request_id,e.actor_id,d.station_id,b.asset_tag,
                       e.delivery_id,NULL::text reason,e.file_id
                FROM workflow_audit e LEFT JOIN delivery d ON d.id=e.delivery_id
                    LEFT JOIN media_binding b ON b.id=d.binding_id
                WHERE e.occurred_at >= $1
                UNION ALL
                SELECT a.id,1,a.occurred_at,a.action,d.request_id,a.operator_id,b.station_id,b.asset_tag,d.id,a.reason,NULL::uuid
                FROM binding_audit a JOIN media_binding b ON b.id=a.binding_id
                LEFT JOIN LATERAL (
                    SELECT id,request_id FROM delivery WHERE binding_id=b.id AND started_at<=a.occurred_at
                    ORDER BY started_at DESC,id DESC LIMIT 1
                ) d ON true
                WHERE a.occurred_at >= $1
            )
            SELECT e.occurred_at,e.action,e.request_id,COALESCE(u.login,''),e.station_id,e.asset_tag,e.reason,items.names,r.request_number
            FROM events e LEFT JOIN export_request r ON r.id=e.request_id LEFT JOIN app_user u ON u.id=e.actor_id
            CROSS JOIN LATERAL (
                SELECT ARRAY(SELECT f.file_name FROM delivery_item i JOIN request_file f ON f.id=i.file_id
                    WHERE i.delivery_id=e.delivery_id AND i.verified_at<=e.occurred_at
                    UNION ALL SELECT file_name FROM request_file WHERE id=e.file_id ORDER BY 1) names
            ) items
            WHERE ($2='' OR u.login=$2) AND ($3='' OR e.asset_tag=$3)
              AND ($4='' OR $4=ANY(items.names))
            ORDER BY e.occurred_at DESC,e.source,e.id DESC LIMIT 500
            """, since?.UtcDateTime ?? DateTime.UnixEpoch, person ?? "", asset ?? "", file ?? "");
        var events = new List<AuditView>();
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            events.Add(new(rows.GetDateTime(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetGuid(2), rows.GetString(3),
                rows.IsDBNull(4) ? null : rows.GetGuid(4), rows.IsDBNull(5) ? null : rows.GetString(5),
                rows.IsDBNull(6) ? null : rows.GetString(6), rows.GetFieldValue<string[]>(7),rows.IsDBNull(8) ? null : rows.GetString(8)));
        return Results.Ok(events);
    }

    private sealed record AuditView(DateTime Time, string Action, Guid? Request, string User,
        Guid? Station, string? Asset, string? Reason, string[] Files, string? Number);
}
