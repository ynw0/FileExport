using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace FileExport.DesktopClient;

internal sealed class HitBackground(string[] markers) : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && markers.Any(marker => text.Contains(marker, StringComparison.Ordinal))
            ? Brushes.Gold : Brushes.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

internal sealed class MarkedText : RichTextBox
{
    private readonly List<(int Start, Run Run)> runs = [];
    private readonly string content;
    private int next;
    internal string Text => content;

    internal MarkedText(string source, string[] markers)
    {
        IsReadOnly = true;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        content = source.ReplaceLineEndings("\n");
        FontSize = 16;
        Padding = new Thickness(18, 12, 18, 12);
        var paragraph = new Paragraph { LineHeight = 27 };
        Document = new FlowDocument(paragraph) { PagePadding = new Thickness(10), FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 16 };
        var words = markers.Where(m => m.Length > 0).OrderByDescending(m => m.Length).ToArray();
        int start = 0;
        for (int i = 0; words.Length > 0 && i < content.Length;)
        {
            string? hit = null;
            foreach (var word in words)
            {
                if (!content.AsSpan(i).StartsWith(word, StringComparison.Ordinal)) continue;
                hit = word;
                break;
            }
            if (hit is null) { i++; continue; }
            Add(start, i, false);
            Add(i, i + hit.Length, true);
            i += hit.Length;
            start = i;
        }
        Add(start, content.Length, false);

        void Add(int from, int to, bool marked)
        {
            if (from == to) return;
            var run = new Run(content[from..to]);
            if (marked) { run.Background = Brushes.Gold; run.Foreground = Brushes.Black; }
            paragraph.Inlines.Add(run);
            runs.Add((from, run));
        }
    }

    // 用预览原文的索引跨越高亮片段查找，避免格式标记占用字符位置。
    internal bool FindNext(string query)
    {
        int index = content.IndexOf(query, next, StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return false;
        next = index + query.Length;
        Focus();
        Selection.Select(Position(index), Position(next));
        var bounds = Selection.Start.GetCharacterRect(LogicalDirection.Forward);
        if (!bounds.IsEmpty) ScrollToVerticalOffset(Math.Max(0, VerticalOffset + bounds.Top - 30));
        return true;
    }

    private TextPointer Position(int index)
    {
        var part = runs.Last(run => run.Start <= index);
        return part.Run.ContentStart.GetPositionAtOffset(index - part.Start);
    }
}
