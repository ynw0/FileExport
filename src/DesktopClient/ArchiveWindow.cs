using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    private sealed record ArchiveMember(int Id, string Name, bool Directory, int Pages, bool HasPreview, string? Reason);

    private async Task ShowArchiveAsync(string path, string name)
    {
        var members = await api.GetAsync<ArchiveMember[]>(path + "/members/");
        var tree = new TreeView();
        var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            var parts = member.Name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var items = tree.Items;
            var prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                if (i == parts.Length - 1 && !member.Directory)
                {
                    items.Add(new TreeViewItem { Header = parts[i], Tag = member });
                    break;
                }
                prefix += "/" + parts[i];
                if (!folders.TryGetValue(prefix, out var folder))
                {
                    folder = new TreeViewItem { Header = parts[i] };
                    folders.Add(prefix, folder);
                    items.Add(folder);
                }
                items = folder.Items;
            }
        }
        var open = new Button { Content = "查看文件", IsEnabled = false };
        var info = Hint("");
        var layout = new DockPanel { Margin = new Thickness(10) };
        var footer = Row(open, info);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer); layout.Children.Add(tree);
        var window = new Window
        {
            Title = name, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(760, SystemParameters.WorkArea.Width), Height = Math.Min(620, SystemParameters.WorkArea.Height),
            Content = layout
        };
        tree.SelectedItemChanged += (_, _) =>
        {
            var item = (tree.SelectedItem as TreeViewItem)?.Tag as ArchiveMember;
            open.IsEnabled = item?.HasPreview == true;
            info.Text = item?.Reason ?? "";
        };
        async Task OpenSelectedAsync()
        {
            if (!tree.IsEnabled || (tree.SelectedItem as TreeViewItem)?.Tag is not ArchiveMember { HasPreview: true } item) return;
            tree.IsEnabled = open.IsEnabled = false;
            try { await ShowPreviewAsync(window, $"{path}/members/{item.Id}/preview", item.Name, item.Pages); }
            catch (Exception error) { info.Text = error.Message; }
            finally { tree.IsEnabled = open.IsEnabled = true; }
        }
        open.Click += async (_, _) => await OpenSelectedAsync();
        tree.MouseDoubleClick += async (_, _) => await OpenSelectedAsync();
        tree.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await OpenSelectedAsync(); }
        };
        window.ShowDialog();
    }
}
