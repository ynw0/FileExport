using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) AccountScreen()
    {
        var table = Table(("账号", "Login"), ("状态", "Status"), ("角色", "RoleText"));
        var login = new TextBox { MaxLength = 120, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var password = new PasswordBox { MaxLength = 256, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var enabled = new CheckBox { Content = "启用账号", IsChecked = true, Margin = new Thickness(0, 8, 12, 8) };
        var roleNames = new Dictionary<string, string>
        {
            ["Applicant"] = "申请人", ["Approver"] = "审批人", ["Admin"] = "管理员", ["Auditor"] = "审计员"
        };
        var roles = roleNames.ToDictionary(item => item.Key, item => new CheckBox
        {
            Content = item.Value, Margin = new Thickness(0, 8, 12, 8)
        });

        async Task Refresh() => table.ItemsSource = await api.GetAsync<AccountRow[]>("accounts");
        table.SelectionChanged += (_, _) =>
        {
            if (table.SelectedItem is not AccountRow row) return;
            login.Text = row.Login;
            enabled.IsChecked = row.Enabled;
            foreach (var role in roles) role.Value.IsChecked = row.Roles.Contains(role.Key);
            password.Clear();
        };
        return (Scroll(Form(Button("刷新账号", Refresh), table, Label("账号"), login,
            Label("初始口令或新口令（现有账号留空保留原口令）"), password,
            Row([enabled, .. roles.Values]), Button("保存账号设置", async () =>
            {
                var secret = password.Password;
                password.Clear();
                await api.PutAsync("accounts", new
                {
                    login = login.Text.Trim(), password = secret, enabled = enabled.IsChecked == true,
                    roles = roles.Where(role => role.Value.IsChecked == true).Select(role => role.Key).ToArray()
                });
                await Refresh();
            }))), Refresh);
    }

    private sealed record AccountRow(string Login, bool Enabled, string[] Roles)
    {
        public string Status => Enabled ? "已启用" : "已停用";
        public string RoleText => string.Join("、", Roles.Select(role => role switch
        {
            "Applicant" => "申请人", "Approver" => "审批人", "Admin" => "管理员", "Auditor" => "审计员", _ => role
        }));
    }
}
