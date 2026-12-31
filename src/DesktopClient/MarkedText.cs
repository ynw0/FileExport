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
    private readonly (int Start, int Length)[] hits;
    private readonly List<Run> markedRuns = [];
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
        hits = MainWindow.FindPreviewMatches(content, markers).Spans;
        int start = 0;
        foreach (var hit in hits)
        {
            Add(start, hit.Start, false);
            Add(hit.Start, hit.Start + hit.Length, true);
            start = hit.Start + hit.Length;
        }
        Add(start, content.Length, false);

        void Add(int from, int to, bool marked)
        {
            if (from == to) return;
            var run = new Run(content[from..to]);
            if (marked) { markedRuns.Add(run); run.Background = Brushes.Gold; run.Foreground = Brushes.Black; }
            paragraph.Inlines.Add(run);
            runs.Add((from, run));
        }
    }

    internal int HitCount => hits.Length;

    internal void SetHighlight(bool enabled)
    {
        foreach (var run in markedRuns)
        {
            run.Background = enabled ? Brushes.Gold : null;
            run.Foreground = enabled ? Brushes.Black : null;
        }
    }

    internal bool SelectHit(int index)
    {
        if (index < 0 || index >= hits.Length) return false;
        var hit = hits[index];
        SelectRange(hit.Start, hit.Length);
        return true;
    }

    // 用预览原文的索引跨越高亮片段查找，避免格式标记占用字符位置。
    internal bool FindNext(string query)
    {
        if (string.IsNullOrEmpty(query)) return false;
        int index = content.IndexOf(query, next, StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = content.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return false;
        next = index + query.Length;
        SelectRange(index, query.Length);
        return true;
    }

    private void SelectRange(int index, int length)
    {
        Focus();
        Selection.Select(Position(index), Position(index + length));
        UpdateLayout();
        var bounds = Selection.Start.GetCharacterRect(LogicalDirection.Forward);
        if (!bounds.IsEmpty) ScrollToVerticalOffset(Math.Max(0, VerticalOffset + bounds.Top - 30));
    }

    private TextPointer Position(int index)
    {
        var part = runs.Last(run => run.Start <= index);
        return part.Run.ContentStart.GetPositionAtOffset(index - part.Start);
    }
}
