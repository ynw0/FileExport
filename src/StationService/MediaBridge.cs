using FileExport.MediaPolicy;
using FileExport.WindowsMedia;

namespace FileExport.StationService;

internal sealed record BridgeOperation(string Action, Guid? Job = null, string? DeviceInstanceId = null,
    string? HardwareSerial = null, string? Attachment = null, IReadOnlyList<StagedFile>? Files = null);
internal sealed record StagedFile(Guid Id, string Name, string Path, long Length, string Sha256, string? Folder = null);
internal sealed record BridgeReply(bool Ok, string? Attachment, MediaObservation? Observation, bool InitializedEmpty,
    Guid[]? VerifiedFiles, string? FileSystem = null, string? Failure = null);

internal sealed class MediaBridge(string stationData) : IDisposable
{
    private readonly PrivateUsbMedia media = new(stationData);

    internal IReadOnlyList<BindingCandidate> ListEligibleMedia(CancellationToken ct, Action<string>? diagnostic = null) => media.ListEligibleMedia(ct, diagnostic);

    internal IReadOnlyList<(string InstanceId, string Serial)> ConnectedExportDisks() => media.ConnectedExportDisks();

    internal BindingCandidate? InspectSelectedMedia(string instance, string serial) =>
        media.InspectSelectedMedia(instance, serial);

    internal async Task<BindingCandidate> ConfigureSelectedMediaAsync(BindingCandidate candidate, CancellationToken ct, bool automatic = false)
    {
        if (!candidate.NeedsConfiguration) return candidate;
        if (automatic) await UsbProvisioningClient.AutoConfigureAsync(candidate.DeviceInstanceId, ct);
        else await UsbProvisioningClient.ConfigureAsync(candidate.DeviceInstanceId, ct);
        // PnP 重新枚举存在延时；仅在设备确实进入私有接口、权限检查通过后继续。
        for (int attempt = 0; attempt < 40; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var device = media.InspectSelectedMedia(candidate.DeviceInstanceId, candidate.HardwareSerial);
            if (device is not null && !device.NeedsConfiguration) return device;
            await Task.Delay(250, ct);
        }
        await UsbProvisioningClient.QuarantineAsync(candidate.DeviceInstanceId, ct);
        throw new IOException("设备驱动或访问权限未通过验证，已停止绑定。");
    }

    internal BindingCandidate InitializeSelectedMedia(string instance, string serial, long capacityBytes,
        string format, CancellationToken ct, Action<int, string>? progress = null) =>
        media.InitializeSelectedMedia(instance, serial, capacityBytes, format, ct, progress);

    internal Task EjectIdleAsync(string instance, string serial, CancellationToken ct) =>
        media.EjectIdleAsync(instance, serial, UsbProvisioningClient.EjectAsync, ct);
    internal void ReleaseIdleHandle() => media.ReleaseIdleHandle();
    internal bool SamplePhysicalRemoval() => media.SamplePhysicalRemoval();
    internal string? PendingEject(Guid job, string instance) => media.PendingEject(job, instance);
    internal bool EjectWasConfirmed(Guid job,string instance,string serial,string attachment) => media.EjectWasConfirmed(job,instance,serial,attachment);
    internal bool EjectDevicePresent(Guid job,string instance,string serial,string attachment) => media.EjectDevicePresent(job,instance,serial,attachment);

    internal async Task<BridgeReply> ExecuteAsync(BridgeOperation operation, CancellationToken ct, Action<int,string>? progress = null)
    {
        // 底层 USB 命令有独立的传输超时；不因整个大文件操作持续超过固定时长而中断。
        if (operation.Action == "Observe")
        {
            if (string.IsNullOrEmpty(operation.DeviceInstanceId))
                throw new InvalidDataException("缺少已绑定盘的设备实例。");
            var observation = media.Observe(operation.DeviceInstanceId, operation.Job,ct);
            return new BridgeReply(true, observation.Attachment, observation.Media,
                observation.InitializedEmpty, null, observation.FileSystem);
        }

        if (operation.Job is not Guid job || operation.DeviceInstanceId is not { Length: > 0 } instance ||
            operation.HardwareSerial is not { Length: > 0 } serial || operation.Attachment is not { Length: > 0 } attachment)
            throw new InvalidDataException("介质操作缺少已验证的设备和作业身份。");
        switch (operation.Action)
        {
            case "Write":
                var files = operation.Files?.Select(file => new ApprovedPayload(file.Id, file.Name, file.Path,
                    file.Length, file.Sha256, file.Folder)).ToArray()
                    ?? throw new InvalidDataException("缺少服务器批准的写入清单。");
                var written = media.Write(job, instance, serial, attachment, files, ct, progress);
                return new BridgeReply(written.Complete, null, null, false, written.VerifiedFiles, Failure: written.Failure);
            case "Eject":
                await media.EjectAsync(job, instance, serial, attachment, UsbProvisioningClient.EjectAsync, ct);
                break;
            case "Clean":
                media.Clean(job, instance, serial, attachment, ct, progress);
                break;
            default:
                throw new InvalidDataException("无效的受控介质操作。");
        }
        return new BridgeReply(true, null, null, false, null);
    }

    public void Dispose() => media.Dispose();
}
