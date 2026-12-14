using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private sealed record PreviewMember(int Id, string Name, long Length, bool IsDirectory, bool HasPreview,
        bool IsArchive, int Pages, string? IncompleteReason, string[]? Markers)
    {
        public string Size => IsDirectory ? "目录" : Length.ToString("N0") + " B";
        public string Result => IsDirectory ? "" : IncompleteReason ?? "已检测";
    }

    private sealed record PreviewSheet(string Name,bool Hidden,string[] Columns,string[][] Rows,bool Truncated)
    {
        public string DisplayName=>Hidden?Name+"（隐藏）":Name;
    }
    private sealed record PreviewWorkbook(PreviewSheet[] Sheets);
    private static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant()
        is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz" or ".tbz2" or ".xz" or ".txz";

    private async Task<bool> ShowFilePreviewAsync(Window owner, string route, string name, int pages, string? warning, string[] markers, string? member = null)
    {
        string query = member is null ? "" : "?member=" + Uri.EscapeDataString(member);
        var dialog = new Window { Owner = owner, Title = name + " — 文件预览", Width = Math.Min(1080, SystemParameters.WorkArea.Width), Height = Math.Min(760, SystemParameters.WorkArea.Height),
            MinWidth = 620, MinHeight = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin = new Thickness(12) };
        dialog.Content = panel;
        var footer = Hint(warning ?? "");
        DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        var tools = new WrapPanel { Margin = new Thickness(0,0,0,8) };
        DockPanel.SetDock(tools, Dock.Top); panel.Children.Add(tools);
        bool busy = false;
        Button ActionButton(string caption, Func<Task> action)
        {
            var button = new Button { Content = caption, Margin = new Thickness(0,3,8,3) };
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
                        items.Add(new TreeViewItem { Header = parts[i] + "    " + entry.Size + (entry.IncompleteReason is null ? "" : "    检测未完成"), Tag = entry, ToolTip = entry.Name + "\n" + entry.Result });
                        break;
                    }
                    prefix += "/" + parts[i];
                    if (!folders.TryGetValue(prefix, out var folder))
                    {
                        folder = new TreeViewItem { Header = parts[i], IsExpanded = i == 0 };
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
                await ShowFilePreviewAsync(dialog, route, row.Name, row.Pages, row.IncompleteReason, row.Markers ?? markers, child);
            }
            var open = ActionButton("打开", OpenSelected);
            open.IsEnabled = false;
            tree.SelectedItemChanged += (_,_) =>
            {
                var node = tree.SelectedItem as TreeViewItem;
                var row = node?.Tag as PreviewMember;
                open.IsEnabled = node is not null && (row is null || row.HasPreview);
                footer.Text = row is null ? warning ?? "" : row.Name + "    " + row.Size + "    " + row.Result;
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
            var text = new MarkedText(await api.GetTextAsync(route + query), markers);
            var content = new Grid();
            panel.Children.Add(content);
            content.Children.Add(text);
            void Show(FrameworkElement control)
            {
                foreach (UIElement child in content.Children)
                    child.Visibility = ReferenceEquals(child,control)?Visibility.Visible:Visibility.Collapsed;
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
            ActionButton("查找", Find);
            find.KeyDown += (_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){_ = Find();e.Handled=true;}};
            if (pages > 0)
            {
                int page = 1;
                var indicator = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,12,0) };
                var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
                var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Gainsboro };
                var layout = new DockPanel();
                content.Children.Add(layout);
                var thumbnails = new ListBox { Width = 125, Background = Brushes.WhiteSmoke, Visibility = Visibility.Collapsed };
                DockPanel.SetDock(thumbnails,Dock.Left);
                layout.Children.Add(thumbnails);
                layout.Children.Add(scroll);
                Button? previous = null, next = null;
                ComboBox? pageSelect = null;
                bool updatingPage = false;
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
                async Task LoadPage(int number)
                {
                    var bitmap = await ReadPage(number);
                    image.Source = bitmap; page = number;
                    indicator.Text = $"{page} / {pages} 页";
                    if (previous is not null) previous.IsEnabled = page > 1;
                    if (next is not null) next.IsEnabled = page < pages;
                    updatingPage=true;
                    try { if (pageSelect is not null) pageSelect.SelectedItem=page; }
                    finally { updatingPage=false; }
                    Show(layout);
                    scroll.ScrollToTop();
                }
                previous = ActionButton("上一页", () => page > 1 ? LoadPage(page - 1) : Task.CompletedTask);
                next = ActionButton("下一页", () => page < pages ? LoadPage(page + 1) : Task.CompletedTask);
                tools.Children.Add(indicator);
                ActionButton("查看页面", () => { Show(layout); return Task.CompletedTask; });
                ActionButton("文字与批注", () => { Show(text); return Task.CompletedTask; });
                void Zoom(double scale) { Show(layout); image.Width = Math.Clamp((double.IsNaN(image.Width) ? Math.Max(100,image.ActualWidth) : image.Width)*scale,100,12000); }
                ActionButton("放大", () => { Zoom(1.25); return Task.CompletedTask; });
                ActionButton("缩小", () => { Zoom(0.8); return Task.CompletedTask; });
                var rotation = new RotateTransform(0);
                image.LayoutTransform = rotation;
                ActionButton("旋转", () => { Show(layout); rotation.Angle = (rotation.Angle+90)%360; return Task.CompletedTask; });
                scroll.PreviewMouseWheel += (_,e) =>
                {
                    if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
                    Zoom(e.Delta>0?1.15:1/1.15); e.Handled = true;
                };
                ActionButton("原始大小", () => { Show(layout); if (image.Source is BitmapSource bitmap) image.Width = bitmap.PixelWidth; return Task.CompletedTask; });
                ActionButton("适合窗口", () => { Show(layout); image.Width = Math.Max(100, scroll.ViewportWidth - 16); return Task.CompletedTask; });
                dialog.Loaded += (_,_) => image.Width = Math.Max(100, scroll.ViewportWidth - 16);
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
                        Show(layout);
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
                    var continuous=new ListBox { ItemsSource=Enumerable.Range(1,pages), Background=Brushes.Gainsboro,
                        HorizontalContentAlignment=HorizontalAlignment.Center, SelectionMode=SelectionMode.Single };
                    ScrollViewer.SetCanContentScroll(continuous,true);
                    VirtualizingPanel.SetIsVirtualizing(continuous,true);
                    VirtualizingPanel.SetVirtualizationMode(continuous,VirtualizationMode.Standard);
                    VirtualizingPanel.SetScrollUnit(continuous,ScrollUnit.Pixel);
                    var imageFactory=new FrameworkElementFactory(typeof(Image));
                    imageFactory.SetValue(Image.StretchProperty,Stretch.Uniform);
                    imageFactory.SetValue(FrameworkElement.WidthProperty,Math.Max(300,dialog.Width-100));
                    imageFactory.SetValue(FrameworkElement.MinHeightProperty,100d);
                    imageFactory.SetValue(FrameworkElement.MarginProperty,new Thickness(0,5,0,5));
                    imageFactory.AddHandler(FrameworkElement.LoadedEvent,new RoutedEventHandler(async (sender,_) =>
                    {
                        if (sender is not Image pageImage || pageImage.Source is not null || pageImage.DataContext is not int n) return;
                        try { var bitmap=await ReadPage(n,Math.Max(400,(int)(dialog.Width*1.5)));
                            if (pageImage.DataContext is int loaded && loaded==n && pageImage.IsLoaded) pageImage.Source=bitmap; }
                        catch(Exception error){footer.Text=error.Message;}
                    }));
                    continuous.ItemTemplate=new DataTemplate {VisualTree=imageFactory};
                    content.Children.Add(continuous);
                    ActionButton("连续滚动", () => { Show(continuous);continuous.ScrollIntoView(page);return Task.CompletedTask; });
                }
                await LoadPage(1);
            }

        }
        dialog.ShowDialog();
        return true;
    }
}
