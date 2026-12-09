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

        var app = new Application();
        using var gateway = new Gateway(address);
        app.Run(new MainWindow(gateway, args.Contains("--station", StringComparer.Ordinal)));
    }
}
