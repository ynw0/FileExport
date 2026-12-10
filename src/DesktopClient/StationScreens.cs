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
        async Task Refresh() => table.ItemsSource = await api.GetAsync<ExportRow[]>("exports/mine");
        return (Scroll(Form(Row(Button("刷新任务", Refresh), Button("检查专用 U 盘", async () =>
            status.Text = await Gateway.StationAsync(new { action = "Status" }))),
            table, Button("导出所选申请", async () =>
            {
                if (table.SelectedItem is not ExportRow row) throw new InvalidOperationException("请先选择已批准的申请。");
                if (MessageBox.Show(this, $"确认将发送给“{row.Recipient}”的文件写入专用盘？", "确认领取",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                status.Text = await Gateway.StationAsync(new { action = "Export", token = api.Token, requestId = row.Id });
                await Refresh();
            }))), Refresh);
    }

    private (FrameworkElement, Func<Task>) BindingScreen()
    {
        var current = new TextBlock { Text = "正在查询当前绑定…", TextWrapping = TextWrapping.Wrap };
        Guid? binding = null;
        Button? bindButton = null;
        async Task Refresh()
        {
            var result = await Gateway.StationAsync(new { action = "Binding" });
            if (result == "none")
            {
                binding = null;
                current.Text = "尚未绑定外发专用 U 盘。";
                if (bindButton is not null) bindButton.Content = "绑定介质";
            }
            else
            {
                var parts = result.Split('|', 2);
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id))
                {
                    current.Text = result;
                    throw new InvalidOperationException(result);
                }
                binding = id;
                current.Text = $"当前专用盘 {parts[1]}";
                if (bindButton is not null) bindButton.Content = "修改绑定介质";
            }
        }
        async Task Bind()
        {
            var selection = SelectBindingCandidate();
            if (selection is null) return;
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
        return (Scroll(Form(Label("介质管理"), current,
            Row(bindButton, Button("解除绑定", Release), Button("刷新绑定", Refresh)),
            Button("取消未完成的介质配置", CancelPreparation))), Refresh);
    }

    private BindingSelection? SelectBindingCandidate()
    {
        var table = Table(("设备型号", "Device.Model"), ("序列号", "Device.HardwareSerial"), ("容量", "Capacity"));
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        var refresh = new Button { Content = "刷新列表", Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(10, 5, 10, 5) };
        var fileSystem = new ComboBox { ItemsSource = new[] { "NTFS", "exFAT", "FAT32" }, SelectedIndex = 0, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
        var confirm = new Button { Content = "确认格式化并绑定", Margin = new Thickness(0, 0, 12, 0),
            Padding = new Thickness(10, 5, 10, 5), IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(10, 5, 10, 5) };
        var dialog = new Window
        {
            Owner = this, Title = "绑定介质", Width = 640, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = Form(table, message, Label("格式化后的文件系统"), fileSystem,
                Label("格式化将删除所选 U 盘上的全部现有数据。"), Row(refresh, confirm, cancel))
        };
        BindingSelection? selected = null;
        bool loading = false;
        var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        async Task Load()
        {
            if (loading) return;
            loading = true;
            refresh.IsEnabled = false;
            var previous = (table.SelectedItem as BindingCandidateRow)?.Device.DeviceInstanceId;
            try
            {
                var response = await Gateway.StationAsync(new { action = "BindingCandidates", token = api.Token });
                if (!response.TrimStart().StartsWith('{')) throw new InvalidOperationException(response);
                var candidates = JsonSerializer.Deserialize<BindingCandidatesReply>(response, Gateway.Json)
                    ?? throw new InvalidOperationException("输出服务未返回 U 盘列表。");
                var rows = candidates.Devices.Select(device => new BindingCandidateRow(device)).ToArray();
                table.ItemsSource = rows;
                table.SelectedItem = rows.FirstOrDefault(row => row.Device.DeviceInstanceId == previous);
                message.Text = candidates.Message ?? "";
            }
            catch (Exception error) { table.ItemsSource = null; message.Text = error.Message; }
            finally { refresh.IsEnabled = true; loading = false; }
        }

        table.SelectionChanged += (_, _) => confirm.IsEnabled = table.SelectedItem is BindingCandidateRow;
        confirm.Click += (_, _) =>
        {
            if (table.SelectedItem is not BindingCandidateRow item) return;
            if (fileSystem.SelectedItem is not string format) return;
            var device = item.Device;
            if (MessageBox.Show(dialog,
                    $"将格式化 {device.Model}（序列号：{device.HardwareSerial}，{item.Capacity}）为 {format}。盘内全部数据将被删除，是否继续？",
                    "确认格式化", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            selected = new BindingSelection(device, format);
            dialog.DialogResult = true;
        };
        refresh.Click += async (_, _) => await Load();
        poll.Tick += async (_, _) => await Load();
        dialog.Loaded += async (_, _) => { await Load(); if (dialog.IsLoaded) poll.Start(); };
        dialog.Closed += (_, _) => poll.Stop();
        return dialog.ShowDialog() == true ? selected : null;
    }

    private sealed record BindingSelection(BindingCandidate Device, string FileSystem);

    private sealed record BindingCandidateRow(BindingCandidate Device)
    {
        public string Capacity => Device.CapacityBytes == 0 ? "配置后识别" : $"{Device.CapacityBytes / 1073741824d:0.#} GiB";
    }
}
