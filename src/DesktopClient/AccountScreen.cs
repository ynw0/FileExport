using System.Windows;
using System.IO;
using Microsoft.Win32;
using System.Windows.Controls;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) AccountScreen()
    {
        var table = Table(("账号", "Login"), ("姓名", "FullName"), ("状态", "Status"), ("角色", "RoleText"));
        var search = new TextBox { Width = 220, ToolTip = "搜索账号或角色" };
        var count = Hint("");
        AccountRow[] accounts = [];
        Button? edit = null;
        void Filter()
        {
            var selected = (table.SelectedItem as AccountRow)?.Login;
            var q = search.Text.Trim();
            var rows = accounts.Where(r => (r.Login + " " + r.FullName + " " + r.RoleText).Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
            table.ItemsSource = rows;
            table.SelectedItem = rows.FirstOrDefault(r => r.Login == selected);
            count.Text = $"共 {rows.Length} 个用户";
        }
        async Task Refresh() { accounts = await api.GetAsync<AccountRow[]>("accounts"); Filter(); }
        search.TextChanged += (_, _) => Filter();
        async Task Edit(AccountRow? user)
        {
            var login = new TextBox { MaxLength = 120, Text = user?.Login ?? "", IsReadOnly = user is not null };
            var fullName = new TextBox { MaxLength = 80, Text = user?.FullName ?? "" };
            var password = new PasswordBox { MaxLength = 256 };
            var enabled = new CheckBox { Content = "启用账号", IsChecked = user?.Enabled ?? true };
            var roles = new[] {"Applicant","Approver","Admin","Auditor"}.ToDictionary(r => r,
                r => new CheckBox { Content = RoleName(r), IsChecked = user?.Roles.Contains(r) ?? r == "Applicant", Margin = new Thickness(0,8,14,8) });
            if (user?.Login == signedInLogin)
            {
                password.IsEnabled = enabled.IsEnabled = false;
                foreach (var role in roles.Values) role.IsEnabled = false;
            }
            var save = new Button { Content = "保存", Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
            var cancel = new Button { Content = "取消", IsCancel = true };
            var note = Hint("");
            var dialog = new Window { Owner = this, Title = user is null ? "新增用户" : "编辑用户", Width = 490, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = Form(Label("账号"),login,Label("姓名"),fullName,
                    Label(user is null ? "初始密码（留空为 123456）" : "新密码（留空不修改）"),password, enabled, Label("角色"), Row(roles.Values.Cast<UIElement>().ToArray()), note, Row(save,cancel)) };
            save.Click += (_,_) =>
            {
                if (string.IsNullOrWhiteSpace(login.Text) || !roles.Values.Any(r => r.IsChecked == true)) { note.Text = "请填写账号并选择角色。"; return; }
                if (user is null && accounts.Any(r => r.Login.Equals(login.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
                { note.Text = "该账号已存在，请使用其他账号。"; return; }
                dialog.DialogResult = true;
            };
            if (dialog.ShowDialog() != true) return;
            await api.PutAsync("accounts", new {login=login.Text.Trim(),fullName=fullName.Text.Trim(),password=password.Password,enabled=enabled.IsChecked==true,roles=roles.Where(r=>r.Value.IsChecked==true).Select(r=>r.Key).ToArray()});
            password.Clear(); status.Text = "用户设置已保存。"; await Refresh();
        }
        edit = Button("编辑用户", () => table.SelectedItem is AccountRow row ? Edit(row) : Task.CompletedTask);
        edit.IsEnabled = false;
        table.SelectionChanged += (_,_) => edit.IsEnabled = table.SelectedItem is AccountRow;
        table.MouseDoubleClick += async (_,_) => { if(edit.IsEnabled && table.SelectedItem is AccountRow row) await RunAsync(()=>Edit(row)); };
        async Task DownloadTemplate()
        {
            var picker = new SaveFileDialog { Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", FileName = "FileExport-账号导入模板.xlsx" };
            if (picker.ShowDialog(this) != true) return;
            await File.WriteAllBytesAsync(picker.FileName, await api.GetImageAsync("accounts/import-template"));
            status.Text = "模板已保存。";
        }
        async Task Import()
        {
            var picker = new OpenFileDialog { Filter = "Excel 工作簿 (*.xlsx)|*.xlsx", CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            var result = await api.ImportAccountsAsync(picker.FileName);
            await Refresh();
            var summary = $"导入成功 {result.Imported} 个，跳过 {result.Skipped} 个，失败 {result.Failed} 个。";
            status.Text = summary;
            var details = Table(("Excel 行号","Row"),("账号","Login"),("结果","Message"));
            details.ItemsSource = result.Rows;
            details.MinHeight = 0; details.MaxHeight = double.PositiveInfinity;
            var dialog = new Window { Owner = this, Title = "账号导入结果", Width = 760, Height = 460,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var close = new Button { Content = "关闭", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
            dialog.Content = ListPage(Hint(summary), details, close);
            dialog.ShowDialog();
        }
        return (ListPage(Row(Button("新增用户",()=>Edit(null)),edit,Button("Excel 导入",Import),
            Button("下载模板",DownloadTemplate),Button("刷新",Refresh),search,count),table),Refresh);
    }

    private sealed record AccountRow(string Login, bool Enabled, string[] Roles, string FullName)
    {
        public string Status => Enabled ? "已启用" : "已停用";
        public string RoleText => string.Join("、", Roles.Select(role => role switch
        {
            "Applicant" => "申请人", "Approver" => "审批人", "Admin" => "管理员", "Auditor" => "审计员", _ => role
        }));
    }
}
