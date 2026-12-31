using System.Security.Principal;
using System.Security.AccessControl;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.WindowsMedia;

public sealed record PrivateObservation(string? Attachment, MediaObservation? Media, bool InitializedEmpty, string? FileSystem = null);

public sealed class PrivateUsbMedia : IDisposable
{
    private readonly string ledgerDirectory;
    private readonly SecurityIdentifier serviceSid;
    private Attachment? attached;
    private readonly object ledgerGate = new();

    public PrivateUsbMedia(string stationDirectory)
    {
        if (!Path.IsPathFullyQualified(stationDirectory) ||
            new DriveInfo(Path.GetPathRoot(stationDirectory)!).DriveType != DriveType.Fixed)
            throw new ArgumentException("输出服务数据目录必须为本机固定存储的绝对路径。");
        ledgerDirectory = stationDirectory;
        serviceSid = (SecurityIdentifier)new NTAccount(StationSecurity.AccountName).Translate(typeof(SecurityIdentifier));
        using var identity = WindowsIdentity.GetCurrent();
        if (!serviceSid.Equals(identity.User))
            throw new UnauthorizedAccessException("只能由 FileExportStation 的专用服务账户访问设备。");
        EnsurePrivateDirectory(stationDirectory);
        MigrateLegacyLedger();
    }

    public IReadOnlyList<(string InstanceId, string Serial)> ConnectedExportDisks()
    {
        var found = new List<(string InstanceId, string Serial)>();
        foreach (var device in DeviceDiscovery.ListPrivate(serviceSid))
        {
            if (ExportDeviceIdentity.TryParse(device.InstanceId, out _, out _, out var serial))
                found.Add((device.InstanceId, serial));
        }
        return found;
    }

    public IReadOnlyList<BindingCandidate> ListEligibleMedia(CancellationToken ct, Action<string>? diagnostic = null)
    {
        var candidates = new List<BindingCandidate>();
        foreach (var device in DeviceDiscovery.ListPrivate(serviceSid))
        {
            ct.ThrowIfCancellationRequested();
            var candidate = InspectCandidate(device, diagnostic);
            if (candidate is not null) candidates.Add(candidate);
        }
        candidates.AddRange(UsbProvisioning.ListCandidates(diagnostic).Where(candidate => !candidates.Any(known =>
            known.DeviceInstanceId.Equals(candidate.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))));
        return candidates.GroupBy(candidate => candidate.HardwareSerial, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    public BindingCandidate? InspectSelectedMedia(string instanceId, string serial)
    {
        var device = DeviceDiscovery.FindPrivate(instanceId, serviceSid);
        var candidate = device is null ? null : InspectCandidate(device);
        return string.Equals(candidate?.HardwareSerial, serial, StringComparison.OrdinalIgnoreCase) ? candidate : null;
    }

    private BindingCandidate? InspectCandidate(PrivateInterface device, Action<string>? diagnostic = null)
    {
        try
        {
            if (attached is { } active && active.Interface == device && active.Disk.CheckHandle())
                return CreateCandidate(device, active.Disk);
            using var probe = new BulkDisk(device);
            return CreateCandidate(device, probe);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            diagnostic?.Invoke(error is InvalidDataException ? error.Message : error is System.ComponentModel.Win32Exception win32
                ? $"私有设备接口无法访问（Windows 错误 {win32.NativeErrorCode}）" : "私有设备接口无法打开或设备身份校验失败");
            return null;
        }
    }

    private static BindingCandidate CreateCandidate(PrivateInterface device, BulkDisk disk)
    {
        var hardware = device.InstanceId.Split('\\')[1].ToUpperInvariant();
        var asset = $"USB-{hardware[4..8]}-{hardware[13..17]}-{disk.Serial}";
        return new(device.InstanceId, disk.Serial, asset, disk.Model, (long)disk.Sectors * BulkDisk.SectorSize);
    }

    public BindingCandidate InitializeSelectedMedia(string instanceId, string serial, long capacityBytes,
        string format, CancellationToken ct, Action<int, string>? progress = null)
    {
        // 只接受现有私有接口，并重新核对实际物理设备；不使用盘符、任意路径或磁盘编号。
        var device = DeviceDiscovery.FindPrivate(instanceId, serviceSid)
            ?? throw new IOException("目标 U 盘已拔出或设备保护未生效。");
        CloseAttachment();
        using var disk = new BulkDisk(device,ct);
        var candidate = CreateCandidate(device, disk);
        if (!string.Equals(candidate.HardwareSerial, serial, StringComparison.Ordinal) ||
            candidate.CapacityBytes != capacityBytes || !disk.CheckHandle() ||
            DeviceDiscovery.FindPrivate(instanceId, serviceSid) != device)
            throw new IOException("目标设备身份或容量已变化，停止格式化。");
        using var cancellation = disk.RegisterCancellation(ct);
        ExportVolume.Initialize(disk, format, ct, progress);
        return candidate;
    }

    // Observe the physical port independently of API traffic and device I/O.
    // PnP removal by itself may only indicate logical eject, not physical removal.
    public bool SamplePhysicalRemoval()
    {
        lock (ledgerGate)
        {
            bool removed = false;
            Exception? failure = null;
            foreach (string path in Directory.EnumerateFiles(ledgerDirectory, "physical-media-*.json"))
            {
                try { removed |= SampleLedger(ReadLedgerFile(path)); }
                catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or
                    UnauthorizedAccessException or JsonException or InvalidDataException)
                { failure ??= error; }
            }
            // 一个端口查询失败不阻止其他盘的物理拔出记录。
            if (failure is not null) throw new IOException("部分专用盘的端口状态未能确认。", failure);
            return removed;
        }
    }

    private bool SampleLedger(PhysicalLedger? ledger)
    {
        if (ledger is not { Removed: false, Cleaned: false } || (!ledger.Ejected && ledger.ReadyFiles is not { Length: > 0 })) return false;
        var presence = DeviceDiscovery.PortStatus(ledger.Hub, ledger.Port);
        if (presence == PortPresence.Connected && !ledger.ConnectedAfterEject)
            SaveLedger(ledger with { ConnectedAfterEject = true });
        else if (presence == PortPresence.Empty && ledger.ConnectedAfterEject)
        {
            SaveLedger(ledger with { Removed = true });
            return true;
        }
        return false;
    }

    public string? PendingEject(Guid job, string instance)
    {
        var ledger = ReadLedger(instance);
        return ledger is { Ejected: false, Removed: false, Cleaned: false, ReadyFiles.Length: > 0 } && ledger.Job == job
            ? ledger.EjectAttachment : null;
    }

    public bool EjectWasConfirmed(Guid job, string instance, string serial, string attachment)
    {
        var ledger = ReadLedger(instance);
        return ledger is { Ejected: true } && ledger.Job == job &&
            ledger.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) && ledger.Serial == serial &&
            ledger.EjectAttachment == attachment;
    }

    public bool EjectDevicePresent(Guid job, string instance, string serial, string attachment)
    {
        var ledger = ReadLedger(instance);
        if (ledger is not { Ejected: false, Removed: false, Layout: not null, ReadyFiles: { Length: > 0 } } ||
            ledger.Job != job || ledger.EjectAttachment != attachment ||
            !ledger.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) || ledger.Serial != serial)
            return false;
        var device = DeviceDiscovery.FindPrivate(instance, serviceSid);
        return device is not null && device.Port == ledger.Port &&
            DeviceDiscovery.HubInstance(device.Parent).Equals(ledger.Hub, StringComparison.OrdinalIgnoreCase);
    }

    public PrivateObservation Observe(string instanceId, Guid? checkout,CancellationToken ct=default)
    {
        var ledger = ReadLedger(instanceId);
        bool loanOnThisPc = ledger is { Cleaned: false } && checkout == ledger.Job;
        if (loanOnThisPc && ledger is { Removed: false })
        {
            lock (ledgerGate)
            {
                try { _ = SampleLedger(ReadLedger(instanceId)); }
                catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                { /* 后台监测器记录端口查询异常。 */ }
                ledger = ReadLedger(instanceId);
            }
        }
        var current = DeviceDiscovery.FindPrivate(instanceId, serviceSid);
        if (current is null)
        {
            CloseAttachment();
            return new(null, null, false);
        }
        string hub = DeviceDiscovery.HubInstance(current.Parent);
        if (loanOnThisPc && ledger is { Removed: false } pending)
        {
            // 同一设备出现在不同物理端口，本身就是重新连接的证据。
            bool changedPort = !hub.Equals(pending.Hub, StringComparison.OrdinalIgnoreCase) || current.Port != pending.Port;
            DateTime now = DateTime.UtcNow;
            DateTime boot = now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            // 兼容升级前的借出记录：仅使用成功弹出后持久化的文件时间作为参考。
            DateTime reference = pending.EjectionReferenceUtc ?? File.GetLastWriteTimeUtc(LedgerPath(instanceId));
            bool canConfirm = ReturnConnectionEvidence.CanConfirm(false, changedPort, pending.Ejected,
                reference, pending.Ejected && !changedPort ? DeviceDiscovery.ConnectionDate(current.DevNode, 102) : null,
                pending.Ejected && !changedPort ? DeviceDiscovery.ConnectionDate(current.DevNode, 103) : null,
                pending.Ejected && !changedPort ? DeviceDiscovery.ConnectionDate(current.DevNode, 100) : null, boot, now);
            if (!canConfirm || !current.InstanceId.Equals(pending.Instance, StringComparison.OrdinalIgnoreCase))
            {
                CloseAttachment();
                return new(null, null, false);
            }
        }
        if (attached is null || attached.Interface != current || !attached.Disk.CheckHandle())
        {
            CloseAttachment();
            attached = new Attachment(Guid.NewGuid().ToString("N"), current, hub, new BulkDisk(current,ct));
        }
        var value = attached;
        using var cancellation=value.Disk.RegisterCancellation(ct);
        ct.ThrowIfCancellationRequested();
        if (loanOnThisPc && ledger is { Removed: false } original && MatchesIdentity(value, original))
        {
            lock (ledgerGate)
            {
                // 已独占打开当前受控接口并核验硬件序列号后，才持久化补充的归还证据。
                var latest = ReadLedger(instanceId);
                if (latest is { Cleaned: false } && latest.Job == original.Job && MatchesIdentity(value, latest))
                {
                    ledger = latest with { Removed = true };
                    SaveLedger(ledger);
                }
            }
        }
        // 跨电脑使用服务器当前借出周期及当前受控盘身份，不依赖原电脑本地记录。
        var observedReturn = loanOnThisPc && ledger is { Removed: true } && MatchesIdentity(value, ledger)
            || checkout is Guid && !loanOnThisPc;
        var observation=new MediaObservation(current.InstanceId,value.Disk.Serial,true,observedReturn?checkout:null);
        try
        {
            var volume = checkout is null ? new ExportVolume(value.Disk) : null;
            var initialized = volume?.IsEmpty() == true;
            return new(value.Id,observation,initialized,initialized?volume!.InspectLayout().FileSystem:null);
        }
        catch(Exception error) when(!ct.IsCancellationRequested&&error is IOException or InvalidDataException)
        {
            return new(value.Id,observation,false);
        }
    }

    private void EnsurePrivateDirectory(string path)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var trustedInstaller = new NTAccount(@"NT SERVICE\TrustedInstaller").Translate(typeof(SecurityIdentifier));
        bool Allowed(IdentityReference? identity) => serviceSid.Equals(identity) || administrators.Equals(identity) ||
            system.Equals(identity) || trustedInstaller.Equals(identity);

        var root = new DirectoryInfo(path);
        var access = ReadDirectoryAccess(root);
        var rules = access.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>();
        if (!Allowed(access.GetOwner(typeof(SecurityIdentifier))) || !access.AreAccessRulesProtected ||
            rules.Any(rule => rule.AccessControlType == AccessControlType.Allow && !Allowed(rule.IdentityReference)) ||
            !rules.Any(rule => rule.AccessControlType == AccessControlType.Allow && serviceSid.Equals(rule.IdentityReference) &&
                (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify &&
                !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)))
            throw new UnauthorizedAccessException("任务日志和待写文件目录的 ACL 未按输出服务要求隔离。");

        const FileSystemRights replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x10000000;
        for (var parent = root.Parent; parent is not null; parent = parent.Parent)
        {
            var parentAccess = ReadDirectoryAccess(parent);
            if (!Allowed(parentAccess.GetOwner(typeof(SecurityIdentifier))) ||
                parentAccess.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                    .Any(rule => rule.AccessControlType == AccessControlType.Allow && !Allowed(rule.IdentityReference) &&
                        !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) && (rule.FileSystemRights & replace) != 0))
                throw new UnauthorizedAccessException("输出服务数据目录的父路径可被其他账号替换。");
        }
    }

    private static DirectorySecurity ReadDirectoryAccess(DirectoryInfo directory)
    {
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("输出服务数据目录必须预先创建，且路径不能经过链接。");
        var access = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        if (new RawSecurityDescriptor(access.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null)
            throw new UnauthorizedAccessException("输出服务数据目录路径缺少受限的访问控制表。");
        return access;
    }

    public MediaWriteResult Write(Guid job, string instance, string serial, string attachment,
        IReadOnlyList<ApprovedPayload> files, CancellationToken ct, Action<int,string>? progress = null)
    {
        if (job == Guid.Empty) throw new InvalidDataException("缺少写入作业号。");
        var current = RequireAttachment(instance, serial, attachment);
        // 当前写入已由服务器为新的可用借出周期授权，且 ExportVolume.Write 会再次验证空盘。
        // 其他电脑已归还时，本机旧借出记录不能继续阻止新的合法写入。
        using var cancellation = current.Disk.RegisterCancellation(ct);
        var volume = new ExportVolume(current.Disk);
        var result = volume.Write(files, ct, progress);
        if (result.Complete)
        {
            // Persist the verified delivery before releasing the exclusive handle.
            SaveLedger(new PhysicalLedger(job, instance, serial, current.Hub, current.Interface.Port,
                attachment, false, true, false, false, volume.InspectLayout(),
                files.ToArray()));
        }
        return result;
    }

    // Status probes do not need to retain an exclusive handle on an available disk.
    public void ReleaseIdleHandle() => CloseAttachment();

    public async Task EjectIdleAsync(string instance, string serial,
        Func<string, string, uint, CancellationToken, Task> eject, CancellationToken ct)
    {
        var device = DeviceDiscovery.FindPrivate(instance, serviceSid)
            ?? throw new IOException("未检测到已绑定的 U 盘，或设备已经弹出。");
        // No open file/device handle may survive the idle flush, even if it fails.
        CloseAttachment();
        using (var disk = new BulkDisk(device,ct))
        {
            using var cancellation=disk.RegisterCancellation(ct);
            if (!string.Equals(disk.Serial, serial, StringComparison.OrdinalIgnoreCase))
                throw new IOException("U 盘身份与绑定记录不一致。");
            disk.Flush();
        }
        await eject(instance, DeviceDiscovery.HubInstance(device.Parent), device.Port, ct);
    }

    public async Task EjectAsync(Guid job, string instance, string serial, string attachment,
        Func<string, string, uint, CancellationToken, Task> eject, CancellationToken ct)
    {
        var existing = ReadLedger(instance);
        if (existing is { Ejected: true } && existing.Job == job &&
            existing.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) && existing.Serial == serial &&
            existing.EjectAttachment == attachment) return;

        PhysicalLedger pending;
        try
        {
            if (attached is not null && attached.Id == attachment)
            {
                var current = RequireAttachment(instance, serial, attachment);
                using var cancellation = current.Disk.RegisterCancellation(ct);
                current.Disk.Flush();
                pending = existing is { Ejected: false } && existing.Job == job && existing.EjectAttachment == attachment
                    ? existing : new PhysicalLedger(job, instance, serial, current.Hub, current.Interface.Port,
                        attachment, false, false, false, false, new ExportVolume(current.Disk).InspectLayout());
            }
            else
            {
                // Restart/retry: only resume a locally persisted, fully verified write.
                if (existing is not { Ejected: false, Removed: false, Layout: not null, ReadyFiles: { Length: > 0 } } ||
                    existing.Job != job || existing.EjectAttachment != attachment ||
                    !existing.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) || existing.Serial != serial)
                    throw new IOException("缺少可恢复的已写入文件记录，请管理员核对。");
                CloseAttachment();
                var device = DeviceDiscovery.FindPrivate(instance, serviceSid)
                    ?? throw new IOException("请连接原外发 U 盘，或联系管理员核对弹出状态。");
                using var disk = new BulkDisk(device,ct);
                using var cancellation = disk.RegisterCancellation(ct);
                var hub = DeviceDiscovery.HubInstance(device.Parent);
                if (disk.Serial != serial || hub != existing.Hub || device.Port != existing.Port)
                    throw new IOException("设备身份或连接端口与原作业不一致。");
                var volume = new ExportVolume(disk);
                if (volume.InspectLayout() != existing.Layout ||
                    !volume.Verify(existing.ReadyFiles, ct))
                    throw new IOException("U 盘内容与原已核验文件清单不一致。");
                disk.Flush();
                pending = existing;
            }
            lock (ledgerGate)
            {
                if (ReadLedger(instance) is { Removed: true } removed && removed.Job == job)
                    throw new IOException("已检测到专用盘拔出。");
                SaveLedger(pending with { ConnectedAfterEject = true, EjectionReferenceUtc = DateTime.UtcNow });
            }
        }
        finally { CloseAttachment(); }

        // Do not reopen the device after a Windows veto. Retry revalidates the
        // durable write record, and leaves the device free for Windows eject.
        await eject(instance, pending.Hub, pending.Port, ct);
        lock (ledgerGate)
        {
            var latest = ReadLedger(instance) ?? throw new IOException("找不到本次写盘记录。");
            SaveLedger(latest with { Ejected = true });
        }
        // The independent monitor may also sample this ledger. Never overwrite
        // its removal evidence with a stale snapshot.
        try { lock (ledgerGate) _ = SampleLedger(ReadLedger(instance)); }
        catch (IOException) { }
    }

    public void Clean(Guid job, string instance, string serial, string attachment, CancellationToken ct,
        Action<int, string>? progress = null)
    {
        var current = RequireAttachment(instance, serial, attachment);
        var previous = ReadLedger(instance);
        if (previous is { Cleaned: true, Job: var done } && done == job &&
            previous.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) && previous.Serial == serial)
            return;
        // 本机写出的盘仍要先拔出再插入。其他电脑没有这份记录，按盘上现有的单一数据分区清理。
        bool loanOnThisPc = previous is { Cleaned: false, Job: var loan } && loan == job &&
            previous.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase) && previous.Serial == serial;
        VolumeLayout layout;
        if (loanOnThisPc)
        {
            if (previous is not { Removed: true } || !MatchesIdentity(current, previous) || previous.EjectAttachment == attachment)
                throw new InvalidOperationException("未取得此绑定盘在本借出周期内重新插入的物理证据。");
            layout = previous.Layout ?? throw new InvalidOperationException("旧版借出记录缺少分区信息，请由管理员核对介质。");
        }
        else
            layout = new ExportVolume(current.Disk).InspectLayout();
        using var cancellation = current.Disk.RegisterCancellation(ct);
        new ExportVolume(current.Disk).Clean(layout, ct, progress);
        SaveLedger(loanOnThisPc
            ? previous! with { Cleaned = true }
            : new PhysicalLedger(job, instance, serial, current.Hub, current.Interface.Port, attachment,
                true, true, true, true, layout));
    }

    private Attachment RequireAttachment(string instance, string serial, string attachment)
    {
        var current = attached;
        if (current is null || attachment != current.Id || serial != current.Disk.Serial ||
            !current.Interface.InstanceId.Equals(instance, StringComparison.OrdinalIgnoreCase) ||
            DeviceDiscovery.FindPrivate(instance, serviceSid) != current.Interface || !current.Disk.CheckHandle())
            throw new InvalidOperationException("设备已移除或当前设备身份与授权不一致。");
        return current;
    }

    private static bool MatchesIdentity(Attachment current, PhysicalLedger recorded) =>
        current.Interface.InstanceId.Equals(recorded.Instance, StringComparison.OrdinalIgnoreCase) &&
        current.Disk.Serial == recorded.Serial;

    internal static string LedgerFileName(string instance) =>
        "physical-media-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(instance.ToUpperInvariant()))) + ".json";

    private string LedgerPath(string instance) => Path.Combine(ledgerDirectory, LedgerFileName(instance));

    private static PhysicalLedger? ReadLedgerFile(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<PhysicalLedger>(File.ReadAllText(path))
            ?? throw new InvalidDataException("本地介质记录无效。")
        : null;

    private PhysicalLedger? ReadLedger(string instance)
    {
        lock (ledgerGate) return ReadLedgerFile(LedgerPath(instance));
    }

    private void MigrateLegacyLedger()
    {
        lock (ledgerGate)
        {
            string legacy = Path.Combine(ledgerDirectory, "physical-media.json");
            if (ReadLedgerFile(legacy) is not { } old) return;
            if (!File.Exists(LedgerPath(old.Instance)))
                SaveLedger(old with { EjectionReferenceUtc = old.EjectionReferenceUtc ??
                    (old.Ejected ? File.GetLastWriteTimeUtc(legacy) : null) });
            File.Delete(legacy);
        }
    }

    private void SaveLedger(PhysicalLedger value)
    {
        lock (ledgerGate)
        {
            string ledgerPath = LedgerPath(value.Instance);
            var temporary = ledgerPath + ".new";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, ledgerPath, overwrite: true);
        }
    }

    public void Dispose() => CloseAttachment();

    private void CloseAttachment()
    {
        attached?.Disk.Dispose();
        attached = null;
    }

    private sealed record Attachment(string Id, PrivateInterface Interface, string Hub, BulkDisk Disk);
    private sealed record PhysicalLedger(Guid Job, string Instance, string Serial, string Hub, uint Port,
        string EjectAttachment, bool Ejected, bool ConnectedAfterEject, bool Removed, bool Cleaned, VolumeLayout? Layout = null, ApprovedPayload[]? ReadyFiles = null,
        DateTime? EjectionReferenceUtc = null);
}
