using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) MediaAdministrationScreen()
    {
        var table = Table(("资产号", "AssetTag"), ("状态", "Status"), ("输出机", "StationNumber"),
            ("上次领取人", "LastOperator"), ("上次申请", "Number"), ("处置原因", "Reason"));
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var reason = new TextBox { MaxLength = 500, Height = 70, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
        PendingRetirement? pending = null;
        Button? lostButton = null, retireButton = null, restoreButton = null;

        async Task Refresh()
        {
            var id = (table.SelectedItem as MediaRow)?.BindingId;
            var rows = await api.GetAsync<MediaRow[]>("media-management");
            table.ItemsSource = rows; table.SelectedItem = rows.FirstOrDefault(r => r.BindingId == id);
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
            if (lostButton is not null) lostButton.IsEnabled = row is { ReleasedAt: null } && row.State is ("Available" or "CheckedOut" or "NeedsReview");
            if (retireButton is not null) retireButton.IsEnabled = row is { ReleasedAt: null, State: "NeedsReview" };
            if (restoreButton is not null) restoreButton.IsEnabled = row is { ReleasedAt: null, State: "NeedsReview" };
            reason.Clear();
            details.Text = row?.LastJob is Guid job ? $"最近交付 {row.Number} · {row.DeliveryStateText}" : "";
        };
        async Task Restore()
        {
            if (table.SelectedItem is not MediaRow row || row.ReleasedAt.HasValue || row.State != "NeedsReview")
                throw new InvalidOperationException("请选择待核对的介质。");
            if (string.IsNullOrWhiteSpace(reason.Text)) throw new InvalidOperationException("请填写处置原因。");
            var note = reason.Text.Trim();
            if (pending is null || pending.BindingId != row.BindingId || pending.Action != "Restore" || pending.Reason != note)
            {
                var response = MessageBox.Show(this,
                    $"确认恢复专用盘“{row.AssetTag}”？盘将回到可用，尚未交付的待核对申请可以再次导出。盘内若已有残留文件，需解除绑定后重新格式化。",
                    "确认恢复", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (response != MessageBoxResult.Yes) return;
                pending = new(Guid.NewGuid(), row.BindingId, row.State, "Restore", note);
            }
            await api.PostAsync($"media-management/{row.StationId:D}/{row.BindingId:D}/restore", pending);
            pending = null;
            reason.Clear();
            await Refresh();
        }

        lostButton = Button("挂失并解除绑定", () => Retire(true));
        retireButton = Button("隔离退役并解除绑定", () => Retire(false));
        restoreButton = Button("恢复待核对", Restore);
        lostButton.IsEnabled = retireButton.IsEnabled = restoreButton.IsEnabled = false;
        var footer = Form(details, Label("处置原因"), reason, Row(restoreButton, lostButton, retireButton));
        return (ListPage(Row(Button("刷新介质记录",Refresh)),table,footer),Refresh);
    }

    private sealed record PendingRetirement(Guid OperationId, Guid BindingId, string ExpectedState, string Action, string Reason);

    private sealed record MediaRow(Guid StationId, Guid BindingId, string AssetTag, string State, DateTime? ReleasedAt,
        Guid? LastJob, Guid? LastRequest, string? DeliveryState, string? LastOperator, string? Reason, string? Number, string StationNumber)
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
