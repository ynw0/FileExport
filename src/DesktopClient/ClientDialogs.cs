using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FileExport.DesktopClient;

internal static class ClientDialogs
{
    // 设置关闭按钮行为和开机自启。
    internal static void ShowSettings(Window owner)
    {
        var preferences = ClientPreferences.Load();
        var window = Dialog(owner, "设置", 420, 280);
        var exit = new RadioButton { Content = "退出系统", IsChecked = !preferences.CloseToTray, Margin = new Thickness(0, 4, 0, 4) };
        var tray = new RadioButton { Content = "最小化到托盘", IsChecked = preferences.CloseToTray, Margin = new Thickness(0, 4, 0, 4) };
        var autoStart = new CheckBox { Content = "开机时自动启动客户端", IsChecked = preferences.AutoStart, Margin = new Thickness(0, 12, 0, 8) };
        var save = new Button { Content = "保存", MinWidth = 88, IsDefault = true, Margin = new Thickness(0, 8, 8, 0) };
        var cancel = new Button { Content = "取消", MinWidth = 88, IsCancel = true, Margin = new Thickness(0, 8, 0, 0) };
        save.Click += (_, _) =>
        {
            preferences.CloseToTray = tray.IsChecked == true;
            preferences.AutoStart = autoStart.IsChecked == true;
            preferences.Save();
            window.DialogResult = true;
        };
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "点击关闭按钮时", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(exit);
        panel.Children.Add(tray);
        panel.Children.Add(autoStart);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { save, cancel } });
        window.Content = panel;
        window.ShowDialog();
    }

    // 初始密码登录后必须设置新密码，取消则退出本次登录。
    internal static async Task<bool> ChangeInitialPasswordAsync(Window owner, Gateway api, string currentPassword)
    {
        var window = Dialog(owner, "设置新密码", 420, 320);
        var next = new PasswordBox { MinHeight = 36, MaxLength = 256, Margin = new Thickness(0, 0, 0, 8) };
        var confirm = new PasswordBox { MinHeight = 36, MaxLength = 256, Margin = new Thickness(0, 0, 0, 8) };
        var note = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        var save = new Button { Content = "保存新密码", MinWidth = 110, IsDefault = true, Margin = new Thickness(0, 8, 8, 0) };
        var cancel = new Button { Content = "取消登录", MinWidth = 88, IsCancel = true, Margin = new Thickness(0, 8, 0, 0) };
        var changed = false;
        save.Click += async (_, _) =>
        {
            if (next.Password.Length == 0 || next.Password != confirm.Password)
            {
                note.Text = "请输入两次一致的新密码。";
                return;
            }
            if (next.Password == "123456")
            {
                note.Text = "新密码不能继续使用初始密码。";
                return;
            }
            save.IsEnabled = false;
            try
            {
                await api.PutAsync("session/password", new { currentPassword, newPassword = next.Password });
                changed = true;
                window.DialogResult = true;
            }
            catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or TaskCanceledException)
            {
                note.Text = error.Message;
                save.IsEnabled = true;
            }
        };
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock
        {
            Text = "当前账号仍在使用初始密码，请设置新密码后继续。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        panel.Children.Add(new TextBlock { Text = "新密码", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(next);
        panel.Children.Add(new TextBlock { Text = "确认新密码", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(confirm);
        panel.Children.Add(note);
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { save, cancel } });
        window.Content = panel;
        window.ShowDialog();
        return changed;
    }

    private static Window Dialog(Window owner, string title, double width, double height) => new()
    {
        Title = title, Owner = owner, Width = width, Height = height, ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        Background = Brushes.White, FontFamily = owner.FontFamily, FontSize = owner.FontSize
    };
}
