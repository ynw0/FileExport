using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Threading;

namespace FileExport.DesktopClient;

// 由资源管理器一次传入整个选择集，文件路径不经过命令行。
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ExplorerRequestTarget : IExplorerFactory, IExplorerDropTarget, IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Action<string[]> receive;
    private bool initialized;
    private uint cookie;

    internal ExplorerRequestTarget(Action<string[]> receive)
    {
        this.receive = receive;
        var clsid = new Guid("BCCF50C6-94D0-4C0F-B25F-AD19092616D8");
        // 在客户端 STA 注册可重复激活的进程外对象，复用当前登录窗口。
        int result = OleInitialize(0);
        initialized = result >= 0;
        if (initialized) result = CoRegisterClassObject(ref clsid, this, 4, 1, out cookie);
        if (result < 0) ClientDiagnostics.Write("注册资源管理器菜单失败", $"0x{result:X8}");
    }

    public void Dispose()
    {
        if (cookie != 0) CoRevokeClassObject(cookie);
        cookie = 0;
        if (initialized) OleUninitialize();
        initialized = false;
    }

    public int CreateInstance(nint outer, ref Guid iid, out nint instance)
    {
        instance = 0;
        if (outer != 0) return unchecked((int)0x80040110);
        var unknown = Marshal.GetIUnknownForObject(this);
        try { return Marshal.QueryInterface(unknown, ref iid, out instance); }
        finally { Marshal.Release(unknown); }
    }

    public int LockServer(bool locked) => 0;
    public int DragEnter(IDataObject data, uint keys, long point, ref uint effect) => DragOver(keys, point, ref effect);
    public int DragLeave() => 0;
    public int DragOver(uint keys, long point, ref uint effect)
    {
        effect &= 1; // 只接受复制，不移动源文件。
        return 0;
    }

    public int Drop(IDataObject data, uint keys, long point, ref uint effect)
    {
        var format = new FORMATETC
        {
            cfFormat = 15, // CF_HDROP
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = TYMED.TYMED_HGLOBAL
        };
        data.GetData(ref format, out var medium);
        try
        {
            var drop = medium.unionmember;
            var paths = new string[DragQueryFileW(drop, uint.MaxValue, null, 0)];
            for (uint i = 0; i < paths.Length; i++)
            {
                var length = DragQueryFileW(drop, i, null, 0);
                var path = new StringBuilder((int)length + 1);
                DragQueryFileW(drop, i, path, length + 1);
                paths[i] = path.ToString();
            }
            dispatcher.InvokeAsync(() => receive(paths));
            effect &= 1;
            return 0;
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.IUnknown)] object factory,
        uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFileW(nint drop, uint index, StringBuilder? path, uint capacity);
}

[ComVisible(true), Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IExplorerFactory
{
    [PreserveSig] int CreateInstance(nint outer, ref Guid iid, out nint instance);
    [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
}

[ComVisible(true), Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IExplorerDropTarget
{
    [PreserveSig] int DragEnter(IDataObject data, uint keys, long point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, long point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(IDataObject data, uint keys, long point, ref uint effect);
}
