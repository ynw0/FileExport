using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) OutputScreen()
    {
        var table = Table(("申请编号", "Number"), ("接收方", "Recipient"), ("用途", "Purpose"), ("申请时间", "CreatedAt"));
        table.MinHeight = 0;
        table.SelectionMode = DataGridSelectionMode.Extended;
        FitTable(table,[150,96,110,136],[1,2,3,1]);
        var readiness = Hint("正在检查本机专用 U 盘…");
        var deviceChip=Hint("检查中");
        deviceChip.FontWeight=FontWeights.SemiBold;deviceChip.Margin=new Thickness(0,2,0,4);
        var empty = Hint("");
        Button? exportButton = null, ejectButton = null;
        var transferProgress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 10, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 8) };
        var transferMessage = Hint("");
        var selectedTask=Hint("请选择一项待输出申请。");
        var lastTaskText=Hint("");
        var bindingLabel=Hint("");
        string? mediaStage = null;
        ExportRow? lastTask=null;
        var outputFlow=new ContentControl { Content=FlowStrip(["领取申请","文件写入","完整性校验","安全弹出"],-1,compact:true), HorizontalAlignment=HorizontalAlignment.Left };
        bool automaticCheck = false;
        ExportRow[] SelectedExports() => table.SelectedItems.Cast<ExportRow>().ToArray();
        void UpdateExport()
        {
            var chosen=SelectedExports();
            selectedTask.Text=chosen.Length switch
            {
                0 => "未选中待输出申请。",
                1 => $"{chosen[0].Number} · {chosen[0].Recipient} · {chosen[0].Purpose}",
                _ => $"已选择 {chosen.Length} 项，一次写入后弹出"
            };
            deviceChip.Text=mediaStage ?? (readiness.Text.StartsWith("归还清理中", StringComparison.Ordinal) ? "清理中" : readiness.Text=="绑定盘已就绪。"?"已就绪":readiness.Text.Contains("等待安全弹出")?"待弹出":readiness.Text.Contains("等待归还")?"待归还":"请查看设备状态");
            deviceChip.Foreground=readiness.Text=="绑定盘已就绪。"?Brush("Success"):Brush("Muted");
            lastTaskText.Text=lastTask is null?"本次会话尚未执行输出。":"最近执行："+lastTask.Number;
            if (exportButton is not null) exportButton.IsEnabled = chosen.Length>0 && readiness.Text == "绑定盘已就绪。";
            if (ejectButton is not null) ejectButton.IsEnabled = readiness.Text == "绑定盘已就绪。" ||
                readiness.Text.Contains("等待安全弹出") || readiness.Text.Contains("安全弹出未完成") || readiness.Text.Contains("可以安全弹出");
        }
        async Task CheckMedia(bool manual)
        {
            if (manual)
            {
                readiness.Text = "正在检查专用 U 盘…";
                UpdateExport();
            }
            try {
                // 同一次查询返回设备与状态，自动刷新时同步清除已拔出设备的信息。
                var response = await Gateway.StationAsync(new { action = "Status", includeMedia = true });
                if (!response.StartsWith('{')) throw new IOException(response);
                var media = JsonSerializer.Deserialize<OutputMediaStatus>(response, Gateway.Json)
                    ?? throw new IOException("输出服务未返回设备状态。");
                readiness.Text = media.Detail;
                mediaStage = media.Stage;
                bindingLabel.Text = media.Device ?? "";
                bindingLabel.Visibility = media.Device is null ? Visibility.Collapsed : Visibility.Visible;
                if (readiness.Text.StartsWith("归还清理中", StringComparison.Ordinal)) SetOutputStage(-1);
                if(readiness.Text.Contains("等待安全弹出",StringComparison.Ordinal))SetOutputStage(3);
                else if(readiness.Text.Contains("等待归还",StringComparison.Ordinal))SetOutputStage(3,true);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                mediaStage = "设备检查失败";
                bindingLabel.Visibility = Visibility.Collapsed;
                readiness.Text = error switch
                {
                    TimeoutException => "连接本机输出服务超时，请检查 FileExportStation 是否正在运行。",
                    OperationCanceledException => "本机输出服务未在规定时间内返回设备状态。",
                    _ => error.Message
                };
                ClientDiagnostics.Write("U 盘状态检查失败", error.GetType().Name);
                if (manual) throw;
            }
            finally { UpdateExport(); }
        }
        void SetOutputStage(int stage,bool complete=false) => outputFlow.Content=FlowStrip(["领取申请","文件写入","完整性校验","安全弹出"],stage,complete,compact:true);
        async Task Refresh()
        {
            var selected = table.SelectedItems.Cast<ExportRow>().Select(row => row.Id).ToHashSet();
            var rows = await api.GetAsync<ExportRow[]>("exports/mine");
            table.ItemsSource = rows;
            table.SelectedItems.Clear();
            foreach (var row in rows.Where(row => selected.Contains(row.Id))) table.SelectedItems.Add(row);
            if (table.SelectedItems.Count == 0 && rows.Length > 0) table.SelectedIndex = 0;
            empty.Text = rows.Length == 0 ? "暂无已批准、可领取的申请。" : $"共 {rows.Length} 项可领取申请，可多选后一次导出。";
            await CheckMedia(true);
        }
        exportButton = Button("导出所选申请", async () =>
        {
            var chosen = SelectedExports();
            if (chosen.Length == 0) throw new InvalidOperationException("请先选择已批准的申请。");
            await CheckMedia(true);
            if (readiness.Text != "绑定盘已就绪。") throw new InvalidOperationException(readiness.Text);
            string confirm = chosen.Length == 1
                ? $"确认将发送给“{chosen[0].Recipient}”的文件写入专用盘？"
                : $"确认将 {chosen.Length} 项申请一次写入专用盘？全部完成后再弹出。";
            if (MessageBox.Show(this, confirm, "确认领取", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            lastTask=chosen[0];
            UpdateExport();
            SetOutputStage(0);
            transferProgress.Value = 0;
            transferProgress.Visibility = Visibility.Visible;
            var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 12, Margin = new Thickness(0, 10, 0, 10) };
            var message = Hint("正在准备外发任务…");
            var cancel = new Button { Content = "取消外发", HorizontalAlignment = HorizontalAlignment.Right };
            var progressWindow = new Window
            {
                Owner = this, Title = "正在外发文件", Width = 540, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                Content = Form(message, progressBar, cancel)
            };
            bool finished = false;
            progressWindow.Closing += (_, e) => { if (!finished) e.Cancel = true; };
            string? token = api.Token;
            var requestIds = chosen.Select(row => row.Id).ToArray();
            cancel.Click += async (_, _) =>
            {
                cancel.IsEnabled = false;
                try
                {
                    message.Text = await Gateway.StationAsync(new { action = "CancelExport", token, requestId = requestIds[0] }, cancelChannel: true);
                    if (message.Text == "没有可取消的当前外发任务。") cancel.IsEnabled = true;
                }
                catch (Exception error) { message.Text = error.Message; cancel.IsEnabled = true; }
            };
            progressWindow.Show();
            try
            {
                object export = requestIds.Length == 1
                    ? new { action = "Export", token, requestId = requestIds[0], reportProgress = true }
                    : new { action = "Export", token, requestId = requestIds[0], requestIds, reportProgress = true };
                status.Text = await Gateway.StationAsync(export,
                    (percent, detail) =>
                    {
                        progressBar.Value = transferProgress.Value = percent;
                        message.Text = transferMessage.Text = detail;
                        if(percent>=100)SetOutputStage(3);
                        else if(detail.StartsWith("正在校验",StringComparison.Ordinal))SetOutputStage(2);
                        else if(percent>0)SetOutputStage(1);
                        if (percent >= 100) cancel.IsEnabled = false;
                    });
                transferMessage.Text = status.Text;
            }
            finally
            {
                finished = true;
                progressWindow.Close();
                // Keep the last reported progress visible; only the service response confirms completion.
            }
            ShowEjectResult(status.Text, manual: false);
            await Refresh();
        });
        table.SelectionChanged += (_, _) => UpdateExport();
        ejectButton = Button("安全弹出 U 盘", async () =>
        {
            status.Text = await EjectWithNoticeAsync();
            transferMessage.Text = status.Text;
            ShowEjectResult(status.Text, manual: true);
            await Refresh();
        });
        void ShowEjectResult(string result, bool manual)
        {
            if (result.StartsWith("文件外发已完成，U 盘已安全弹出", StringComparison.Ordinal))
            {
                SetOutputStage(3,true);
                if (!manual) MessageBox.Show(this, result, "外发完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if(result.Contains("等待安全弹出",StringComparison.Ordinal)||result.Contains("安全弹出未完成",StringComparison.Ordinal))
            {
                SetOutputStage(3);
                if (!manual) MessageBox.Show(this, result, "安全弹出未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        UpdateExport();

        var tablePanel=new DockPanel();
        selectedTask.TextWrapping=TextWrapping.NoWrap;selectedTask.TextTrimming=TextTrimming.CharacterEllipsis;selectedTask.VerticalAlignment=VerticalAlignment.Center;
        var taskBar=new DockPanel{Margin=new Thickness(0,6,0,0)};
        DockPanel.SetDock(exportButton,Dock.Right);taskBar.Children.Add(exportButton);taskBar.Children.Add(selectedTask);
        DockPanel.SetDock(taskBar,Dock.Bottom);tablePanel.Children.Add(taskBar);
        DockPanel.SetDock(empty,Dock.Bottom);tablePanel.Children.Add(empty);
        tablePanel.Children.Add(TableArea("待输出申请",table,Button("刷新任务",Refresh)));
        var taskPanel=Form(SectionTitle("最近一次作业进度"),lastTaskText,outputFlow,transferProgress,transferMessage);
        taskPanel.Margin=new Thickness(0);
        var rightPanel=new StackPanel();
        var mediaRow=new Grid();mediaRow.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});mediaRow.ColumnDefinitions.Add(new ColumnDefinition());
        mediaRow.Children.Add(DeviceMark());var deviceInfo=Form(deviceChip,bindingLabel);deviceInfo.Margin=new Thickness(10,0,0,0);Grid.SetColumn(deviceInfo,1);mediaRow.Children.Add(deviceInfo);
        var deviceStatusPanel=new Border{Background=Brush("AccentSoft"),CornerRadius=new CornerRadius(7),Padding=new Thickness(10,7,10,0),Child=readiness};
        var device=Form(SectionTitle("专用 U 盘状态与归还"),mediaRow,deviceStatusPanel,Row(Button("检查设备",()=>CheckMedia(true)),ejectButton));device.Margin=new Thickness(0);
        rightPanel.Children.Add(Card(device,new Thickness(12),new Thickness(0,0,0,10)));
        rightPanel.Children.Add(Card(taskPanel,new Thickness(12),new Thickness(0)));
        var content=new Grid();content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(272)});
        content.Children.Add(Card(tablePanel,new Thickness(12),new Thickness(0)));
        var rightScroll=Scroll(rightPanel);rightScroll.Margin=new Thickness(10,0,0,0);Grid.SetColumn(rightScroll,1);content.Children.Add(rightScroll);
        var root=new DockPanel();
        var banner=PageHeading("输出工作台","领取已审批文件，写入专用 U 盘并完成校验及安全弹出。");
        DockPanel.SetDock(banner,Dock.Top);root.Children.Add(banner);root.Children.Add(content);

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += async (_, _) =>
        {
            if (busy || automaticCheck || !root.IsVisible || api.Token is null) return;
            automaticCheck = true;
            try { await CheckMedia(false); }
            finally { automaticCheck = false; }
        };
        root.Loaded += (_, _) => timer.Start();
        root.Unloaded += (_, _) => timer.Stop();
        return (root, Refresh);
    }

    private async Task<string> EjectWithNoticeAsync()
    {
        status.Text = "正在安全弹出 U 盘…";
        ClientDiagnostics.Write("请求安全弹出");
        string result;
        try { result = await Gateway.StationAsync(new { action = "Eject" }); }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            result = $"无法确认输出服务的弹出结果。{error.Message}";
        }
        bool success = result.Contains("已安全弹出", StringComparison.Ordinal);
        ClientDiagnostics.Write("手动弹出结果", result);
        MessageBox.Show(this, result, success ? "已安全弹出" : "安全弹出未完成", MessageBoxButton.OK,
            success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        return result;
    }

    private (FrameworkElement, Func<Task>) BindingScreen()
    {
        var current = new TextBlock { Text = "正在查询当前绑定…", Foreground = Brush("Ink"), FontSize = 17, TextWrapping = TextWrapping.Wrap };
        Guid? binding = null;
        Button? bindButton = null;
        Button? releaseButton = null, safeEjectButton = null;
        var bindingState = Hint("尚未核实介质状态。");
        var registration = Hint("");
        registration.Visibility = Visibility.Collapsed;
        var devices = Table(("资产号", "AssetTag"), ("硬件序列号", "HardwareSerial"), ("磁盘子实例", "Disk"), ("首次登记时间", "LocalTime"));
        devices.MaxHeight = 200;
        devices.Visibility = Visibility.Collapsed;
        var deviceSummary = Hint("正在读取已登记专用盘…");
        async Task LoadRegisteredDevices()
        {
            try
            {
                var rows = await api.GetAsync<RegisteredDevice[]>("media-management/devices");
                devices.ItemsSource = rows.Select(row => new
                {
                    row.AssetTag, row.HardwareSerial, Disk = row.DiskInstanceId ?? "待补采，请重新登记", LocalTime = row.RegisteredAt.ToLocalTime()
                }).ToArray();
                devices.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                deviceSummary.Text = rows.Length == 0 ? "尚未登记专用盘。" : $"已登记 {rows.Length} 只专用盘";
            }
            catch (Exception error)
            {
                devices.Visibility = Visibility.Collapsed;
                deviceSummary.Text = $"读取登记清单失败：{error.Message}";
            }
        }
        async Task Refresh()
        {
            binding = null;
            if (bindButton is not null) bindButton.IsEnabled = false;
            if (releaseButton is not null) releaseButton.IsEnabled = false;
            if (safeEjectButton is not null) safeEjectButton.IsEnabled=false;
            current.Text = "正在查询…";
            bindingState.Text = "正在查询当前绑定…";
            string result;
            try { result = await Gateway.StationAsync(new { action = "Binding" }); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                current.Text = "绑定查询失败";
                bindingState.Text = error.Message + " 请点击“刷新绑定”重试。";
                throw;
            }
            if (result == "none")
            {
                binding = null;
                current.Text = "尚未绑定外发专用 U 盘。";
                if (bindButton is not null) { bindButton.Content = "绑定介质"; bindButton.IsEnabled = true; }
                bindingState.Text = "已登记的专用盘可直接点击“绑定介质”。";
            }
            else
            {
                var parts = result.Split('|', 2);
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id))
                {
                    current.Text = "未能确认当前绑定";
                    bindingState.Text = result;
                    throw new InvalidOperationException(result);
                }
                binding = id;
                current.Text = $"当前专用盘 {parts[1]}";
                if (bindButton is not null) { bindButton.Content = "绑定介质"; bindButton.IsEnabled = true; }
                if (releaseButton is not null) releaseButton.IsEnabled = true;
                bindingState.Text = await Gateway.StationAsync(new { action = "Status" });
                if (bindingState.Text.StartsWith("归还清理中", StringComparison.Ordinal))
                {
                    if (bindButton is not null) bindButton.IsEnabled = false;
                    if (releaseButton is not null) releaseButton.IsEnabled = false;
                }
                if(safeEjectButton is not null)safeEjectButton.IsEnabled=bindingState.Text=="绑定盘已就绪。"||
                    bindingState.Text.Contains("可以安全弹出")||bindingState.Text.Contains("等待安全弹出");
            }
        }
        async Task Register()
        {
            registration.Visibility = Visibility.Visible;
            status.Text = registration.Text = "请选择要登记的专用 U 盘。";
            string serial = "";
            bool saved = false;
            try
            {
                var selection = SelectBindingCandidate("NTFS", registerOnly: true);
                if (selection is null) { status.Text = registration.Text = "已取消登记。"; return; }
                serial = selection.Device.HardwareSerial;
                registration.Text = $"正在登记专用盘 {serial}…";
                await api.PostAsync("media-management/devices", new
                {
                    selection.Device.AssetTag,
                    selection.Device.DeviceInstanceId,
                    selection.Device.DiskInstanceId,
                    selection.Device.HardwareSerial
                });
                saved = true;
                registration.Text = $"专用盘 {serial} 已登记，正在配置本机驱动，请勿拔出。";
                var result = await Gateway.StationAsync(new
                {
                    action = "ApplyRegisteredDevice", token = api.Token,
                    selection.Device.DeviceInstanceId, selection.Device.HardwareSerial
                });
                status.Text = registration.Text = $"专用盘 {serial} 已登记。{result}";
            }
            catch (Exception error)
            {
                status.Text = registration.Text = saved
                    ? $"专用盘 {serial} 已登记，本机驱动配置未完成：{error.Message}"
                    : $"专用盘 {serial} 登记未确认：{error.Message}";
                MessageBox.Show(this, registration.Text, "专用盘登记", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            await LoadRegisteredDevices();
        }
        async Task Bind()
        {
            status.Text = "请选择要绑定的 U 盘。";
            var settings = await api.GetAsync<BindingDefaults>("management/settings");
            var selection = SelectBindingCandidate(settings.DefaultFileSystem);
            if (selection is null) { status.Text = "已取消介质绑定。"; return; }
            bindingProgress.Value = 0;
            bindingProgress.Visibility = Visibility.Visible;
            status.Text = "正在核对所选设备，请勿拔出 U 盘。";
            string result;
            try
            {
                result = await Gateway.StationAsync(new {
                    action = "Bind", token = api.Token,
                    selection.Device.DeviceInstanceId, selection.Device.HardwareSerial,
                    selection.Device.CapacityBytes, fileSystem = selection.FileSystem, confirmFormat = true, reportProgress = true
                }, (completed, message) =>
                {
                    bindingProgress.Value = completed;
                    status.Text = $"{message}（已完成 {completed}/6 个步骤）";
                });
            }
            finally { bindingProgress.Visibility = Visibility.Collapsed; }
            status.Text = result;
            if (result == "绑定设置已保存。") registration.Visibility = Visibility.Collapsed;
            else
            {
                MessageBox.Show(this, result, "介质绑定未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            await Refresh();
        }
        async Task Release()
        {
            if (binding is null) throw new InvalidOperationException("当前没有绑定。");
            if (MessageBox.Show(this, "解除当前专用 U 盘绑定？", "确认解绑",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            status.Text = await Gateway.StationAsync(new { action = "Release", token = api.Token, bindingId = binding });
            await Refresh();
        }
        async Task CancelPreparation()
        {
            if (MessageBox.Show(this, "取消未完成的介质配置？原绑定不变，已经格式化的数据不能恢复，目标盘仍受本机介质策略限制。",
                "取消介质配置", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            status.Text = await Gateway.StationAsync(new { action = "CancelPreparation", token = api.Token });
            await Refresh();
        }
        var registerButton = Button("登记专用盘", Register);
        bindButton = Button("绑定介质", Bind);
        releaseButton = Button("解除绑定", Release);
        bindButton.IsEnabled = releaseButton.IsEnabled = false;
        var currentGroup = new GroupBox { Header = "当前绑定介质", Foreground = Brush("Ink"), BorderBrush = Brush("Line"),
            Padding = new Thickness(10), Margin = new Thickness(0, 8, 0, 14),
            Content = Form(current, bindingState) };
        var recoveryGroup = new GroupBox { Header = "维护与诊断", Foreground = Brush("Ink"), BorderBrush = Brush("Line"), Padding = new Thickness(8),
            Content = Form(Row(Button("取消未完成的介质配置", CancelPreparation), Button("打开客户端日志", OpenClientLogs))) };
        safeEjectButton=Button("安全弹出 U 盘",async()=>
        {
            status.Text = await EjectWithNoticeAsync();
            await Refresh();
        });
        safeEjectButton.IsEnabled=false;
        async Task RefreshPage() => await Task.WhenAll(Refresh(), LoadRegisteredDevices());
        var mediaView = Scroll(Form(PageHeading("专用 U 盘", "首次使用先登记，再绑定。登记不清除文件，绑定会格式化所选 U 盘。"),
            Row(registerButton, bindButton, releaseButton, Button("刷新", RefreshPage),safeEjectButton),
            registration, currentGroup, deviceSummary, devices, recoveryGroup));
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        bool refreshing = false;
        timer.Tick += async (_, _) =>
        {
            if (busy || refreshing || !mediaView.IsVisible || !bindingState.Text.StartsWith("归还清理中", StringComparison.Ordinal)) return;
            refreshing = true;
            try { await Refresh(); }
            catch (Exception error) { bindingState.Text = error.Message; }
            finally { refreshing = false; }
        };
        mediaView.Loaded += (_, _) => timer.Start();
        mediaView.Unloaded += (_, _) => timer.Stop();
        return (mediaView, RefreshPage);
    }

    private sealed record BindingDefaults(string DefaultFileSystem);
    private BindingSelection? SelectBindingCandidate(string defaultFormat, bool registerOnly = false)
    {
        var table = Table(("设备名称", "Device.Model"), ("VID", "Vid"), ("PID", "Pid"), ("硬件序列号", "Device.HardwareSerial"), ("容量", "Capacity"));
        table.Columns[0].Width = new DataGridLength(1.6, DataGridLengthUnitType.Star);
        table.Columns[1].Width = new DataGridLength(78);
        table.Columns[2].Width = new DataGridLength(78);
        table.Columns[3].Width = new DataGridLength(1.3, DataGridLengthUnitType.Star);
        table.Columns[4].Width = new DataGridLength(130);
        table.Columns[1].MinWidth = table.Columns[2].MinWidth = 65;
        table.MinHeight = 130; table.MaxHeight = 220;
        var identity = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 82, Text = "请选择上方设备。", Foreground = Brush("Ink") };
        var details = new GroupBox { Header = "所选设备硬件信息（可复制）", Foreground = Brush("Ink"), BorderBrush = Brush("Line"), Padding = new Thickness(6), Content = identity };
        var message = Hint("正在识别移动存储设备…");
        message.MinHeight = 42;
        var warning = new TextBlock { Text = "格式化将删除所选 U 盘上的全部现有数据。", Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 8) };
        var consent = new CheckBox { Content = "我已核对设备，并同意删除盘内数据", Margin = new Thickness(0, 8, 0, 8) };
        var refresh = new Button { Content = "刷新列表", Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(10, 5, 10, 5) };
        var fileSystem = new ComboBox { ItemsSource = new[] { "NTFS", "exFAT", "FAT32" }, SelectedItem = defaultFormat, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        var confirm = new Button { Content = registerOnly ? "登记这只专用盘" : "确认格式化并绑定", Margin = new Thickness(0, 0, 12, 0),
            Padding = new Thickness(10, 5, 10, 5), IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        var formatRow = Row(Field("格式化后的文件系统", fileSystem));
        if (registerOnly)
        {
            formatRow.Visibility = Visibility.Collapsed;
            warning.Visibility = Visibility.Collapsed;
            consent.Visibility = Visibility.Collapsed;
        }
        var dialog = new Window
        {
            Owner = this, Title = registerOnly ? "登记专用盘" : "绑定介质", Width = Math.Min(980, SystemParameters.WorkArea.Width - 40), MaxHeight = SystemParameters.WorkArea.Height - 40, SizeToContent = SizeToContent.Height,
            Foreground = Brush("Ink"), Background = System.Windows.Media.Brushes.White,
            ResizeMode = ResizeMode.CanResizeWithGrip, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Scroll(Form(PageHeading(registerOnly ? "登记外发专用 U 盘" : "绑定外发专用 U 盘",
                registerOnly ? "核对设备后登记。各办公电脑会自动配置这只盘的驱动。" : "核对设备名称、VID、PID 和硬件序列号后再选择。"),
                Row(refresh), table, message, details, formatRow, warning, consent, Row(confirm, cancel)))
        };
        BindingSelection? selected = null;
        confirm.Style = (Style)FindResource("PrimaryButton");
        bool loading = false, closed = false;
        void UpdateConfirm() => confirm.IsEnabled = !closed && table.SelectedItem is BindingCandidateRow &&
            (registerOnly || consent.IsChecked == true);
        var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        async Task Load(bool manual = false)
        {
            if (loading || closed) return;
            loading = true;
            if (manual) refresh.IsEnabled = false;
            var previous = (table.SelectedItem as BindingCandidateRow)?.Device.DeviceInstanceId;
            try
            {
                var response = await Gateway.StationAsync(new { action = registerOnly ? "RegistrationCandidates" : "BindingCandidates", token = api.Token });
                if (!response.TrimStart().StartsWith('{')) throw new InvalidOperationException(response);
                var candidates = JsonSerializer.Deserialize<BindingCandidatesReply>(response, Gateway.Json)
                    ?? throw new InvalidOperationException("输出服务未返回 U 盘列表。");
                var rows = candidates.Devices.Select(device => new BindingCandidateRow(device)).ToArray();
                if (closed) return;
                var existing = (table.ItemsSource as BindingCandidateRow[]) ?? [];
                if (!existing.SequenceEqual(rows))
                {
                    consent.IsChecked = false;
                    table.ItemsSource = rows;
                    table.SelectedItem = rows.FirstOrDefault(row => row.Device.DeviceInstanceId == previous);
                }
                var summary = candidates.Message ?? $"已找到 {rows.Length} 个可绑定设备，请选择。";
                if (message.Text != summary) message.Text = summary;
            }
            catch (Exception error) { if (!closed) { table.ItemsSource = null; message.Text = error.Message; consent.IsChecked = false; } }
            finally { loading = false; if (!closed && manual) refresh.IsEnabled = true; }
        }

        table.SelectionChanged += (_, _) => {
            consent.IsChecked = false;
            identity.Text = table.SelectedItem is BindingCandidateRow row ? row.Details : "请选择上方设备。";
            UpdateConfirm();
        };
        fileSystem.SelectionChanged += (_, _) => { consent.IsChecked = false; UpdateConfirm(); };
        consent.Checked += (_, _) => UpdateConfirm();
        consent.Unchecked += (_, _) => UpdateConfirm();
        confirm.Click += (_, _) =>
        {
            if (closed || table.SelectedItem is not BindingCandidateRow item) return;
            if (!registerOnly && consent.IsChecked != true) return;
            var format = registerOnly ? defaultFormat : fileSystem.SelectedItem as string;
            if (format is null) return;
            var device = item.Device;
            if (registerOnly && device.DiskInstanceId is null)
            {
                MessageBox.Show(dialog, "未找到唯一磁盘子实例，请在保留该盘原始 USBSTOR 记录的电脑上登记。", "无法登记");
                return;
            }
            poll.Stop();
            if (registerOnly)
            {
                if (MessageBox.Show(dialog, $"登记以下专用盘？\n\n{item.Details}\n磁盘子实例：{device.DiskInstanceId}\n\n登记将配置设备驱动，请先关闭盘内文件并停止复制。",
                    "确认登记", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { poll.Start(); return; }
            }
            else if (MessageBox.Show(dialog,
                    $"将格式化以下 U 盘为 {format}：\n\n{item.Details}\n\n盘内全部数据将被删除，是否继续？",
                    "确认格式化", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) { poll.Start(); return; }
            selected = new BindingSelection(device, format);
            dialog.DialogResult = true;
        };
        refresh.Click += async (_, _) => await Load(manual: true);
        poll.Tick += async (_, _) => await Load();
        dialog.Loaded += async (_, _) => { await Load(manual: true); if (!closed) poll.Start(); };
        dialog.Closed += (_, _) => { closed = true; poll.Stop(); };
        return dialog.ShowDialog() == true ? selected : null;
    }

    private sealed record BindingSelection(BindingCandidate Device, string FileSystem);

    internal sealed record BindingCandidateRow(BindingCandidate Device)
    {
        public string Capacity => Device.CapacityBytes == 0 ? "尚未读取" : $"{Device.CapacityBytes / 1073741824d:0.##} GiB";
        public string Vid => HardwareId("VID");
        public string Pid => HardwareId("PID");
        public string Details => $"设备名称：{Device.Model}\nVID：{Vid}    PID：{Pid}    硬件序列号：{Device.HardwareSerial}\n容量：{Capacity}    驱动状态：{(Device.NeedsConfiguration ? "待配置 WinUSB" : "已配置私有接口")}\n设备实例 ID：{Device.DeviceInstanceId}";
        private string HardwareId(string name)
        {
            var match = System.Text.RegularExpressions.Regex.Match(Device.DeviceInstanceId,
                $@"(?:^|[\\&]){name}_([0-9a-f]{{4}})(?=[\\&]|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value.ToUpperInvariant() : "未知";
        }
    }
}
