using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.VisualBasic.FileIO;

namespace FileExport.Server;

internal sealed record SheetPreview(string Name, bool Hidden, string[] Columns, string[][] Rows, bool Truncated);
internal sealed record WorkbookView(SheetPreview[] Sheets);

internal static class WorkbookPreview
{
    private const int MaxRows=2000, MaxColumns=128, MaxCells=200_000, MaxCharacters=1_000_000;
    internal static string PathFor(string directory)=>Path.Combine(directory,"sheets.json");
    internal static void WriteExcel(string source,string directory)
    {
        using var book=new XLWorkbook(source);
        var sheets=new List<SheetPreview>();
        int cells=0,characters=0;
        foreach(var sheet in book.Worksheets)
        {
            int lastRow=sheet.LastRowUsed()?.RowNumber()??0;
            int lastColumn=sheet.LastColumnUsed()?.ColumnNumber()??0;
            int columns=Math.Min(lastColumn,MaxColumns);
            var rows=new List<string[]>();
            bool truncated=lastRow>MaxRows||lastColumn>columns;
            for(int row=1;row<=Math.Min(lastRow,MaxRows)&&columns>0;row++)
            {
                if(cells+columns>MaxCells||characters>=MaxCharacters){truncated=true;break;}
                var values=new string[columns+1];values[0]=row.ToString(CultureInfo.InvariantCulture);
                for(int col=1;col<=columns;col++)
                {
                    var cell=sheet.Cell(row,col);
                    var value=cell.HasFormula?cell.CachedValue.ToString(CultureInfo.InvariantCulture):cell.GetFormattedString(CultureInfo.InvariantCulture);
                    if(value.Length>4096){value=value[..4096];truncated=true;}
                    if(characters+value.Length>MaxCharacters){value="";truncated=true;}
                    values[col]=value;characters+=value.Length;
                }
                rows.Add(values);cells+=columns;
            }
            sheets.Add(new(sheet.Name,sheet.Visibility!=XLWorksheetVisibility.Visible,Columns(columns),rows.ToArray(),truncated));
        }
        Write(directory,sheets);
    }

    internal static void WriteDelimited(string source,string extension,string directory)
    {
        using var stream=File.OpenRead(source);
        using var parser=new TextFieldParser(new StringReader(ContentInspection.ReadText(stream,8*1024*1024)));
        parser.TextFieldType=FieldType.Delimited;
        parser.SetDelimiters(extension==".tsv"?"\t":",");
        parser.HasFieldsEnclosedInQuotes=true;
        var rows=new List<string[]>();int max=0,cells=0,characters=0;bool truncated=false;
        while(!parser.EndOfData)
        {
            if(rows.Count>=MaxRows||cells>=MaxCells||characters>=MaxCharacters){truncated=true;break;}
            var values=parser.ReadFields()??[];
            if(values.Length>MaxColumns){values=values.Take(MaxColumns).ToArray();truncated=true;}
            max=Math.Max(max,values.Length);
            for(int i=0;i<values.Length;i++)
            {
                if(values[i].Length>4096){values[i]=values[i][..4096];truncated=true;}
                if(characters+values[i].Length>MaxCharacters){values[i]="";truncated=true;}
                characters+=values[i].Length;
            }
            cells+=values.Length;rows.Add(values.Prepend((rows.Count+1).ToString(CultureInfo.InvariantCulture)).ToArray());
        }
        Write(directory,[new("表格",false,Columns(max),rows.ToArray(),truncated)]);
    }
    private static string[] Columns(int n)=>Enumerable.Range(1,n).Select(i=>
    {
        string value="";while(i>0){i--;value=(char)('A'+i%26)+value;i/=26;}return value;
    }).Prepend("行号").ToArray();

    private static void Write(string directory,List<SheetPreview> sheets)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(PathFor(directory),JsonSerializer.Serialize(new WorkbookView(sheets.ToArray()),new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
