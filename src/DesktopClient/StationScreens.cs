using System.Windows;
using System.Windows.Controls;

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

    private (FrameworkElement, Func<Task>) BindingScreen(string login)
    {
        var current = new TextBlock();
        var asset = new TextBox { MaxLength = 120, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        var password = new PasswordBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        Guid? binding = null;
        async Task Refresh()
        {
            var result = await Gateway.StationAsync(new { action = "Binding" });
            if (result == "none")
            {
                binding = null;
                current.Text = "当前没有绑定。";
            }
            else
            {
                var parts = result.Split('|', 2);
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id))
                    throw new InvalidOperationException(result);
                binding = id;
                current.Text = $"当前专用盘 {parts[1]}";
            }
        }
        async Task Change(bool install)
        {
            if (!install && MessageBox.Show(this, "解除当前专用 U 盘绑定？", "确认解绑",
                MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var credential = password.Password;
            password.Clear();
            status.Text = await Gateway.StationAsync(new { action = install ? "Bind" : "Release",
                login, password = credential, bindingId = binding, assetTag = asset.Text });
            await Refresh();
        }
        return (Scroll(Form(current, Button("刷新绑定", Refresh), Label("新盘资产号"), asset, Label("管理员口令"), password,
            Row(Button("绑定或更换", () => Change(true)), Button("解除绑定", () => Change(false))))), Refresh);
    }
}
