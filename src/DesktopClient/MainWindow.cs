using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow : Window
{
    private readonly Gateway api;
    private readonly bool station;
    private readonly DockPanel root = new() { Margin = new Thickness(22) };
    private readonly StackPanel header = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock status = new() { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
    private FrameworkElement? page;
    private bool busy;
    private readonly System.Windows.Threading.DispatcherTimer alerts = new() { Interval = TimeSpan.FromSeconds(20) };
    private TabItem? notificationTab;
    private bool polling;

    internal MainWindow(Gateway api, bool station)
    {
        this.api = api;
        this.station = station;
        Title = station ? "文件外发 · 输出端" : "文件外发 · 办公端";
        Width = 1040;
        Height = 760;
        MinWidth = 760;
        MinHeight = 520;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        Background = new SolidColorBrush(Color.FromRgb(245, 247, 250));
        Content = root;
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(status);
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
        Closed += (_, _) => alerts.Stop();
        ShowLogin();
    }

    private void ShowLogin()
    {
        alerts.Stop();
        notificationTab = null;
        header.Children.Clear();
        var login = new TextBox { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
        var password = new PasswordBox { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
        var panel = Form(new TextBlock { Text = Title, FontSize = 26, Margin = new Thickness(0, 0, 0, 15) },
            Label("账号"), login, Label("口令"), password);
        panel.Children.Add(Button("登录", async () =>
        {
            var credentials = password.Password;
            password.Clear();
            var session = await api.LoginAsync(login.Text.Trim(), credentials);
            api.Token = session.Token;
            ClientDiagnostics.Write("登录成功");
            await ShowWorkspaceAsync(session);
        }));
        SetPage(panel);
        login.Focus();
    }

    private async Task ShowWorkspaceAsync(Session session)
    {
        header.Children.Clear();
        header.Children.Add(new TextBlock { Text = $"{Title}   ·   {session.Login}", FontSize = 20, Margin = new Thickness(0, 10, 20, 12) });
        header.Children.Add(Button("退出登录", async () =>
        {
            try { await api.LogoutAsync(); }
            finally { ClientDiagnostics.Write("退出登录"); ShowLogin(); }
        }));

        var tabs = new TabControl();
        var loads = new List<Func<Task>>();
        void Add(string label, (FrameworkElement View, Func<Task> Load) screen)
        {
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
        if (!station && session.Roles.Contains("Applicant"))
        {
            var tab = new TabItem { Header = "通知" };
            var screen = NotificationsScreen(tab);
            tab.Content = screen.Item1;
            tabs.Items.Add(tab);
            loads.Add(screen.Item2);
            notificationTab = tab;
            alerts.Start();
        }
        SetPage(tabs);
        tabs.SelectionChanged += async (_, args) =>
        {
            if (args.Source == tabs && tabs.SelectedIndex >= 0) await RunAsync(loads[tabs.SelectedIndex]);
        };
        if (loads.Count > 0) await loads[0]();
    }

    private void SetPage(FrameworkElement element)
    {
        if (page is not null) root.Children.Remove(page);
        page = element;
        root.Children.Add(element);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        status.Text = "正在处理…";
        try
        {
            await action();
            if (status.Text == "正在处理…") status.Text = "操作完成。";
        }
        catch (Exception error) { ClientDiagnostics.Write("界面操作失败", error.GetType().Name); status.Text = error.Message; }
        finally { busy = false; }
    }

    private Button Button(string caption, Func<Task> action)
    {
        var button = new Button { Content = caption, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 5, 8, 5),
            HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 7, 0, 3) };
    private static StackPanel Form(params UIElement[] elements)
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        foreach (var element in elements) panel.Children.Add(element);
        return panel;
    }

    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static DataGrid Table(params (string Title, string Property)[] fields)
    {
        var table = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            MinHeight = 130, MaxHeight = 360, Margin = new Thickness(0, 6, 0, 8) };
        foreach (var (title, property) in fields)
            table.Columns.Add(new DataGridTextColumn { Header = title,
                Binding = new System.Windows.Data.Binding(property),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        return table;
    }

    private static ScrollViewer Scroll(UIElement content) => new()
        { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
}
