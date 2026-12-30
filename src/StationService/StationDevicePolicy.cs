using System.Net.Http.Json;
using FileExport.MediaPolicy;
using FileExport.WindowsMedia;

namespace FileExport.StationService;

internal sealed partial class StationCoordinator
{
    // 下发、设备到达、管理员手动配置共用介质锁，网络拉取不占用介质锁。
    private readonly Dictionary<string, ExportDevicePolicy> policies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> policyErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> attempted = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool configuringDevice;

    private async Task<ExportDevicePolicy[]> ReadPoliciesAsync(CancellationToken ct) =>
        await api.GetFromJsonAsync<ExportDevicePolicy[]>($"{StationPath}/export-devices?includeDisks=true", ct)
            ?? throw new IOException("未收到专用盘策略。");

    private async Task StageDeviceAsync(string instance, CancellationToken ct)
    {
        var policy = (await ReadPoliciesAsync(ct)).SingleOrDefault(p =>
            p.Instance.Equals(instance, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("未找到已登记的专用盘。");
        await StagePolicyAsync(policy, ct);
        policyErrors.Remove(instance);
    }

    private async Task StagePolicyAsync(ExportDevicePolicy policy, CancellationToken ct)
    {
        // 只有设备服务确认安装限制和旧记录处理均完成后才允许自动配置。
        policies.Remove(policy.Instance);
        await UsbProvisioningClient.StageAsync(policy, ct);
        policies[policy.Instance] = policy;
        if (!attempted.Contains(policy.Instance)) policyErrors.Remove(policy.Instance);
    }

    private async Task SyncDeviceAsync(ExportDevicePolicy policy, CancellationToken ct)
    {
        try { await StagePolicyAsync(policy, ct); }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
        {
            RecordPolicyError(policy.Instance, error);
        }
    }

    internal async Task ApplyExportDevicePolicyAsync(CancellationToken ct)
    {
        var snapshot = await ReadPoliciesAsync(ct);
        await gate.WaitAsync(ct);
        try
        {
            policies.Clear();
            foreach (var policy in snapshot)
            {
                if (!policy.MatchesDisk(policy.DiskInstanceId))
                {
                    policyErrors[policy.Instance] = "缺少磁盘子实例，需管理员补采登记信息。";
                    continue;
                }
                await SyncDeviceAsync(policy, ct);
            }
        }
        finally { gate.Release(); }
    }

    private async Task ConfigureArrivalsAsync(CancellationToken ct)
    {
        // 插盘期间未能接管的设备在拔出后立即处理，无需等下次定时同步。
        foreach (var id in attempted.Where(id => !UsbProvisioning.DeviceIsPresent(id)).ToArray())
        {
            attempted.Remove(id);
            if (policyErrors.ContainsKey(id) && policies.TryGetValue(id, out var policy))
                await SyncDeviceAsync(policy, ct);
        }
        var pending = policies.Keys.Where(id => !attempted.Contains(id) && UsbProvisioning.DeviceIsPresent(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (pending.Count == 0) return;
        var controlled = bridge.ConnectedExportDisks();
        pending.ExceptWith(controlled.Select(d => d.InstanceId));
        if (pending.Count == 0) return;
        foreach (var device in UsbProvisioning.ListCandidates())
        {
            var id = device.DeviceInstanceId;
            if (!pending.Contains(id)) continue;
            var policy = policies[id];
            // 子节点枚举可能晚于父节点到达通知。每次插入只尝试一次驱动安装。
            if (device.DiskInstanceId is null) continue;
            attempted.Add(id);
            try
            {
                configuringDevice = true;
                if (!string.Equals(device.DiskInstanceId, policy.DiskInstanceId, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("本机磁盘子实例与登记不符，未切换驱动。");
                await bridge.ConfigureSelectedMediaAsync(device, ct, automatic: true);
                policyErrors.Remove(id);
                logger.LogInformation("已核验专用盘 WinUSB 接口及服务权限。");
            }
            catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException or
                UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                RecordPolicyError(id, error);
            }
            finally { configuringDevice = false; }
        }
    }

    private void RecordPolicyError(string id, Exception error)
    {
        var detail = error is TimeoutException ? "设备配置服务连接超时。" : error.Message;
        if (policyErrors.GetValueOrDefault(id) != detail) logger.LogWarning("专用盘策略未完成：{Detail}", detail);
        policyErrors[id] = detail;
    }

    private OutputMediaStatus UnboundDeviceStatus(string[] registered)
    {
        if (registered.Length == 0) return new("请管理员在“专用 U 盘”中登记设备。", Stage: "尚未登记");
        foreach (var id in registered)
        {
            if (!UsbProvisioning.DeviceIsPresent(id)) continue;
            if (policyErrors.TryGetValue(id, out var error)) return new(error, Stage: "已登记，驱动未就绪");
            return new("尚未确认专用接口，暂不可输出。", Stage: "正在核对设备");
        }
        foreach (var id in registered)
        {
            if (attempted.Contains(id) && policyErrors.ContainsKey(id))
                return new("请保持专用盘拔出，等待处理旧设备记录。", Stage: "正在更新策略");
            if (!policies.ContainsKey(id))
                return new(policyErrors.GetValueOrDefault(id) ?? "正在同步专用盘清单，请暂勿插盘。", Stage: "策略未就绪");
        }
        return new($"本机已写入 {registered.Length} 条磁盘限制。请插入已绑定的专用盘。", Stage: "等待插盘");
    }
}
