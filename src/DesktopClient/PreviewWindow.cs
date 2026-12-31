using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Text.RegularExpressions;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private sealed record PreviewMember(int Id, string Name, long Length, bool IsDirectory, bool HasPreview,
        bool IsArchive, int Pages, string? IncompleteReason, int? FindingCount = null, string[]? Markers = null, Match[]? Comments = null, string? Advisory = null)
    {
        public string Size => IsDirectory ? "目录" : Length < 1024 ? Length.ToString("N0") + " B" :
            Length < 1048576 ? $"{Length / 1024d:N1} KiB" : $"{Length / 1048576d:N1} MiB";
        public string Result => IsDirectory ? "" : (IncompleteReason is null ? "已检测" : "检测不完整") +
            (FindingCount is > 0 ? $"，发现 {FindingCount} 处关键词" : "") +
            (Advisory is null ? "" : "，有 OCR 质量提示");
        public string? Message => IncompleteReason is null ? Advisory : Advisory is null ? IncompleteReason : IncompleteReason + "\n" + Advisory;
    }

    private sealed record PreviewSheet(string Name,bool Hidden,string[] Columns,string[][] Rows,bool Truncated)
    {
        public string DisplayName=>Hidden?Name+"（隐藏）":Name;
    }
    private sealed record PreviewWorkbook(PreviewSheet[] Sheets);
    private static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant()
        is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz" or ".tbz2" or ".xz" or ".txz";

    // Icons describe the member type without opening the original file or loading shell extensions.
    internal static string PreviewTypeIcon(string name, bool folder = false)
    {
        if (folder) return "DIR";
        if (IsArchive(name)) return "ZIP";
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".doc" or ".docx" or ".odt" or ".wps" or ".rtf" => "DOC",
            ".xls" or ".xlsx" or ".ods" or ".et" or ".csv" or ".tsv" => "XLS",
            ".ppt" or ".pptx" or ".odp" or ".dps" => "PPT",
            ".pdf" => "PDF", ".ofd" => "OFD",
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp" or ".svg" or ".ico" => "IMG",
            ".dwg" or ".dxf" => "CAD", ".step" or ".stp" or ".iges" or ".igs" or ".stl" => "3D",
            ".mp4" or ".avi" or ".mkv" or ".mov" => "VID", ".mp3" or ".wav" => "AUD",
            ".html" or ".htm" => "WEB", ".txt" or ".md" or ".log" => "TXT",
            _ => "FILE"
        };
    }
    private static UIElement PreviewTreeHeader(string name, string type, string? detail = null, bool warning = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Border { Width = 34, Height = 21, CornerRadius = new CornerRadius(2),
            Background = Brush("Line"), Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock { Text = type, FontSize = 10, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        if (detail is not null)
            row.Children.Add(new TextBlock { Text = detail, Margin = new Thickness(12,0,0,0),
                Foreground = warning ? Brushes.Firebrick : Brush("Muted"), VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    internal static (int Count, (int Start, int Length)[] Spans) FindPreviewMatches(string text, IEnumerable<string> keywords, int highlightLimit = 5000)
    {
        var terms = keywords.Where(word => !string.IsNullOrEmpty(word))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(word => word.Length).ToArray();
        if (terms.Length == 0) return (0, []);
        var pattern = string.Join("|", terms.Select(Regex.Escape));
        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        var spans = new List<(int Start,int Length)>();
        int count = 0;
        foreach (System.Text.RegularExpressions.Match match in regex.Matches(text))
        {
            if (spans.Count < highlightLimit) spans.Add((match.Index,match.Length));
            count++;
        }
        return (count,spans.ToArray());
    }

    private async Task<bool> ShowFilePreviewAsync(Window owner, string route, string name, int pages, string? warning, string? member = null,
        string[]? matchedKeywords = null, Match[]? comments = null)
    {
        string query = member is null ? "" : "?member=" + Uri.EscapeDataString(member);
        var dialog = new Window { Owner = owner, Title = name + " — 文件预览", Width = Math.Min(1080, SystemParameters.WorkArea.Width), Height = Math.Min(760, SystemParameters.WorkArea.Height),
            MinWidth = 620, MinHeight = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.UseLayoutRounding = true;
        var panel = new DockPanel { Margin = new Thickness(16) };
        dialog.Content = panel;
        var footer = Hint(warning ?? "");
        DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        var tools = new WrapPanel { Margin = new Thickness(0,0,0,8) };
        DockPanel.SetDock(tools, Dock.Top); panel.Children.Add(tools);
        bool busy = false;
        Button ActionButton(string caption, Func<Task> action)
        {
            var button = new Button { Content = caption, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 3, 6, 3) };
            button.Click += async (_,_) =>
            {
                if (busy) return;
                busy = true;
                try { await action(); }
                catch (Exception error) { footer.Text = error.Message; }
                finally { busy = false; }
            };
            tools.Children.Add(button);
            return button;
        }
        var close = new Button { Content = "关闭", Margin = new Thickness(0,3,8,3) };
        tools.Children.Add(close);
        close.Click += (_,_) => dialog.Close();
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; dialog.Close(); } };

        if (IsArchive(name))
        {
            PreviewMember[] entries;
            try { entries = await api.GetAsync<PreviewMember[]>(route + (query.Length == 0 ? "?catalog=true" : query + "&catalog=true")); }
            catch (IOException) when (member is null)
            {
                // Existing ZIP scans from older versions only have text summaries.
                var legacy = await api.GetTextAsync(route);
                panel.Children.Add(new TextBox { Text = legacy, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
                footer.Text = "此压缩包使用旧版检测结果，重新检测后可逐个打开成员。";
                dialog.ShowDialog();
                return true;
            }
            var tree = new TreeView();
            var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                var parts = entry.Name.Replace('\\','/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                var items = tree.Items;
                string prefix = "";
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i == parts.Length - 1 && !entry.IsDirectory)
                    {
                        items.Add(new TreeViewItem { Header = PreviewTreeHeader(parts[i], PreviewTypeIcon(entry.Name), entry.Size + "    " + entry.Result, entry.Message is not null || entry.FindingCount is > 0),
                            Tag = entry, ToolTip = entry.Name + "\n" + entry.Result + (entry.Message is null ? "" : "\n" + entry.Message) });
                        break;
                    }
                    prefix += "/" + parts[i];
                    if (!folders.TryGetValue(prefix, out var folder))
                    {
                        folder = new TreeViewItem { Header = PreviewTreeHeader(parts[i], PreviewTypeIcon(parts[i], true)), IsExpanded = i == 0 };
                        folders.Add(prefix, folder);
                        items.Add(folder);
                    }
                    items = folder.Items;
                }
            }
            async Task OpenSelected()
            {
                if (tree.SelectedItem is not TreeViewItem node) return;
                if (node.Tag is not PreviewMember row) { node.IsExpanded = !node.IsExpanded; return; }
                if (!row.HasPreview) { footer.Text = row.IncompleteReason ?? "当前格式无法预览。"; return; }
                var child = (member is null ? "" : member + ".") + row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await ShowFilePreviewAsync(dialog, route, row.Name, row.Pages, row.Message, child, row.Markers ?? matchedKeywords, row.Comments);
            }
            var open = ActionButton("打开", OpenSelected);
            open.IsEnabled = false;
            tree.SelectedItemChanged += (_,_) =>
            {
                var node = tree.SelectedItem as TreeViewItem;
                var row = node?.Tag as PreviewMember;
                open.IsEnabled = node is not null && (row is null || row.HasPreview);
                footer.Text = row is null ? warning ?? "" : row.Name + "    " + row.Size + "    " + row.Result +
                    (row.Message is null ? "" : "\n" + row.Message);
            };
            tree.MouseDoubleClick += (_,e) =>
            {
                if (tree.SelectedItem is TreeViewItem { Tag: PreviewMember } && open.IsEnabled)
                { e.Handled = true; open.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); }
            };
            tree.KeyDown += (_,e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter && open.IsEnabled)
                { e.Handled = true; open.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); }
            };
            panel.Children.Add(tree);
        }
        else
        {
            var markers = matchedKeywords ?? [];
            var original = await api.GetTextAsync(route + query);
            var text = new MarkedText(original, markers);
            text.SetHighlight(false);
            var keywordViews = new List<(MarkedText Text, FrameworkElement View)>();
            var content = new Grid();
            panel.Children.Add(content);
            content.Children.Add(text);
            keywordViews.Add((text, text));
            void Show(FrameworkElement control)
            {
                foreach (UIElement child in content.Children)
                    child.Visibility = ReferenceEquals(child,control)?Visibility.Visible:Visibility.Collapsed;
            }
            if (comments is { Length: > 0 })
            {
                var notes = new StackPanel();
                var noteView = Scroll(notes);
                foreach (var group in comments.GroupBy(hit => (hit.Location, hit.Note)))
                {
                    notes.Children.Add(Label(group.Key.Location));
                    var note = new MarkedText(group.Key.Note ?? "", group.Select(hit => hit.Marker).Distinct().ToArray())
                        { MaxHeight = 180 };
                    notes.Children.Add(note);
                    keywordViews.Add((note, noteView));
                }
                noteView.Visibility = Visibility.Collapsed;
                content.Children.Add(noteView);
                var showNotes = ActionButton($"批注命中（{comments.Length}）", () => { Show(noteView); return Task.CompletedTask; });
                showNotes.Style = (Style)FindResource("PrimaryButton");
            }
            if(Path.GetExtension(name).ToLowerInvariant() is ".xlsx" or ".xls" or ".et" or ".ods" or ".csv" or ".tsv")
            {
                var sheetPanel=new DockPanel();
                var chooser=new ComboBox { DisplayMemberPath="DisplayName",Margin=new Thickness(0,0,0,6),MinWidth=160,
                    HorizontalAlignment=HorizontalAlignment.Left };
                DockPanel.SetDock(chooser,Dock.Top);sheetPanel.Children.Add(chooser);
                var grid=new DataGrid { IsReadOnly=true,AutoGenerateColumns=true,CanUserAddRows=false,EnableRowVirtualization=true,
                    EnableColumnVirtualization=true,HeadersVisibility=DataGridHeadersVisibility.Column };
                sheetPanel.Children.Add(grid);content.Children.Add(sheetPanel);sheetPanel.Visibility=Visibility.Collapsed;
                PreviewWorkbook? workbook=null;
                void LoadSheet()
                {
                    if(chooser.SelectedItem is not PreviewSheet sheet)return;
                    var table=new System.Data.DataTable();
                    foreach(var col in sheet.Columns)table.Columns.Add(col);
                    foreach(var row in sheet.Rows)table.Rows.Add(row.Cast<object>().ToArray());
                    grid.ItemsSource=table.DefaultView;
                    footer.Text=sheet.Truncated?"工作表较大，仅显示部分单元格。"+(warning??""):warning??"";
                }
                grid.AutoGeneratingColumn += (_, e) =>
                {
                    if (e.Column is not DataGridTextColumn column) return;
                    var style = new Style(typeof(TextBlock));
                    var binding = new System.Windows.Data.Binding("Text")
                    {
                        RelativeSource = System.Windows.Data.RelativeSource.Self,
                        Converter = new HitBackground(markers)
                    };
                    style.Setters.Add(new Setter(TextBlock.BackgroundProperty, binding));
                    column.ElementStyle = style;
                };
                chooser.SelectionChanged+=(_,_)=>LoadSheet();
                ActionButton("工作表",async()=>
                {
                    if(workbook is null)
                    {
                        workbook=await api.GetAsync<PreviewWorkbook>(route+(query.Length==0?"?sheets=true":query+"&sheets=true"));
                        chooser.ItemsSource=workbook.Sheets;chooser.SelectedIndex=0;
                    }
                    Show(sheetPanel);
                });
            }
            var find = new TextBox { Width = 130, ToolTip = "查找文字" };
            tools.Children.Add(find);
            Task Find()
            {
                if (find.Text.Length == 0) return Task.CompletedTask;
                Show(text);
                if (!text.FindNext(find.Text)) footer.Text = "未找到文字。";
                return Task.CompletedTask;
            }
            ActionButton("查找下一个", Find);
            find.KeyDown += (_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){_ = Find();e.Handled=true;}};
            ActionButton("高亮检测关键词", () =>
            {
                foreach (var entry in keywordViews) entry.Text.SetHighlight(true);
                Show(text);
                var count = FindPreviewMatches(text.Text, markers).Count;
                footer.Text = count == 0 ? "正文预览中未找到检测关键词，可查看批注命中。" :
                    $"正文预览中共找到 {count} 处检测关键词。" +
                    (count > text.HitCount ? $"仅显示前 {text.HitCount} 处。" : "");
                if (warning is not null) footer.Text += "\n" + warning;
                return Task.CompletedTask;
            }).IsEnabled = markers.Length > 0 || comments is { Length: > 0 };
            int hitView = 0, hitIndex = 0;
            ActionButton("跳转至关键词", () =>
            {
                for (int i = 0; i <= keywordViews.Count; i++)
                {
                    var entry = keywordViews[hitView];
                    if (hitIndex < entry.Text.HitCount)
                    {
                        Show(entry.View);
                        entry.Text.SetHighlight(true);
                        entry.Text.BringIntoView();
                        entry.Text.SelectHit(hitIndex++);
                        footer.Text = $"当前{(ReferenceEquals(entry.Text, text) ? "正文" : "批注")}关键词 {hitIndex} / {entry.Text.HitCount}。";
                        return Task.CompletedTask;
                    }
                    hitView = (hitView + 1) % keywordViews.Count;
                    hitIndex = 0;
                }
                footer.Text = "当前文字预览中未找到可定位的检测关键词。";
                return Task.CompletedTask;
            }).IsEnabled = keywordViews.Any(entry => entry.Text.HitCount > 0);
            ActionButton("原始文字", () => { text.SetHighlight(false); Show(text); footer.Text = warning ?? ""; return Task.CompletedTask; });
            if (pages > 0)
            {
                int page = 1;
                var indicator = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,12,0) };
                var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                image.Margin = new Thickness(10);
                var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = new SolidColorBrush(Color.FromRgb(229, 234, 239)) };
                var layout = new DockPanel();
                content.Children.Add(layout);
                var thumbnails = new ListBox { Width = 125, Background = Brushes.WhiteSmoke, Visibility = Visibility.Collapsed };
                DockPanel.SetDock(thumbnails,Dock.Left);
                layout.Children.Add(thumbnails);
                layout.Children.Add(scroll);
                Button? previous = null, next = null;
                ComboBox? pageSelect = null;
                bool updatingPage = false;
                ListBox? continuous = null;
                bool continuousMode = false;
                bool InContinuous() => continuous?.Visibility == Visibility.Visible;
                int VisiblePage()
                {
                    if (!InContinuous()) return page;
                    for (int i = 0; i < pages; i++)
                    {
                        if (continuous!.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem item ||
                            !item.IsVisible || item.ActualHeight <= 0) continue;
                        double top = item.TranslatePoint(new Point(0, 0), continuous).Y;
                        if (top + item.ActualHeight > 0 && top < continuous.ActualHeight) return i + 1;
                    }
                    return page;
                }
                async Task<BitmapSource> ReadPage(int number,int width=0)
                {
                    var bytes = await api.GetImageAsync(route + "/" + number + query);
                    using var buffer = new MemoryStream(bytes, false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    if (width>0) bitmap.DecodePixelWidth=width;
                    bitmap.StreamSource = buffer; bitmap.EndInit(); bitmap.Freeze();
                    return bitmap;
                }
                void UpdatePage(int number)
                {
                    page = number;
                    indicator.Text = $"{page} / {pages} 页";
                    if (previous is not null) previous.IsEnabled = page > 1;
                    if (next is not null) next.IsEnabled = page < pages;
                    updatingPage=true;
                    try { if (pageSelect is not null) pageSelect.SelectedItem=page; }
                    finally { updatingPage=false; }
                }
                async Task LoadPage(int number, bool singlePage = false)
                {
                    if (continuousMode && !singlePage && continuous is not null)
                    {
                        Show(continuous);
                        continuous.ScrollIntoView(number);
                        UpdatePage(number);
                        return;
                    }
                    image.Source = await ReadPage(number);
                    continuousMode = false;
                    UpdatePage(number);
                    Show(layout);
                    scroll.ScrollToTop();
                }
                previous = ActionButton("上一页", () => page > 1 ? LoadPage(page - 1) : Task.CompletedTask);
                next = ActionButton("下一页", () => page < pages ? LoadPage(page + 1) : Task.CompletedTask);
                tools.Children.Add(indicator);
                ActionButton("查看页面", () => LoadPage(VisiblePage(), singlePage: true));
                double FitWidth() => Math.Max(100, (InContinuous() ? continuous!.ActualWidth :
                    scroll.ViewportWidth > 0 ? scroll.ViewportWidth : dialog.ActualWidth - 48) - 30);
                void AdjustView(Action change)
                {
                    int anchor = VisiblePage();
                    if (continuousMode && continuous is not null) Show(continuous);
                    else Show(layout);
                    change();
                    if (InContinuous())
                    {
                        continuous!.UpdateLayout();
                        continuous.ScrollIntoView(anchor);
                        UpdatePage(anchor);
                    }
                }
                void Zoom(double scale) => AdjustView(() =>
                    image.Width = Math.Clamp((double.IsNaN(image.Width) ? FitWidth() : image.Width) * scale, 100, 12000));
                ActionButton("放大", () => { Zoom(1.25); return Task.CompletedTask; });
                ActionButton("缩小", () => { Zoom(0.8); return Task.CompletedTask; });
                var rotation = new RotateTransform(0);
                image.LayoutTransform = rotation;
                ActionButton("旋转", () => { AdjustView(() => rotation.Angle = (rotation.Angle+90)%360); return Task.CompletedTask; });
                void ZoomWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
                {
                    if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
                    Zoom(e.Delta>0?1.15:1/1.15); e.Handled = true;
                }
                scroll.PreviewMouseWheel += ZoomWheel;
                ActionButton("原始大小", async () =>
                {
                    var bitmap = await ReadPage(VisiblePage());
                    AdjustView(() => image.Width = bitmap.PixelWidth);
                });
                ActionButton("适合窗口", () => { AdjustView(() => image.Width = FitWidth()); return Task.CompletedTask; });
                image.Width = Math.Max(100, dialog.Width - 80);
                dialog.Loaded += (_,_) => image.Width = FitWidth();
                if (pages > 1)
                {
                    pageSelect = new ComboBox { Width = 72, ItemsSource = Enumerable.Range(1,pages), SelectedIndex = 0,
                        ToolTip = "跳转页面" };
                    tools.Children.Add(pageSelect);
                    pageSelect.SelectionChanged += async (_,_) =>
                    {
                        if (busy || updatingPage || pageSelect.SelectedItem is not int number || number == page) return;
                        busy = true;
                        try { await LoadPage(number); } catch(Exception error) { footer.Text = error.Message; }
                        finally { busy = false; }
                    };
                    ActionButton("页面缩略图", async () =>
                    {
                        if (InContinuous()) await LoadPage(VisiblePage(), singlePage: true);
                        else Show(layout);
                        thumbnails.Visibility = thumbnails.Visibility == Visibility.Visible
                            ? Visibility.Collapsed : Visibility.Visible;
                        if (thumbnails.Visibility != Visibility.Visible) return;
                        for(int i=thumbnails.Items.Count+1;i<=pages;i++)
                        {
                            var bmp=await ReadPage(i,95);
                            var stack=new StackPanel(); stack.Children.Add(new Image {Source=bmp,Width=95,Stretch=Stretch.Uniform});
                            stack.Children.Add(new TextBlock{Text=$"第 {i} 页",HorizontalAlignment=HorizontalAlignment.Center});
                            thumbnails.Items.Add(new ListBoxItem {Content=stack,Tag=i});
                        }
                    });
                    thumbnails.SelectionChanged += async (_,_) =>
                    {
                        if (busy || thumbnails.SelectedItem is not ListBoxItem { Tag: int number }) return;
                        busy=true;try{await LoadPage(number);}catch(Exception error){footer.Text=error.Message;}finally{busy=false;}
                    };
                    // Virtualized continuous view loads only realized pages.
                    continuous=new ListBox { ItemsSource=Enumerable.Range(1,pages), Background=new SolidColorBrush(Color.FromRgb(229, 234, 239)),
                        HorizontalContentAlignment=HorizontalAlignment.Center, SelectionMode=SelectionMode.Single };
                    ScrollViewer.SetCanContentScroll(continuous,true);
                    VirtualizingPanel.SetIsVirtualizing(continuous,true);
                    VirtualizingPanel.SetVirtualizationMode(continuous,VirtualizationMode.Standard);
                    VirtualizingPanel.SetScrollUnit(continuous,ScrollUnit.Pixel);
                    var imageFactory=new FrameworkElementFactory(typeof(Image));
                    imageFactory.SetValue(Image.StretchProperty,Stretch.Uniform);
                    imageFactory.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
                    imageFactory.SetBinding(FrameworkElement.WidthProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.Width)) { Source = image });
                    imageFactory.SetBinding(FrameworkElement.LayoutTransformProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.LayoutTransform)) { Source = image });
                    imageFactory.SetValue(FrameworkElement.MinHeightProperty,100d);
                    imageFactory.SetValue(FrameworkElement.MarginProperty,new Thickness(0,10,0,10));
                    imageFactory.AddHandler(FrameworkElement.LoadedEvent,new RoutedEventHandler(async (sender,_) =>
                    {
                        if (sender is not Image pageImage || pageImage.Source is not null || pageImage.DataContext is not int n) return;
                        try { var bitmap=await ReadPage(n,Math.Max(400,(int)(dialog.Width*1.5)));
                            if (pageImage.DataContext is int loaded && loaded==n && pageImage.IsLoaded) pageImage.Source=bitmap; }
                        catch(Exception error){footer.Text=error.Message;}
                    }));
                    continuous.ItemTemplate=new DataTemplate {VisualTree=imageFactory};
                    content.Children.Add(continuous);
                    continuous.PreviewMouseWheel += ZoomWheel;
                    continuous.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) =>
                    {
                        if (InContinuous()) UpdatePage(VisiblePage());
                    }));
                    ActionButton("连续滚动", () => { int anchor = page; continuousMode = true; Show(continuous); continuous.ScrollIntoView(anchor); UpdatePage(anchor); return Task.CompletedTask; });
                    await LoadPage(1, singlePage: true);
                    continuousMode = true;
                    Show(continuous);
                }
                else await LoadPage(1);
            }

        }
        dialog.ShowDialog();
        return true;
    }
}
