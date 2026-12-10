using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) NotificationsScreen(TabItem tab)
    {
        var table = Table(("时间", "LocalTime"), ("结果", "Message"), ("状态", "ReadState"), ("申请编号", "RequestId"));

        async Task Refresh()
        {
            var items = await api.GetAsync<NotificationRow[]>("notifications");
            table.ItemsSource = items;
            await RefreshNotificationCountAsync(tab);
        }

        return (Scroll(Form(PageHeading("通知中心", "查看文件检测、审批结果和外发领取提醒。"), Row(Button("刷新通知", Refresh), Button("标为已读", async () =>
        {
            if (table.SelectedItem is not NotificationRow item) throw new InvalidOperationException("请选择通知。");
            await api.PutAsync($"notifications/{item.RequestId:D}/read", new { });
            await Refresh();
        })), table)), Refresh);
    }

    private async Task RefreshNotificationCountAsync(TabItem tab)
    {
        var token = api.Token;
        var total = await api.GetAsync<long>("notifications/unread-count");
        if (api.Token == token && notificationTab == tab)
            tab.Header = total > 0 ? $"通知（{total}）" : "通知";
    }

    private sealed record NotificationRow(Guid RequestId, string Kind, string RequestState, DateTime CreatedAt, DateTime? ReadAt)
    {
        public DateTime LocalTime => CreatedAt.ToLocalTime();
        public string ReadState => ReadAt.HasValue ? "已读" : "未读";
        public string Message => Kind switch
        {
            "Approved" when RequestState == "Approved" => "审批通过，请前往输出机",
            "Approved" when RequestState == "Canceled" => "审批通过，申请后来已撤销",
            "Approved" when RequestState == "Delivered" => "审批通过，文件已导出",
            "Approved" => "审批通过，详情见申请状态",
            "Rejected" => "审批驳回",
            "ScanBlocked" => "文件检测不完整",
            _ => Kind
        };
    }
}
