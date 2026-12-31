using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FileExport.DesktopClient;

internal static class ClientDialogs
{
    // 设置关闭按钮行为和开机自启。窗口高度随内容展开，避免按钮被裁切。
    internal static void ShowSettings(Window owner)
    {
        var preferences = ClientPreferences.Load();
        var window = Dialog(owner, "设置", 490);
        var exit = new RadioButton { Content = "退出系统", IsChecked = !preferences.CloseToTray, Margin = new Thickness(0, 4, 0, 4) };
        var tray = new RadioButton { Content = "最小化到托盘", IsChecked = preferences.CloseToTray, Margin = new Thickness(0, 4, 0, 4) };
        var autoStart = new CheckBox { Content = "开机时自动启动客户端", IsChecked = preferences.AutoStart, Margin = new Thickness(0, 8, 0, 8) };
        var note = Hint("");
        note.Foreground = Brush("Danger");
        var save = ActionButton("保存", primary: true);
        var cancel = ActionButton("取消", primary: false);
        cancel.IsCancel = true;
        save.IsDefault = true;
        save.Click += (_, _) =>
        {
            preferences.CloseToTray = tray.IsChecked == true;
            preferences.AutoStart = autoStart.IsChecked == true;
            try
            {
                preferences.Save();
                window.DialogResult = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                note.Text = "保存设置失败：" + error.Message;
            }
        };
        window.Content = Form(
            Heading("设置", "选择关闭窗口时的行为，以及是否开机自动启动。"),
            Label("点击关闭按钮时"), exit, tray, autoStart, note,
            Row(save, cancel));
        window.ShowDialog();
    }

    // 初始密码登录后必须设置新密码，取消则退出本次登录。
    internal static Task<string?> ChangeInitialPasswordAsync(Window owner, Gateway api, string currentPassword)
    {
        var window = Dialog(owner, "设置新密码", 490);
        var next = FieldBox();
        var confirm = FieldBox();
        var note = Hint("");
        note.Foreground = Brush("Danger");
        var save = ActionButton("保存新密码", primary: true);
        var cancel = ActionButton("取消登录", primary: false);
        cancel.IsCancel = true;
        save.IsDefault = true;
        string? changed = null;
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
                changed = next.Password;
                window.DialogResult = true;
            }
            catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or TaskCanceledException)
            {
                note.Text = error.Message;
                save.IsEnabled = true;
            }
        };
        window.Content = Form(
            Heading("设置新密码", "当前账号仍在使用初始密码，请设置新密码后继续。"),
            Label("新密码"), next,
            Label("确认新密码"), confirm,
            note, Row(save, cancel));
        window.ShowDialog();
        return Task.FromResult(changed);
    }

    private static Window Dialog(Window owner, string title, double width) => new()
    {
        Title = title, Owner = owner, Width = width, SizeToContent = SizeToContent.Height,
        ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = owner.FontSize,
        Foreground = Brush("Ink"), Background = Brush("Canvas")
    };

    private static PasswordBox FieldBox() => new()
    {
        MinHeight = 44, MaxLength = 256, HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static Button ActionButton(string caption, bool primary)
    {
        var button = new Button { Content = caption, MinWidth = 108, Margin = new Thickness(0, 8, 8, 0) };
        if (primary) button.Style = (Style)Application.Current.FindResource("PrimaryButton");
        return button;
    }

    private static StackPanel Form(params UIElement[] elements)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        foreach (var element in elements) panel.Children.Add(element);
        return panel;
    }

    private static StackPanel Heading(string title, string description)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink") });
        panel.Children.Add(new TextBlock { Text = description, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        return panel;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, Foreground = Brush("Ink"), FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 0, 4), TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
    };

    private static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
