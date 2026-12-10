using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileExport.DesktopClient;
using FileExport.MediaPolicy;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DesktopClient;component/Theme.xaml", UriKind.Relative)
        });
        var actual = new MainWindow.BindingCandidateRow(new BindingCandidate(
            @"USB\VID_3535&PID_6300\819F32A7C030E663", "819F32A7C030E663", "test", "USB Mass Storage Device", 0, true));
        Assert(actual.Vid == "3535" && actual.Pid == "6300", "Hardware ID parsing");
        Assert(actual.Capacity == "尚未读取" && actual.Details.Contains(actual.Device.DeviceInstanceId), "Unknown capacity and full device instance");
        var unknown = new MainWindow.BindingCandidateRow(actual.Device with { DeviceInstanceId = "unknown" });
        Assert(unknown.Vid == "未知" && unknown.Pid == "未知", "Invalid ID must not produce invented values");

        var ink = (SolidColorBrush)app.FindResource("Ink");
        var muted = (SolidColorBrush)app.FindResource("Muted");
        var accent = (SolidColorBrush)app.FindResource("Accent");
        Assert(Contrast(ink.Color, Colors.White) >= 7, "Main text contrast");
        Assert(Contrast(muted.Color, Colors.White) >= 4.5, "Auxiliary text contrast");
        Assert(Contrast(Colors.White, accent.Color) >= 4.5, "Primary button contrast");

        var text = new TextBlock { Text = "当前绑定介质" };
        var tab = new TabItem { Header = "设置", Content = new StackPanel { Children = { text } } };
        var tabs = new TabControl { Items = { tab }, SelectedIndex = 0 };
        var window = new Window { Content = tabs, Width = 900, Height = 600, Foreground = ink };
        tabs.ApplyTemplate();
        tabs.Measure(new Size(900, 600));
        tabs.Arrange(new Rect(0, 0, 900, 600));
        tabs.UpdateLayout();
        var presenter = tabs.Template.FindName("PART_SelectedContentHost", tabs) as ContentPresenter;
        Assert(presenter is not null, "Selected content host");
        Assert(Contrast(((SolidColorBrush)text.Foreground).Color, Colors.White) >= 4.5, "Selected tab content text contrast");
        Assert(Contrast(((SolidColorBrush)tab.Foreground).Color, Colors.White) >= 4.5, "Selected tab header text contrast");
        Console.WriteLine("Desktop UI: PASS (hardware IDs, unknown capacity, selected tab and text contrast)");
        app.Shutdown();
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            double n = value / 255d;
            return n <= 0.04045 ? n / 12.92 : Math.Pow((n + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Desktop UI check failed: " + message);
    }
}
