using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace FileExport.Server;

internal static class PdfInspection
{
    internal static string? Read(string source, Action<string, string> collect, CancellationToken ct)
    {
        using var document = PdfDocument.Open(source);
        if (document.IsEncrypted) throw new InvalidDataException("PDF 已加密。");
        if (document.NumberOfPages is < 1 or > 128) throw new InvalidDataException("PDF 页数超限。");
        var keys = document.Structure.Catalog.CatalogDictionary.Data;
        string? incomplete = new[] { "Names", "OpenAction", "AA", "AF", "OCProperties", "AcroForm" }.Any(keys.ContainsKey)
            ? "PDF 交互内容按静态页面及可提取字段检查。" : null;

        var info = document.Information;
        collect(string.Join("\n", info.Title, info.Author, info.Subject, info.Keywords, info.Creator, info.Producer), "PDF 文档属性");
        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            if (page.Width is <= 0 or > 1500 || page.Height is <= 0 or > 1500)
                throw new InvalidDataException("PDF 页面尺寸超限。");
            try
            {
                collect(ContentOrderTextExtractor.GetText(page), $"第 {page.Number} 页（原文）");
                if (page.Dictionary.Data.ContainsKey("AA") || page.Dictionary.Data.ContainsKey("AF"))
                    incomplete ??= "PDF 页面含未检查的附加内容。";
                foreach (var note in page.GetAnnotations())
                {
                    incomplete ??= "PDF 批注按页面外观及可提取文本检查。";
                    if (!string.IsNullOrWhiteSpace(note.Content)) collect(note.Content, $"第 {page.Number} 页批注");
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                incomplete = $"第 {page.Number} 页的文本或批注无法完整读取。";
            }
        }
        if (!keys.ContainsKey("AcroForm")) return incomplete;
        try
        {
            // 批注弹窗及表单值可能没有可见外观，以文本供审批人核对。
            if (document.TryGetForm(out var form))
            {
                foreach (var field in form.GetFields())
                {
                    ct.ThrowIfCancellationRequested();
                    var value = field switch
                    {
                        AcroTextField input => input.Value,
                        AcroComboBoxField combo => string.Join("、", combo.SelectedOptions),
                        AcroListBoxField list => string.Join("、", list.SelectedOptions),
                        AcroCheckboxField check => check.CurrentValue?.Data,
                        AcroRadioButtonField radio => radio.CurrentValue?.Data,
                        _ => null
                    };
                    collect($"{field.Information.PartialName} {value}".Trim(), "PDF 表单字段");
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            incomplete = "PDF 表单字段无法完整读取。";
        }
        return incomplete;
    }
}
