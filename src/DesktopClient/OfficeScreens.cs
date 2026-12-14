using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private static Grid WorkArea(UIElement tools, UIElement upper, UIElement lower, UIElement? footer = null)
    {
        var grid = new Grid { Margin = new Thickness(0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 120 });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 170 });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void Place(UIElement element, int row) { Grid.SetRow(element, row); grid.Children.Add(element); }
        Place(Card(tools, new Thickness(10, 4, 10, 4), new Thickness(0, 0, 0, 10)), 0);
        Place(Card(upper, new Thickness(10), new Thickness(0, 0, 0, 6)), 1);
        Place(new GridSplitter { Height = 6, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext }, 2);
        Place(Card(lower, new Thickness(10), new Thickness(0, 6, 0, 0)), 3);
        if (footer is not null) Place(Card(footer, new Thickness(10), new Thickness(0, 8, 0, 0)), 4);
        return grid;
    }

    private static DockPanel TableArea(string title, DataGrid table, params UIElement[] tools)
    {
        var panel = new DockPanel();
        var top = Row(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 9, 14, 8) }, Row(tools));
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        table.MinHeight = 0; table.MaxHeight = double.PositiveInfinity;
        table.Margin = new Thickness(0, 0, 0, 4);
        panel.Children.Add(table);
        return panel;
    }

    private (FrameworkElement, Func<Task>) RequestScreen()
    {
        var host = new Grid();
        var requests = Table(("申请编号", "Number"), ("申请时间", "CreatedAt"), ("接收方", "Recipient"), ("外发用途", "Purpose"),
            ("审批人", "Reviewer"), ("文件", "FileCount"), ("状态", "State"));
        var files = Table(("文件名", "Name"), ("大小", "SizeText"), ("检测结果", "Result"));
        files.Columns[0].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        files.Columns[1].Width = new DataGridLength(100);
        files.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        requests.Columns[0].Width = 220;
        var search = new TextBox { Width = 180, ToolTip = "搜索接收方、用途或文件名" };
        var states = new ComboBox { Width = 145, ItemsSource = new[] { "全部状态", "草稿", "检测中", "待审批", "审批已通过", "已导出", "已驳回", "已撤销", "待核对", "正在导出" }, SelectedIndex = 0 };
        var count = Hint("");
        var detail = Hint("请选择申请。");
        RequestRow[] all = [];
        bool refreshingPending = false;
        bool? scanOnline = null;
        int refreshGeneration = 0;
        Button? add = null, submit = null, cancel = null, revision = null;
        void Update()
        {
            var row = requests.SelectedItem as RequestRow;
            files.ItemsSource = row?.Files;
            if (add is not null) add.IsEnabled = row?.Status == "Draft";
            if (submit is not null) submit.IsEnabled = row is { Status: "Draft", Files.Length: > 0 };
            if (cancel is not null) cancel.IsEnabled = row?.Status is "Draft" or "Scanning" or "Review" or "Approved" or "Exporting";
            if (revision is not null) revision.IsEnabled = row is not null && row.Status is not ("Exporting" or "Delivered" or "NeedsReview");
            detail.Text = row is null ? "请选择申请。" : $"{row.State}    审批人：{row.Reviewer}    {row.FileCount}" +
                (string.IsNullOrWhiteSpace(row.Decision) ? "" : $"    审批意见：{row.Decision}") +
                (row.Signer is null ? "" : $"    签名：{row.Signer}  {row.DecidedAt?.ToUniversalTime().AddHours(8):yyyy-MM-dd}");
            if (row?.Status == "Scanning")
            {
                int finished = row.Files.Count(file => file.ScanStatus is "Complete" or "Incomplete");
                detail.Text += $"    已检测 {finished}/{row.Files.Length} 个文件。" +
                    (scanOnline == false ? " 未收到检测服务心跳，请联系管理员检查服务。" : "");
            }
        }
        void Filter(Guid? id = null)
        {
            string q = search.Text.Trim();
            string state = states.SelectedItem as string ?? "全部状态";
            var rows = all.Where(r => (state == "全部状态" || r.State.StartsWith(state, StringComparison.Ordinal)) &&
                (q.Length == 0 || r.Number.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Recipient.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Purpose.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 r.Files.Any(file => file.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))).ToArray();
            requests.ItemsSource = rows;
            requests.SelectedItem = rows.FirstOrDefault(r => r.Id == id) ?? rows.FirstOrDefault();
            count.Text = $"共 {rows.Length} 项申请";
            Update();
        }
        async Task<bool?> ReadScanHealth(RequestRow[] rows)
        {
            if (!rows.Any(row => row.Status == "Scanning")) return null;
            try { return (await api.GetAsync<ScanHealth>("requests/scan-health")).Online; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { ClientDiagnostics.Write("检测服务状态查询失败", error.GetType().Name); return null; }
        }
        async Task Refresh()
        {
            int generation = ++refreshGeneration;
            var rows = await api.GetAsync<RequestRow[]>("requests");
            bool? online = await ReadScanHealth(rows);
            if (generation != refreshGeneration) return;
            scanOnline = online;
            var id = (requests.SelectedItem as RequestRow)?.Id;
            all = rows;
            Filter(id);
        }
        search.TextChanged += (_, _) => Filter((requests.SelectedItem as RequestRow)?.Id);
        states.SelectionChanged += (_, _) => Filter((requests.SelectedItem as RequestRow)?.Id);
        requests.SelectionChanged += (_, _) => Update();

        async Task Upload(Guid id, IEnumerable<string> names)
        {
            var list = names.ToArray();
            for (int i = 0; i < list.Length; i++)
            {
                status.Text = $"正在上传 {i + 1}/{list.Length}：{Path.GetFileName(list[i])}";
                await api.UploadAsync(id, list[i]);
            }
        }

        async Task NewRequest(RequestRow? original = null)
        {
            var reviewers = await api.GetAsync<Reviewer[]>("requests/reviewers");
            var reviewer = new ComboBox { ItemsSource = reviewers, DisplayMemberPath = "DisplayName", MinWidth = 240,
                SelectedItem = reviewers.FirstOrDefault(r => r.Login == original?.Reviewer) ?? (reviewers.Length == 1 ? reviewers[0] : null) };
            var recipient = new TextBox { Text = original?.Recipient ?? "", MaxLength = 256 };
            var purpose = new TextBox { Text = original?.Purpose ?? "", MaxLength = 2000, Height = 70, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.Wrap };
            var selected = new List<string>();
            var list = new ListBox { Padding = new Thickness(10), BorderBrush = Brush("Line"), MinHeight = 105, SelectionMode = SelectionMode.Extended, AllowDrop = true };
            var choose = new Button { Content = "添加文件" };
            var remove = new Button { Content = "移除所选文件" };
            var save = new Button { Content = "保存草稿" };
            var send = new Button { Content = "提交申请", Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
            var close = new Button { Content = "返回列表" };
            var note = Hint("可多选文件，也可将文件拖入下方列表；最多添加 20 个文件。");
            var fields = new Grid();
            fields.ColumnDefinitions.Add(new ColumnDefinition());
            fields.ColumnDefinitions.Add(new ColumnDefinition());
            fields.Children.Add(Field("审批人", reviewer));
            var target = Field("接收方", recipient);
            target.Margin = new Thickness(0);
            Grid.SetColumn(target, 1);
            fields.Children.Add(target);
            var form = Form(Label(original is null ? "新建外发申请" : "创建新版申请"), fields,
                Label("外发用途"), purpose, Row(Label("外发文件"), choose, remove));
            form.Margin = new Thickness(0,0,0,6);
            var editor = new DockPanel { Margin = new Thickness(18, 8, 18, 12) };
            var actions = Row(send, save, close, note);
            DockPanel.SetDock(form, Dock.Top);
            DockPanel.SetDock(actions, Dock.Bottom);
            editor.Children.Add(form);
            editor.Children.Add(actions);
            editor.Children.Add(list);
            var history = host.Children[0];
            history.Visibility = Visibility.Collapsed;
            host.Children.Add(editor);
            void CloseEditor()
            {
                host.Children.Remove(editor);
                history.Visibility = Visibility.Visible;
            }
            close.Click += (_, _) => CloseEditor();
            void AddFiles(IEnumerable<string> paths)
            {
                var additions = paths.ToArray();
                if (additions.Any(path => !File.Exists(path)))
                { note.Text = "请添加普通文件，不支持直接添加文件夹。"; return; }
                var combined = selected.Concat(additions).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (combined.Length > 20 || combined.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != combined.Length)
                { note.Text = "最多选择 20 个文件，文件名不能重复。"; return; }
                selected.Clear(); selected.AddRange(combined); list.ItemsSource = combined;
                note.Text = $"已选择 {combined.Length} 个文件，可继续添加或提交。";
            }
            choose.Click += (_, _) =>
            {
                var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
                if (picker.ShowDialog(this) == true) AddFiles(picker.FileNames);
            };
            list.PreviewDragOver += (_, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            list.Drop += (_, e) =>
            {
                e.Handled = true;
                if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths);
            };
            remove.Click += (_, _) =>
            {
                foreach (var item in list.SelectedItems.Cast<string>().ToArray()) selected.Remove(item);
                list.ItemsSource = selected.ToArray();
                note.Text = $"已选择 {selected.Count} 个文件。";
            };
            async Task Accept(bool submitNow)
            {
                if (reviewer.SelectedItem is not Reviewer chosen || string.IsNullOrWhiteSpace(recipient.Text) || string.IsNullOrWhiteSpace(purpose.Text))
                { note.Text = "请选择审批人，填写接收方和外发用途。"; return; }
                if (submitNow && selected.Count == 0) { note.Text = "请至少添加一个文件。"; return; }
                if (selected.Count > 20 || selected.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count)
                { note.Text = "最多选择 20 个文件，文件名不能重复。"; return; }
                if (original is not null && MessageBox.Show(this, "创建新版后，原申请尚未使用的审批或领取资格将取消。继续？", "创建新版", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                var id = Guid.NewGuid();
                await api.PostAsync("requests", new DraftCommand(id, chosen.Id, recipient.Text.Trim(), purpose.Text.Trim(), original?.Id));
                CloseEditor();
                try
                {
                    await Upload(id, selected);
                    if (submitNow) await api.PostAsync($"requests/{id:D}/submit");
                    status.Text = submitNow ? "已提交申请。" : "草稿已保存。";
                }
                finally
                {
                    search.Clear(); states.SelectedIndex = 0;
                    await Refresh(); Filter(id);
                }
            }
            save.Click += async (_, _) => await RunAsync(() => Accept(false));
            send.Click += async (_, _) => await RunAsync(() => Accept(true));
        }

        async Task AddToDraft(RequestRow row, string[] paths)
        {
            if (paths.Any(path => !File.Exists(path)))
                throw new InvalidOperationException("请添加普通文件，不支持直接添加文件夹。");
            var names = row.Files.Select(file => file.Name).Concat(paths.Select(path => Path.GetFileName(path))).ToArray();
            if (names.Length > 20 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new InvalidOperationException("最多添加 20 个文件，文件名不能重复。");
            try { await Upload(row.Id, paths); } finally { await Refresh(); }
        }
        add = Button("添加文件", async () =>
        {
            if (requests.SelectedItem is not RequestRow { Status: "Draft" } row) return;
            var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (picker.ShowDialog(this) == true) await AddToDraft(row, picker.FileNames);
        });
        files.AllowDrop = true;
        files.PreviewDragOver += (_, e) =>
        {
            e.Effects = !busy && requests.SelectedItem is RequestRow { Status: "Draft" } &&
                e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        files.Drop += async (_, e) =>
        {
            e.Handled = true;
            if (!busy && requests.SelectedItem is RequestRow { Status: "Draft" } row &&
                e.Data.GetData(DataFormats.FileDrop) is string[] paths)
                await RunAsync(() => AddToDraft(row, paths));
        };
        submit = Button("提交审批", async () =>
        {
            if (requests.SelectedItem is not RequestRow row || row.Status is not "Draft") return;
            await api.PostAsync($"requests/{row.Id:D}/submit");
            status.Text = "已提交，等待检测和审批。"; await Refresh();
        });
        cancel = Button("撤销申请", async () =>
        {
            if (requests.SelectedItem is not RequestRow row) return;
            if (MessageBox.Show(this, "撤销所选申请？", "撤销申请", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await api.PostAsync($"requests/{row.Id:D}/cancel"); await Refresh();
        });
        revision = Button("创建新版", () => requests.SelectedItem is RequestRow row ? NewRequest(row) : Task.CompletedTask);
        var toolbar = Row(Button("新建申请", () => NewRequest()), Button("刷新", Refresh), revision,
            new TextBlock { Text = "搜索", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14,0,8,0) }, search, states, count);
        var top = TableArea("我的申请", requests);
        var bottom = TableArea("申请文件", files, add, submit, cancel);
        var foot = new Border { BorderBrush = Brush("Line"), BorderThickness = new Thickness(0,1,0,0), Child = new ScrollViewer { MaxHeight = 76, Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        Update();
        var view = WorkArea(toolbar, top, bottom, foot);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += async (_, _) =>
        {
            if (busy || refreshingPending || !view.IsVisible || !all.Any(row => row.Status == "Scanning")) return;
            refreshingPending = true;
            int generation = ++refreshGeneration;
            try
            {
                var rows = await api.GetAsync<RequestRow[]>("requests");
                bool? online = await ReadScanHealth(rows);
                if (generation != refreshGeneration || busy || !view.IsVisible) return;
                scanOnline = online;
                all = rows;
                Filter((requests.SelectedItem as RequestRow)?.Id);
            }
            catch (Exception error)
            {
                ClientDiagnostics.Write("自动刷新检测状态失败", error.GetType().Name);
                if (!busy && view.IsVisible) detail.Text = "暂时无法刷新检测状态，请检查服务器连接。";
            }
            finally { refreshingPending = false; }
        };
        view.Loaded += (_, _) => timer.Start();
        view.Unloaded += (_, _) => timer.Stop();
        host.Children.Add(view);
        return (host, Refresh);
    }

    private (FrameworkElement, Func<Task>) ReviewScreen()
    {
        var reviews = Table(("申请编号", "Number"), ("申请人", "Requester"), ("接收方", "Recipient"), ("外发用途", "Purpose"), ("文件", "FileCount"), ("状态", "State"));
        var files = Table(("文件名", "Name"), ("大小", "SizeText"), ("检测结果", "Result"));
        files.Columns[1].Width = new DataGridLength(126);
        files.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        reviews.Columns[0].Width = 220;
        var evidence = new TreeView { BorderThickness = new Thickness(0), MaxHeight = 155 };
        var details = new Expander { Header = "检测明细", Content = evidence, Margin = new Thickness(0, 6, 0, 4) };
        var comment = new TextBox { MaxLength = 2000, MinWidth = 220, Height = 44, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        var count = Hint("");
        var summary = Hint("请选择一项申请。");
        Button? approveButton = null, rejectButton = null, previewButton = null;

        void Update()
        {
            var row = reviews.SelectedItem as RequestRow;
            var file = files.SelectedItem as FileRow;
            if (approveButton is not null) approveButton.IsEnabled = row?.Status == "Review";
            if (rejectButton is not null) rejectButton.IsEnabled = row?.Status is "Review";
            if (previewButton is not null) previewButton.IsEnabled = file is not null && (file.HasPreview || file.ScanStatus == "Complete" || file.PreviewPages > 0);
            summary.Text = row is null ? "请选择一项申请。" : $"{row.Requester} → {row.Recipient}    {row.State}";
        }
        void Clear()
        {
            evidence.Items.Clear();
            details.Visibility = Visibility.Collapsed;
            if (files.SelectedItem is FileRow file)
            {
                var groups = file.Matches.GroupBy(hit => hit.Location.Contains(" / ")
                    ? hit.Location[..hit.Location.LastIndexOf(" / ", StringComparison.Ordinal)] : file.Name);
                foreach (var group in groups)
                {
                    var item = new TreeViewItem { Header = $"{Path.GetFileName(group.Key)}    {group.Count()} 处    {string.Join("、", group.Select(m => m.Marker).Distinct().Take(5))}",
                        ToolTip = group.Key };
                    foreach (var hit in group.GroupBy(m => m))
                    {
                        string location = hit.Key.Location;
                        int cut = location.LastIndexOf(" / ", StringComparison.Ordinal);
                        item.Items.Add($"{hit.Key.Marker}    {(cut < 0 ? location : location[(cut + 3)..])}    {hit.Count()} 处");
                    }
                    evidence.Items.Add(item);
                }
                if (file.ScanMessage is { Length: > 0 }) evidence.Items.Add(Hint(file.ScanMessage));
                details.Header = $"检测明细    {file.Matches.Length} 处命中";
                details.Visibility = evidence.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            Update();
        }
        async Task Refresh()
        {
            var selected = (reviews.SelectedItem as RequestRow)?.Id;
            var rows = (await api.GetAsync<RequestRow[]>("reviews")).Where(r => r.Status is "Review").ToArray();
            reviews.ItemsSource = rows;
            reviews.SelectedItem = rows.FirstOrDefault(r => r.Id == selected) ?? rows.FirstOrDefault();
            count.Text = $"待审批 {rows.Length} 项";
            Update();
        }
        reviews.SelectionChanged += (_, _) =>
        {
            files.ItemsSource = (reviews.SelectedItem as RequestRow)?.Files;
            files.SelectedIndex = 0;
            comment.Clear(); Clear();
        };
        files.SelectionChanged += (_, _) => Clear();
        async Task PreviewFile()
        {
            if (reviews.SelectedItem is not RequestRow row || files.SelectedItem is not FileRow selected ||
                (!selected.HasPreview && selected.ScanStatus != "Complete" && selected.PreviewPages == 0)) return;
            await ShowFilePreviewAsync(this, $"reviews/{row.Id:D}/files/{selected.Id:D}/preview",
                selected.Name, selected.PreviewPages, selected.ScanMessage, matchedKeywords: Markers(selected));
        }
        previewButton = Button("查看文件", PreviewFile);
        // 文件名单击预览，下载单独操作，读取点击行而非上一次选中的行。
        var download = new FrameworkElementFactory(typeof(Button));
        download.SetValue(ContentControl.ContentProperty, "下载");
        download.AddHandler(System.Windows.Controls.Button.ClickEvent, new RoutedEventHandler(async (sender, e) =>
        {
            e.Handled = true;
            if (sender is not Button { DataContext: FileRow file } || reviews.SelectedItem is not RequestRow row) return;
            files.SelectedItem = file;
            var save = new SaveFileDialog { FileName = file.Name, OverwritePrompt = true };
            if (save.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                await api.DownloadAsync(row.Id, file, save.FileName);
                status.Text = $"已下载到 {save.FileName}";
            });
        }));
        files.Columns.Add(new DataGridTemplateColumn { Header = "操作", Width = 90,
            CellTemplate = new DataTemplate { VisualTree = download } });
        var fileNameStyle = new Style(typeof(DataGridCell));
        fileNameStyle.Setters.Add(new Setter(CursorProperty, System.Windows.Input.Cursors.Hand));
        fileNameStyle.Setters.Add(new EventSetter(MouseLeftButtonUpEvent, new System.Windows.Input.MouseButtonEventHandler(
            async (sender, _) =>
            {
                if (sender is not DataGridCell { DataContext: FileRow file }) return;
                files.SelectedItem = file;
                if (previewButton.IsEnabled) await RunAsync(PreviewFile);
                else status.Text = file.ScanMessage ?? "该文件没有可用预览。";
            })));
        files.Columns[0].CellStyle = fileNameStyle;
        async Task Decide(bool approve)
        {
            if (reviews.SelectedItem is not RequestRow row) return;
            if (approve && row.Status != "Review") return;
            var message = string.IsNullOrWhiteSpace(comment.Text) ? (approve ? "同意外发" : "驳回申请") : comment.Text;
            await api.PostAsync($"reviews/{row.Id:D}/decision", new { approve, message });
            status.Text = approve ? "已批准。" : "已驳回。"; await Refresh();
        }
        approveButton = Button("批准", () => Decide(true));
        rejectButton = Button("驳回", () => Decide(false));
        var lower = ListPage(Row(Label("申请文件"), previewButton), files,
            details);
        var decision = new DockPanel();
        var buttons = Row(approveButton, rejectButton);
        DockPanel.SetDock(buttons, Dock.Right);
        decision.Children.Add(buttons);
        decision.Children.Add(Label("审批意见（选填）"));
        comment.Margin = new Thickness(12, 0, 12, 0);
        comment.ToolTip = "留空时根据批准或驳回自动填写";
        decision.Children.Add(comment);
        var footer = Form(summary, decision);
        footer.Margin = new Thickness(0,6,0,0);
        Update();
        return (WorkArea(Row(Button("刷新", Refresh), count), TableArea("待我处理的申请", reviews), lower, footer), Refresh);
    }

    private (FrameworkElement, Func<Task>) AuditScreen()
    {
        var table = Table(("时间", "LocalTime"), ("动作", "Description"), ("人员", "User"), ("盘号", "Asset"),
            ("文件", "FileNames"), ("申请编号", "Number"), ("处置原因", "Reason"));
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
        return (ListPage(Form(Row(Field("起始日期", since), Field("人员账号", person), Field("介质编号", asset), Field("文件名", file)), Row(Button("查询", Load), Button("清除筛选", async () => { since.SelectedDate = null; person.Clear(); asset.Clear(); file.Clear(); await Load(); }))),table),Load);
    }

    private static string[] Markers(FileRow file) =>
        file.Matches
            .Where(hit => hit.Location != "文件名").Select(hit => hit.Marker).Distinct().OrderByDescending(word => word.Length).ToArray();

    private sealed record ScanHealth(bool Online);

    private sealed record DraftCommand(Guid Id, Guid ReviewerId, string Recipient, string Purpose, Guid? SupersedesId);
}
