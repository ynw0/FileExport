using ImageMagick;
using ImageMagick.Drawing;

namespace FileExport.Server;

// 把源代码排成可翻页的预览图。正文关键词仍按原文检测，不把页面再送去 OCR。
internal static class SourcePreview
{
    private static readonly HashSet<string> CodeFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c", ".h", ".cpp", ".hpp", ".cc", ".hh", ".cs", ".java", ".py", ".js", ".ts", ".jsx", ".tsx", ".css",
        ".go", ".rs", ".rb", ".php", ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1", ".vb",
        ".kt", ".kts", ".swift", ".m", ".mm", ".lua", ".dart", ".scala", ".groovy", ".gradle",
        ".pl", ".pm", ".tcl", ".asm", ".s", ".f", ".f90", ".f95", ".v", ".sv", ".vhd", ".vhdl",
        ".cmake", ".mk", ".psm1", ".psd1", ".hlsl", ".glsl", ".cu", ".cuh", ".r", ".sql"
    };
    private static readonly string[] FontFiles =
    [
        "wqy-microhei.ttc", "NotoSansCJK-Regular.ttc", "NotoSansCJKsc-Regular.otf", "NotoSansSC-Regular.otf",
        "msyh.ttc", "msyh.ttf", "simsun.ttc", "CascadiaMono.ttf", "consola.ttf",
        "DejaVuSansMono.ttf", "LiberationMono-Regular.ttf"
    ];
    private static readonly Lazy<string> FontPath = new(ResolveFont);

    internal static bool IsCode(string extension) => CodeFormats.Contains(extension);

    internal static async Task<int> Render(string text, string fileName, string directory, int maxPages, CancellationToken ct, ScanReport? report)
    {
        const int width = 1240, height = 1754, left = 28, codeLeft = 92, top = 72, lineHeight = 26;
        int rows = Math.Max(1, (height - top - 36) / lineHeight);
        int columns = 96;
        var lines = Paginate(text.Replace("\t", "    "), columns);
        int pages = Math.Max(1, Math.Min(maxPages, (lines.Count + rows - 1) / rows));
        Directory.CreateDirectory(directory);
        string font = FontPath.Value;
        for (int page = 0; page < pages; page++)
        {
            ct.ThrowIfCancellationRequested();
            using var image = new MagickImage(MagickColors.White, (uint)width, (uint)height);
            var draw = new Drawables().Font(font).TextAlignment(TextAlignment.Left);
            draw.FontPointSize(15).FillColor(new MagickColor("#5C6B7A"))
                .Text(left, 42, fileName);
            int start = page * rows;
            for (int row = 0; row < rows && start + row < lines.Count; row++)
            {
                int y = top + row * lineHeight;
                draw.FontPointSize(16).FillColor(new MagickColor("#8AA0B8"))
                    .Text(left, y, (start + row + 1).ToString().PadLeft(4));
                if (lines[start + row].Length > 0)
                    draw.FillColor(new MagickColor("#1C2833")).Text(codeLeft, y, lines[start + row]);
            }
            draw.Draw(image);
            image.Write(Path.Combine(directory, $"{page + 1}.image"), MagickFormat.Png);
            if (report is not null) await report(Math.Min(99, (page + 1) * 100 / pages), $"第 {page + 1}/{pages} 页");
        }
        return pages;
    }

    private static List<string> Paginate(string text, int columns)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length == 0) { lines.Add(""); continue; }
            var current = new System.Text.StringBuilder();
            int width = 0;
            foreach (var character in raw)
            {
                int unit = character > 0x2E7F ? 2 : 1;
                if (width + unit > columns && current.Length > 0)
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    width = 0;
                }
                current.Append(character);
                width += unit;
            }
            lines.Add(current.ToString());
        }
        if (lines.Count == 0) lines.Add("");
        return lines;
    }

    private static string ResolveFont()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { @"C:\Windows\Fonts", "/usr/share/fonts", "/usr/local/share/fonts" })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                if (!found.ContainsKey(name)) found[name] = file;
            }
        }
        foreach (var name in FontFiles)
            if (found.TryGetValue(name, out var path)) return path;
        throw new InvalidOperationException("服务器没有可用于显示代码的字体。");
    }
}
