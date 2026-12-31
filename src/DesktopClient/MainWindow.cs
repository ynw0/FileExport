using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using System.Net.Http;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow : Window
{
    private readonly Gateway api;
    private readonly Grid root = new();
    private readonly Grid body = new();
    private readonly DockPanel header = new() { LastChildFill = false, Background = new LinearGradientBrush(Color.FromRgb(224,235,249), Color.FromRgb(244,248,253), 0) };
    private readonly StackPanel sidebar = new() { Background = Brush("Sidebar"), Margin = new Thickness(0) };
    private readonly Grid contentHost = new() { Background = Brush("Canvas") };
    private readonly List<Button> navigationButtons = [];
    private readonly Dictionary<FrameworkElement, FrameworkElement> pageWrappers = new();
    private Button? notificationNavButton;
    private readonly ProgressBar bindingProgress = new() { Minimum = 0, Maximum = 6, Height = 7,
        Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 8, 0) };
    private readonly TextBlock status = new() { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
    private FrameworkElement? page;
    private bool busy;
    private readonly List<string> pendingExplorerFiles = [];
    private Action? selectWorkbench;
    private Func<string[], Task>? editRequest;
    private string TerminalIconPath=>Path.Combine(AppContext.BaseDirectory,"office.ico");
    private System.Drawing.Icon? trayIcon;
    private string signedInLogin = "";
    private readonly System.Windows.Threading.DispatcherTimer alerts = new() { Interval = TimeSpan.FromSeconds(20) };
    private TabItem? notificationTab;
    private bool polling;
    private bool exitRequested;
    private ClientPreferences preferences = ClientPreferences.Load();

    internal MainWindow(Gateway api)
    {
        this.api = api;
        Title = "文件外发管控系统";
        Icon=System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(TerminalIconPath,UriKind.Absolute));
        Width = 1480;
        Height = 920;
        MinWidth = 1180;
        MinHeight = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        Foreground = Brush("Ink");
        Background = Brush("Canvas");

        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.Margin = new Thickness(0);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(164) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sidebar.VerticalAlignment = VerticalAlignment.Stretch;
        sidebar.Margin = new Thickness(0);
        sidebar.Background = new LinearGradientBrush(Color.FromRgb(35,69,110), Color.FromRgb(32,52,88), 90);
        Grid.SetColumn(sidebar, 0);
        Grid.SetColumn(contentHost, 1);
        body.Children.Add(sidebar);
        body.Children.Add(contentHost);

        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 5, 18, 5)
        };
        var footerGrid = new Grid();
        footerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bindingProgress.Style = (Style)FindResource("BindingProgress");
        bindingProgress.Margin = new Thickness(0, 0, 0, 5);
        status.Margin = new Thickness(0);
        status.FontSize = 12;
        status.Foreground = Brush("Muted");
        Grid.SetRow(bindingProgress, 0);
        Grid.SetRow(status, 1);
        footerGrid.Children.Add(bindingProgress);
        footerGrid.Children.Add(status);
        footer.Child = footerGrid;
        Grid.SetRow(header, 0);
        Grid.SetRow(body, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(header);
        root.Children.Add(body);
        root.Children.Add(footer);
        Content = root;

        alerts.Tick += async (_, _) =>
        {
            if (busy || polling || notificationTab is not { } tab || api.Token is null) return;
            polling = true;
            try { await RefreshNotificationCountAsync(tab); }
            catch (System.IO.IOException) { }
            catch (System.Net.Http.HttpRequestException) { }
            catch (TaskCanceledException) { }
            finally { polling = false; }
        };
        Closing += (_, e) =>
        {
            // 按设置决定关闭窗口是退出还是收到托盘。
            if (!exitRequested && preferences.CloseToTray)
            {
                e.Cancel = true;
                HideToTray();
            }
        };
        Closed += (_, _) => { alerts.Stop(); tray?.Dispose(); trayIcon?.Dispose(); };
        ShowLogin();
    }

    private void ShowLogin()
    {
        signedInLogin = "";
        selectWorkbench = null;
        editRequest = null;
        pendingExplorerFiles.Clear();
        alerts.Stop();
        notificationTab = null;
        notificationNavButton = null;
        tray?.Dispose();
        tray = null;
        lastAlert = default;
        updateNotifications = null;
        sidebar.Children.Clear();
        sidebar.Visibility = Visibility.Collapsed;
        body.ColumnDefinitions[0].Width = new GridLength(0);
        status.Text = "";
        header.Children.Clear();

        var brand = BrandBlock();
        brand.Margin = new Thickness(22, 0, 0, 0);
        header.Children.Add(brand);
        var context = new TextBlock
        {
            Text = "企业数据安全  ·  文件合规外发",
            Foreground = Brush("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13, Margin=new Thickness(0,0,16,0)
        };
        DockPanel.SetDock(context, Dock.Right);
        header.Children.Add(context);

        var savedLogin = RememberedLogin.Load(api.ServerAddress);
        var login = new TextBox { Text = savedLogin?.Login ?? "", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44, MaxLength = 120 };
        var password = new PasswordBox { Password = savedLogin?.Password ?? "", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44, MaxLength = 256 };
        var remember = new CheckBox { Content = "记住账号和密码", IsChecked = savedLogin is not null, Margin = new Thickness(0, 10, 0, 0) };
        remember.Unchecked += (_, _) =>
        {
            try { RememberedLogin.Save(api.ServerAddress, null); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { status.Text = "清除保存的登录信息失败：" + error.Message; }
        };
        var form = new StackPanel { Margin = new Thickness(0) };
        form.Children.Add(new TextBlock { Text = "用户登录", FontSize = 25, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink") });
        form.Children.Add(new TextBlock
        {
            Text = "提交申请、处理审批和导出已批准的文件。",
            Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 24)
        });
        form.Children.Add(Label("账号"));
        form.Children.Add(login);
        form.Children.Add(Label("密码"));
        form.Children.Add(password);
        form.Children.Add(remember);
        var submit = Button("登录", async () =>
        {
            var credentials = password.Password;
            password.Clear();
            var session = await api.LoginAsync(login.Text.Trim(), credentials);
            api.Token = session.Token;
            if (session.MustChangePassword)
            {
                var changedPassword = await ClientDialogs.ChangeInitialPasswordAsync(this, api, credentials);
                if (changedPassword is null)
                {
                    await api.LogoutAsync();
                    throw new InvalidOperationException("请先设置新密码后再登录。");
                }
                credentials = changedPassword;
            }
            // 终端登记使用当前登录会话，办公功能不依赖本机输出服务。
            string enrollment;
            try
            {
                enrollment = await Gateway.StationAsync(new { action = "Enroll", token = session.Token });
            }
            catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
            {
                ClientDiagnostics.Write("终端登记未完成", error.GetType().Name);
                enrollment = "本机输出服务未连接，请检查服务后重新登录。";
            }
            string? rememberError = null;
            try
            {
                RememberedLogin.Save(api.ServerAddress, remember.IsChecked == true ? new RememberedLogin(login.Text.Trim(), credentials) : null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                ClientDiagnostics.Write("保存登录信息失败", error.GetType().Name);
                rememberError = "登录成功，但未能保存登录信息。";
            }
            ClientDiagnostics.Write("登录成功");
            await ShowWorkspaceAsync(session);
            if (enrollment != "ok") status.Text = enrollment;
            if (rememberError is not null) status.Text = (status.Text + " " + rememberError).Trim();
        });
        submit.IsDefault = true;
        submit.HorizontalAlignment = HorizontalAlignment.Stretch;
        submit.Margin = new Thickness(0, 18, 0, 8);
        submit.MinHeight = 44;
        form.Children.Add(submit);
        form.Children.Add(Button("设置", () => { ClientDialogs.ShowSettings(this); preferences = ClientPreferences.Load(); return Task.CompletedTask; }));
        var loginCard = Card(form, new Thickness(30), new Thickness(0));
        loginCard.VerticalAlignment = VerticalAlignment.Center;
        loginCard.MaxWidth=440;
        loginCard.HorizontalAlignment=HorizontalAlignment.Stretch;

        var introContent = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        introContent.Children.Add(new TextBlock
        {
            Text = "文件外发",
            FontSize = 28, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        var illustration=SecurityArtwork(400,200,true);
        illustration.HorizontalAlignment=HorizontalAlignment.Center;
        illustration.Margin=new Thickness(0,12,0,0);
        introContent.Children.Add(illustration);
        var intro = new Border
        {
            Background = new LinearGradientBrush(Color.FromRgb(20, 58, 108), Color.FromRgb(42, 119, 207), 20),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(38), Child = introContent,
            Margin = new Thickness(0, 0, 28, 0)
        };
        var loginLayout = new Grid { Margin = new Thickness(36, 28, 36, 28) };
        loginLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        loginLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(loginCard, 1);
        loginLayout.Children.Add(intro);
        loginLayout.Children.Add(loginCard);
        var loginScroll=Scroll(loginLayout);
        loginScroll.SizeChanged+=(_,_)=>loginLayout.MinHeight=Math.Max(0,loginScroll.ActualHeight-56);
        SetPage(loginScroll);
        login.Focus();
    }

    private async Task ShowWorkspaceAsync(Session session)
    {
        signedInLogin = session.Login;
        header.Children.Clear();
        var brand = BrandBlock();
        brand.Margin = new Thickness(22, 0, 0, 0);
        header.Children.Add(brand);

        var account = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var terminal=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        terminal.Children.Add(new Image{Source=Icon,Width=20,Height=20,Margin=new Thickness(0,0,6,0),VerticalAlignment=VerticalAlignment.Center});
        terminal.Children.Add(new TextBlock{Text="统一客户端",FontSize=12,Foreground=Brush("Ink"),VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold});
        account.Children.Add(new Border{Child=terminal,Background=Brush("AccentSoft"),CornerRadius=new CornerRadius(6),Height=30,Padding=new Thickness(9,0,9,0),VerticalAlignment=VerticalAlignment.Center});
        account.Children.Add(new TextBlock
        {
            Text = "本机：" + Environment.MachineName,
            Foreground = Brush("Muted"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 12, 0), FontSize = 12
        });
        account.Children.Add(new Border { Width = 1, Height = 25, Background = Brush("Line"), Margin = new Thickness(0, 0, 10, 0),VerticalAlignment=VerticalAlignment.Center });
        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin=new Thickness(9,0,12,0), MaxWidth=160 };
        var userMark=UserMark();userMark.VerticalAlignment=VerticalAlignment.Center;account.Children.Add(userMark);
        identity.Children.Add(new TextBlock { Text = session.Login, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink"), TextTrimming=TextTrimming.CharacterEllipsis, ToolTip=session.Login });
        identity.Children.Add(new TextBlock { Text = string.Join(" / ", session.Roles.Select(RoleName)), FontSize = 11, Foreground = Brush("Muted"), TextTrimming=TextTrimming.CharacterEllipsis, ToolTip=string.Join(" / ", session.Roles.Select(RoleName)) });
        account.Children.Add(identity);
        account.Children.Add(Button("设置", () => { ClientDialogs.ShowSettings(this); preferences = ClientPreferences.Load(); return Task.CompletedTask; }));
        account.Children.Add(Button("退出登录", async () =>
        {
            try { await api.LogoutAsync(); }
            finally { ClientDiagnostics.Write("退出登录"); ShowLogin(); }
        }));
        account.Margin=new Thickness(0,0,10,0);
        DockPanel.SetDock(account, Dock.Right);
        header.Children.Add(account);

        sidebar.Children.Clear();
        sidebar.Visibility = Visibility.Visible;
        body.ColumnDefinitions[0].Width = new GridLength(164);
        navigationButtons.Clear();
        pageWrappers.Clear();
        notificationNavButton = null;
        notificationTab = new TabItem { Header = "通知" };
        var sectionTitle = new TextBlock
        {
            Text = "业务导航", Foreground = new SolidColorBrush(Color.FromRgb(168, 194, 224)),
            FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 4, 0, 12)
        };
        sidebar.Children.Add(sectionTitle);

        var screens = new List<(string Key, string Label, string Glyph, (FrameworkElement View, Func<Task> Load) Screen)>();
        void Add(string key, string label, string glyph, Func<(FrameworkElement View, Func<Task> Load)> factory)
        {
            screens.Add((key, label, glyph, factory()));
        }
        foreach (var key in VisiblePages(session.Roles))
        {
            switch (key)
            {
                case "output": Add(key, "输出工作台", "\uE8B7", OutputScreen); break;
                case "media": Add(key, "专用 U 盘", "\uE88E", BindingScreen); break;
                case "workbench": Add(key, "工作台", "\uE80F", RequestScreen); break;
                case "reviews": Add(key, "审批中心", "\uE73E", ReviewScreen); break;
                case "audit": Add(key, "审计日志", "\uE9D9", AuditScreen); break;
                case "accounts": Add(key, "账号管理", "\uE77B", AccountScreen); break;
                case "media-admin": Add(key, "介质管理", "\uE8B7", MediaAdministrationScreen); break;
                case "notifications":
                    var screen = NotificationsScreen(notificationTab);
                    Add(key, "通知", "\uE715", () => screen);
                    alerts.Start();
                    break;
            }
        }

        foreach (var item in screens)
        {
            var nav = NavigationButton(item.Label, item.Glyph);
            if (item.Key == "notifications") notificationNavButton = nav;
            navigationButtons.Add(nav);
            nav.Margin = new Thickness(8,3,8,3);
            sidebar.Children.Add(nav);
            void SelectScreen()
            {
                if (notificationTab is not null) notificationTab.IsSelected = item.Key == "notifications";
                SetNavigationSelection(nav);
                SetPage(item.Screen.View, item.Label);
            }
            if (item.Key == "workbench") selectWorkbench = SelectScreen;
            nav.Click += async (_, _) =>
            {
                if (busy) return;
                SelectScreen();
                await RunAsync(item.Screen.Load);
            };
        }

        sidebar.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(55, 220, 235, 252)), Margin = new Thickness(8, 18, 8, 12) });
        var terminalInfo = new StackPanel { Margin = new Thickness(10, 0, 8, 0) };
        terminalInfo.Children.Add(new TextBlock { Text = "统一客户端", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold });
        terminalInfo.Children.Add(new TextBlock { Text = Environment.MachineName, Foreground = new SolidColorBrush(Color.FromRgb(180, 204, 230)), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        sidebar.Children.Add(terminalInfo);

        if (screens.Count == 0)
        {
            SetPage(Scroll(Form(PageHeading("当前账号没有可用功能", "请联系管理员分配适用于此客户端的角色，或退出后使用其他账号登录。"))));
            return;
        }
        var first = screens[0];
        var firstButton = navigationButtons[0];
        if (notificationTab is not null) notificationTab.IsSelected = first.Key == "notifications";
        SetNavigationSelection(firstButton);
        SetPage(first.Screen.View, first.Label);
        // 登录已经在 RunAsync 内部，首屏直接加载，避免被重复操作检查跳过。
        await first.Screen.Load();
        if (notificationTab is not null)
        {
            try { await RefreshNotificationCountAsync(notificationTab); }
            catch (Exception error) when (error is IOException or HttpRequestException or TaskCanceledException)
            { ClientDiagnostics.Write("通知计数刷新失败", error.GetType().Name); }
        }
    }

    private void SetPage(FrameworkElement element, string? title = null)
    {
        if (page is not null) contentHost.Children.Remove(page);
        FrameworkElement displayed;
        if (pageWrappers.TryGetValue(element, out var cached))
        {
            displayed = cached;
        }
        else if (title is not null && title is not ("工作台" or "审批中心" or "输出工作台" or "专用 U 盘"))
        {
            string description = title switch
            {
                "审批中心" => "核对申请资料与文件检测结果，记录审批意见。",
                "审计日志" => "按申请查看完整外发流程，展开查看文件及操作明细。",
                "账号管理" => "维护用户身份、角色和账号状态。",
                "介质管理" => "查看专用介质状态，处理挂失与退役。",
                "通知" => "查看审批结果和需要处理的事项。",
                _ => "管理当前终端的相关业务记录。"
            };
            var wrapper = new Grid();
            wrapper.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            wrapper.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var heading = Card(PageHeading(title, description), new Thickness(14, 10, 14, 10), new Thickness(0, 0, 0, 12));
            Grid.SetRow(heading, 0);
            element.Margin = new Thickness(0);
            Grid.SetRow(element, 1);
            wrapper.Children.Add(heading);
            wrapper.Children.Add(element);
            pageWrappers[element] = wrapper;
            displayed = wrapper;
        }
        else
        {
            displayed = element;
        }
        page = displayed;
        page.Margin = new Thickness(12);
        contentHost.Children.Add(displayed);
        displayed.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, Brush("Ink"));
    }

    internal void ReceiveExplorerFiles(string[] paths)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        pendingExplorerFiles.AddRange(paths);
        if (signedInLogin.Length == 0)
            status.Text = $"已选择 {pendingExplorerFiles.Count} 个文件，登录后继续申请。";
        OpenPendingRequest();
    }

    private void OpenPendingRequest()
    {
        // 登录和其他操作完成后再切换页面，避免打断正在提交的申请。
        if (busy || signedInLogin.Length == 0 || pendingExplorerFiles.Count == 0) return;
        var paths = pendingExplorerFiles.ToArray();
        pendingExplorerFiles.Clear();
        if (selectWorkbench is null || editRequest is null)
        {
            status.Text = "当前账号没有文件外发申请权限。";
            return;
        }
        selectWorkbench();
        _ = RunAsync(() => editRequest(paths));
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        status.Text = "正在处理…";
        status.Foreground = Brush("Muted");
        header.IsEnabled = false;
        sidebar.IsEnabled = false;
        if (page is not null) page.IsEnabled = false;
        try
        {
            await action();
            if (status.Text == "正在处理…") status.Text = "操作完成。";
        }
        catch (Exception error)
        {
            ClientDiagnostics.Write("界面操作失败", error.GetType().Name);
            status.Foreground = Brush("Danger");
            status.Text = error.Message;
        }
        finally
        {
            busy = false;
            header.IsEnabled = true;
            sidebar.IsEnabled = true;
            if (page is not null) page.IsEnabled = true;
            OpenPendingRequest();
        }
    }

    private static Border Card(UIElement child, Thickness padding, Thickness margin)
    {
        return new Border
        {
            Background = Brush("Surface"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = padding,
            Margin = margin,
            Child = child
        };
    }

    private static StackPanel BrandBlock()
    {
        var mark = ShieldMark(36);
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        copy.Children.Add(new TextBlock { Text = "文件外发管控系统", FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        copy.Children.Add(new TextBlock { Text = "企业数据安全 · 全流程可追溯", FontSize = 10, Foreground = Brush("Muted"), Margin = new Thickness(1, 2, 0, 0) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(mark);
        row.Children.Add(copy);
        return row;
    }

    private static Border StatusChip(string label, string backgroundKey, string foregroundKey)
    {
        return new Border
        {
            Background = Brush(backgroundKey),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10, 5, 10, 5),
            Child = new TextBlock { Text = label, Foreground = Brush(foregroundKey), FontSize = 12, FontWeight = FontWeights.SemiBold }
        };
    }

    private Button NavigationButton(string label, string glyph)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 17,
            Width = 26, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(new TextBlock { Text = label, FontSize = 14, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        return new Button
        {
            Content = content,
            Style = (Style)FindResource("NavButton"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = label
        };
    }

    private void SetNavigationSelection(Button selected)
    {
        foreach (var button in navigationButtons)
        {
            button.Background = Brushes.Transparent;
            button.Foreground = new SolidColorBrush(Color.FromRgb(234, 243, 255));
            if (button.Content is StackPanel stack)
                foreach (var child in stack.Children.OfType<TextBlock>()) child.Foreground = new SolidColorBrush(Color.FromRgb(234, 243, 255));
        }
        selected.Background = new SolidColorBrush(Color.FromRgb(34, 119, 231));
        selected.Foreground = Brushes.White;
        if (selected.Content is StackPanel selectedStack)
            foreach (var child in selectedStack.Children.OfType<TextBlock>()) child.Foreground = Brushes.White;
    }

    private Button Button(string caption, Func<Task> action)
    {
        var button = new Button { Content = caption, Margin = new Thickness(0, 5, 8, 5),
            HorizontalAlignment = HorizontalAlignment.Left };
        if (caption is "登录" or "新建申请" or "新增用户" or "提交审批" or "批准" or "导出所选申请" or "登记专用盘" or "绑定介质" or "保存账号设置")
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
        var result = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        result.Children.Add(new TextBlock { Text = title, Foreground = Brush("Ink"), FontSize = 21, FontWeight = FontWeights.SemiBold });
        result.Children.Add(new TextBlock { Text = description, Foreground = Brush("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        return result;
    }
    private static StackPanel Field(string name, UIElement input)
    {
        var result = new StackPanel { Margin = new Thickness(0, 0, 14, 4) };
        result.Children.Add(Label(name)); result.Children.Add(input); return result;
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
            HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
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
        var panel = new DockPanel { Margin = new Thickness(0) };
        var toolbarCard = Card(toolbar, new Thickness(10, 6, 10, 6), new Thickness(0, 0, 0, 10));
        DockPanel.SetDock(toolbarCard, Dock.Top);
        panel.Children.Add(toolbarCard);
        if (footer is not null)
        {
            var footerCard = Card(footer, new Thickness(12), new Thickness(0, 10, 0, 0));
            DockPanel.SetDock(footerCard, Dock.Bottom);
            panel.Children.Add(footerCard);
        }
        if (body is DataGrid table) { table.MinHeight = 0; table.MaxHeight = double.PositiveInfinity; }
        panel.Children.Add(Card(body, new Thickness(8), new Thickness(0)));
        return panel;
    }

    private static ScrollViewer Scroll(UIElement content) => new()
        { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
}
