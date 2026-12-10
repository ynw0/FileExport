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
            login.IsReadOnly = true;
            enabled.IsChecked = row.Enabled;
            foreach (var role in roles) role.Value.IsChecked = row.Roles.Contains(role.Key);
            password.Clear();
        };
        return (Scroll(Form(PageHeading("用户管理", "新增账号，或选择现有账号设置密码、角色和启用状态。"),
            Row(Button("刷新账号", Refresh), Button("新增用户", () => { table.SelectedItem = null; login.IsReadOnly = false; login.Clear(); password.Clear(); enabled.IsChecked = true; foreach (var role in roles) role.Value.IsChecked = role.Key == "Applicant"; return Task.CompletedTask; })), table, Label("账号"), login,
            Label("初始口令或新口令（现有账号留空保留原口令）"), password,
            Row([enabled, .. roles.Values]), Button("保存账号设置", async () =>
            {
                if (string.IsNullOrWhiteSpace(login.Text) || !roles.Values.Any(role => role.IsChecked == true)) throw new InvalidOperationException("请填写账号并选择至少一个角色。");
                var secret = password.Password;
                if ((!login.IsReadOnly || secret.Length != 0) && secret.Length < 12) throw new InvalidOperationException("密码至少需要 12 个字符。");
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
