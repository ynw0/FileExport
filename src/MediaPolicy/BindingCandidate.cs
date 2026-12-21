namespace FileExport.MediaPolicy;

public sealed record BindingCandidate(string DeviceInstanceId, string HardwareSerial,
    string AssetTag, string Model, long CapacityBytes, bool NeedsConfiguration = false);

public sealed record BindingCandidatesReply(IReadOnlyList<BindingCandidate> Devices, string? Message = null);

public sealed record RegisteredDevice(string AssetTag, string HardwareSerial, DateTime RegisteredAt);

public sealed record OutputMediaStatus(string Detail, string? Device = null, string? Stage = null);
