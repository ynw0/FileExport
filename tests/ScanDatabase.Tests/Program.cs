using System.IO.Compression;
using System.Text;
using FileExport.Server;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

static string Required(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException("Missing isolated test database configuration: " + name);
static void Assert(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException("Database regression: " + description);
}
await using var admin = NpgsqlDataSource.Create(Required("FILEEXPORT_TEST_DB_ADMIN"));
await using var scanner = NpgsqlDataSource.Create(Required("FILEEXPORT_TEST_DB_SCAN"));
await using var api = NpgsqlDataSource.Create(Required("FILEEXPORT_TEST_DB_API"));
await using var db = await admin.OpenConnectionAsync();
var ct = CancellationToken.None;
async Task Execute(string sql, params object[] args)
{
    await using var cmd = db.Command(null, sql, args);
    await cmd.ExecuteNonQueryAsync(ct);
}
async Task<object?> Scalar(string sql, params object[] args)
{
    await using var cmd = db.Command(null, sql, args);
    return await cmd.ExecuteScalarAsync(ct);
}
var applicant = Guid.NewGuid();
var reviewer = Guid.NewGuid();
await Execute("INSERT INTO app_user(id,login,password_hash) VALUES($1,'test-applicant','test'),($2,'test-reviewer','test')",applicant,reviewer);
await Execute("INSERT INTO user_role(user_id,role) VALUES($1,'Applicant'),($2,'Approver')",applicant,reviewer);
var root = Path.Combine(Path.GetTempPath(), "fileexport-db-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var files = new RequestFiles(root);
    var tools = new DocumentTools(new ConfigurationBuilder().Build());
    var worker = new ScanWorker(scanner,files,tools,NullLogger<ScanWorker>.Instance);
    var requests = new RequestStore(api,files);
    var actor = new Actor(reviewer,"test-reviewer",["Approver"]);
    async Task<Guid> Seed(string name, byte[] content)
    {
        var request = Guid.NewGuid();
        var file = Guid.NewGuid();
        var storage = Guid.NewGuid();
        using var stream = new MemoryStream(content);
        var saved = await files.SaveAsync(storage,stream,ct);
        await Execute("INSERT INTO export_request(id,requester_id,reviewer_id,recipient,purpose,status) VALUES($1,$2,$3,'test','test','Scanning')",request,applicant,reviewer);
        await Execute("INSERT INTO request_file(id,storage_id,request_id,file_name,length,sha256) VALUES($1,$2,$3,$4,$5,$6)",file,storage,request,name,saved.Length,saved.Digest);
        return request;
    }
    var plain = await Seed("report.txt",Encoding.UTF8.GetBytes("普通测试文件"));
    Assert(await worker.ProcessAsync(ct),"plain file picked");
    Assert((string?)await Scalar("SELECT status FROM export_request WHERE id=$1",plain)=="Review","complete scan moves to review");
    Assert((string?)await Scalar("SELECT scan_status FROM request_file WHERE request_id=$1",plain)=="Complete","complete result committed");
    using var zipBuffer = new MemoryStream();
    using (var zip = new ZipArchive(zipBuffer,ZipArchiveMode.Create,true))
    {
        using var text = new StreamWriter(zip.CreateEntry("unknown.bin").Open());
        text.Write("测试不可完整检测的成员");
    }
    var archive = await Seed("sample.zip",zipBuffer.ToArray());
    Assert(await worker.ProcessAsync(ct),"archive picked");
    Assert((string?)await Scalar("SELECT status FROM export_request WHERE id=$1",archive)=="Review","incomplete archive reaches reviewer");
    Assert((string?)await Scalar("SELECT scan_status FROM request_file WHERE request_id=$1",archive)=="Incomplete","incomplete evidence retained");
    Assert((long?)await Scalar("SELECT count(*) FROM approval_notification WHERE request_id=$1 AND kind='Review' AND user_id=$2",archive,reviewer)==1,"reviewer notified");
    Assert((await requests.ChangeAsync(actor,archive,"Approve","",ct)) is Microsoft.AspNetCore.Http.IStatusCodeHttpResult { StatusCode:204 },"reviewer can approve");
    Assert((string?)await Scalar("SELECT kind FROM approval_notification WHERE request_id=$1",archive)=="Approved","approval notification");
    var secondFile=Guid.NewGuid();
    using(var secondStream=new MemoryStream(Encoding.UTF8.GetBytes("第二个文件")))
    {
        var storage=Guid.NewGuid();var saved=await files.SaveAsync(storage,secondStream,ct);
        await Execute("INSERT INTO request_file(id,storage_id,request_id,file_name,length,sha256,scan_status) VALUES($1,$2,$3,'第二个文件.txt',$4,$5,'Complete')",secondFile,storage,archive,saved.Length,saved.Digest);
    }
    // 模拟已经写盘的输出机，验证提交、重发、手动弹出归还和自动弹出互相独立。
    var station = new StationIdentity(Guid.NewGuid(), new string('A',64));
    var binding = Guid.NewGuid();
    var job = Guid.NewGuid();
    await Execute("INSERT INTO station(id,certificate_sha256) VALUES ($1,$2)",station.Id,station.Fingerprint);
    await Execute("INSERT INTO media_binding(id,station_id,asset_tag,device_instance,hardware_serial,state) VALUES ($1,$2,'test','device','serial','Writing')",binding,station.Id);
    await Execute("UPDATE export_request SET status='Exporting' WHERE id=$1",archive);
    await Execute("INSERT INTO delivery(id,request_id,binding_id,station_id,actor_id,state,physical_write_started_at) VALUES ($1,$2,$3,$4,$5,'Writing',now())",job,archive,binding,station.Id,applicant);
    var deliveries = new DeliveryStore(api,files);
    await deliveries.EventAsync(station,job,new("WriteComplete",null),ct);
    Assert((string?)await Scalar("SELECT status FROM export_request WHERE id=$1",archive)=="Exporting","unverified write cannot complete");
    var fileId = (Guid)(await Scalar("SELECT id FROM request_file WHERE request_id=$1 AND file_name='sample.zip'",archive))!;
    await deliveries.EventAsync(station,job,new("FileVerified",fileId),ct);
    await deliveries.EventAsync(station,job,new("WriteComplete",null),ct);
    Assert((string?)await Scalar("SELECT status FROM export_request WHERE id=$1",archive)=="Exporting","partially verified write cannot complete");
    await deliveries.EventAsync(station,job,new("FileVerified",secondFile),ct);
    await deliveries.EventAsync(station,job,new("WriteComplete",null),ct);
    await deliveries.EventAsync(station,job,new("WriteComplete",null),ct);
    Assert((string?)await Scalar("SELECT status FROM export_request WHERE id=$1",archive)=="Delivered","verified write completes before eject");
    Assert((long?)await Scalar("SELECT count(*) FROM workflow_audit WHERE delivery_id=$1 AND action='Delivered'",job)==1,"write receipt idempotent");
    var written=await AuditApi.ReadRecordsAsync(api,null,null,null,null,"sample",null,null,1,ct);
    Assert(written.Records.Single().Category=="进行中"&&written.Records.Single().Stage=="文件已写入，尚未确认弹出","write receipt is not eject confirmation");
    await deliveries.EventAsync(station,job,new("Ejected",null),ct);
    var ejected=await AuditApi.ReadRecordsAsync(api,null,null,null,null,"sample",null,null,1,ct);
    Assert(ejected.Records.Single().Category=="已完成"&&ejected.Records.Single().FileCount==2&&ejected.Records.Single().Verified==2,"multi-file confirmed eject");
    await deliveries.ReturnAsync(station,job,new(binding,"device","serial","Begin"),ct);
    await deliveries.ReturnAsync(station,job,new(binding,"device","serial","Cleaned"),ct);
    Assert((string?)await Scalar("SELECT state FROM media_binding WHERE id=$1",binding)=="Available","manual eject and return allow next claim");
    Assert(await Scalar("SELECT has_table_privilege('fileexport_scan','approval_notification','UPDATE')") is false,"scanner still cannot update approval notifications");
    // 同一人具备两种权限时，可收到待办并以本人姓名签署。
    await Execute("UPDATE app_user SET full_name='张三' WHERE id=$1",applicant);
    await Execute("INSERT INTO user_role(user_id,role) VALUES ($1,'Approver')",applicant);
    var self = new Actor(applicant,"test-applicant",["Applicant","Approver"]);
    var own = Guid.NewGuid();
    await requests.CreateAsync(self,new(own,applicant,"接收方","用途",null),ct);
    await using var sample = new MemoryStream(Encoding.UTF8.GetBytes("测试"));
    await requests.UploadAsync(self,own,Guid.NewGuid(),"测试.txt",sample,ct);
    await requests.ChangeAsync(self,own,"Submit","",ct);
    Assert(await worker.ProcessAsync(ct),"self review scan");
    await requests.ChangeAsync(self,own,"Reject","",ct);
    Assert(await Scalar("SELECT signer_name='张三' AND decision_message='驳回申请' AND request_number LIKE '%-test-applicant-0003' FROM export_request WHERE id=$1",own) is true,"self review signature and daily number");
    await Execute("UPDATE system_settings SET retention_days=1 WHERE id=1");
    await Execute("UPDATE export_request SET status='Canceled' WHERE id=$1",plain);
    await Execute("INSERT INTO workflow_audit(request_id,action,occurred_at) VALUES($1,'Cancel',clock_timestamp()-interval '2 days')",plain);
    var retention = new FileRetentionWorker(scanner,files,0,NullLogger<FileRetentionWorker>.Instance);
    await retention.MarkExpiredAsync(ct);
    Assert(await Scalar("SELECT purge_started_at IS NOT NULL FROM export_request WHERE id=$1",plain) is true,"retention works with column-level privileges");
    var grouped=await AuditApi.ReadRecordsAsync(api,null,null,null,null,null,null,null,1,ct);
    Assert(grouped.Records.Count(r=>r.Request==archive)==1,"one audit row per request");
    Assert(grouped.Records.Any(r=>r.Request==archive&&r.Stage=="介质已归还"),"returned delivery state");
    Assert(grouped.Records.Any(r=>r.Request==plain&&r.Category=="已撤销"),"canceled request remains visible");
    Assert(grouped.Records.Any(r=>r.Request==own&&r.Category=="已驳回"),"rejected request remains visible");
    var groupedFile=await AuditApi.ReadRecordsAsync(api,null,null,null,null,"sample",null,null,1,ct);
    Assert(groupedFile.Records.Count==1&&groupedFile.Records[0].Request==archive,"partial filename returns request");
    var audit=await AuditApi.ReadDetailAsync(api,archive,ct);
    Assert(audit is not null&&audit.Files.Count==2&&audit.Files.All(f=>f.VerifiedAttempts.SequenceEqual(new[]{1}))&&audit.Events.Any(e=>e.Action=="介质归还完成")&&audit.Events.Count(e=>e.Action=="文件核验完成")==2,"real verification and return events");
    Console.WriteLine("Scanner PostgreSQL permissions, audit grouping, complete scan, manual archive approval and retention: PASS");
}
finally { Directory.Delete(root,true); }
