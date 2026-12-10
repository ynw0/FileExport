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
        var files = Table(("文件", "Name"), ("大小", "SizeText"), ("检测", "Result"));
        var reviewer = new ComboBox { DisplayMemberPath = "Login", MinWidth = 130 };
        var recipient = new TextBox { MinWidth = 160, MaxLength = 256 };
        var purpose = new TextBox { MinWidth = 260, MaxLength = 2000 };
        var create = Row(Field("审批人", reviewer), Field("接收方", recipient), Field("外发用途", purpose));
        reviewer.ToolTip = "审批人";
        recipient.ToolTip = "接收方";
        purpose.ToolTip = "用途";
        purpose.AcceptsReturn = true; purpose.TextWrapping = TextWrapping.Wrap; purpose.Height = 68; purpose.Width = 310;
        var filter = new TextBox { MinWidth = 220, MaxWidth = 320 };
        var stateFilter = new ComboBox { ItemsSource = new[] { "全部状态", "草稿", "检测中", "待审批", "审批已通过", "已导出", "已驳回", "已撤销", "检测不完整", "待核对" }, SelectedIndex = 0, MinWidth = 140 };
        var count = Hint("");
        RequestRow[] allRows = [];
        bool refreshing = false;
        void ApplyFilter(Guid? selected = null)
        {
            string query = filter.Text.Trim();
            string selectedState = stateFilter.SelectedItem as string ?? "全部状态";
            var rows = allRows.Where(row => (selectedState == "全部状态" || row.State.StartsWith(selectedState, StringComparison.Ordinal)) &&
                (query.Length == 0 || row.Recipient.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Purpose.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Files.Any(file => file.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))).ToArray();
            refreshing = true;
            try { requests.ItemsSource = rows; requests.SelectedItem = rows.FirstOrDefault(row => row.Id == selected); }
            finally { refreshing = false; }
            files.ItemsSource = (requests.SelectedItem as RequestRow)?.Files;
            count.Text = $"显示 {rows.Length} / {allRows.Length} 项申请";
        }
        filter.TextChanged += (_, _) => ApplyFilter((requests.SelectedItem as RequestRow)?.Id);
        stateFilter.SelectionChanged += (_, _) => ApplyFilter((requests.SelectedItem as RequestRow)?.Id);
        DraftCommand? draft = null;

        async Task Refresh()
        {
            var selected = (requests.SelectedItem as RequestRow)?.Id;
            allRows = await api.GetAsync<RequestRow[]>("requests");
            if (reviewer.ItemsSource is null) reviewer.ItemsSource = await api.GetAsync<Reviewer[]>("requests/reviewers");
            ApplyFilter(selected);
        }

        async Task Upload(Guid id)
        {
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            int done = 0;
            foreach (var item in picker.FileNames)
            {
                status.Text = $"正在上传第 {done + 1} / {picker.FileNames.Length} 个文件…";
                await api.UploadAsync(id, item); done++;
            }
            status.Text = $"已上传 {done} 个文件。";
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
            filter.Clear(); stateFilter.SelectedIndex = 0;
            await Refresh();
            requests.SelectedItem = (requests.ItemsSource as RequestRow[])?.FirstOrDefault(row => row.Id == created);
        }

        requests.SelectionChanged += (_, _) =>
        {
            var selected = requests.SelectedItem as RequestRow;
            files.ItemsSource = selected?.Files;
            if (selected is null || refreshing) return;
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
        var addFiles = Button("添加文件", async () =>
        {
            if (requests.SelectedItem is not RequestRow { Status: "Draft" } row)
                throw new InvalidOperationException("请先选中草稿。");
            await Upload(row.Id);
            await Refresh();
        });
        var submitRequest = Button("提交检测和审批", async () =>
        {
            if (requests.SelectedItem is not RequestRow { Status: "Draft" } row)
                throw new InvalidOperationException("请选择要提交的草稿。");
            if (row.Files.Length == 0) throw new InvalidOperationException("草稿中没有文件，请先添加文件。");
            if (MessageBox.Show(this, $"提交 {row.Files.Length} 个文件进行检测及审批？提交后不能继续修改该草稿。", "确认提交", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await api.PostAsync($"requests/{row.Id:D}/submit");
            await Refresh();
        });
        var cancelRequest = Button("撤销申请", async () =>
        {
            if (requests.SelectedItem is not RequestRow row) throw new InvalidOperationException("请选择申请。");
            var prompt = row.Status == "Exporting"
                ? "登记撤销请求？已开始的介质操作可能继续完成，需以输出记录为准。"
                : "撤销所选申请？";
            if (MessageBox.Show(this, prompt, "撤销申请", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await api.PostAsync($"requests/{row.Id:D}/cancel");
            await Refresh();
        });
        var selectedActions = Row(addFiles, submitRequest, cancelRequest);
        var details = Hint("请先选择一项申请，查看文件和可用操作。");
        void UpdateActions()
        {
            var selected = requests.SelectedItem as RequestRow;
            addFiles.IsEnabled = selected?.Status == "Draft";
            submitRequest.IsEnabled = selected?.Status == "Draft" && selected.Files.Length > 0;
            cancelRequest.IsEnabled = selected?.Status is "Draft" or "Scanning" or "ScanBlocked" or "Review" or "Approved" or "Exporting";
            details.Text = selected is null ? "请先选择一项申请，查看文件和可用操作。" :
                $"当前申请：{selected.Recipient} · {selected.State} · {selected.Files.Length} 个文件" +
                (string.IsNullOrWhiteSpace(selected.Decision) ? "" : $"\n审批意见：{selected.Decision}");
        }
        requests.SelectionChanged += (_, _) => UpdateActions();
        UpdateActions();
        return (Scroll(Form(PageHeading("我的外发申请", "新建草稿、上传文件并提交检测与审批。审批通过后前往输出机领取。"),
            Label("新建申请"), create, Row(Button("清空表单", () => { requests.SelectedItem = null; recipient.Clear(); purpose.Clear(); reviewer.SelectedIndex = -1; draft = null; return Task.CompletedTask; })), actions,
            Label("申请列表"), Row(Field("搜索接收方、用途或文件名", filter), Field("申请状态", stateFilter)), requests, count,
            Label("所选申请的文件"), details, selectedActions, files)), Refresh);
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
        var comment = new TextBox { MaxLength = 2000, MinHeight = 70, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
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

        return (Scroll(Form(PageHeading("待我审批", "查看申请信息、文件检测结果及预览，核对后作出审批决定。"),
            Button("刷新", Refresh), Label("待审批申请"), reviews, Label("申请文件"), files, Button("打开所选文件预览", async () =>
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
        return (Scroll(Form(PageHeading("审计记录", "按时间、人员、介质及文件名称查询外发操作记录。"),
            Row(Field("起始日期", since), Field("人员账号", person), Field("介质编号", asset), Field("文件名", file)),
            Row(Button("查询", Load), Button("清除筛选", async () => { since.SelectedDate = null; person.Clear(); asset.Clear(); file.Clear(); await Load(); })),
            table)), Load);
    }

    private sealed record Match(string Marker, string Location);
    private sealed record DraftCommand(Guid Id, Guid ReviewerId, string Recipient, string Purpose, Guid? SupersedesId);
}
