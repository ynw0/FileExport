using FileExport.MediaPolicy;

namespace FileExport.Server;

// BindingId 同时作为客户端此次绑定操作的幂等标识，改绑必须携带上一条绑定 ID。
internal sealed record BindRequest(Guid BindingId, Guid? PreviousBindingId, string AssetTag,
    string DeviceInstanceId, string HardwareSerial, bool VerifiedInitializedEmptyDisk)
{
    internal bool IsValid => BindingId != Guid.Empty && PreviousBindingId != Guid.Empty &&
        PreviousBindingId != BindingId && ValidText(AssetTag, 120) &&
        ValidText(DeviceInstanceId, 512) && ValidText(HardwareSerial, 256) && VerifiedInitializedEmptyDisk;

    private static bool ValidText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && value == value.Trim() && !value.Any(char.IsControl);
}

internal sealed record BindingView(Guid BindingId, string AssetTag, ActiveBinding Binding);
// 避免凭据随记录对象的默认字符串表示进入诊断日志。
internal sealed class AdminCredentials(string login, string password)
{
    internal string Login { get; } = login;
    internal string Password { get; } = password;
}
