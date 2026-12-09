using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FileExport.WindowsMedia;

internal sealed class EjectPrivilege : IDisposable
{
    private readonly SafeAccessTokenHandle token;
    private readonly TokenPrivileges previous;

    internal EjectPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token))
            throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValueW(null, "SeLoadDriverPrivilege", out var id))
                throw new Win32Exception();
            var requested = new TokenPrivileges { Count = 1, Id = id, Attributes = 2 };
            if (!AdjustTokenPrivileges(token, false, ref requested, (uint)Marshal.SizeOf<TokenPrivileges>(), out previous, out _) ||
                Marshal.GetLastWin32Error() != 0)
                throw new IOException("输出服务未取得 Windows 非交互安全弹出所需权限。", new Win32Exception());
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        using (token)
        {
            if (previous.Count == 0) return;
            var restore = previous;
            if (!AdjustTokenPrivileges(token, false, ref restore, (uint)Marshal.SizeOf<TokenPrivileges>(), out _, out _) ||
                Marshal.GetLastWin32Error() != 0)
                Environment.FailFast("无法撤销输出服务的临时 Windows 弹出权限。");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public Luid Id; public uint Attributes; }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid id);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges requested, uint size, out TokenPrivileges previous, out uint returned);
}
