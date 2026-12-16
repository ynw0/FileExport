using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
        var leftPane = new Grid();
        var workbenchHost = new Grid();
        var infoText = Hint("请选择申请。");
        var approvalSlot = new ContentControl();
        var workflowSlot = new ContentControl();
        var ring = new ScanRing();
        var pendingSummary = Hint("");
        var fileSummary = new StackPanel();
        var requests = Table(("申请编号", "Number"), ("申请时间", "CreatedAt"), ("接收方", "Recipient"), ("外发用途", "Purpose"),
            ("文件数", "FileCount"), ("总大小", "TotalSize"), ("检测结果", "ScanSummary"), ("状态", "DisplayState"));
        var files = Table(("文件名", "Name"), ("大小", "SizeText"), ("检测结果", "Result"));
        files.Columns[0].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        files.Columns[1].Width = new DataGridLength(100);
        files.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        requests.Columns[0].Width = 160;
        foreach(var column in requests.Columns) column.MinWidth=64;
        StatusColumn(requests,6,"ScanSummary");StatusColumn(requests,7,"DisplayState");
        FitTable(requests,[155,137,90,100,58,84,99,95],[0,0,2,3,0,0,0,0]);
        FitTable(files,[118,80,105],[3,0,2]);
        var search = new TextBox { Width = 190, ToolTip = "搜索接收方、用途或文件名" };
        var states = new ComboBox { Width = 145, ItemsSource = new[] { "全部状态", "草稿", "检测中", "待审批", "审批已通过", "已导出", "已驳回", "已撤销", "待核对", "正在导出" }, SelectedIndex = 0 };
        var count = Hint("");
        var detail = Hint("请选择申请。");
        RequestRow[] all = [];
        bool refreshingPending = false;
        bool? scanOnline = null;
        int refreshGeneration = 0;
        Button? add = null, submit = null, cancel = null, revision = null;
        var scanServiceState = Hint("正在读取检测服务状态…");
        var scanServiceDetail = Hint("");
        var scanResultHeadline=Hint("尚未选择申请。");
        var scanProgressLabel = Hint("选择申请查看文件检测进度。");
        Button? newRequestButton=null;
        var recentRequests = new StackPanel();
        void UpdateOverview()
        {
            scanServiceState.Text = scanOnline switch { true => "检测服务运行正常", false => "检测服务离线", _ => "暂时无法确认检测服务状态" };
            scanServiceState.Foreground = scanOnline switch { true => Brush("Success"), false => Brush("Danger"), _ => Brush("Muted") };
            scanServiceDetail.Text = scanOnline == true ? "检测任务可以正常处理。" :
                scanOnline == false ? "检测任务可能无法继续，请联系管理员检查服务。" : "请刷新申请列表重新获取服务状态。";
            var selected = requests.SelectedItem as RequestRow;
            if (selected is null)
            {
                ring.Set(0,false);
                scanProgressLabel.Text = "选择申请查看文件检测进度。";

            }
            else
            {
                int total = selected.Files.Length;
                int finished = selected.Files.Count(file => file.ScanStatus is "Complete" or "Incomplete");
                int incomplete = selected.Files.Count(file => file.ScanStatus == "Incomplete");
                double percent=total==0?0:finished*100d/total;
                ring.Set(percent,incomplete>0);
                scanProgressLabel.Text = total == 0 ? "该申请尚未添加文件。" :
                    $"{finished}/{total} 个文件已有检测结果 · {percent:0}%" +
                    (incomplete > 0 ? $" · {incomplete} 个文件检测不完整" : "");

            }
            scanResultHeadline.Text=selected is null?"尚未选择申请。":
                selected.Files.Length==0?"尚未添加文件。":
                selected.Files.Any(file=>file.ScanStatus=="Pending")?"部分文件尚未完成检测":
                selected.Files.Any(file=>file.ScanStatus=="Incomplete")?"存在检测不完整的文件":
                selected.Files.Any(file=>file.Matches.Length>0)?"发现敏感关键词，请查看检测结果":"检测完成，未发现配置的关键词";
            scanResultHeadline.Foreground=selected?.Files.Any(file=>file.ScanStatus=="Incomplete"||file.Matches.Length>0)==true?Brush("Warning"):Brush("Ink");
            detail.ToolTip=detail.Text;
            var currentStatus = selected?.Status;
            int stage=currentStatus switch { null=>-1,"Scanning"=>1,"Review"=>2,"Approved" or "Exporting" or "Delivered"=>3,_=>0 };
            if(currentStatus is "Rejected" or "Canceled" or "NeedsReview") stage=-1;
            workflowSlot.Content=FlowStrip(["提交申请","安全检测","审批处理","输出外发"],stage,currentStatus=="Delivered");
            infoText.Text=selected is null?"请选择申请。":$"接收方：{selected.Recipient}\n\n外发用途：{selected.Purpose}\n\n审批人：{selected.Reviewer}";
            approvalSlot.Content=ApprovalTimeline(selected);
            pendingSummary.Text=$"待领取：{all.Count(r=>r.Status=="Approved")} 项     待审批：{all.Count(r=>r.Status=="Review")} 项";
            fileSummary.Children.Clear();
            foreach(var file in selected?.Files.Take(6)??Enumerable.Empty<FileRow>())
                fileSummary.Children.Add(new TextBlock { Text=$"{file.Name}  ·  {file.Result}",FontSize=12,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,4), Foreground=file.ScanStatus=="Incomplete"?Brush("Warning"):Brush("Ink") });
            recentRequests.Children.Clear();
            foreach (var item in all.OrderByDescending(r => r.CreatedAt).Take(4))
            {
                var line = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel();
                left.Children.Add(new TextBlock { Text = item.Number, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink") });
                left.Children.Add(new TextBlock { Text = $"{item.Recipient} · {item.CreatedAt.ToLocalTime():MM-dd HH:mm}", FontSize = 11, Foreground = Brush("Muted") });
                var state = new TextBlock { Text = item.State, FontSize = 11, Foreground = item.Status is "Rejected" or "NeedsReview" ? Brush("Danger") : Brush("Muted"), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(left, 0); Grid.SetColumn(state, 1);
                line.Children.Add(left); line.Children.Add(state);
                recentRequests.Children.Add(line);
                recentRequests.Children.Add(new Border { Height = 1, Background = Brush("Line") });
            }
            if (all.Length == 0) recentRequests.Children.Add(Hint("暂无申请记录。"));
        }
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
            UpdateOverview();
        }
        async Task<bool?> ReadScanHealth(RequestRow[] rows)
        {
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
        requests.SelectionChanged += (_, _) => { Update(); UpdateOverview(); };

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
            if(workbenchHost.Children.Count>1)return;
            var reviewers = await api.GetAsync<Reviewer[]>("requests/reviewers");
            var reviewer = new ComboBox { ItemsSource = reviewers, DisplayMemberPath = "DisplayName", MinWidth = 0,
                SelectedItem = reviewers.FirstOrDefault(r => r.Login == original?.Reviewer) ?? (reviewers.Length == 1 ? reviewers[0] : null) };
            var recipient = new TextBox { Text = original?.Recipient ?? "", MaxLength = 256 };
            var purpose = new TextBox { Text = original?.Purpose ?? "", MaxLength = 2000, Height = 70, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.Wrap };
            var selected = new List<string>();
            var list = new ListBox { Padding = new Thickness(8), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                MinHeight = 112, SelectionMode = SelectionMode.Extended, AllowDrop = true };
            var dropHint = new TextBlock
            {
                Text = "拖拽文件到此处，或点击“添加文件”\n支持一次选择多个文件",
                Foreground = Brush("Muted"), FontSize = 13, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            var dropContent = new Grid();
            dropContent.Children.Add(list);
            var dropVisual=new StackPanel{VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,IsHitTestVisible=false};
            dropVisual.Children.Add(UploadMark());dropVisual.Children.Add(dropHint);
            dropContent.Children.Add(dropVisual);
            var dropZone = new Border
            {
                Background = Brush("AccentSoft"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(6), MinHeight = 132,
                Child = dropContent
            };
            var choose = new Button { Content = "添加文件" };
            var remove = new Button { Content = "移除所选文件" };
            var save = new Button { Content = "保存草稿" };
            var send = new Button { Content = "提交申请", Style = (Style)FindResource("PrimaryButton"), IsDefault = true };
            var close = new Button { Content = "返回列表" };
            var note = Hint("可多选文件，也可将文件拖入下方列表；最多添加 20 个文件。");
            var editor = new DockPanel { Margin = new Thickness(0) };
            var actions = Row(send, save, close);
            DockPanel.SetDock(actions, Dock.Bottom);editor.Children.Add(actions);
            DockPanel.SetDock(note,Dock.Bottom);editor.Children.Add(note);
            var steps=FlowStrip(["提交申请","安全检测","审批处理","输出外发"],0);
            DockPanel.SetDock(steps,Dock.Top);editor.Children.Add(steps);
            var title=Label(original is null?"新建外发申请":"创建新版申请");
            DockPanel.SetDock(title,Dock.Top);editor.Children.Add(title);
            var editColumns=new Grid();
            editColumns.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            editColumns.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(1.5,GridUnitType.Star) });
            var form=Form(Label("申请信息"),Field("接收方",recipient),Field("外发用途",purpose),Field("审批人",reviewer));
            form.Margin=new Thickness(0);
            var filePanel=new DockPanel();
            var fileActions=Row(Label("文件添加区"),choose,remove);
            DockPanel.SetDock(fileActions,Dock.Top);filePanel.Children.Add(fileActions);filePanel.Children.Add(dropZone);
            var formCard=Card(Scroll(form),new Thickness(9),new Thickness(0,0,8,0));
            var fileCard=Card(filePanel,new Thickness(9),new Thickness(0));
            Grid.SetColumn(fileCard,1);editColumns.Children.Add(formCard);editColumns.Children.Add(fileCard);
            editor.Children.Add(editColumns);
            var history = workbenchHost.Children[0];
            history.Visibility = Visibility.Collapsed;
            if(newRequestButton is not null)newRequestButton.IsEnabled=false;
            requests.IsEnabled=false;search.IsEnabled=false;states.IsEnabled=false;
            workbenchHost.Children.Add(editor);
            void CloseEditor()
            {
                workbenchHost.Children.Remove(editor);
                history.Visibility = Visibility.Visible;
                if(newRequestButton is not null)newRequestButton.IsEnabled=true;
                requests.IsEnabled=true;search.IsEnabled=true;states.IsEnabled=true;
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
                dropVisual.Visibility = combined.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                dropZone.BorderBrush=e.Effects==DragDropEffects.Copy?Brush("Accent"):Brush("Line");
                e.Handled = true;
            };
            list.DragLeave+=(_,_)=>dropZone.BorderBrush=Brush("Line");
            list.Drop += (_, e) =>
            {
                dropZone.BorderBrush=Brush("Line");
                e.Handled = true;
                if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths);
            };
            remove.Click += (_, _) =>
            {
                foreach (var item in list.SelectedItems.Cast<string>().ToArray()) selected.Remove(item);
                list.ItemsSource = selected.ToArray();
                dropVisual.Visibility = selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        var view = new Grid();
        view.RowDefinitions.Add(new RowDefinition { Height=new GridLength(.88,GridUnitType.Star),MinHeight=180 });
        view.RowDefinitions.Add(new RowDefinition { Height=new GridLength(1.15,GridUnitType.Star),MinHeight=190 });
        var allTab=Button("我的申请",()=>{states.SelectedIndex=0;return Task.CompletedTask;});
        var reviewTab=Button("待审批",()=>{states.SelectedIndex=Array.IndexOf((string[])states.ItemsSource,"待审批");return Task.CompletedTask;});
        var outputTab=Button("待输出",()=>{states.SelectedIndex=Array.IndexOf((string[])states.ItemsSource,"审批已通过");return Task.CompletedTask;});
        void UpdateTabs()
        {
            foreach(var item in new[]{(allTab,"全部状态"),(reviewTab,"待审批"),(outputTab,"审批已通过")})
            {
                bool active=Equals(states.SelectedItem,item.Item2);
                item.Item1.Background=active?Brush("AccentSoft"):Brush("Surface");
                item.Item1.Foreground=active?Brush("Accent"):Brush("Ink");
                item.Item1.BorderBrush=active?Brush("Accent"):Brush("Line");
            }
        }
        states.SelectionChanged+=(_,_)=>UpdateTabs();UpdateTabs();
        var tabs=Row(allTab,reviewTab,outputTab);
        var listHeader=new DockPanel();
        newRequestButton=Button("新建申请",()=>NewRequest());
        DockPanel.SetDock(newRequestButton,Dock.Right);listHeader.Children.Add(newRequestButton);listHeader.Children.Add(SectionTitle("申请单列表"));
        var top=new DockPanel();
        DockPanel.SetDock(listHeader,Dock.Top);top.Children.Add(listHeader);
        var filters=Row(tabs,SearchField(search,"搜索申请编号、文件名"),states,Button("刷新",Refresh),count);
        DockPanel.SetDock(filters,Dock.Top);top.Children.Add(filters);
        top.Children.Add(requests);requests.MinHeight=0;requests.MaxHeight=double.PositiveInfinity;
        var topCard=Card(top,new Thickness(10),new Thickness(0,0,0,10));view.Children.Add(topCard);
        var bottom=new DockPanel();
        var bottomTitle=SectionTitle("申请工作台");DockPanel.SetDock(bottomTitle,Dock.Top);bottom.Children.Add(bottomTitle);
        DockPanel.SetDock(workflowSlot,Dock.Top);bottom.Children.Add(workflowSlot);
        var resultButton=Button("查看检测结果",()=>
        {
            if(requests.SelectedItem is not RequestRow row)return Task.CompletedTask;
            var detailList=new StackPanel{Margin=new Thickness(12)};
            var chosen=files.SelectedItem as FileRow;
            foreach(var file in chosen is null?row.Files:new[]{chosen})
            {
                detailList.Children.Add(Label(file.Name));
                detailList.Children.Add(Hint(file.Result));
                if(!string.IsNullOrWhiteSpace(file.ScanMessage))detailList.Children.Add(Hint(file.ScanMessage));
                foreach(var hit in file.Matches.GroupBy(m=>new{m.Marker,m.Location}).Take(100))
                    detailList.Children.Add(Hint($"{hit.Key.Marker} · {hit.Key.Location} · {hit.Count()} 处"));
                detailList.Children.Add(new Border{Height=1,Background=Brush("Line")});
            }
            if(row.Files.Length==0)detailList.Children.Add(Hint("当前申请尚未添加文件。"));
            var dialog=new Window{Owner=this,Title="文件检测结果",Width=680,Height=520,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=Scroll(detailList)};
            dialog.ShowDialog();return Task.CompletedTask;
        });
        var actions=Row(add,submit,cancel,revision,resultButton);
        DockPanel.SetDock(actions,Dock.Bottom);bottom.Children.Add(actions);
        detail.FontSize=11;detail.Margin=new Thickness(0,3,0,3);detail.MaxHeight=48;detail.ToolTip=detail.Text;
        DockPanel.SetDock(detail,Dock.Bottom);bottom.Children.Add(detail);
        var columns=new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(.83,GridUnitType.Star)});
        columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1.75,GridUnitType.Star)});
        columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(.82,GridUnitType.Star)});
        var info=Card(Scroll(Form(Label("申请信息"),infoText)),new Thickness(7),new Thickness(0,0,7,0));
        var filePanel=TableArea("文件列表",files);
        var fileCard2=Card(filePanel,new Thickness(7),new Thickness(0,0,7,0));Grid.SetColumn(fileCard2,1);
        var flow=Card(Scroll(Form(Label("审批流程"),approvalSlot)),new Thickness(7),new Thickness(0));Grid.SetColumn(flow,2);
        columns.Children.Add(info);columns.Children.Add(fileCard2);columns.Children.Add(flow);bottom.Children.Add(columns);
        workbenchHost.Children.Add(bottom);
        var bottomCard=Card(workbenchHost,new Thickness(10),new Thickness(0));Grid.SetRow(bottomCard,1);view.Children.Add(bottomCard);
        leftPane.Children.Add(view);

        var rightRail=new StackPanel();
        var scanPanel=new StackPanel();
        scanPanel.Children.Add(SectionTitle("检测进度与结果"));
        var scanRow=new Grid();scanRow.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});scanRow.ColumnDefinitions.Add(new ColumnDefinition());
        scanRow.Children.Add(ring);var scanCopy=Form(scanProgressLabel,scanServiceState);scanCopy.Margin=new Thickness(9,0,0,0);Grid.SetColumn(scanCopy,1);scanRow.Children.Add(scanCopy);
        scanPanel.Children.Add(scanRow);scanPanel.Children.Add(scanServiceDetail);
        var scanResult=Form(scanResultHeadline,fileSummary);scanResult.Margin=new Thickness(0);
        scanPanel.Children.Add(new Border{Background=Brush("AccentSoft"),CornerRadius=new CornerRadius(6),Padding=new Thickness(9),Child=scanResult});
        rightRail.Children.Add(Card(scanPanel,new Thickness(12),new Thickness(0,0,0,10)));
        var currentPanel=Form(SectionTitle("本人待输出申请"),pendingSummary,Hint("请在输出端领取本人已批准的文件。"));currentPanel.Margin=new Thickness(0);
        rightRail.Children.Add(Card(currentPanel,new Thickness(12),new Thickness(0,0,0,10)));
        var recentPanel=Form(SectionTitle("申请动态"),recentRequests);recentPanel.Margin=new Thickness(0);
        rightRail.Children.Add(Card(recentPanel,new Thickness(12),new Thickness(0)));
        var railScroll=Scroll(rightRail);railScroll.Margin=new Thickness(10,0,0,0);
        var bodyGrid=new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition());
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(292)});
        bodyGrid.Children.Add(leftPane);Grid.SetColumn(railScroll,1);bodyGrid.Children.Add(railScroll);
        bodyGrid.SizeChanged+=(_,_)=>bodyGrid.ColumnDefinitions[1].Width=new GridLength(bodyGrid.ActualWidth<1000?248:306);
        var dashboard=new DockPanel();
        var banner=WorkbenchBanner("申请与外发一体化工作台","文件申请 · 安全检测 · 审批流转 · 合规输出 · 全程留痕");
        DockPanel.SetDock(banner,Dock.Top);dashboard.Children.Add(banner);dashboard.Children.Add(bodyGrid);
        host.Children.Add(dashboard);
        Update();UpdateOverview();

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += async (_, _) =>
        {
            if (busy || refreshingPending || !view.IsVisible || workbenchHost.Children.Count>1 || !all.Any(row => row.Status == "Scanning")) return;
            refreshingPending = true;
            int generation = ++refreshGeneration;
            try
            {
                var rows = await api.GetAsync<RequestRow[]>("requests");
                bool? online = await ReadScanHealth(rows);
                if (generation != refreshGeneration || busy || !view.IsVisible || workbenchHost.Children.Count>1) return;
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
        return (host, Refresh);
    }

    private (FrameworkElement, Func<Task>) ReviewScreen()
    {
        var reviews = Table(("申请编号", "Number"), ("申请人", "Requester"), ("接收方", "Recipient"), ("外发用途", "Purpose"), ("文件", "FileCount"), ("状态", "State"));
        var files = Table(("文件名", "Name"), ("大小", "SizeText"), ("检测结果", "Result"));
        files.Columns[1].Width = new DataGridLength(126);
        files.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        reviews.Columns[0].Width = 170;
        StatusColumn(reviews,5,"State");
        FitTable(reviews,[155,92,110,150,62,110],[0,1,2,4,0,0]);
        var evidence = new TreeView { BorderThickness = new Thickness(0), MaxHeight = 155 };
        var evidenceSummary=Hint("请选择文件。");
        var details = new Expander { Header = "检测明细", Content = evidence, Margin = new Thickness(0, 6, 0, 4) };
        var comment = new TextBox { MaxLength = 2000, MinWidth = 180, Height = 112, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        var count = Hint("");
        var reviewFilter=new ComboBox{Width=115,ItemsSource=new[]{"待审批","审批记录"},SelectedIndex=0};
        RequestRow[] reviewRows=[];
        var summary = Hint("请选择一项申请。");
        Button? approveButton = null, rejectButton = null, previewButton = null;

        void Update()
        {
            var row = reviews.SelectedItem as RequestRow;
            var file = files.SelectedItem as FileRow;
            if (approveButton is not null) approveButton.IsEnabled = row?.Status == "Review";
            if (rejectButton is not null) rejectButton.IsEnabled = row?.Status is "Review";
            if (previewButton is not null) previewButton.IsEnabled = file is not null && (file.HasPreview || file.ScanStatus == "Complete" || file.PreviewPages > 0);
            summary.Text = row is null ? "请选择一项申请。" : $"申请人：{row.Requester}\n\n接收方：{row.Recipient}\n\n外发用途：{row.Purpose}\n\n{row.State}";
        }
        void Clear()
        {
            evidence.Items.Clear();
            evidenceSummary.Text="请选择文件。";
            details.Visibility = Visibility.Collapsed;
            if (files.SelectedItem is FileRow file)
            {
                evidenceSummary.Text=file.Name+"\n"+file.Result;
                evidenceSummary.Foreground=file.ScanStatus=="Incomplete"||file.Matches.Length>0?Brush("Warning"):Brush("Ink");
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
                    foreach (var note in group.Select(m => m.Note).OfType<string>().Distinct())
                        item.Items.Add(new MarkedText(note, group.Select(m => m.Marker).Distinct().ToArray()) { MaxHeight = 115, Width = 540 });
                    evidence.Items.Add(item);
                }
                if (file.ScanMessage is { Length: > 0 }) evidence.Items.Add(Hint(file.ScanMessage));
                details.Header = $"检测明细    {file.Matches.Length} 处命中";
                details.Visibility = evidence.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            Update();
        }
        void FilterReviews()
        {
            var selected = (reviews.SelectedItem as RequestRow)?.Id;
            var rows=reviewRows.Where(r=>reviewFilter.SelectedIndex==0?r.Status=="Review":r.Status!="Review").ToArray();
            reviews.ItemsSource=rows;
            reviews.SelectedItem=rows.FirstOrDefault(r=>r.Id==selected)??rows.FirstOrDefault();
            count.Text=$"共 {rows.Length} 项";
            Update();
        }
        async Task Refresh()
        {
            reviewRows=await api.GetAsync<RequestRow[]>("reviews");
            FilterReviews();
        }
        reviewFilter.SelectionChanged+=(_,_)=>FilterReviews();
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
                selected.Name, selected.PreviewPages, selected.ScanMessage, matchedKeywords: Markers(selected), comments: selected.Matches.Where(m => m.Note is not null).ToArray());
        }
        previewButton = Button("查看文件", PreviewFile);
        // 文件名单击预览，下载单独操作，读取点击行而非上一次选中的行。
        var download = new FrameworkElementFactory(typeof(Button));
        download.SetValue(Control.MinHeightProperty,26d);download.SetValue(Control.PaddingProperty,new Thickness(10,3,10,3));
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
        FitTable(files,[190,88,155,94],[3,0,2,0]);
        var fileNameStyle = new Style(typeof(DataGridCell),(Style)FindResource(typeof(DataGridCell)));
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
        var inlinePreview=new ContentControl { Content=Hint("选择文件后可在此预览。") };
        int previewGeneration=0;
        async Task LoadInline()
        {
            if(reviews.SelectedItem is not RequestRow row || files.SelectedItem is not FileRow file)return;
            int generation=++previewGeneration;
            inlinePreview.Content=Hint("正在读取文件预览…");
            string route=$"reviews/{row.Id:D}/files/{file.Id:D}/preview";
            try
            {
                if(file.PreviewPages>0)
                {
                    var bytes=await api.GetImageAsync(route+"/1");
                    if(generation!=previewGeneration)return;
                    var bitmap=new System.Windows.Media.Imaging.BitmapImage();
                    using var stream=new MemoryStream(bytes);
                    bitmap.BeginInit();bitmap.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;bitmap.StreamSource=stream;bitmap.EndInit();
                    inlinePreview.Content=new Image { Source=bitmap, Stretch=Stretch.Uniform, MaxHeight=360 };
                }
                else
                {
                    var text=await api.GetTextAsync(route);
                    if(generation!=previewGeneration)return;
                    inlinePreview.Content=Scroll(new MarkedText(text,Markers(file)));
                }
            }
            catch(Exception error) when(error is not OutOfMemoryException)
            {
                if(generation==previewGeneration)inlinePreview.Content=Hint("无法显示当前预览。可点击“查看文件”打开完整预览。");
            }
        }
        files.SelectionChanged+=(_,_)=>{previewGeneration++;inlinePreview.Content=Hint("点击“工作台预览”查看所选文件。");};
        var analysis=new Grid();
        analysis.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star),MinHeight=110});
        analysis.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1.2,GridUnitType.Star),MinHeight=110});
        analysis.Children.Add(TableArea("文件检测与内容分析",files,Button("工作台预览",LoadInline),previewButton));
        var previewArea=new Grid();
        previewArea.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1.5,GridUnitType.Star)});
        previewArea.ColumnDefinitions.Add(new ColumnDefinition());
        var previewCard=Card(inlinePreview,new Thickness(8),new Thickness(0,0,8,0));
        var evidenceCard=Card(Scroll(Form(SectionTitle("检测结果"),evidenceSummary,details)),new Thickness(8),new Thickness(0));
        details.IsExpanded=true;
        previewArea.Children.Add(previewCard);Grid.SetColumn(evidenceCard,1);previewArea.Children.Add(evidenceCard);
        Grid.SetRow(previewArea,1);analysis.Children.Add(previewArea);
        var main=new Grid();main.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star),MinHeight=145});
        main.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1.8,GridUnitType.Star),MinHeight=240});
        main.Children.Add(Card(TableArea("分配给我的审批",reviews,reviewFilter,Button("刷新",Refresh),count),new Thickness(10),new Thickness(0,0,0,10)));
        var lower=Card(analysis,new Thickness(10),new Thickness(0));Grid.SetRow(lower,1);main.Children.Add(lower);
        var decision=Form(Label("审批处理"),summary,Label("审批意见（选填）"),comment,Row(approveButton,rejectButton));
        decision.Margin=new Thickness(0);
        var right=Scroll(Card(decision,new Thickness(12),new Thickness(10,0,0,0)));
        var body=new Grid();body.ColumnDefinitions.Add(new ColumnDefinition());body.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(292)});
        body.SizeChanged+=(_,_)=>body.ColumnDefinitions[1].Width=new GridLength(body.ActualWidth<1000?248:306);
        body.Children.Add(main);Grid.SetColumn(right,1);body.Children.Add(right);
        var root=new DockPanel();var banner=WorkbenchBanner("审批中心","核对申请内容与文件检测结果，填写审批意见");
        DockPanel.SetDock(banner,Dock.Top);root.Children.Add(banner);root.Children.Add(body);
        Update();
        return (root,Refresh);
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
            .Where(hit => hit.Location != "文件名" && hit.Note is null && !hit.Location.Contains("批注")).Select(hit => hit.Marker).Distinct().OrderByDescending(word => word.Length).ToArray();

    private sealed record ScanHealth(bool Online);

    private sealed record DraftCommand(Guid Id, Guid ReviewerId, string Recipient, string Purpose, Guid? SupersedesId);
}
