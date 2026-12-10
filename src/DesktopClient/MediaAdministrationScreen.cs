using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) MediaAdministrationScreen()
    {
        var table = Table(("资产号", "AssetTag"), ("状态", "Status"), ("输出机", "StationId"),
            ("上次领取人", "LastOperator"), ("上次申请", "LastRequest"), ("处置原因", "Reason"));
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var reason = new TextBox { MaxLength = 500, Height = 70, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        PendingRetirement? pending = null;

        async Task Refresh()
        {
            table.ItemsSource = await api.GetAsync<MediaRow[]>("media-management");
        }

        async Task Retire(bool lost)
        {
            if (table.SelectedItem is not MediaRow row || row.ReleasedAt.HasValue ||
                !(lost ? row.State is "Available" or "CheckedOut" or "NeedsReview" : row.State == "NeedsReview"))
                throw new InvalidOperationException("请选择可处置的介质。");
            if (string.IsNullOrWhiteSpace(reason.Text)) throw new InvalidOperationException("请填写处置原因。");

            string action = lost ? "ReportLost" : "Quarantine";
            var note = reason.Text.Trim();
            if (pending is null || pending.BindingId != row.BindingId || pending.Action != action || pending.Reason != note)
            {
                var response = MessageBox.Show(this, $"确认{(lost ? "挂失" : "隔离退役")}专用盘“{row.AssetTag}”？此盘将永久禁止重新登记。",
                    "确认介质处置", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (response != MessageBoxResult.Yes) return;
                pending = new(Guid.NewGuid(), row.BindingId, row.State, action, note);
            }

            await api.PostAsync($"media-management/{row.StationId:D}/{row.BindingId:D}/retire", pending);
            pending = null;
            reason.Clear();
            await Refresh();
        }

        table.SelectionChanged += (_, _) =>
        {
            var row = table.SelectedItem as MediaRow;
            details.Text = row?.LastJob is Guid job ? $"最近交付 {job:D} · {row.DeliveryStateText}" : "";
        };
        return (Scroll(Form(PageHeading("介质处置", "查看登记的专用 U 盘。挂失和隔离退役属于不可逆操作，请先核对介质及原因。"),
            Button("刷新介质记录", Refresh), table, details, Label("处置原因"), reason,
            Row(Button("挂失并解除绑定", () => Retire(true)), Button("隔离退役并解除绑定", () => Retire(false))))), Refresh);
    }

    private sealed record PendingRetirement(Guid OperationId, Guid BindingId, string ExpectedState, string Action, string Reason);

    private sealed record MediaRow(Guid StationId, Guid BindingId, string AssetTag, string State, DateTime? ReleasedAt,
        Guid? LastJob, Guid? LastRequest, string? DeliveryState, string? LastOperator, string? Reason)
    {
        public string Status => State switch
        {
            "Lost" => "已挂失",
            "NeedsReview" when ReleasedAt.HasValue => "已隔离退役",
            "NeedsReview" => "待核对",
            "Available" => "可用",
            "Writing" => "写入中",
            "CheckedOut" => "已借出",
            "Cleaning" => "归还清理中",
            _ => "未知"
        };

        public string DeliveryStateText => DeliveryState switch
        {
            "Delivered" => "已交付",
            "NeedsReview" => "交付结果待核对",
            "Writing" => "写入中",
            "ReadyToEject" => "待弹出",
            _ => "状态未知"
        };
    }
}
