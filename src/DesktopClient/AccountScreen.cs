using System.Windows;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) AccountScreen()
    {
        var table = Table(("账号", "Login"), ("状态", "Status"), ("角色", "RoleText"));
        var search = new TextBox { Width = 220, ToolTip = "搜索账号或角色" };
        var count = Hint("");
        AccountRow[] accounts = [];
        Button? edit = null;
        void Filter()
        {
            var selected = (table.SelectedItem as AccountRow)?.Login;
            var q = search.Text.Trim();
            var rows = accounts.Where(r => (r.Login + " " + r.RoleText).Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
            table.ItemsSource = rows;
            table.SelectedItem = rows.FirstOrDefault(r => r.Login == selected);
            count.Text = $"共 {rows.Length} 个用户";
        }
        async Task Refresh() { accounts = await api.GetAsync<AccountRow[]>("accounts"); Filter(); }
        search.TextChanged += (_, _) => Filter();
        async Task Edit(AccountRow? user)
        {
            var login = new TextBox { MaxLength = 120, Text = user?.Login ?? "", IsReadOnly = user is not null };
            var password = new PasswordBox { MaxLength = 256 };
            var enabled = new CheckBox { Content = "启用账号", IsChecked = user?.Enabled ?? true };
            var roles = new[] {"Applicant","Approver","Admin","Auditor"}.ToDictionary(r => r,
                r => new CheckBox { Content = RoleName(r), IsChecked = user?.Roles.Contains(r) ?? r == "Applicant", Margin = new Thickness(0,8,14,8) });
            var save = new Button { Content = "保存", Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
            var cancel = new Button { Content = "取消", IsCancel = true };
            var note = Hint("");
            var dialog = new Window { Owner = this, Title = user is null ? "新增用户" : "编辑用户", Width = 490, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = Form(Label("账号"),login,
                    Label(user is null ? "初始密码" : "新密码（留空不修改）"),password, enabled, Label("角色"), Row(roles.Values.Cast<UIElement>().ToArray()), note, Row(save,cancel)) };
            save.Click += (_,_) =>
            {
                if (string.IsNullOrWhiteSpace(login.Text) || !roles.Values.Any(r => r.IsChecked == true)) { note.Text = "请填写账号并选择角色。"; return; }
                if (user is null && (password.Password.Length == 0 || accounts.Any(r => r.Login.Equals(login.Text.Trim(), StringComparison.OrdinalIgnoreCase))))
                { note.Text = "请输入初始密码，并使用尚未登记的账号。"; return; }
                dialog.DialogResult = true;
            };
            if (dialog.ShowDialog() != true) return;
            await api.PutAsync("accounts", new {login=login.Text.Trim(),password=password.Password,enabled=enabled.IsChecked==true,roles=roles.Where(r=>r.Value.IsChecked==true).Select(r=>r.Key).ToArray()});
            password.Clear(); status.Text = "用户设置已保存。"; await Refresh();
        }
        edit = Button("编辑用户", () => table.SelectedItem is AccountRow row ? Edit(row) : Task.CompletedTask);
        edit.IsEnabled = false;
        table.SelectionChanged += (_,_) => edit.IsEnabled = table.SelectedItem is AccountRow row && row.Login != signedInLogin;
        table.MouseDoubleClick += async (_,_) => { if(edit.IsEnabled && table.SelectedItem is AccountRow row) await RunAsync(()=>Edit(row)); };
        return (ListPage(Row(Button("新增用户",()=>Edit(null)),edit,Button("刷新",Refresh),search,count),table),Refresh);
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
