namespace FileExport.MediaPolicy;

public enum MediaState
{
    Unknown, Available, Writing, CheckedOut, Cleaning, Lost, NeedsReview
}

public enum InsertionDecision
{
    Isolate, AwaitApprovedClaim, RequestReturnCleaning
}

// 服务器只返回当前有效绑定；借出周期由每次成功借出时的服务端记录确定。
public sealed record ActiveBinding(
    Guid StationId, string DeviceInstanceId, string HardwareSerial,
    MediaState State, Guid? CheckoutId);

// 设备层仅在确认同一物理盘已经拔出并重新插入时提供对应的借出周期。
// 当前句柄须已确认指向受保护的单数据卷 USB 盘，且排除系统盘和内部磁盘。
public sealed record MediaObservation(
    string DeviceInstanceId, string HardwareSerial, bool VerifiedExportDisk,
    Guid? ReinsertedAfterCheckoutId);

public static class MediaInsertionPolicy
{
    public static InsertionDecision Evaluate(
        Guid authenticatedStationId, ActiveBinding? binding, MediaObservation? device)
    {
        if (authenticatedStationId == Guid.Empty || binding is null ||
            binding.StationId != authenticatedStationId || device is not { VerifiedExportDisk: true } ||
            !SameIdentifier(binding.DeviceInstanceId, device.DeviceInstanceId, StringComparison.OrdinalIgnoreCase) ||
            !SameIdentifier(binding.HardwareSerial, device.HardwareSerial, StringComparison.Ordinal))
            return InsertionDecision.Isolate;

        // 已借出的盘必须与本次拔插证据属于同一借出周期，避免旧事件触发清理。
        return binding.State switch
        {
            MediaState.Available when binding.CheckoutId is null => InsertionDecision.AwaitApprovedClaim,
            MediaState.CheckedOut when binding.CheckoutId is Guid cycle && cycle != Guid.Empty &&
                device.ReinsertedAfterCheckoutId == cycle => InsertionDecision.RequestReturnCleaning,
            _ => InsertionDecision.Isolate
        };
    }

    private static bool SameIdentifier(string expected, string actual, StringComparison comparison) =>
        !string.IsNullOrWhiteSpace(expected) &&
        string.Equals(expected, actual, comparison);
}
