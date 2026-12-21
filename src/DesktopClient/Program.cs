using System.Windows;
using System.Runtime.InteropServices;

namespace FileExport.DesktopClient;

internal static class Program
{
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    private static void Main(string[] args)
    {
        var site = FileExport.MediaPolicy.ClientSite.Load();
        var address = site?.Address;
        if (address is null && (args.Length == 0 || !Uri.TryCreate(args[0], UriKind.Absolute, out address) ||
            address.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("请在启动参数中提供业务服务器的 HTTPS 地址。", "文件外发管控");
            return;
        }

        SetCurrentProcessExplicitAppUserModelID("FileExport.Universal");
        ClientDiagnostics.Write("启动", "统一客户端");
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DesktopClient;component/Theme.xaml", UriKind.Relative)
        });
        app.DispatcherUnhandledException += (_, e) => ClientDiagnostics.Write("界面异常", e.Exception.GetType().Name);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ClientDiagnostics.Write("进程异常", e.ExceptionObject.GetType().Name);
        app.Exit += (_, _) => ClientDiagnostics.Write("退出");
        using var gateway = new Gateway(address);
        var window = new MainWindow(gateway);
        using var explorer = new ExplorerRequestTarget(window.ReceiveExplorerFiles);
        app.Run(window);
    }
}
