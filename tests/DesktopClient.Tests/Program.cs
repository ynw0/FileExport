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
        using var gateway = new Gateway(new Uri("https://localhost:7443/"));
        var main = new MainWindow(gateway, false);
        var output = new MainWindow(gateway, true);
        foreach (var (owner, name, required) in new (MainWindow, string, string[])[]
        {
            (main, "RequestScreen", ["新建申请","提交审批","添加文件"]),
            (main, "ReviewScreen", ["批准","驳回","查看文件"]),
            (main, "AccountScreen", ["新增用户","编辑用户","Excel 导入","下载模板"]),
            (main, "MediaAdministrationScreen", ["挂失并解除绑定","隔离退役并解除绑定"]),
            (main, "AuditScreen", ["查询","清除筛选"]),
            (main, "NotificationsScreen", ["标为已读"]),
            (output, "OutputScreen", ["安全弹出 U 盘","导出所选申请"]),
            (output, "BindingScreen", ["绑定介质","解除绑定","安全弹出 U 盘"])
        })
        {
            var method = typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var args = name == "NotificationsScreen" ? new object[] { new TabItem() } : Array.Empty<object>();
            var screen = ((FrameworkElement, Func<Task>))method.Invoke(owner,args)!;
            screen.Item1.Measure(new Size(1180, 700));
            screen.Item1.Arrange(new Rect(0, 0, 1180, 700));
            var buttons = Descendants(screen.Item1).OfType<Button>().Select(b => b.Content?.ToString()).ToArray();
            foreach (var caption in required)
                Assert(buttons.Contains(caption), name + " missing " + caption);
        }
        var (count,spans) = MainWindow.FindPreviewMatches("机密 和 机密★ ABC abc", ["机密","机密★","abc"]);
        Assert(count==4 && spans[1].Length==3 && spans[3].Length==3,"Keyword highlight, longest literal and case-insensitive search");
        var limited = MainWindow.FindPreviewMatches("AAA",["a"],2);
        Assert(limited.Count==3 && limited.Spans.Length==2,"Highlight rendering limit preserves total matches");
        Assert(MainWindow.PreviewTypeIcon("nested.tar.xz")=="ZIP" && MainWindow.PreviewTypeIcon("report.xlsx")=="XLS" &&
            MainWindow.PreviewTypeIcon("a",true)=="DIR","Archive type icons");
        Console.WriteLine("Desktop UI: PASS (eight actual screen layouts, button presence, hardware IDs, text contrast and preview search)");
        app.Shutdown();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var element in Descendants(child)) yield return element;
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
