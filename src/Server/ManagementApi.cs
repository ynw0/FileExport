using System.Net;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace FileExport.Server;

internal static class ManagementApi
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/management/setup", SetupStatusAsync);
        app.MapPost("/management/setup", SetupAsync).RequireRateLimiting("credentials");
        app.MapPost("/stations/{id:guid}/heartbeat", StationHeartbeatAsync);
        app.MapPost("/stations/{id:guid}/deactivate", DeactivateStationAsync);
        // 终端首次登记使用登录会话和本机服务证书，管理操作仍由管理员执行。
        if (app.Configuration.GetValue<bool>("StationEnrollment"))
            RequestApi.UserRoutes(app, "/management/stations").MapPost("/{id:guid}/enroll", EnrollStationAsync);
        var group = RequestApi.UserRoutes(app, "/management");
        group.AddEndpointFilter(async (context, next) =>
            RequestApi.User(context.HttpContext).Has("Admin") ? await next(context) : Results.StatusCode(403));
        group.MapGet("/dashboard", DashboardAsync);
        group.MapGet("/settings", SettingsAsync);
        group.MapPut("/settings", SaveSettingsAsync);
        group.MapGet("/services", ServicesAsync);
        group.MapPut("/stations/{id:guid}", SetStationAsync);
        group.MapGet("/roles", () => Results.Ok(new[] {
            new { id="Admin", name="管理员", description="用户、角色、系统设置与介质管理" },
            new { id="Applicant", name="申请人", description="提交外发申请、查询本人任务、领取批准文件" },
            new { id="Approver", name="审批人", description="审核分配的申请及文件预览" },
            new { id="Auditor", name="审计员", description="查看业务及外发审计记录" }
        }));
    }

    private static bool Local(HttpContext http) => http.Connection.RemoteIpAddress is { } address &&
        (IPAddress.IsLoopback(address) || (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4())));

    private static async Task<IResult> SetupStatusAsync(HttpContext http, NpgsqlDataSource db, CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT EXISTS(SELECT 1 FROM user_role WHERE role='Admin')");
        return Results.Ok(new { initialized = await command.ExecuteScalarAsync(ct) is true, local = Local(http), downloads = http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("StationEnrollment") });
    }

    private static async Task<IResult> SetupAsync(InitialPassword input, HttpContext http, NpgsqlDataSource db,
        PasswordHasher<string> passwords, CancellationToken ct)
    {
        if (!Local(http)) return Results.StatusCode(403);
        if (!PasswordPolicy.IsValid(input.Password) || input.Password != input.ConfirmPassword)
            return Results.BadRequest("密码不能为空，最多 256 个字符，且两次输入必须一致。");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var lockUsers = connection.Command(tx, "LOCK TABLE app_user IN SHARE ROW EXCLUSIVE MODE");
        await lockUsers.ExecuteNonQueryAsync(ct);
        await using var check = connection.Command(tx, """
            SELECT EXISTS(SELECT 1 FROM user_role WHERE role='Admin') OR
                EXISTS(SELECT 1 FROM app_user WHERE lower(login)='admin')
            """);
        if (await check.ExecuteScalarAsync(ct) is true) return Results.Conflict("系统已初始化或 admin 账号已存在。");
        var id = Guid.NewGuid();
        await using var create = connection.Command(tx, """
            WITH created AS (
                INSERT INTO app_user(id,login,password_hash) VALUES($1,'admin',$2) RETURNING id
            ), roles AS (
                INSERT INTO user_role(user_id,role) SELECT id, unnest(ARRAY['Admin','Auditor']) FROM created
            )
            INSERT INTO management_audit(actor_id,action,detail) SELECT id,'Initialize','首次注册管理员' FROM created
            """, id, passwords.HashPassword("admin",input.Password));
        await create.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DashboardAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT (SELECT count(*) FROM app_user WHERE enabled),
                   (SELECT count(*) FROM station WHERE enabled),
                   (SELECT count(*) FROM export_request WHERE status='Review'),
                   (SELECT count(*) FROM export_request WHERE status='Delivered'),
                   (SELECT count(*) FROM media_binding WHERE released_at IS NULL),
                   (SELECT count(*) FROM export_request WHERE status='Scanning'),
                   (SELECT count(*) FROM export_request r WHERE r.status='Review' AND EXISTS
                       (SELECT 1 FROM request_file f WHERE f.request_id=r.id AND f.scan_status='Incomplete'))
            """);
        await using var rows = await command.ExecuteReaderAsync(ct);
        await rows.ReadAsync(ct);
        return Results.Ok(new { users=rows.GetInt64(0), stations=rows.GetInt64(1), pending=rows.GetInt64(2),
            delivered=rows.GetInt64(3), media=rows.GetInt64(4), scanning=rows.GetInt64(5), incompleteReviews=rows.GetInt64(6) });
    }

    private static async Task<IResult> ServicesAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var heartbeat = connection.Command(null,"SELECT seen_at FROM service_heartbeat WHERE name='Scan'");
        var seen = await heartbeat.ExecuteScalarAsync(ct) as DateTime?;
        var services = new List<object> {
            new { name="业务 API", state="正常", detail="当前请求响应正常" },
            new { name="PostgreSQL", state="正常", detail="数据库查询成功" },
            new { name="文件检测服务", state=seen is DateTime stamp && DateTime.UtcNow-stamp<TimeSpan.FromSeconds(60)?"在线":"未确认在线",
                detail=seen?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "尚未收到心跳" }
        };
        await using var command = connection.Command(null, """
            SELECT s.id,s.enabled,s.last_seen_at,b.asset_tag,b.file_system,b.state,s.station_number
            FROM station s LEFT JOIN media_binding b ON b.station_id=s.id AND b.released_at IS NULL
            ORDER BY s.id
            """);
        var stations = new List<object>();
        await using var rows=await command.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            var last=rows.IsDBNull(2)?(DateTime?)null:rows.GetDateTime(2);
            stations.Add(new { id=rows.GetGuid(0), number=rows.GetString(6), enabled=rows.GetBoolean(1), lastSeen=last,
                online=last is DateTime moment && DateTime.UtcNow-moment<TimeSpan.FromSeconds(60),
                asset=rows.IsDBNull(3)?null:rows.GetString(3), fileSystem=rows.IsDBNull(4)?null:rows.GetString(4),
                mediaState=rows.IsDBNull(5)?null:rows.GetString(5) });
        }
        return Results.Ok(new { services, stations });
    }

    private static async Task<IResult> SetStationAsync(Guid id, StationSetting input, HttpContext http,
        NpgsqlDataSource db, CancellationToken ct)
    {
        var actor = RequestApi.User(http);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var station = connection.Command(tx,"SELECT id FROM station WHERE id=$1 FOR UPDATE",id);
        if (await station.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        await using var auth = connection.Command(tx, """
            SELECT 1 FROM app_user u JOIN user_role r ON u.id=r.user_id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """,actor.Id);
        if (await auth.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        if (!input.Enabled && await StationBusyAsync(connection, tx, id, ct))
            return Results.Conflict("该输出机存在未完成的介质配置或交付任务。");
        await using var update = connection.Command(tx,"UPDATE station SET enabled=$2 WHERE id=$1",id,input.Enabled);
        await update.ExecuteNonQueryAsync(ct);
        await using var audit = connection.Command(tx,"INSERT INTO management_audit(actor_id,action,detail) VALUES($1,$2,$3)",
            actor.Id,input.Enabled?"EnableStation":"DisableStation",id.ToString("D"));
        await audit.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private sealed record StationSetting(bool Enabled);

    private static async Task<bool> StationBusyAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var busy = connection.Command(tx, """
            SELECT EXISTS(SELECT 1 FROM media_preparation WHERE station_id=$1 AND state='Pending')
                OR EXISTS(SELECT 1 FROM media_binding WHERE station_id=$1 AND released_at IS NULL
                    AND (state<>'Available' OR checkout_id IS NOT NULL))
                OR EXISTS(SELECT 1 FROM delivery WHERE station_id=$1 AND state IN ('Writing','ReadyToEject'))
            """, id);
        return await busy.ExecuteScalarAsync(ct) is true;
    }

    // 彻底卸载只允许终端凭自己的证书停用自身，保留历史交付及审计关联。
    private static async Task<IResult> DeactivateStationAsync(Guid id, HttpContext http, NpgsqlDataSource db,
        ILoggerFactory logs, CancellationToken ct)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, ct);
        if (fingerprint is null) return Results.StatusCode(403);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var station = connection.Command(tx,
            "SELECT enabled FROM station WHERE id=$1 AND certificate_sha256=$2 FOR UPDATE", id, fingerprint);
        if (await station.ExecuteScalarAsync(ct) is not bool enabled) return Results.StatusCode(403);
        if (!enabled) return Results.NoContent();
        if (await StationBusyAsync(connection, tx, id, ct)) return Results.Conflict();
        await using var update = connection.Command(tx, "UPDATE station SET enabled=false WHERE id=$1", id);
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        logs.CreateLogger("Station").LogInformation("终端彻底卸载，已停用 {StationId}", id);
        return Results.NoContent();
    }

    private static async Task<IResult> EnrollStationAsync(Guid id, HttpContext http, NpgsqlDataSource db, CancellationToken ct)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, ct);
        if (id == Guid.Empty || fingerprint is null) return Results.StatusCode(403);
        var actor = RequestApi.User(http);
        await using var create = db.CreateCommand("""
            WITH added AS (
                INSERT INTO station(id,certificate_sha256,station_number)
                VALUES ($1,$2,to_char(now() AT TIME ZONE 'Asia/Shanghai','YYYYMMDD')||'-'||$3||'-'||nextval('station_serial'))
                ON CONFLICT DO NOTHING RETURNING id
            )
            INSERT INTO management_audit(actor_id,action,detail)
            SELECT $4,'EnrollStation',id::text FROM added
            """);
        create.Parameters.AddWithValue(id);
        create.Parameters.AddWithValue(fingerprint);
        create.Parameters.AddWithValue(actor.Login);
        create.Parameters.AddWithValue(actor.Id);
        if (await create.ExecuteNonQueryAsync(ct) == 1) return Results.NoContent();
        return await StationHeartbeatAsync(id, http, db, ct);
    }

    private static async Task<IResult> StationHeartbeatAsync(Guid id,HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, ct);
        if (fingerprint is null) return Results.StatusCode(403);
        await using var command=db.CreateCommand("""
            UPDATE station SET last_seen_at=clock_timestamp()
            WHERE id=$1 AND certificate_sha256=$2 AND enabled
            """);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(fingerprint);
        return await command.ExecuteNonQueryAsync(ct)==1?Results.NoContent():Results.StatusCode(403);
    }

    private static async Task<IResult> SettingsAsync(NpgsqlDataSource db,IConfiguration configuration,CancellationToken ct)
    {
        await using var command=db.CreateCommand("SELECT system_name,retention_days,default_file_system,scan_timeout_seconds,preview_max_pages,archive_max_members,archive_max_mib,scan_keywords,rule_version,scan_file_timeout_seconds,archive_max_depth,ocr_min_confidence FROM system_settings WHERE id=1");
        await using var rows=await command.ExecuteReaderAsync(ct);
        await rows.ReadAsync(ct);
        return Results.Ok(new { systemName=rows.GetString(0), retentionDays=rows.IsDBNull(1)?(int?)null:rows.GetInt32(1),
            defaultFileSystem=rows.GetString(2), timeoutSeconds=rows.GetInt32(3), maxPages=rows.GetInt32(4),
            maxArchiveMembers=rows.GetInt32(5), maxArchiveMiB=rows.GetInt32(6), keywords=rows.GetFieldValue<string[]>(7),
            ruleVersion=rows.GetInt32(8), fileTimeoutSeconds=rows.GetInt32(9), maxArchiveDepth=rows.GetInt32(10),
            ocrMinConfidence=rows.GetInt32(11), components=new DocumentTools(configuration).ComponentStatus() });
    }

    private static async Task<IResult> SaveSettingsAsync(SystemSettings input,HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(input.SystemName)||input.SystemName.Length>80||input.SystemName.Any(char.IsControl)||
            input.RetentionDays is <0 or >36500) return Results.BadRequest("系统名称或留存天数无效。");
        if (input.DefaultFileSystem is not null && input.DefaultFileSystem is not ("NTFS" or "exFAT" or "FAT32") ||
            input.TimeoutSeconds is <5 or >1800 || input.MaxPages is <1 or >512 ||
            input.MaxArchiveMembers is <1 or >2000 || input.MaxArchiveMiB is <1 or >8192 ||
            input.FileTimeoutSeconds is <60 or >7200 || input.MaxArchiveDepth is <1 or >8 || input.OcrMinConfidence is <55 or >95 ||
            input.Keywords is { } words && (words.Length>1000 || words.Any(w=>w is null || w.Length>120 || w.Any(char.IsControl))))
            return Results.BadRequest("文件检测设置不在允许范围内。");
        string[]? keywords=input.Keywords is null?null:ScanOptions.NormalizeKeywords(input.Keywords);
        var actor=RequestApi.User(http);
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using var check=connection.Command(tx,"""
            SELECT 1 FROM app_user u JOIN user_role r ON r.user_id=u.id
            WHERE u.id=$1 AND u.enabled AND r.role='Admin' FOR SHARE OF u,r
            """,actor.Id);
        if(await check.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
        await using var save=connection.Command(tx,"""
            UPDATE system_settings SET system_name=$1,retention_days=$2::integer,
                default_file_system=COALESCE($3::text,default_file_system),
                scan_timeout_seconds=COALESCE($4::integer,scan_timeout_seconds),
                preview_max_pages=COALESCE($5::integer,preview_max_pages),
                archive_max_members=COALESCE($6::integer,archive_max_members),
                archive_max_mib=COALESCE($7::integer,archive_max_mib),
                scan_keywords=COALESCE($8::text[],scan_keywords),
                scan_file_timeout_seconds=COALESCE($9::integer,scan_file_timeout_seconds),
                archive_max_depth=COALESCE($10::integer,archive_max_depth),
                ocr_min_confidence=COALESCE($11::integer,ocr_min_confidence),
                rule_version=rule_version+CASE WHEN
                    COALESCE($4::integer,scan_timeout_seconds)<>scan_timeout_seconds OR
                    COALESCE($5::integer,preview_max_pages)<>preview_max_pages OR
                    COALESCE($6::integer,archive_max_members)<>archive_max_members OR
                    COALESCE($7::integer,archive_max_mib)<>archive_max_mib OR
                    COALESCE($8::text[],scan_keywords)<>scan_keywords OR
                    COALESCE($9::integer,scan_file_timeout_seconds)<>scan_file_timeout_seconds OR
                    COALESCE($10::integer,archive_max_depth)<>archive_max_depth OR
                    COALESCE($11::integer,ocr_min_confidence)<>ocr_min_confidence THEN 1 ELSE 0 END
            WHERE id=1
            """,input.SystemName.Trim(),input.RetentionDays is int days?(object)days:DBNull.Value,
            (object?)input.DefaultFileSystem??DBNull.Value,(object?)input.TimeoutSeconds??DBNull.Value,
            (object?)input.MaxPages??DBNull.Value,(object?)input.MaxArchiveMembers??DBNull.Value,
            (object?)input.MaxArchiveMiB??DBNull.Value,(object?)keywords??DBNull.Value,
            (object?)input.FileTimeoutSeconds??DBNull.Value,(object?)input.MaxArchiveDepth??DBNull.Value,(object?)input.OcrMinConfidence??DBNull.Value);
        await save.ExecuteNonQueryAsync(ct);
        await using var audit=connection.Command(tx,"INSERT INTO management_audit(actor_id,action,detail) VALUES($1,'Settings',$2)",
            actor.Id,$"留存天数：{input.RetentionDays?.ToString()??"使用部署配置"}；默认文件系统：{input.DefaultFileSystem}；检测超时：{input.TimeoutSeconds}；最大页数：{input.MaxPages}；压缩包成员：{input.MaxArchiveMembers}；解压量 MiB：{input.MaxArchiveMiB}；关键词数量：{keywords?.Length}；整个文件检测时限：{input.FileTimeoutSeconds}；压缩包嵌套层数：{input.MaxArchiveDepth}；OCR 最低置信度：{input.OcrMinConfidence}");
        await audit.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private sealed record InitialPassword(string Password,string ConfirmPassword);
    private sealed record SystemSettings(string SystemName,int? RetentionDays,string? DefaultFileSystem=null,
        int? TimeoutSeconds=null,int? MaxPages=null,int? MaxArchiveMembers=null,int? MaxArchiveMiB=null,string[]? Keywords=null,
        int? FileTimeoutSeconds=null,int? MaxArchiveDepth=null,int? OcrMinConfidence=null);
}

internal sealed class ScanHeartbeat(NpgsqlDataSource database,ILogger<ScanHeartbeat> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await using var command=database.CreateCommand("""
                    INSERT INTO service_heartbeat(name,seen_at) VALUES('Scan',clock_timestamp())
                    ON CONFLICT(name) DO UPDATE SET seen_at=excluded.seen_at
                    """);
                await command.ExecuteNonQueryAsync(ct);
            }
            catch(Exception e) when(!ct.IsCancellationRequested) {logger.LogWarning("检测进程心跳未确认：{ErrorType}",e.GetType().Name);}
        }while(await timer.WaitForNextTickAsync(ct));
    }
}
