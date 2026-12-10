using FileExport.MediaPolicy;

namespace FileExport.Server;

// BindingId 同时作为客户端此次绑定操作的幂等标识，改绑必须携带上一条绑定 ID。
internal sealed record BindRequest(Guid BindingId, Guid? PreviousBindingId, string AssetTag,
    string DeviceInstanceId, string HardwareSerial, bool VerifiedInitializedEmptyDisk, string FileSystem, long CapacityBytes)
{
    internal bool IsValid => BindingId != Guid.Empty && PreviousBindingId != Guid.Empty &&
        PreviousBindingId != BindingId && ValidText(AssetTag, 120) &&
        ValidText(DeviceInstanceId, 512) && ValidText(HardwareSerial, 256) && VerifiedInitializedEmptyDisk &&
        MediaPreparation.ValidFormat(FileSystem) && CapacityBytes > 0;

    internal static bool ValidText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value == value.Trim() && !value.Any(char.IsControl);
}

internal sealed record BindingView(Guid BindingId, string AssetTag, ActiveBinding Binding, string FileSystem);

internal sealed record MediaPreparation(Guid? PreviousBindingId, string AssetTag,
    string DeviceInstanceId, string HardwareSerial, long CapacityBytes, string FileSystem)
{
    internal bool IsValid => PreviousBindingId != Guid.Empty && CapacityBytes >= 0 &&
        BindRequest.ValidText(AssetTag, 120) && BindRequest.ValidText(DeviceInstanceId, 512) &&
        BindRequest.ValidText(HardwareSerial, 256) && ValidFormat(FileSystem);

    internal static bool ValidFormat(string? format) => format is "NTFS" or "exFAT" or "FAT32";
}
