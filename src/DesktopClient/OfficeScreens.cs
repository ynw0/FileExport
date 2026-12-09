using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private (FrameworkElement, Func<Task>) RequestScreen()
    {
        var requests = Table(("接收方", "Recipient"), ("用途", "Purpose"), ("状态", "State"),
            ("审批意见", "Decision"), ("原申请编号", "SupersedesId"));
        var files = Table(("文件", "Name"), ("字节", "Length"), ("检测", "Result"));
        var reviewer = new ComboBox { DisplayMemberPath = "Login", MinWidth = 130 };
        var recipient = new TextBox { MinWidth = 160, MaxLength = 256 };
        var purpose = new TextBox { MinWidth = 260, MaxLength = 2000 };
        var create = Row(reviewer, recipient, purpose);
        reviewer.ToolTip = "审批人";
        recipient.ToolTip = "接收方";
        purpose.ToolTip = "用途";
        foreach (FrameworkElement item in create.Children) item.Margin = new Thickness(0, 3, 8, 3);
        DraftCommand? draft = null;

        async Task Refresh()
        {
            var selected = (requests.SelectedItem as RequestRow)?.Id;
            var rows = await api.GetAsync<RequestRow[]>("requests");
            requests.ItemsSource = rows;
            requests.SelectedItem = rows.FirstOrDefault(row => row.Id == selected);
            if (reviewer.ItemsSource is null) reviewer.ItemsSource = await api.GetAsync<Reviewer[]>("requests/reviewers");
        }

        async Task Upload(Guid id)
        {
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            foreach (var item in picker.FileNames) await api.UploadAsync(id, item);
        }

        async Task Create(Guid? supersedes = null)
        {
            if (reviewer.SelectedItem is not Reviewer user || string.IsNullOrWhiteSpace(recipient.Text) ||
                string.IsNullOrWhiteSpace(purpose.Text))
                throw new InvalidOperationException("请选择审批人并填写接收方、用途。");
            var input = new DraftCommand(draft?.Id ?? Guid.NewGuid(), user.Id, recipient.Text.Trim(), purpose.Text.Trim(), supersedes);
            if (draft is not null && draft != input) input = input with { Id = Guid.NewGuid() };
            draft = input;
            await api.PostAsync("requests", input);
            var created = input.Id;
            draft = null;
            await Refresh();
            requests.SelectedItem = (requests.ItemsSource as RequestRow[])?.FirstOrDefault(row => row.Id == created);
        }

        requests.SelectionChanged += (_, _) =>
        {
            var selected = requests.SelectedItem as RequestRow;
            files.ItemsSource = selected?.Files;
            if (selected is null) return;
            recipient.Text = selected.Recipient;
            purpose.Text = selected.Purpose;
            reviewer.SelectedItem = (reviewer.ItemsSource as Reviewer[])?.FirstOrDefault(user => user.Login == selected.Reviewer);
        };
        var actions = Row(Button("新建草稿", () => Create()), Button("从所选申请创建新版", async () =>
        {
            if (requests.SelectedItem is not RequestRow row) throw new InvalidOperationException("请选择原申请。");
            if (MessageBox.Show(this, "新草稿需要重新上传文件和提交审批，原版本的待办或领取资格将取消。",
                "创建新版", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await Create(row.Id);
        }), Button("刷新", Refresh));
        var selectedActions = Row(Button("添加文件", async () =>
        {
            if (requests.SelectedItem is not RequestRow { Status: "Draft" } row)
                throw new InvalidOperationException("请先选中草稿。");
            await Upload(row.Id);
            await Refresh();
        }), Button("提交检测和审批", async () =>
        {
            if (requests.SelectedItem is not RequestRow { Status: "Draft" } row)
                throw new InvalidOperationException("请选择要提交的草稿。");
            await api.PostAsync($"requests/{row.Id:D}/submit");
            await Refresh();
        }), Button("撤销申请", async () =>
        {
            if (requests.SelectedItem is not RequestRow row) throw new InvalidOperationException("请选择申请。");
            var prompt = row.Status == "Exporting"
                ? "登记撤销请求？已开始的介质操作可能继续完成，需以输出记录为准。"
                : "撤销所选申请？";
            if (MessageBox.Show(this, prompt, "撤销申请", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await api.PostAsync($"requests/{row.Id:D}/cancel");
            await Refresh();
        }));
        return (Scroll(Form(Label("审批人 / 接收方 / 用途"), create, actions, requests, selectedActions, files)), Refresh);
    }

    private (FrameworkElement, Func<Task>) ReviewScreen()
    {
        var reviews = Table(("申请人", "Requester"), ("接收方", "Recipient"), ("用途", "Purpose"), ("状态", "State"));
        var files = Table(("文件", "Name"), ("检测", "Result"));
        var evidence = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var preview = new TextBox { Height = 260, IsReadOnly = true, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        var image = new Image { MaxHeight = 720, Visibility = Visibility.Collapsed };
        var pageIndicator = new TextBlock { Margin = new Thickness(8, 10, 8, 0) };
        int page = 0;
        var comment = new TextBox { MaxLength = 2000, MinHeight = 28 };
        var opened = new HashSet<(Guid Request, Guid File)>();

        async Task Refresh()
        {
            var selected = (reviews.SelectedItem as RequestRow)?.Id;
            var rows = await api.GetAsync<RequestRow[]>("reviews");
            reviews.ItemsSource = rows;
            reviews.SelectedItem = rows.FirstOrDefault(row => row.Id == selected);
        }

        void Clear()
        {
            preview.Clear();
            evidence.Text = "";
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            page = 0;
            pageIndicator.Text = "";
        }
        reviews.SelectionChanged += (_, _) =>
        {
            files.ItemsSource = (reviews.SelectedItem as RequestRow)?.Files;
            Clear();
        };
        files.SelectionChanged += (_, _) => Clear();

        async Task OpenPage(int number)
        {
            if (reviews.SelectedItem is not RequestRow row || files.SelectedItem is not FileRow selected ||
                number < 1 || number > selected.PreviewPages) return;
            var bytes = await api.GetImageAsync($"reviews/{row.Id:D}/files/{selected.Id:D}/preview/{number}");
            if (!ReferenceEquals(files.SelectedItem, selected) || !ReferenceEquals(reviews.SelectedItem, row)) return;
            using var buffer = new MemoryStream(bytes, writable: false);
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.StreamSource = buffer;
            bitmap.EndInit();
            image.Source = bitmap;
            image.Visibility = Visibility.Visible;
            page = number;
            pageIndicator.Text = $"第 {number} / {selected.PreviewPages} 页";
        }

        async Task Decide(bool approve)
        {
            if (reviews.SelectedItem is not RequestRow { Status: "Review" } row)
                throw new InvalidOperationException("请选择待审批申请。");
            if (approve && row.Files.Any(file => !opened.Contains((row.Id, file.Id))))
                throw new InvalidOperationException("请先打开该申请下的所有文件预览。");
            if (!approve && string.IsNullOrWhiteSpace(comment.Text))
                throw new InvalidOperationException("请输入驳回原因。");
            await api.PostAsync($"reviews/{row.Id:D}/decision", new { approve, message = comment.Text });
            comment.Clear();
            await Refresh();
        }

        return (Scroll(Form(Button("刷新", Refresh), reviews, files, Button("打开所选文件预览", async () =>
        {
            if (reviews.SelectedItem is not RequestRow row || files.SelectedItem is not FileRow selected)
                throw new InvalidOperationException("请选择申请中的文件。");
            var text = await api.GetTextAsync($"reviews/{row.Id:D}/files/{selected.Id:D}/preview");
            if (!ReferenceEquals(files.SelectedItem, selected) || !ReferenceEquals(reviews.SelectedItem, row)) return;
            preview.Text = text;
            await OpenPage(1);
            var matches = selected.Findings is { } json
                ? System.Text.Json.JsonSerializer.Deserialize<Match[]>(json, Gateway.Json) ?? [] : [];
            evidence.Text = matches.Length == 0 ? "无关键词命中" :
                string.Join("、", matches.Take(100).Select(item => $"{item.Marker}（{item.Location}）"));
            if (matches.Length > 100) evidence.Text += $"，共 {matches.Length} 处。";
            opened.Add((row.Id, selected.Id));
        }), evidence, Row(Button("上一页", () => OpenPage(page - 1)), pageIndicator,
            Button("下一页", () => OpenPage(page + 1))), image, preview, Label("审批意见"), comment,
            Row(Button("批准", () => Decide(true)), Button("驳回", () => Decide(false))))), Refresh);
    }

    private (FrameworkElement, Func<Task>) AuditScreen()
    {
        var table = Table(("时间", "LocalTime"), ("动作", "Description"), ("人员", "User"), ("盘号", "Asset"),
            ("文件", "FileNames"), ("申请编号", "Request"), ("处置原因", "Reason"));
        var person = new TextBox { MinWidth = 120 };
        var asset = new TextBox { MinWidth = 120 };
        var file = new TextBox { MinWidth = 200 };
        var since = new DatePicker();
        async Task Load()
        {
            var after = since.SelectedDate is DateTime date ? new DateTimeOffset(date).ToString("O") : "";
            var path = $"audit/events?person={Uri.EscapeDataString(person.Text)}&asset={Uri.EscapeDataString(asset.Text)}&file={Uri.EscapeDataString(file.Text)}";
            if (after.Length > 0) path += "&since=" + Uri.EscapeDataString(after);
            table.ItemsSource = await api.GetAsync<AuditRow[]>(path);
        }
        return (Scroll(Form(Label("起始日期 / 人员账号 / 盘号 / 文件名"), Row(since, person, asset, file, Button("查询", Load)), table)), Load);
    }

    private sealed record Match(string Marker, string Location);
    private sealed record DraftCommand(Guid Id, Guid ReviewerId, string Recipient, string Purpose, Guid? SupersedesId);
}
