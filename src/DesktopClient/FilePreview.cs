using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private async Task ShowFilePreviewAsync(Guid requestId, FileRow file)
    {
        string path = $"reviews/{requestId:D}/files/{file.Id:D}";
        if (file.HasMembers) await ShowArchiveAsync(path, file.Name);
        else await ShowPreviewAsync(this, path + "/preview", file.Name, file.PreviewPages);
    }

    private async Task ShowPreviewAsync(Window owner, string path, string name, int pageCount)
    {
        var text = new TextBox
        {
            Text = await api.GetTextAsync(path), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var window = new Window
        {
            Owner = owner, Title = name, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(1000, SystemParameters.WorkArea.Width), Height = Math.Min(800, SystemParameters.WorkArea.Height)
        };
        if (pageCount > 0)
        {
            var image = new Image { Stretch = Stretch.Uniform };
            var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var fullSize = new CheckBox { Content = "原始大小", VerticalAlignment = VerticalAlignment.Center };
            void SetSize(bool original)
            {
                image.Stretch = original ? Stretch.None : Stretch.Uniform;
                scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility =
                    original ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            }
            fullSize.Checked += (_, _) => SetSize(true);
            fullSize.Unchecked += (_, _) => SetSize(false);
            var previous = new Button { Content = "上一页" };
            var next = new Button { Content = "下一页" };
            var indicator = Hint("");
            int current = 0;
            async Task LoadPageAsync(int number)
            {
                previous.IsEnabled = next.IsEnabled = false;
                try
                {
                    var bytes = await api.GetImageAsync($"{path}/{number}");
                    using var stream = new MemoryStream(bytes, writable: false);
                    var page = new BitmapImage();
                    page.BeginInit(); page.CacheOption = BitmapCacheOption.OnLoad;
                    page.StreamSource = stream; page.EndInit();
                    image.Source = page;
                    scroll.ScrollToTop();
                    current = number;
                    indicator.Text = $"{number} / {pageCount} 页";
                }
                catch (Exception error) { indicator.Text = error.Message; }
                finally
                {
                    previous.IsEnabled = current > 1;
                    next.IsEnabled = current < pageCount;
                }
            }
            previous.Click += async (_, _) => await LoadPageAsync(current - 1);
            next.Click += async (_, _) => await LoadPageAsync(current + 1);
            var toolbar = Row(previous, indicator, next, fullSize);
            var pages = new DockPanel();
            DockPanel.SetDock(toolbar, Dock.Top);
            pages.Children.Add(toolbar); pages.Children.Add(scroll);
            // 批注正文和表单文本可独立于打印页面查看。
            var tabs = new TabControl();
            tabs.Items.Add(new TabItem { Header = "页面", Content = pages });
            tabs.Items.Add(new TabItem { Header = "提取文本", Content = text });
            window.Content = tabs;
            window.Loaded += async (_, _) => await LoadPageAsync(1);
        }
        else window.Content = text;
        window.ShowDialog();
    }
}
