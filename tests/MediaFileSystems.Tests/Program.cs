using System.Security.Cryptography;
using FileExport.WindowsMedia;
using FileExport.MediaPolicy;

var boot = new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc);
var eject = boot.AddHours(1);
var removal = eject.AddSeconds(1);
var arrival = eject.AddHours(1);
var now = arrival.AddMinutes(1);
Assert(ReturnConnectionEvidence.CanConfirm(true, false, false, null, null, null, null, boot, now), "已确认拔出后正常归还");
Assert(ReturnConnectionEvidence.CanConfirm(false, true, true, null, null, null, null, boot, now), "原电脑其他端口归还");
Assert(ReturnConnectionEvidence.CanConfirm(false, false, true, eject, arrival, removal, boot, boot, now), "同端口拔出采样遗漏后的归还");
Assert(!ReturnConnectionEvidence.CanConfirm(false, false, true, eject, eject.AddSeconds(-1), removal, boot, boot, now), "安全弹出但未重新连接");
Assert(!ReturnConnectionEvidence.CanConfirm(false, false, false, eject, arrival, removal, boot, boot, now), "未经安全弹出且缺少物理证据");
Assert(!ReturnConnectionEvidence.CanConfirm(false, false, true, eject, arrival, removal, boot, eject.AddMinutes(1), now), "系统重启不能视为物理归还");
Assert(!ReturnConnectionEvidence.CanConfirm(false, false, true, eject, arrival, removal, removal, boot, now), "驱动重新安装不能视为物理归还");
Assert(!ReturnConnectionEvidence.CanConfirm(false, false, true, eject, arrival, null, boot, boot, now), "缺少连接记录不自动清理");
var originalStation = Guid.NewGuid();
var returnStation = Guid.NewGuid();
var cycle = Guid.NewGuid();
var binding = new ActiveBinding(originalStation, @"USB\VID_1234&PID_5678\SERIAL", "SERIAL", MediaState.CheckedOut, cycle);
var observed = new MediaObservation(binding.DeviceInstanceId, binding.HardwareSerial, true, cycle);
Assert(MediaInsertionPolicy.Evaluate(returnStation, binding, observed) == InsertionDecision.RequestReturnCleaning, "其他已认证电脑归还");
Assert(MediaInsertionPolicy.Evaluate(returnStation, binding, observed with { ReinsertedAfterCheckoutId = Guid.NewGuid() }) == InsertionDecision.Isolate, "拒绝过期借出周期");
Assert(MediaInsertionPolicy.Evaluate(returnStation, binding, observed with { HardwareSerial = "OTHER" }) == InsertionDecision.Isolate, "拒绝其他设备");
Assert(MediaInsertionPolicy.Evaluate(returnStation, binding, observed with { VerifiedExportDisk = false }) == InsertionDecision.Isolate, "拒绝未核验专用接口");

Assert(PrivateUsbMedia.LedgerFileName(binding.DeviceInstanceId) ==
    PrivateUsbMedia.LedgerFileName(binding.DeviceInstanceId.ToLowerInvariant()), "同一设备实例大小写共用借出记录");
Assert(PrivateUsbMedia.LedgerFileName(binding.DeviceInstanceId) !=
    PrivateUsbMedia.LedgerFileName(binding.DeviceInstanceId + "-OTHER"), "不同专用盘独立保存借出记录");
UsbProvisioning.VerifyInboxDriverSelection();
Console.WriteLine("WinUSB inbox driver selection: PASS (read-only native Windows enumeration)");

var root = Path.Combine(Path.GetTempPath(), "FileExport-media-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var source = Path.Combine(root, "source.bin");
    var data = RandomNumberGenerator.GetBytes(150_001);
    File.WriteAllBytes(source, data);
    var payload = new ApprovedPayload(Guid.NewGuid(), "测试文件.bin", source, data.Length,
        Convert.ToHexString(SHA256.HashData(data)));
    foreach (var format in new[] { "NTFS", "exFAT", "FAT32" })
    {
        using var disk = new ImageDisk(Path.Combine(root, format + ".img"));
        var steps = new List<int>();
        var expected = ExportVolume.Initialize(disk, format, CancellationToken.None, (step, _) => steps.Add(step));
        Assert(steps.Count >= 3 && steps.First() == 2 && steps.Contains(3) && steps.Last() == 4 &&
            steps.SequenceEqual(steps.OrderBy(step => step)), format + " 真实初始化阶段进度");
        var volume = new ExportVolume(disk);
        Assert(volume.InspectLayout() == expected && volume.IsEmpty(), format + " 初始化");
        var writeProgress = new List<int>();
        var result = volume.Write([payload], CancellationToken.None, (percent, _) => writeProgress.Add(percent));
        Assert(result.Complete && result.VerifiedFiles.SequenceEqual(new[] { payload.Id }), format + " 写入及读回");
        Assert(writeProgress.Count >= 2 && writeProgress.Last() == 100 &&
            writeProgress.All(p => p >= 0 && p <= 100) &&
            writeProgress.SequenceEqual(writeProgress.OrderBy(p => p)), format + " 写入进度");
        var reopened = new ExportVolume(disk);
        Assert(reopened.Verify([payload], CancellationToken.None), format + " 重启后重新验证文件");
        Assert(!reopened.Verify([payload with { Sha256 = new string('0', 64) }], CancellationToken.None), format + " 拒绝校验值不匹配的文件");
        Assert(!volume.IsEmpty(), format + " 文件存在");
        volume.Clean(expected, CancellationToken.None);
        Assert(volume.IsEmpty() && volume.InspectLayout() == expected, format + " 归还清理");
        var folderA = payload with { Id = Guid.NewGuid(), Name = "同名.txt", Folder = "req-1" };
        var folderB = payload with { Id = Guid.NewGuid(), Name = "同名.txt", Folder = "req-2" };
        var batch = volume.Write([folderA, folderB], CancellationToken.None);
        Assert(batch.Complete && batch.VerifiedFiles.Length == 2, format + " 按申请目录批量写入");
        Assert(new ExportVolume(disk).Verify([folderA, folderB], CancellationToken.None), format + " 批量目录复核");
        volume.Clean(expected, CancellationToken.None);
        Assert(volume.IsEmpty(), format + " 批量写入后清理");
        var previous = disk.Writes;
        try { volume.Clean(expected with { Length = expected.Length - 1 }, CancellationToken.None); throw new Exception("不匹配的分区未被拒绝"); }
        catch (InvalidDataException) { }
        Assert(disk.Writes == previous, format + " 错误分区无写入");
        Console.WriteLine(format + ": PASS");
    }
}
finally { Directory.Delete(root, true); }

static void Assert(bool ok, string name)
{
    if (!ok) throw new Exception("测试失败：" + name);
}

sealed class ImageDisk : IBlockDisk, IDisposable
{
    private readonly FileStream file;
    public uint Sectors => 1_310_720;
    public int Writes { get; private set; }
    public ImageDisk(string path)
    {
        file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        file.SetLength((long)Sectors * 512);
    }
    public void Transfer(uint first, byte[] data, bool read)
    {
        if (data.Length % 512 != 0 || (ulong)first + (uint)(data.Length / 512) > Sectors)
            throw new IOException("测试镜像访问越界");
        file.Position = (long)first * 512;
        if (read) file.ReadExactly(data);
        else { file.Write(data); Writes++; }
    }
    public void Flush() => file.Flush();
    public void Dispose() => file.Dispose();
}
