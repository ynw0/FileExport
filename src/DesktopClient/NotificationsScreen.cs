using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private System.Windows.Forms.NotifyIcon? tray;
    private DateTime lastAlert;
    private Action<NotificationRow[]>? updateNotifications;

    // 托盘图标同时用于通知提醒和关闭后继续驻留。
    private void EnsureTray()
    {
        if (tray is not null) return;
        tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = trayIcon ??= new System.Drawing.Icon(TerminalIconPath),
            Text = "文件外发管控系统", Visible = true
        };
        tray.DoubleClick += (_, _) => RestoreFromTray();
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开", null, (_, _) => RestoreFromTray());
        menu.Items.Add("退出", null, (_, _) => { exitRequested = true; Close(); });
        tray.ContextMenuStrip = menu;
    }

    private void HideToTray()
    {
        EnsureTray();
        ShowInTaskbar = false;
        Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
    }

    private (FrameworkElement, Func<Task>) NotificationsScreen(TabItem tab)
    {
        var table = Table(("时间", "LocalTime"), ("结果", "Message"), ("状态", "ReadState"), ("申请编号", "Number"), ("审批意见", "Decision"), ("签名", "Signature"));

        table.Columns[3].Width = 220;
        Button? mark = null;
        var count = Hint("");
        updateNotifications = items =>
        {
            var id = (table.SelectedItem as NotificationRow)?.RequestId;
            table.ItemsSource = items;
            table.SelectedItem = items.FirstOrDefault(r => r.RequestId == id);
            count.Text = $"共 {items.Length} 条通知，未读 {items.Count(r=>r.ReadAt is null)} 条";
        };
        Task Refresh() => RefreshNotificationCountAsync(tab);

        mark = Button("标为已读", async () =>
        {
            if (table.SelectedItem is not NotificationRow { ReadAt: null } item) return;
            await api.PutAsync($"notifications/{item.RequestId:D}/read", new { });
            await Refresh();
        });
        mark.IsEnabled = false;
        table.SelectionChanged += (_,_) => mark.IsEnabled = table.SelectedItem is NotificationRow { ReadAt: null };
        return (ListPage(Row(Button("刷新",Refresh),mark,count),table),Refresh);
    }

    private async Task RefreshNotificationCountAsync(TabItem tab)
    {
        var token = api.Token;
        var unread = await api.GetAsync<NotificationRow[]>("notifications");
        if (api.Token != token || notificationTab != tab) return;
        var fresh = unread.Where(n => n.ReadAt is null).OrderByDescending(n => n.CreatedAt).ToArray();
        if (fresh.Length > 0 && fresh[0].CreatedAt > lastAlert)
        {
            lastAlert = fresh[0].CreatedAt;
            EnsureTray();
            tray.ShowBalloonTip(6000, fresh[0].Message, $"{fresh[0].Number}    共 {fresh.Length} 条未读通知",
                System.Windows.Forms.ToolTipIcon.Info);
        }
        var settled = fresh.Where(item => item.IsSettled).ToArray();
        if (settled.Length > 0)
        {
            var now = DateTime.UtcNow;
            var done = new HashSet<Guid>();
            foreach (var item in settled)
            {
                try
                {
                    await api.PutAsync($"notifications/{item.RequestId:D}/read", new { });
                    done.Add(item.RequestId);
                }
                catch (Exception error) when (error is System.IO.IOException or System.Net.Http.HttpRequestException or TaskCanceledException)
                { ClientDiagnostics.Write("通知自动已读失败", error.GetType().Name); }
            }
            if (api.Token != token || notificationTab != tab) return;
            unread = unread.Select(item => done.Contains(item.RequestId) ? item with { ReadAt = item.ReadAt ?? now } : item).ToArray();
        }
        if (tab.IsSelected) updateNotifications?.Invoke(unread);
        var items = unread.Where(n => n.ReadAt is null && !n.IsSettled).OrderByDescending(n => n.CreatedAt).ToArray();
        tab.Header = items.Length > 0 ? $"通知（{items.Length}）" : "通知";
        if (notificationNavButton?.Content is StackPanel nav && nav.Children.OfType<TextBlock>().LastOrDefault() is TextBlock label)
            label.Text = items.Length > 0 ? $"通知（{items.Length}）" : "通知";
    }

    private sealed record NotificationRow(Guid RequestId, string Kind, string RequestState, DateTime CreatedAt, DateTime? ReadAt, string Number, string? Decision, string? Signer)
    {
        public DateTime LocalTime => CreatedAt.ToLocalTime();
        public string Signature => Signer is null ? "" : $"{Signer}  {CreatedAt.ToUniversalTime().AddHours(8):yyyy-MM-dd}";
        public string ReadState => ReadAt.HasValue ? "已读" : "未读";
        // 审批或导出已经结束的通知不再要求手动点已读。
        public bool IsSettled => Kind == "Rejected" || RequestState is "Delivered" or "Canceled" or "Rejected"
            || (Kind == "Review" && RequestState != "Review");
        public string Message => Kind switch
        {
            "Review" => "收到新的外发审批申请",
            "Approved" when RequestState == "Approved" => "审批通过，请前往输出机",
            "Approved" when RequestState == "Canceled" => "审批通过，申请后来已撤销",
            "Approved" when RequestState == "Delivered" => "审批通过，文件已导出",
            "Approved" => "审批通过，详情见申请状态",
            "Rejected" => "审批驳回",
            _ => Kind
        };
    }
}
