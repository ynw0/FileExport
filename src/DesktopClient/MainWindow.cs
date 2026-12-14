using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Diagnostics;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow : Window
{
    private readonly Gateway api;
    private readonly bool station;
    private readonly DockPanel root = new() { Margin = new Thickness(14) };
    private readonly DockPanel header = new() { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
    private readonly ProgressBar bindingProgress = new() { Minimum = 0, Maximum = 6, Height = 7,
        Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 8, 0) };
    private readonly TextBlock status = new() { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
    private FrameworkElement? page;
    private bool busy;
    private string signedInLogin = "";
    private readonly System.Windows.Threading.DispatcherTimer alerts = new() { Interval = TimeSpan.FromSeconds(20) };
    private TabItem? notificationTab;
    private bool polling;

    internal MainWindow(Gateway api, bool station)
    {
        this.api = api;
        this.station = station;
        Title = station ? "文件外发 · 输出端" : "文件外发 · 办公端";
        Width = 1200;
        Height = 800;
        MinWidth = 900;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 15;
        Foreground = Brush("Ink");
        Background = new SolidColorBrush(Color.FromRgb(244, 246, 248));
        Content = root;
        DockPanel.SetDock(header, Dock.Top);
        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        bindingProgress.Style = (Style)FindResource("BindingProgress");
        footer.Children.Add(bindingProgress);
        footer.Children.Add(new Border { BorderBrush = Brush("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(8, 4, 8, 4), Child = status });
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(footer);
        alerts.Tick += async (_, _) =>
        {
            if (busy || polling || notificationTab is not { } tab || api.Token is null) return;
            polling = true;
            try
            {
                await RefreshNotificationCountAsync(tab);
            }
            catch (System.IO.IOException) { }
            catch (System.Net.Http.HttpRequestException) { }
            catch (TaskCanceledException) { }
            finally { polling = false; }
        };
        Closed += (_, _) => { alerts.Stop(); tray?.Dispose(); };
        ShowLogin();
    }

    private void ShowLogin()
    {
        alerts.Stop();
        notificationTab = null;
        tray?.Dispose();
        tray = null;
        lastAlert = default;
        updateNotifications = null;
        header.Children.Clear();
        status.Text = "";
        var login = new TextBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 42, MaxLength = 120 };
        var password = new PasswordBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 42, MaxLength = 256 };
        var panel = Form(PageHeading(station ? "登录输出端" : "登录办公端",
                station ? "领取已审批文件，或管理本机外发专用 U 盘。" : "提交外发申请、处理审批和查看通知。"),
            Label("账号"), login, Label("密码"), password);
        var submit = Button("登录", async () =>
        {
            var credentials = password.Password;
            password.Clear();
            var session = await api.LoginAsync(login.Text.Trim(), credentials);
            api.Token = session.Token;
            ClientDiagnostics.Write("登录成功");
            await ShowWorkspaceAsync(session);
        });
        submit.IsDefault = true;
        submit.HorizontalAlignment = HorizontalAlignment.Stretch;
        submit.Margin = new Thickness(0, 18, 0, 6);
        submit.MinHeight = 42;
        panel.Children.Add(submit);
        panel.Children.Add(Button("打开诊断日志", OpenClientLogs));
        var card = new Border { Background = Brushes.White, BorderBrush = Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2), Padding = new Thickness(22), Width = 430, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = panel };
        SetPage(card);
        login.Focus();
    }

    private async Task ShowWorkspaceAsync(Session session)
    {
        signedInLogin = session.Login;
        header.Children.Clear();
        var account = Row(new TextBlock { Text = session.Login + "  ·  " + string.Join(" / ", session.Roles.Select(RoleName)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) },
            Button("诊断日志", OpenClientLogs), Button("退出登录", async () =>
            {
                try { await api.LogoutAsync(); }
                finally { ClientDiagnostics.Write("退出登录"); ShowLogin(); }
            }));
        DockPanel.SetDock(account, Dock.Right);
        header.Children.Add(account);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 21, Foreground = Brush("Ink"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var tabs = new TabControl();
        var loads = new List<Func<Task>>();
        void Add(string label, (FrameworkElement View, Func<Task> Load) screen)
        {
            screen.View.SetValue(System.Windows.Documents.TextElement.FontWeightProperty, FontWeights.Normal);
            tabs.Items.Add(new TabItem { Header = label, Content = screen.View });
            loads.Add(screen.Load);
        }
        if (session.Roles.Contains("Applicant"))
        {
            if (station) Add("输出领取", OutputScreen());
            else Add("我的申请", RequestScreen());
        }
        if (!station && session.Roles.Contains("Approver")) Add("待我审批", ReviewScreen());
        if (!station && session.Roles.Contains("Auditor")) Add("审计", AuditScreen());
        if (!station && session.Roles.Contains("Admin"))
        {
            Add("账号管理", AccountScreen());
            Add("介质处置", MediaAdministrationScreen());
        }
        if (station && session.Roles.Contains("Admin")) Add("设置", BindingScreen());
        if (!station && (session.Roles.Contains("Applicant") || session.Roles.Contains("Approver")))
        {
            var tab = new TabItem { Header = "通知" };
            var screen = NotificationsScreen(tab);
            screen.Item1.SetValue(System.Windows.Documents.TextElement.FontWeightProperty, FontWeights.Normal);
            tab.Content = screen.Item1;
            tabs.Items.Add(tab);
            loads.Add(screen.Item2);
            notificationTab = tab;
            alerts.Start();
            await RefreshNotificationCountAsync(tab);
        }
        if (loads.Count == 0)
        {
            SetPage(Scroll(Form(PageHeading("当前账号没有可用功能", "请联系管理员分配适用于此客户端的角色，或退出后使用其他账号登录。"))));
            return;
        }
        SetPage(tabs);
        tabs.SelectionChanged += async (_, args) =>
        {
            if (args.Source == tabs && tabs.SelectedIndex >= 0) await RunAsync(loads[tabs.SelectedIndex]);
        };
        tabs.SelectedIndex = 0;
        await loads[0]();
    }

    private void SetPage(FrameworkElement element)
    {
        if (page is not null) root.Children.Remove(page);
        page = element;
        root.Children.Add(element);
        element.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, Brush("Ink"));
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        status.Text = "正在处理，请勿重复操作…";
        status.Foreground = Brush("Muted");
        header.IsEnabled = false;
        if (page is not null) page.IsEnabled = false;
        try
        {
            await action();
            if (status.Text == "正在处理，请勿重复操作…") status.Text = "操作完成。";
        }
        catch (Exception error) { ClientDiagnostics.Write("界面操作失败", error.GetType().Name); status.Foreground = Brushes.Firebrick; status.Text = error.Message; }
        finally { busy = false; header.IsEnabled = true; if (page is not null) page.IsEnabled = true; }
    }

    private Button Button(string caption, Func<Task> action)
    {
        var button = new Button { Content = caption, Margin = new Thickness(0, 5, 8, 5),
            HorizontalAlignment = HorizontalAlignment.Left };
        if (caption is "登录" or "新建申请" or "新增用户" or "提交审批" or "批准" or "导出所选申请" or "绑定介质" or "保存账号设置")
            button.Style = (Style)FindResource("PrimaryButton");
        else if (caption is "撤销申请" or "驳回" or "解除绑定" or "挂失并解除绑定" or "隔离退役并解除绑定")
            button.Style = (Style)FindResource("DangerButton");
        button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    private static string RoleName(string role) => role switch
    { "Admin" => "管理员", "Applicant" => "申请人", "Approver" => "审批人", "Auditor" => "审计员", _ => role };
    private static TextBlock Label(string text) => new() { Text = text, Foreground = Brush("Ink"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4), TextWrapping = TextWrapping.Wrap };
    private static TextBlock Hint(string text) => new() { Text = text, Foreground = Brush("Muted"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 10) };
    private static StackPanel PageHeading(string title, string description)
    {
        var result = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        result.Children.Add(new TextBlock { Text = title, Foreground = Brush("Ink"), FontSize = 23, FontWeight = FontWeights.SemiBold });
        result.Children.Add(Hint(description));
        return result;
    }
    private static StackPanel Field(string name, UIElement input)
    {
        var result = new StackPanel { Margin = new Thickness(0, 0, 14, 4) };
        result.Children.Add(Label(name)); result.Children.Add(input); return result;
    }
    private static Task OpenClientLogs()
    {
        System.IO.Directory.CreateDirectory(ClientDiagnostics.DirectoryPath);
        Process.Start(new ProcessStartInfo(ClientDiagnostics.DirectoryPath) { UseShellExecute = true });
        return Task.CompletedTask;
    }
    private static StackPanel Form(params UIElement[] elements)
    {
        var panel = new StackPanel { Margin = new Thickness(10), Background = Brushes.Transparent };
        panel.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, Brush("Ink"));
        foreach (var element in elements) panel.Children.Add(element);
        return panel;
    }

    private static WrapPanel Row(params UIElement[] children)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children)
        {
            if (child is FrameworkElement element)
            {
                element.VerticalAlignment = VerticalAlignment.Center;
                if (element.Margin == new Thickness(0)) element.Margin = new Thickness(0, 4, 10, 4);
            }
            panel.Children.Add(child);
        }
        return panel;
    }

    private static DataGrid Table(params (string Title, string Property)[] fields)
    {
        var table = new DataGrid { Foreground = Brush("Ink"), AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            MinHeight = 150, MaxHeight = 420, Margin = new Thickness(0, 8, 0, 10) };
        foreach (var (title, property) in fields)
        {
            var cellText = new Style(typeof(TextBlock));
            cellText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            cellText.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(property)));
            table.Columns.Add(new DataGridTextColumn { Header = title, ElementStyle = cellText,
                Binding = new System.Windows.Data.Binding(property) { StringFormat = property is "LocalTime" or "CreatedAt" ? "yyyy-MM-dd HH:mm" : null },
                MinWidth = 85, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        }
        return table;
    }

    private static DockPanel ListPage(UIElement toolbar, FrameworkElement body, UIElement? footer = null)
    {
        var panel = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(toolbar, Dock.Top); panel.Children.Add(toolbar);
        if (footer is not null) { DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer); }
        if (body is DataGrid table) { table.MinHeight = 0; table.MaxHeight = double.PositiveInfinity; }
        panel.Children.Add(body); return panel;
    }

    private static ScrollViewer Scroll(UIElement content) => new()
        { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
}
