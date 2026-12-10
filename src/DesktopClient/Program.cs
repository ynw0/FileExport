using System.Windows;

namespace FileExport.DesktopClient;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 0 || !Uri.TryCreate(args[0], UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps)
        {
            MessageBox.Show("请在启动参数中提供业务服务器的 HTTPS 地址。", "文件外发管控");
            return;
        }

        ClientDiagnostics.Write("启动", args.Contains("--station", StringComparer.Ordinal) ? "输出端" : "申请端");
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DesktopClient;component/Theme.xaml", UriKind.Relative)
        });
        app.DispatcherUnhandledException += (_, e) => ClientDiagnostics.Write("界面异常", e.Exception.GetType().Name);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ClientDiagnostics.Write("进程异常", e.ExceptionObject.GetType().Name);
        app.Exit += (_, _) => ClientDiagnostics.Write("退出");
        using var gateway = new Gateway(address);
        app.Run(new MainWindow(gateway, args.Contains("--station", StringComparer.Ordinal)));
    }
}
