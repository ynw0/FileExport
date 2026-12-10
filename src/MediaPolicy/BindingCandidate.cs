namespace FileExport.MediaPolicy;

public sealed record BindingCandidate(string DeviceInstanceId, string HardwareSerial,
    string AssetTag, string Model, long CapacityBytes);

public sealed record BindingCandidatesReply(IReadOnlyList<BindingCandidate> Devices, string? Message = null);
