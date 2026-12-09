using System.Diagnostics;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.StationService;

internal sealed record BridgeOperation(string Action, Guid? Job = null, string? DeviceInstanceId = null,
    string? HardwareSerial = null, string? Attachment = null, IReadOnlyList<StagedFile>? Files = null);
internal sealed record StagedFile(Guid Id, string Name, string Path, long Length, string Sha256);
internal sealed record BridgeReply(bool Ok, string? Attachment, MediaObservation? Observation, bool InitializedEmpty);

internal sealed class MediaBridge
{
    private readonly string executable;

    internal MediaBridge(string executablePath)
    {
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
            throw new ArgumentException("请在受保护目录安装已验收的介质控制组件并配置绝对路径。");
        executable = executablePath;
    }

    internal async Task<BridgeReply> ExecuteAsync(BridgeOperation operation, CancellationToken ct)
    {
        // 组件负责从内核策略取得证据，并按当前挂接标识持有设备。服务不接受盘符。
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new IOException("无法启动介质控制组件。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            var read = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(operation, StationWorker.Json).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var reply = JsonSerializer.Deserialize<BridgeReply>(await read, StationWorker.Json);
            if (process.ExitCode != 0 || reply is not { Ok: true }) throw new IOException("受控介质操作未成功。");
            return reply;
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
