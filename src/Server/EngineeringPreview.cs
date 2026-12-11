using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;

namespace FileExport.Server;

// These formats have usable offline previews, but do not yet provide complete
// inspection coverage. The caller must retain the Incomplete result.
internal static class EngineeringPreview
{
    internal static void InspectOfd(string source, Action<string,string> preview,
        Action<string,string> evidence, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(source);
        if (archive.Entries.Count is 0 or > 1500 ||
            archive.Entries.Any(entry => entry.Length > 80L * 1024 * 1024) ||
            archive.Entries.Sum(entry => entry.Length) > 80L * 1024 * 1024)
            throw new InvalidDataException("OFD 文档包成员数量或解压量超限。");
        var root = archive.GetEntry("OFD.xml") ?? throw new InvalidDataException("OFD 文档包缺少 OFD.xml。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries.OrderBy(entry => entry == root ? 0 : 1))
        {
            ct.ThrowIfCancellationRequested();
            if (!names.Add(entry.FullName) || entry.FullName.Contains('\\') ||
                entry.FullName.StartsWith('/') || entry.FullName.Split('/').Any(part => part is "." or ".."))
                throw new InvalidDataException("OFD 文档包含重复或异常成员路径。");
            evidence(entry.FullName,"OFD 成员名称");
            if (!entry.FullName.EndsWith(".xml",StringComparison.OrdinalIgnoreCase)) continue;
            using var input = entry.Open();
            using var reader = XmlReader.Create(input,new XmlReaderSettings {
                DtdProcessing= DtdProcessing.Prohibit, XmlResolver=null,
                MaxCharactersInDocument=2_000_000
            });
            var xml = XDocument.Load(reader);
            if (entry == root && xml.Root?.Name.LocalName != "OFD")
                throw new InvalidDataException("OFD 文档包根元素无效。");
            if (xml.Root is null) throw new InvalidDataException("OFD XML 内容为空。");
            var text = new StringBuilder();
            foreach (var element in xml.Root.DescendantsAndSelf())
            {
                ct.ThrowIfCancellationRequested();
                foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    evidence(attribute.Value,entry.FullName + " / XML 属性");
                foreach (var node in element.Nodes().OfType<XText>())
                    if (!string.IsNullOrWhiteSpace(node.Value)) text.AppendLine(node.Value);
            }
            // Split text runs on a page may contain a single sensitive word.
            foreach (var textObject in xml.Descendants().Where(element => element.Name.LocalName == "TextObject"))
                evidence(string.Concat(textObject.Descendants().Where(element => element.Name.LocalName == "TextCode").Select(element => element.Value)),
                    entry.FullName + " / 连续文字");
            if (text.Length > 0) preview(text.ToString(),entry.FullName);
        }
    }

    internal static void InspectCadText(string source,string extension,Action<string,string> preview,CancellationToken ct)
    {
        using var input=File.OpenRead(source);
        string text=ContentInspection.ReadText(input,8*1024*1024);
        ct.ThrowIfCancellationRequested();
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("工程模型文本含无法读取的控制字符。");
        bool step=extension is ".step" or ".stp";
        if (step && !text.TrimStart().StartsWith("ISO-10303-21;",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("STEP 文件头无效。");
        preview(text,step?"STEP 原始文本":"IGES 原始文本");
        if (!step) return;
        // Decode standard STEP wide-character escapes. Other code pages and
        // geometry still require a dedicated CAD inspection engine.
        var escapes=new Regex(@"\\X([24])\\([0-9A-Fa-f]+)\\X0\\",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
        foreach (Match match in escapes.Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            byte[] bytes=Convert.FromHexString(match.Groups[2].Value);
            Encoding encoding=match.Groups[1].Value=="2" ?
                new UnicodeEncoding(true,false,true) : new UTF32Encoding(true,false,true);
            preview(encoding.GetString(bytes),"STEP Unicode 字符");
        }
    }

    private readonly record struct Vertex(float X,float Y,float Z)
    {
        internal bool Valid => float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z);
        internal double At(int axis) => axis switch {0=>X,1=>Y,_=>Z};
    }
    private readonly record struct Triangle(Vertex A,Vertex B,Vertex C);
    private const int MaxTriangles=1_000_000;

    internal static int RenderStl(string source,string directory,int maxPages,Action<string,string> preview,CancellationToken ct)
    {
        var triangles=new List<Triangle>();
        using var input=File.OpenRead(source);
        byte[] header=new byte[84];
        int size=input.ReadAtLeast(header,header.Length,throwOnEndOfStream:false);
        uint count=size==84?BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80)):0;
        if (size==84 && 84L+50L*count==input.Length)
        {
            if (count is 0 or > MaxTriangles) throw new InvalidDataException("STL 三角面数量超出预览限制。");
            string label=new string(Encoding.UTF8.GetString(header,0,80).Where(c=>!char.IsControl(c)).ToArray()).Trim();
            if (label.Length>0) preview(label,"STL 二进制文件头");
            var buffer=new byte[50];
            for(uint i=0;i<count;i++)
            {
                if ((i&255)==0) ct.ThrowIfCancellationRequested();
                input.ReadExactly(buffer);
                Add(new Triangle(ReadVertex(buffer,12),ReadVertex(buffer,24),ReadVertex(buffer,36)));
            }
        }
        else
        {
            input.Position=0;
            string text=ContentInspection.ReadText(input,8*1024*1024);
            if (!text.TrimStart().StartsWith("solid",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("STL 文件结构无效。");
            preview(text,"STL ASCII 原始文本");
            using var reader=new StringReader(text);
            var vertices=new List<Vertex>(3);
            bool inside=false, ended=false;
            while(reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                var fields=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
                if(fields.Length==0) continue;
                switch(fields[0].ToLowerInvariant())
                {
                    case "facet":
                        if(inside || ended) throw new InvalidDataException("STL 面片结构无效。");
                        inside=true;vertices.Clear();break;
                    case "vertex":
                        if(!inside || fields.Length!=4 || vertices.Count>=3 ||
                           !float.TryParse(fields[1],NumberStyles.Float,CultureInfo.InvariantCulture,out float x) ||
                           !float.TryParse(fields[2],NumberStyles.Float,CultureInfo.InvariantCulture,out float y) ||
                           !float.TryParse(fields[3],NumberStyles.Float,CultureInfo.InvariantCulture,out float z))
                            throw new InvalidDataException("STL 顶点坐标无效。");
                        vertices.Add(new(x,y,z));break;
                    case "endfacet":
                        if(!inside || vertices.Count!=3) throw new InvalidDataException("STL 面片顶点数量无效。");
                        Add(new Triangle(vertices[0],vertices[1],vertices[2]));inside=false;break;
                    case "endsolid":
                        if(inside) throw new InvalidDataException("STL 面片未结束。");
                        ended=true;break;
                }
            }
            if(inside || !ended) throw new InvalidDataException("STL 文件未完整结束。");
        }
        if(triangles.Count==0) throw new InvalidDataException("STL 文件没有有效三角面。");
        double[] min=[double.PositiveInfinity,double.PositiveInfinity,double.PositiveInfinity];
        double[] max=[double.NegativeInfinity,double.NegativeInfinity,double.NegativeInfinity];
        foreach(var triangle in triangles)
        {
            Bounds(triangle.A);Bounds(triangle.B);Bounds(triangle.C);
        }
        int pages=Math.Min(3,maxPages);
        int step=Math.Max(1,(triangles.Count+9999)/10000);
        preview(FormattableString.Invariant($"三角面数量：{triangles.Count:N0}\nX 范围：{min[0]:G6} 至 {max[0]:G6}\nY 范围：{min[1]:G6} 至 {max[1]:G6}\nZ 范围：{min[2]:G6} 至 {max[2]:G6}\n坐标使用原文件单位，STL 本身不指定长度单位。\n预览依次为 XY、XZ、YZ 正交投影，当前显示 {pages} 个视图。")+
            (step>1?"\n三角面过多，投影使用均匀抽样，仅供查看模型轮廓。":""),"STL 模型概览");
        Directory.CreateDirectory(directory);
        (int A,int B)[] axes=[(0,1),(0,2),(1,2)];
        for(int page=0;page<pages;page++)
            RenderProjection(triangles,min,max,axes[page].A,axes[page].B,step,Path.Combine(directory,$"{page+1}.image"),ct);
        return pages;

        void Add(Triangle t)
        {
            if(!t.A.Valid || !t.B.Valid || !t.C.Valid || triangles.Count>=MaxTriangles)
                throw new InvalidDataException("STL 坐标无效或三角面数量超限。");
            triangles.Add(t);
        }
        void Bounds(Vertex v)
        {
            for(int axis=0;axis<3;axis++)
            { min[axis]=Math.Min(min[axis],v.At(axis));max[axis]=Math.Max(max[axis],v.At(axis)); }
        }
    }

    private static Vertex ReadVertex(byte[] bytes,int offset) => new(
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset,4)),
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset+4,4)),
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset+8,4)));

    private static void RenderProjection(List<Triangle> triangles,double[] min,double[] max,int a,int b,
        int step,string path,CancellationToken ct)
    {
        const int width=800,height=600,padding=28;
        var header=Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        var pixels=new byte[header.Length+width*height*3];
        Array.Fill(pixels,(byte)255);
        header.CopyTo(pixels,0);
        double spanA=max[a]-min[a],spanB=max[b]-min[b];
        double scale=Math.Min((width-padding*2)/Math.Max(spanA,1e-30),(height-padding*2)/Math.Max(spanB,1e-30));
        (int X,int Y) Point(Vertex v) =>
            ((int)Math.Round(width/2d+(v.At(a)-(min[a]+max[a])/2)*scale),
             (int)Math.Round(height/2d-(v.At(b)-(min[b]+max[b])/2)*scale));
        for(int i=0;i<triangles.Count;i+=step)
        {
            if((i&127)==0) ct.ThrowIfCancellationRequested();
            var t=triangles[i];var x=Point(t.A);var y=Point(t.B);var z=Point(t.C);
            Line(x,y);Line(y,z);Line(z,x);
        }
        using var image=new MagickImage(pixels);
        image.Write(path,MagickFormat.Png);
        void Line((int X,int Y) start,(int X,int Y) end)
        {
            int x=start.X,y=start.Y,dx=Math.Abs(end.X-x),dy=-Math.Abs(end.Y-y);
            int sx=x<end.X?1:-1,sy=y<end.Y?1:-1,error=dx+dy;
            while(true)
            {
                if(x>=0 && x<width && y>=0 && y<height)
                {
                    int index=header.Length+(y*width+x)*3;
                    pixels[index]=39;pixels[index+1]=65;pixels[index+2]=78;
                }
                if(x==end.X && y==end.Y) break;
                int twice=2*error;
                if(twice>=dy){error+=dy;x+=sx;}
                if(twice<=dx){error+=dx;y+=sy;}
            }
        }
    }
}
