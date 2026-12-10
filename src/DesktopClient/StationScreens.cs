using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using FileExport.MediaPolicy;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) OutputScreen()
    {
        var table = Table(("接收方", "Recipient"), ("用途", "Purpose"), ("申请时间", "CreatedAt"));
        var readiness = Hint("正在检查本机专用 U 盘…");
        var empty = Hint("");
        Button? exportButton = null;
        void UpdateExport() { if (exportButton is not null) exportButton.IsEnabled = table.SelectedItem is ExportRow && readiness.Text == "绑定盘已就绪。"; }
        async Task CheckMedia()
        {
            readiness.Text = "正在检查专用 U 盘…";
            UpdateExport();
            readiness.Text = await Gateway.StationAsync(new { action = "Status" });
            UpdateExport();
        }
        async Task Refresh()
        {
            var selected = (table.SelectedItem as ExportRow)?.Id;
            var rows = await api.GetAsync<ExportRow[]>("exports/mine");
            table.ItemsSource = rows;
            table.SelectedItem = rows.FirstOrDefault(row => row.Id == selected);
            empty.Text = rows.Length == 0 ? "暂无已批准、可领取的申请。" : $"共 {rows.Length} 项可领取申请。";
            await CheckMedia();
        }
        exportButton = Button("导出所选申请", async () =>
            {
                if (table.SelectedItem is not ExportRow row) throw new InvalidOperationException("请先选择已批准的申请。");
                await CheckMedia();
                if (readiness.Text != "绑定盘已就绪。") throw new InvalidOperationException(readiness.Text);
                if (MessageBox.Show(this, $"确认将发送给“{row.Recipient}”的文件写入专用盘？", "确认领取",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                status.Text = await Gateway.StationAsync(new { action = "Export", token = api.Token, requestId = row.Id });
                await Refresh();
            });
        table.SelectionChanged += (_, _) => UpdateExport();
        UpdateExport();
        return (Scroll(Form(PageHeading("文件领取", "选择已批准的申请，将文件写入本机绑定的外发专用 U 盘。"),
            Label("专用 U 盘状态"), readiness, Row(Button("刷新任务", Refresh), Button("检查专用 U 盘", CheckMedia)),
            Label("可领取申请"), table, empty, exportButton)), Refresh);
    }

    private (FrameworkElement, Func<Task>) BindingScreen()
    {
        var current = new TextBlock { Text = "正在查询当前绑定…", TextWrapping = TextWrapping.Wrap };
        Guid? binding = null;
        Button? bindButton = null;
        Button? releaseButton = null;
        var bindingState = Hint("尚未核实介质状态。");
        async Task Refresh()
        {
            binding = null;
            if (bindButton is not null) bindButton.IsEnabled = false;
            if (releaseButton is not null) releaseButton.IsEnabled = false;
            current.Text = "正在查询…";
            bindingState.Text = "正在查询当前绑定…";
            var result = await Gateway.StationAsync(new { action = "Binding" });
            if (result == "none")
            {
                binding = null;
                current.Text = "尚未绑定外发专用 U 盘。";
                if (bindButton is not null) { bindButton.Content = "绑定介质"; bindButton.IsEnabled = true; }
                bindingState.Text = "请先绑定外发专用 U 盘。";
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
                if (bindButton is not null) { bindButton.Content = "修改绑定介质"; bindButton.IsEnabled = true; }
                if (releaseButton is not null) releaseButton.IsEnabled = true;
                bindingState.Text = await Gateway.StationAsync(new { action = "Status" });
            }
        }
        async Task Bind()
        {
            var selection = SelectBindingCandidate();
            if (selection is null) return;
            status.Text = "正在配置 WinUSB 驱动、格式化并验证介质，请勿拔出 U 盘。";
            status.Text = await Gateway.StationAsync(new {
                action = "Bind", token = api.Token, bindingId = binding,
                selection.Device.DeviceInstanceId, selection.Device.HardwareSerial,
                selection.Device.CapacityBytes, fileSystem = selection.FileSystem, confirmFormat = true
            });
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
        bindButton = Button("绑定介质", Bind);
        releaseButton = Button("解除绑定", Release);
        bindButton.IsEnabled = releaseButton.IsEnabled = false;
        var card = new Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 246, 255)), CornerRadius = new CornerRadius(9), Padding = new Thickness(12), Child = Form(Label("当前绑定介质"), current, bindingState) };
        return (Scroll(Form(PageHeading("介质管理", "绑定、更换外发专用 U 盘，或检查当前介质的使用状态。"), card,
            Row(bindButton, releaseButton, Button("刷新绑定", Refresh)),
            Label("故障处理"), Hint("如果上一次绑定没有完成，可在确认设备状态后取消该配置。取消不会恢复已经格式化的数据。"),
            Button("取消未完成的介质配置", CancelPreparation), Button("打开客户端日志", OpenClientLogs))), Refresh);
    }

    private BindingSelection? SelectBindingCandidate()
    {
        var table = Table(("设备型号", "Device.Model"), ("序列号", "Device.HardwareSerial"), ("容量", "Capacity"));
        var message = Hint("正在识别移动存储设备…");
        message.MinHeight = 42;
        var scanning = new ProgressBar { Height = 3, IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var warning = new TextBlock { Text = "格式化将删除所选 U 盘上的全部现有数据。", Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 8) };
        var consent = new CheckBox { Content = "我已核对设备，并同意删除盘内数据", Margin = new Thickness(0, 8, 0, 8) };
        var refresh = new Button { Content = "刷新列表", Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(10, 5, 10, 5) };
        var fileSystem = new ComboBox { ItemsSource = new[] { "NTFS", "exFAT", "FAT32" }, SelectedIndex = 0, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        var confirm = new Button { Content = "确认格式化并绑定", Margin = new Thickness(0, 0, 12, 0),
            Padding = new Thickness(10, 5, 10, 5), IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        var dialog = new Window
        {
            Owner = this, Title = "绑定介质", Width = 760, MaxHeight = SystemParameters.WorkArea.Height - 40, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Scroll(Form(PageHeading("绑定外发专用 U 盘", "插入 U 盘后自动刷新列表。请根据型号、序列号核对目标设备。"),
                scanning, table, message, Label("格式化后的文件系统"), fileSystem,
                Hint("NTFS 为默认选项；exFAT 适用于跨平台读取；FAT32 单文件不得达到 4 GiB。"),
                warning, consent, Row(confirm, refresh, cancel)))
        };
        BindingSelection? selected = null;
        confirm.Style = (Style)FindResource("PrimaryButton");
        bool loading = false, closed = false;
        void UpdateConfirm() => confirm.IsEnabled = !loading && !closed && consent.IsChecked == true && table.SelectedItem is BindingCandidateRow;
        var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        async Task Load()
        {
            if (loading || closed) return;
            loading = true;
            refresh.IsEnabled = false;
            scanning.Visibility = Visibility.Visible;
            UpdateConfirm();
            var previous = (table.SelectedItem as BindingCandidateRow)?.Device.DeviceInstanceId;
            try
            {
                var response = await Gateway.StationAsync(new { action = "BindingCandidates", token = api.Token });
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
                message.Text = candidates.Message ?? $"已找到 {rows.Length} 个可绑定设备，请选择。";
            }
            catch (Exception error) { if (!closed) { table.ItemsSource = null; message.Text = error.Message; consent.IsChecked = false; } }
            finally { loading = false; if (!closed) { refresh.IsEnabled = true; scanning.Visibility = Visibility.Collapsed; UpdateConfirm(); } }
        }

        table.SelectionChanged += (_, _) => { consent.IsChecked = false; UpdateConfirm(); };
        fileSystem.SelectionChanged += (_, _) => { consent.IsChecked = false; UpdateConfirm(); };
        consent.Checked += (_, _) => UpdateConfirm();
        consent.Unchecked += (_, _) => UpdateConfirm();
        confirm.Click += (_, _) =>
        {
            if (loading || consent.IsChecked != true || table.SelectedItem is not BindingCandidateRow item) return;
            if (fileSystem.SelectedItem is not string format) return;
            var device = item.Device;
            poll.Stop();
            if (MessageBox.Show(dialog,
                    $"将格式化 {device.Model}（序列号：{device.HardwareSerial}，{item.Capacity}）为 {format}。盘内全部数据将被删除，是否继续？",
                    "确认格式化", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) { poll.Start(); return; }
            selected = new BindingSelection(device, format);
            dialog.DialogResult = true;
        };
        refresh.Click += async (_, _) => await Load();
        poll.Tick += async (_, _) => await Load();
        dialog.Loaded += async (_, _) => { await Load(); if (dialog.IsLoaded) poll.Start(); };
        dialog.Closed += (_, _) => { closed = true; poll.Stop(); };
        return dialog.ShowDialog() == true ? selected : null;
    }

    private sealed record BindingSelection(BindingCandidate Device, string FileSystem);

    private sealed record BindingCandidateRow(BindingCandidate Device)
    {
        public string Capacity => Device.CapacityBytes == 0 ? "配置后识别" : $"{Device.CapacityBytes / 1073741824d:0.#} GiB";
    }
}
