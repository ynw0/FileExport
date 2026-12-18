using Npgsql;

namespace FileExport.Server;

internal static class AuditApi
{
    internal static void Map(WebApplication app)
    {
        var routes = RequestApi.UserRoutes(app, "/audit");
        routes.MapGet("/events", QueryAsync);
        routes.MapGet("/records", RecordsAsync);
        routes.MapGet("/records/{id:guid}", DetailAsync);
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


    // Keep raw events intact. The new view groups by the immutable request ID, not
    // by filename or the latest job. Binding operations have their own rows.
    private static async Task<IResult> RecordsAsync(HttpContext http,NpgsqlDataSource database,
        DateTimeOffset? since,DateTimeOffset? until,string? person,string? asset,string? file,
        string? number,string? state,int? page,CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Auditor")) return Results.StatusCode(403);
        return Results.Ok(await ReadRecordsAsync(database,since,until,person,asset,file,number,state,page??1,ct));
    }
    private static async Task<IResult> DetailAsync(HttpContext http,NpgsqlDataSource database,Guid id,CancellationToken ct)
    {
        if (!RequestApi.User(http).Has("Auditor")) return Results.StatusCode(403);
        var detail=await ReadDetailAsync(database,id,ct);
        return detail is null?Results.NotFound():Results.Ok(detail);
    }

    internal static async Task<AuditPage> ReadRecordsAsync(NpgsqlDataSource database,DateTimeOffset? since,
        DateTimeOffset? until,string? person,string? asset,string? file,string? number,string? state,int page,CancellationToken ct)
    {
        page=Math.Max(1,page);
        await using var connection=await database.OpenConnectionAsync(ct);
        await using var command=connection.Command(null,"""
            WITH requests AS (
                SELECT r.id request_id,r.request_number number,r.created_at time,owner.login person,r.recipient,
                    r.status, r.cancel_requested_at, coalesce(d.asset_tag,'') asset,
                    f.file_count,f.total_size,coalesce(d.verified,0)::int verified,
                    d.state delivery_state,d.ejected,d.return_started,d.return_succeeded,
                    greatest(r.created_at,a.last_at) activity,
                    ''::text action,''::text reason,
                    0::bigint event_id
                FROM export_request r JOIN app_user owner ON owner.id=r.requester_id
                LEFT JOIN LATERAL (
                    SELECT max(occurred_at) last_at FROM workflow_audit WHERE request_id=r.id
                ) a ON true
                LEFT JOIN LATERAL (
                    SELECT count(*)::int file_count,coalesce(sum(length),0)::bigint total_size
                    FROM request_file WHERE request_id=r.id
                ) f ON true
                LEFT JOIN LATERAL (
                    SELECT j.state,b.asset_tag,
                        (SELECT count(*)::int FROM delivery_item WHERE delivery_id=j.id) verified,
                        EXISTS(SELECT 1 FROM workflow_audit WHERE delivery_id=j.id AND action='Ejected') ejected,
                        m.started_at return_started,m.succeeded return_succeeded
                    FROM delivery j JOIN media_binding b ON b.id=j.binding_id
                    LEFT JOIN media_return m ON m.id=j.id
                    WHERE j.request_id=r.id ORDER BY j.started_at DESC,j.id DESC LIMIT 1
                ) d ON true
                WHERE ((r.created_at >= $1 AND r.created_at < $2) OR EXISTS(
                    SELECT 1 FROM workflow_audit e WHERE e.request_id=r.id AND e.occurred_at >= $1 AND e.occurred_at < $2))
                AND ($3='' OR owner.login=$3 OR EXISTS(
                    SELECT 1 FROM workflow_audit e JOIN app_user u ON u.id=e.actor_id WHERE e.request_id=r.id AND u.login=$3))
                AND ($4='' OR EXISTS(SELECT 1 FROM delivery j JOIN media_binding b ON b.id=j.binding_id
                    WHERE j.request_id=r.id AND b.asset_tag=$4))
                AND ($5='' OR EXISTS(SELECT 1 FROM request_file x WHERE x.request_id=r.id AND strpos(lower(x.file_name),lower($5))>0))
                AND ($6='' OR strpos(lower(r.request_number),lower($6))>0)
            ), rows AS (
                SELECT request_id,number,time,person,recipient,asset,file_count,total_size,verified,
                    CASE WHEN status='Canceled' THEN '已撤销' WHEN status='Rejected' THEN '已驳回'
                         WHEN status IN ('NeedsReview','ScanBlocked') OR return_succeeded=false THEN '异常'
                         WHEN status='Delivered' AND (ejected OR return_succeeded=true) THEN '已完成'
                         ELSE '进行中' END category,
                    CASE WHEN status='Canceled' THEN '申请已撤销' WHEN status='Rejected' THEN '审批驳回'
                         WHEN status='Draft' THEN '草稿' WHEN status='Scanning' THEN '文件检测'
                         WHEN status='ScanBlocked' THEN '检测未完成' WHEN status='Review' THEN '待审批'
                         WHEN status='Approved' THEN '待输出' WHEN status='NeedsReview' THEN '输出结果待核对'
                         WHEN status='Exporting' AND cancel_requested_at IS NOT NULL THEN '撤销处理中'
                         WHEN status='Exporting' AND delivery_state='ReadyToEject' THEN '待安全弹出'
                         WHEN status='Exporting' THEN '输出中'
                         WHEN return_succeeded=true THEN '介质已归还'
                         WHEN return_succeeded=false THEN '归还异常'
                         WHEN return_started IS NOT NULL THEN '介质归还中'
                         WHEN status='Delivered' AND ejected THEN '已安全弹出，待归还'
                         WHEN status='Delivered' THEN '文件已写入，尚未确认弹出'
                         ELSE '未知状态' END stage,
                    activity,action,reason,event_id
                FROM requests
                UNION ALL
                SELECT NULL::uuid,''::text,a.occurred_at,u.login,''::text,b.asset_tag,0,0::bigint,0,
                    '介质操作',a.action,a.occurred_at,a.action,coalesce(a.reason,''),a.id
                FROM binding_audit a JOIN media_binding b ON b.id=a.binding_id
                JOIN app_user u ON u.id=a.operator_id
                WHERE a.occurred_at >= $1 AND a.occurred_at < $2
                  AND ($3='' OR u.login=$3) AND ($4='' OR b.asset_tag=$4) AND $5='' AND $6=''
            )
            SELECT request_id,number,time,person,recipient,asset,file_count,total_size,verified,
                   category,stage,activity,reason,event_id
            FROM rows WHERE ($7='' OR category=$7)
            ORDER BY activity DESC,request_id,event_id DESC LIMIT 101 OFFSET $8
            """,since?.UtcDateTime??DateTime.UnixEpoch,until?.UtcDateTime??DateTime.MaxValue,
            person??"",asset??"",file??"",number??"",state??"",((long)page-1)*100);
        var result=new List<AuditRecordView>();
        await using var rows=await command.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            var request=rows.IsDBNull(0)?(Guid?)null:rows.GetGuid(0);
            result.Add(new(request,rows.GetString(1),rows.GetDateTime(2),rows.GetString(3),rows.GetString(4),
                rows.GetString(5),rows.GetInt32(6),rows.GetInt64(7),rows.GetInt32(8),rows.GetString(9),
                request.HasValue?rows.GetString(10):ActionName(rows.GetString(10)),
                rows.GetDateTime(11),rows.GetString(12),rows.GetInt64(13)));
        }
        bool more=result.Count>100;
        if(more)result.RemoveAt(100);
        return new(result,more);
    }

    internal static async Task<AuditDetailView?> ReadDetailAsync(NpgsqlDataSource database,Guid id,CancellationToken ct)
    {
        await using var connection=await database.OpenConnectionAsync(ct);
        string requester,reviewer,recipient,purpose,number,decision,signer;
        DateTime? decidedAt;
        await using(var command=connection.Command(null,"""
            SELECT a.login,b.login,r.recipient,r.purpose,r.request_number,coalesce(r.decision_message,''),
                   coalesce(r.signer_name,''),r.decided_at
            FROM export_request r JOIN app_user a ON a.id=r.requester_id JOIN app_user b ON b.id=r.reviewer_id WHERE r.id=$1
            """,id))
        await using(var rows=await command.ExecuteReaderAsync(ct))
        {
            if(!await rows.ReadAsync(ct))return null;
            requester=rows.GetString(0);reviewer=rows.GetString(1);recipient=rows.GetString(2);purpose=rows.GetString(3);
            number=rows.GetString(4);decision=rows.GetString(5);signer=rows.GetString(6);
            decidedAt=rows.IsDBNull(7)?null:rows.GetDateTime(7);
        }
        var files=new List<AuditFileView>();
        await using(var command=connection.Command(null,"""
            WITH jobs AS (
                SELECT id,row_number() OVER(ORDER BY started_at,id)::int attempt FROM delivery WHERE request_id=$1
            )
            SELECT f.file_name,f.length,f.scan_status,coalesce(f.scan_message,''),coalesce(f.findings,'[]'::jsonb)::text,
                ARRAY(SELECT j.attempt FROM jobs j JOIN delivery_item i ON i.delivery_id=j.id
                    WHERE i.file_id=f.id ORDER BY j.attempt),
                coalesce(jsonb_array_length(f.findings),0)
            FROM request_file f WHERE f.request_id=$1 ORDER BY f.file_name,f.id
            """,id))
        await using(var rows=await command.ExecuteReaderAsync(ct))
        {
            while(await rows.ReadAsync(ct))
            {
                var count=rows.GetInt32(6);
                var scan=rows.GetString(2) switch {
                    "Pending"=>"待检测","Incomplete"=>count==0?"检测不完整":$"检测不完整，命中 {count} 处",
                    "Complete"=>count==0?"未发现关键词":$"命中关键词 {count} 处",_=>"未知检测状态"};
                files.Add(new(rows.GetString(0),rows.GetInt64(1),scan,rows.GetString(3),rows.GetString(4),rows.GetFieldValue<int[]>(5)));
            }
        }
        var events=new List<AuditEventView>();
        await using(var command=connection.Command(null,"""
            WITH jobs AS (
                SELECT d.id,d.actor_id,b.asset_tag,row_number() OVER(ORDER BY d.started_at,d.id)::int attempt
                FROM delivery d JOIN media_binding b ON b.id=d.binding_id WHERE d.request_id=$1
            ), events AS (
                SELECT e.occurred_at,e.action,coalesce(u.login,'系统') actor,coalesce(j.asset_tag,'') asset,
                    coalesce(j.attempt,0) attempt,coalesce(f.file_name,'') file_name,0 source,e.id event_id
                FROM workflow_audit e LEFT JOIN app_user u ON u.id=e.actor_id LEFT JOIN jobs j ON j.id=e.delivery_id
                LEFT JOIN request_file f ON f.id=e.file_id WHERE e.request_id=$1
                UNION ALL
                SELECT i.verified_at,'FileVerified',u.login,j.asset_tag,j.attempt,f.file_name,1,0::bigint
                FROM jobs j JOIN delivery_item i ON i.delivery_id=j.id
                JOIN request_file f ON f.id=i.file_id JOIN app_user u ON u.id=j.actor_id
            )
            SELECT occurred_at,action,actor,asset,attempt,file_name FROM events
            ORDER BY occurred_at,source,event_id,file_name
            """,id))
        await using(var rows=await command.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))
                events.Add(new(rows.GetDateTime(0),ActionName(rows.GetString(1)),rows.GetString(2),rows.GetString(3),rows.GetInt32(4),rows.GetString(5)));
        return new(number,requester,reviewer,recipient,purpose,decision,signer,decidedAt,files,events);
    }

    internal static string ActionName(string action)=>action switch
    {
        "Submit"=>"提交申请","Review"=>"进入审批","ScanBlocked"=>"检测未完成","Approve"=>"审批通过",
        "Reject"=>"审批驳回","Cancel"=>"撤销申请","CancelRequested"=>"请求撤销",
        "RevisionCreated"=>"创建新版申请","ReviewDownload"=>"审批人下载原件",
        "Writing"=>"领取申请","BeginWrite"=>"开始写入","FileVerified"=>"文件核验完成",
        "ReadyToEject"=>"文件写入完成，待弹出","AuthorizeEject"=>"授权弹出","Delivered"=>"文件写入完成",
        "Ejected"=>"确认安全弹出","ReleasedBeforeWrite"=>"写入前取消领取","NeedsReview"=>"输出结果待核对",
        "ReturnBegin"=>"开始归还介质","ReturnCleaned"=>"介质归还完成","ReturnFailed"=>"介质归还失败",
        "Bind"=>"绑定专用盘","Release"=>"解除绑定","ReportLost"=>"介质挂失","Quarantine"=>"隔离退役",
        "Restore"=>"恢复待核对",
        "FileContentPurged"=>"清理到期文件内容",_=>"其他操作"
    };
    internal sealed record AuditPage(List<AuditRecordView> Records,bool HasMore);
    internal sealed record AuditRecordView(Guid? Request,string Number,DateTime Time,string Person,string Recipient,
        string Asset,int FileCount,long TotalSize,int Verified,string Category,string Stage,DateTime Activity,string Reason,long EventId);
    internal sealed record AuditDetailView(string Number,string Requester,string Reviewer,string Recipient,string Purpose,
        string Decision,string Signer,DateTime? DecidedAt,List<AuditFileView> Files,List<AuditEventView> Events);
    internal sealed record AuditFileView(string Name,long Length,string ScanResult,string ScanMessage,string Findings,int[] VerifiedAttempts);
    internal sealed record AuditEventView(DateTime Time,string Action,string User,string Asset,int Attempt,string File);

    private sealed record AuditView(DateTime Time, string Action, Guid? Request, string User,
        Guid? Station, string? Asset, string? Reason, string[] Files, string? Number);
}
