using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private sealed record PreviewMember(int Id, string Name, long Length, bool IsDirectory, bool HasPreview,
        bool IsArchive, int Pages, string? IncompleteReason)
    {
        public string Size => IsDirectory ? "目录" : Length.ToString("N0") + " B";
        public string Result => IsDirectory ? "" : IncompleteReason ?? "已检测";
    }

    private static bool IsArchive(string name) => Path.GetExtension(name).ToLowerInvariant()
        is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz" or ".tbz2" or ".xz" or ".txz";

    private async Task<bool> ShowFilePreviewAsync(Window owner, string route, string name, int pages, string? warning, string? member = null)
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
                await ShowFilePreviewAsync(dialog, route, row.Name, row.Pages, row.IncompleteReason, child);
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
            var text = new TextBox { Text = await api.GetTextAsync(route + query), IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var find = new TextBox { Width = 130, ToolTip = "查找文字" };
            tools.Children.Add(find);
            ActionButton("查找", () =>
            {
                if (find.Text.Length == 0) return Task.CompletedTask;
                int start = text.SelectionStart + text.SelectionLength;
                int index = text.Text.IndexOf(find.Text, Math.Min(start,text.Text.Length), StringComparison.OrdinalIgnoreCase);
                if (index < 0) index = text.Text.IndexOf(find.Text, StringComparison.OrdinalIgnoreCase);
                if (index < 0) footer.Text = "未找到文字。";
                else { text.Visibility = Visibility.Visible; text.Focus(); text.Select(index,find.Text.Length); text.ScrollToLine(text.GetLineIndexFromCharacterIndex(index)); }
                return Task.CompletedTask;
            });
            var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };

            var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Gainsboro, Visibility = Visibility.Collapsed };
            var content = new Grid(); content.Children.Add(text); content.Children.Add(scroll);
            panel.Children.Add(content);
            text.IsVisibleChanged += (_,_) => { if (text.IsVisible) { foreach (var child in content.Children.OfType<ScrollViewer>()) child.Visibility = Visibility.Collapsed; } };
            if (pages > 0)
            {
                int page = 1;
                var indicator = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,12,0) };
                Button? previous = null, next = null;
                async Task LoadPage(int number)
                {
                    var bytes = await api.GetImageAsync(route + "/" + number + query);
                    using var buffer = new MemoryStream(bytes, false);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = buffer; bitmap.EndInit(); bitmap.Freeze();
                    image.Source = bitmap; page = number;
                    indicator.Text = $"{page} / {pages} 页";
                    if (previous is not null) previous.IsEnabled = page > 1;
                    if (next is not null) next.IsEnabled = page < pages;
                    text.Visibility = Visibility.Collapsed; scroll.Visibility = Visibility.Visible;
                    scroll.ScrollToTop();
                }
                previous = ActionButton("上一页", () => page > 1 ? LoadPage(page - 1) : Task.CompletedTask);
                next = ActionButton("下一页", () => page < pages ? LoadPage(page + 1) : Task.CompletedTask);
                tools.Children.Add(indicator);
                ActionButton("查看页面", () => { text.Visibility = Visibility.Collapsed; scroll.Visibility = Visibility.Visible; return Task.CompletedTask; });
                ActionButton("文字与批注", () => { scroll.Visibility = Visibility.Collapsed; text.Visibility = Visibility.Visible; return Task.CompletedTask; });
                ActionButton("放大", () => { image.Width = Math.Max(100, double.IsNaN(image.Width) ? image.ActualWidth : image.Width) * 1.25; return Task.CompletedTask; });
                ActionButton("缩小", () => { image.Width = Math.Max(100, (double.IsNaN(image.Width) ? image.ActualWidth : image.Width) / 1.25); return Task.CompletedTask; });
                var rotation = new RotateTransform(0);
                image.LayoutTransform = rotation;
                ActionButton("旋转", () => { rotation.Angle = (rotation.Angle+90)%360; return Task.CompletedTask; });
                scroll.PreviewMouseWheel += (_,e) =>
                {
                    if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
                    image.Width = Math.Clamp((double.IsNaN(image.Width) ? image.ActualWidth : image.Width) * (e.Delta>0?1.15:1/1.15),100,12000);
                    e.Handled = true;
                };
                ActionButton("原始大小", () => { if (image.Source is BitmapSource bitmap) image.Width = bitmap.PixelWidth; return Task.CompletedTask; });
                ActionButton("适合窗口", () => { image.Width = Math.Max(100, scroll.ViewportWidth - 16); return Task.CompletedTask; });
                dialog.Loaded += (_,_) => image.Width = Math.Max(100, scroll.ViewportWidth - 16);
                if (pages > 1)
                {
                    var pageSelect = new ComboBox { Width = 72, ItemsSource = Enumerable.Range(1,pages), SelectedIndex = 0,
                        ToolTip = "跳转页面" };
                    tools.Children.Add(pageSelect);
                    pageSelect.SelectionChanged += async (_,_) =>
                    {
                        if (busy || pageSelect.SelectedItem is not int number || number == page) return;
                        busy = true;
                        try { await LoadPage(number); } catch(Exception error) { footer.Text = error.Message; }
                        finally { busy = false; }
                    };
                    var thumbnails = new ListBox { Width = 125, Background = Brushes.WhiteSmoke };
                    var layout = new DockPanel();
                    content.Children.Remove(scroll);
                    DockPanel.SetDock(thumbnails,Dock.Left);
                    layout.Children.Add(thumbnails); layout.Children.Add(scroll);
                    content.Children.Add(layout);
                    layout.Visibility = Visibility.Collapsed;
                    // Load thumbnails only when requested; reuse the actual page images.
                    ActionButton("页面缩略图", async () =>
                    {
                        thumbnails.Visibility = thumbnails.Visibility == Visibility.Visible && thumbnails.Items.Count>0
                            ? Visibility.Collapsed : Visibility.Visible;
                        if (thumbnails.Visibility != Visibility.Visible || thumbnails.Items.Count>0) return;
                        for(int i=1;i<=pages;i++)
                        {
                            var bytes=await api.GetImageAsync(route+"/"+i+query);
                            using var buffer=new MemoryStream(bytes,false);
                            var bmp=new BitmapImage();
                            bmp.BeginInit(); bmp.CacheOption=BitmapCacheOption.OnLoad; bmp.DecodePixelWidth=95; bmp.StreamSource=buffer; bmp.EndInit(); bmp.Freeze();
                            var stack=new StackPanel(); stack.Children.Add(new Image {Source=bmp,Width=95,Stretch=Stretch.Uniform});
                            stack.Children.Add(new TextBlock{Text=$"第 {i} 页",HorizontalAlignment=HorizontalAlignment.Center});
                            thumbnails.Items.Add(new ListBoxItem {Content=stack,Tag=i});
                        }
                    });
                    thumbnails.Visibility=Visibility.Collapsed;
                    thumbnails.SelectionChanged += async (_,_) =>
                    {
                        if (busy || thumbnails.SelectedItem is not ListBoxItem { Tag: int number }) return;
                        busy=true;try{await LoadPage(number);}catch(Exception error){footer.Text=error.Message;}finally{busy=false;}
                    };
                    // The container follows page/text mode.
                    scroll.IsVisibleChanged += (_,_) => { if (scroll.Visibility == Visibility.Visible) layout.Visibility=Visibility.Visible; };
                    text.IsVisibleChanged += (_,_) => { if (text.IsVisible) layout.Visibility=Visibility.Collapsed; };
                    layout.Visibility=Visibility.Visible;
                }
                await LoadPage(1);
            }
        }
        dialog.ShowDialog();
        return true;
    }
}
