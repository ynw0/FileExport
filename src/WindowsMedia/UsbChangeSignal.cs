using System.Runtime.InteropServices;

namespace FileExport.WindowsMedia;

// Wake the existing serial device worker on PnP arrival/removal; retain polling
// for physical hub-port evidence and missed notifications.
public sealed class UsbChangeSignal : IDisposable
{
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly NotificationCallback callback;
    private readonly List<nint> registrations = [];
    private readonly TimeSpan interval;
    public UsbChangeSignal(TimeSpan? pollingInterval = null)
    {
        interval = pollingInterval ?? TimeSpan.FromSeconds(1);
        callback = OnChange;
        foreach (var id in new[] { DeviceDiscovery.PrivateClass, new Guid("a5dcbf10-6530-11d2-901f-00c04fb951ed") })
        {
            // CM_NOTIFY_FILTER: four DWORDs, then union containing MAX_DEVICE_ID_LEN WCHARs.
            var filter = new byte[416];
            BitConverter.GetBytes((uint)filter.Length).CopyTo(filter, 0);
            id.TryWriteBytes(filter.AsSpan(16, 16));
            if (CM_Register_Notification(filter, 0, callback, out var handle) == 0)
                registrations.Add(handle);
        }
    }
    private uint OnChange(nint notification, nint context, uint action, nint data, uint size)
    {
        if (action is 0 or 1)
        {
            try { wake.Release(); } catch (SemaphoreFullException) { }
        }
        return 0;
    }
    public async Task WaitAsync(CancellationToken ct) =>
        _ = await wake.WaitAsync(interval, ct);
    public void Dispose()
    {
        foreach (var registration in registrations) _ = CM_Unregister_Notification(registration);
        wake.Dispose();
        GC.KeepAlive(callback);
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint NotificationCallback(nint notification, nint context, uint action, nint data, uint size);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Register_Notification(byte[] filter, nint context, NotificationCallback callback, out nint notification);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Unregister_Notification(nint notification);
}
