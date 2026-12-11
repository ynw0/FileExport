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
        is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".tgz";

    private async Task<bool> ShowFilePreviewAsync(Window owner, string route, string name, int pages, string? warning, string? member = null)
    {
        string query = member is null ? "" : "?member=" + Uri.EscapeDataString(member);
        var dialog = new Window { Owner = owner, Title = name + " — 文件预览", Width = 1080, Height = 760,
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
            var table = Table(("文件名或目录", "Name"), ("大小", "Size"), ("检测结果", "Result"));
            table.Columns[0].Width = new DataGridLength(3, DataGridLengthUnitType.Star);
            table.Columns[1].Width = new DataGridLength(120);
            table.Columns[2].Width = new DataGridLength(2, DataGridLengthUnitType.Star);
            table.MinHeight = 0; table.MaxHeight = double.PositiveInfinity;
            string folder = "";
            string Normalize(string path) => path.Replace('\\','/').Trim('/');
            var location = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8,0,0,0) };
            Button? open = null, up = null;
            void Refresh()
            {
                var rows = new List<PreviewMember>();
                var directories = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    var path = Normalize(entry.Name);
                    if (!path.StartsWith(folder, StringComparison.Ordinal) || path.Length <= folder.Length) continue;
                    var rest = path[folder.Length..];
                    int separator = rest.IndexOf('/');
                    if (separator >= 0 || entry.IsDirectory)
                    {
                        string segment = separator >= 0 ? rest[..separator] : rest;
                        if (directories.Add(segment))
                            rows.Add(new(-1,segment,0,true,false,false,0,null));
                    }
                    else rows.Add(entry with { Name = rest });
                }
                table.ItemsSource = rows.OrderByDescending(r => r.IsDirectory).ThenBy(r => r.Name).ToArray();
                location.Text = "/" + folder;
                if (up is not null) up.IsEnabled = folder.Length != 0;
                if (open is not null) open.IsEnabled = false;
            }
            async Task OpenSelected()
            {
                if (table.SelectedItem is not PreviewMember row) return;
                if (row.IsDirectory) { folder += row.Name + "/"; Refresh(); return; }
                if (!row.HasPreview) { footer.Text = row.IncompleteReason ?? "当前格式无法预览。"; return; }
                var child = (member is null ? "" : member + ".") + row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await ShowFilePreviewAsync(dialog, route, row.Name, row.Pages, row.IncompleteReason, child);
            }
            open = ActionButton("打开", OpenSelected);
            up = ActionButton("上一级", () =>
            {
                var parent = folder.TrimEnd('/');
                int slash = parent.LastIndexOf('/');
                folder = slash < 0 ? "" : parent[..(slash + 1)];
                Refresh(); return Task.CompletedTask;
            });
            tools.Children.Add(location);
            table.SelectionChanged += (_,_) => { open.IsEnabled = table.SelectedItem is PreviewMember r && (r.IsDirectory || r.HasPreview);
                footer.Text = (table.SelectedItem as PreviewMember)?.IncompleteReason ?? warning ?? ""; };
            table.MouseDoubleClick += (_,_) => { if (open.IsEnabled) open.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); };
            panel.Children.Add(table); Refresh();
        }
        else
        {
            var text = new TextBox { Text = await api.GetTextAsync(route + query), IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
            var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Gainsboro, Visibility = Visibility.Collapsed };
            var content = new Grid(); content.Children.Add(text); content.Children.Add(scroll);
            panel.Children.Add(content);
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
                ActionButton("适合窗口", () => { image.Width = Math.Max(100, scroll.ViewportWidth - 16); return Task.CompletedTask; });
                dialog.Loaded += (_,_) => image.Width = Math.Max(100, scroll.ViewportWidth - 16);
                await LoadPage(1);
            }
        }
        dialog.ShowDialog();
        return true;
    }
}
