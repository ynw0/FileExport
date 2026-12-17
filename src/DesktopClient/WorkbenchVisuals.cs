using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace FileExport.DesktopClient;

internal sealed partial class MainWindow
{
    // Desktop navigation follows the existing server role grants; role combinations are additive.
    internal static string[] VisiblePages(bool output, IEnumerable<string> roles)
    {
        var set = roles.ToHashSet(StringComparer.Ordinal);
        var pages = new List<string>();
        if (output)
        {
            if (set.Contains("Applicant")) pages.Add("output");
            if (set.Contains("Admin")) pages.Add("media");
            if (set.Contains("Auditor")) pages.Add("audit");
        }
        else
        {
            if (set.Contains("Applicant")) pages.Add("workbench");
            if (set.Contains("Approver")) pages.Add("reviews");
            if (set.Contains("Auditor")) pages.Add("audit");
            if (set.Contains("Admin")) { pages.Add("accounts"); pages.Add("media-admin"); }
            if (set.Contains("Applicant") || set.Contains("Approver")) pages.Add("notifications");
        }
        return pages.ToArray();
    }

    private static Brush Tone(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    private static FrameworkElement ShieldMark(double size)
    {
        var art = new Grid { Width = 48, Height = 48 };
        art.Children.Add(new Path { Data = Geometry.Parse("M24,2 L44,10 L40,32 L24,46 L8,32 L4,10 Z"),
            Fill = new LinearGradientBrush(Color.FromRgb(47,153,247),Color.FromRgb(17,79,184),45) });
        art.Children.Add(new Path { Data = Geometry.Parse("M24,2 L24,46 L8,32 L4,10 Z"), Fill = Tone("#407ECFEF") });
        art.Children.Add(new Path { Data = Geometry.Parse("M13,23 L21,31 L35,15"), Stroke = Brushes.White,
            StrokeThickness = 4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
        return new Viewbox { Width = size, Height = size, Child = art };
    }
    // Local decorative vector artwork, independent of actual security status.
    private static FrameworkElement SecurityArtwork(double width,double height,bool dark=false)
    {
        var art=new Canvas{Width=400,Height=200,IsHitTestVisible=false};
        void Shape(string geometry,Brush fill,Brush? stroke=null,double thickness=1)
        { art.Children.Add(new Path{Data=Geometry.Parse(geometry),Fill=fill,Stroke=stroke,StrokeThickness=thickness}); }
        Shape("M0,165 C100,104 223,197 400,75 L400,200 L0,200 Z",Tone(dark?"#344C89C6":"#80B9D6FA"));
        Shape("M0,181 C140,126 250,207 400,117 L400,200 L0,200 Z",Tone(dark?"#4668A9DE":"#8FDDEBFC"));
        var orbit=new Ellipse{Width=332,Height=86,Stroke=Tone(dark?"#80D0E9FF":"#CFFFFFFF"),StrokeThickness=2.4,RenderTransform=new RotateTransform(-12,166,43)};
        Canvas.SetLeft(orbit,45);Canvas.SetTop(orbit,83);art.Children.Add(orbit);
        var platform=new Ellipse{Width=240,Height=44,Fill=Tone(dark?"#50314A82":"#406E9DCD")};
        Canvas.SetLeft(platform,101);Canvas.SetTop(platform,157);art.Children.Add(platform);
        Shape("M166,25 L270,12 L315,49 L329,146 L180,165 Z",Tone("#598FCD"),Tone("#A0C6EF"),1.5);
        Shape("M158,20 L265,8 L307,46 L320,140 L172,157 Z",new LinearGradientBrush(Color.FromRgb(232,246,255),Color.FromRgb(139,184,236),35),Brushes.White,1.6);
        Shape("M265,8 L271,51 L307,46 Z",Tone("#83B3E9"),Tone("#D4E6FA"),1.2);
        Shape("M192,60 L252,53 L253,58 L193,65 Z M194,77 L286,66 L287,71 L195,82 Z M196,94 L289,83 L290,88 L197,99 Z M198,111 L265,103 L266,108 L199,116 Z",Tone("#82ABDA"));
        Shape("M109,51 L198,36 L230,64 L245,157 L123,177 Z",Tone("#306FC3"),Tone("#79A8E3"),1.2);
        Shape("M101,46 L191,31 L222,59 L237,151 L115,171 Z",new LinearGradientBrush(Color.FromRgb(212,233,255),Color.FromRgb(76,143,222),45),Tone("#D4E9FF"),1.5);
        Shape("M191,31 L196,64 L222,59 Z",Tone("#6297D7"));
        Shape("M126,78 L190,67 L191,72 L127,83 Z M129,93 L203,80 L204,85 L130,98 Z M132,108 L207,95 L208,100 L133,113 Z",Tone("#B9D9F9"));
        var shield=ShieldMark(88);Canvas.SetLeft(shield,73);Canvas.SetTop(shield,95);art.Children.Add(shield);
        return new Viewbox{Width=width,Height=height,Stretch=Stretch.Uniform,Child=art,IsHitTestVisible=false};
    }

    private static Border WorkbenchBanner(string title,string subtitle)
    {
        var grid=new Grid{Height=84,ClipToBounds=true};
        var art=SecurityArtwork(220,84);
        art.HorizontalAlignment=HorizontalAlignment.Right;art.VerticalAlignment=VerticalAlignment.Center;
        art.Margin=new Thickness(0,0,5,0);grid.Children.Add(art);
        grid.SizeChanged+=(_,_)=>{art.Visibility=grid.ActualWidth>=620?Visibility.Visible:Visibility.Collapsed;};
        var copy=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(18,0,12,0)};
        grid.SizeChanged+=(_,_)=>copy.Margin=new Thickness(18,0,grid.ActualWidth>=620?230:12,0);
        copy.Children.Add(new TextBlock{Text=title,FontSize=23,FontWeight=FontWeights.Bold,Foreground=Brush("Ink")});
        copy.Children.Add(new TextBlock{Text=subtitle,FontSize=12,Foreground=Brush("Muted"),Margin=new Thickness(0,5,0,0),TextWrapping=TextWrapping.Wrap});
        grid.Children.Add(copy);
        return new Border{Background=new LinearGradientBrush(Color.FromRgb(237,245,255),Color.FromRgb(202,222,249),0),
            CornerRadius=new CornerRadius(8),Child=grid,Margin=new Thickness(0,0,0,10)};
    }

    private static FrameworkElement UploadMark()
    {
        var canvas=new Canvas{Width=48,Height=40,IsHitTestVisible=false};
        canvas.Children.Add(new Path{Data=Geometry.Parse("M13,30 C1,30 1,15 11,13 C12,2 30,1 34,13 C47,12 50,30 36,30"),Stroke=Brush("Accent"),StrokeThickness=2.4,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round});
        canvas.Children.Add(new Path{Data=Geometry.Parse("M24,38 L24,16 M15,24 L24,15 L33,24"),Stroke=Brush("Accent"),StrokeThickness=2.4,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,StrokeLineJoin=PenLineJoin.Round});
        return canvas;
    }

    private static FrameworkElement ApprovalTimeline(RequestRow? row)
    {
        var stack=new StackPanel();
        if(row is null){stack.Children.Add(Hint("请选择申请。"));return stack;}
        void Step(string title,string description,string state,bool current=false,bool final=false)
        {
            var grid=new Grid{Margin=new Thickness(0,0,0,2)};
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(22)});
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var marker=new Grid();
            if(!final)marker.Children.Add(new Border{Width=1,Background=Brush("Line"),HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,14,0,0)});
            var dot=new Border{Width=12,Height=12,CornerRadius=new CornerRadius(6),BorderThickness=new Thickness(2),
                BorderBrush=Brush(current?"Accent":"Line"),Background=current?Brush("Accent"):Brush("Surface"),VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,5,0,0)};
            marker.Children.Add(dot);grid.Children.Add(marker);
            var content=new StackPanel{Margin=new Thickness(3,2,0,9)};
            content.Children.Add(new TextBlock{Text=title,FontSize=12,FontWeight=FontWeights.SemiBold,Foreground=Brush("Ink"),TextWrapping=TextWrapping.Wrap});
            content.Children.Add(new TextBlock{Text=description,FontSize=12,Foreground=Brush("Muted"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,0)});
            content.Children.Add(new TextBlock{Text=state,FontSize=11,Foreground=Brush(current?"Accent":"Muted"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,0)});
            Grid.SetColumn(content,1);grid.Children.Add(content);stack.Children.Add(grid);
        }
        Step("申请人",row.Requester,row.Status=="Draft"?"草稿":"创建于 "+row.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),row.Status=="Draft");
        string reviewState=row.Status switch{"Draft"=>"尚未提交","Scanning"=>"等待检测","Review"=>"待审批","Approved" or "Exporting" or "Delivered"=>"审批通过","Rejected"=>"已驳回","Canceled"=>"申请已撤销",_=>row.State};
        Step("审批人",row.Reviewer,reviewState,row.Status=="Review",true);
        if(!string.IsNullOrWhiteSpace(row.Decision))stack.Children.Add(Hint("审批意见："+row.Decision));
        if(row.Signer is not null)stack.Children.Add(Hint($"签名：{row.Signer}  {row.DecidedAt?.ToLocalTime():yyyy-MM-dd HH:mm}"));
        return stack;
    }

    private static Grid FlowStrip(string[] labels, int active, bool terminal = false, bool compact = false)
    {
        var grid=new Grid { Margin=new Thickness(0,compact?2:4,0,compact?4:12), HorizontalAlignment=compact?HorizontalAlignment.Left:HorizontalAlignment.Stretch };
        for(int i=0;i<labels.Length*2-1;i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = i%2==0 ? new GridLength(compact?54:76) : compact ? new GridLength(4) : new GridLength(1,GridUnitType.Star) });
        for(int i=0;i<labels.Length;i++)
        {
            bool done=i<active || terminal;
            bool current=i==active && !terminal;
            var circle=new Border { Width=34, Height=34, CornerRadius=new CornerRadius(17),
                BorderThickness=new Thickness(current?2:1),BorderBrush=current?Tone("#B8D5FF"):Tone("#D6E2EF"),
                Background=done?Tone("#DDF1E6"):current?Brush("Accent"):Tone("#E4EBF4"),
                Child=new TextBlock { Text=done?"✓":(i+1).ToString(), FontWeight=FontWeights.SemiBold,
                    Foreground=done?Brush("Success"):current?Brushes.White:Brush("Muted"), HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center } };
            var item=new StackPanel { HorizontalAlignment=HorizontalAlignment.Center };
            item.Children.Add(circle);
            item.Children.Add(new TextBlock { Text=labels[i], FontSize=11, Margin=new Thickness(0,5,0,0), Foreground=current?Brush("Accent"):Brush("Muted"), HorizontalAlignment=HorizontalAlignment.Center, TextAlignment=TextAlignment.Center, TextWrapping=compact?TextWrapping.Wrap:TextWrapping.NoWrap, MaxWidth=compact?54:double.PositiveInfinity });
            Grid.SetColumn(item,i*2);grid.Children.Add(item);
            if(i<labels.Length-1)
            {
                var line=new Border { Height=2, VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(0,16,0,0), Background=done?Brush("Accent"):Brush("Line") };
                Grid.SetColumn(line,i*2+1);grid.Children.Add(line);
            }
        }
        return grid;
    }

    // Explicit pixel widths prevent WPF star columns from collapsing when a table
    // is first measured inside a nested workbench. Narrow windows scroll instead.
    internal static double[] FitColumnWidths(double available, double[] minimum, double[] weights)
    {
        if(minimum.Length!=weights.Length || weights.Any(w=>w<0))throw new ArgumentException("Invalid column layout");
        double extra=Math.Max(0,available-minimum.Sum()), total=weights.Sum();
        return minimum.Select((m,i)=>m+(total>0?extra*weights[i]/total:0)).ToArray();
    }
    private static void FitTable(DataGrid grid,double[] minimum,double[] weights)
    {
        if(grid.Columns.Count!=minimum.Length)throw new ArgumentException("Column layout mismatch");
        void Resize()
        {
            if(grid.ActualWidth<=0)return;
            var widths=FitColumnWidths(Math.Max(0,grid.ActualWidth-20),minimum,weights);
            for(int i=0;i<widths.Length;i++)
            {
                grid.Columns[i].MinWidth=minimum[i];
                if(!grid.Columns[i].Width.IsAbsolute || Math.Abs(grid.Columns[i].Width.Value-widths[i])>.5)
                    grid.Columns[i].Width=new DataGridLength(widths[i]);
            }
        }
        for(int i=0;i<minimum.Length;i++){grid.Columns[i].MinWidth=minimum[i];grid.Columns[i].Width=minimum[i];}
        grid.SizeChanged+=(_,_)=>Resize();grid.Loaded+=(_,_)=>Resize();
    }

    private static FrameworkElement UserMark()
    {
        var canvas=new Canvas{Width=32,Height=32};
        canvas.Children.Add(new Ellipse{Width=32,Height=32,Fill=Tone("#578AD8")});
        var head=new Ellipse{Width=10,Height=10,Fill=Brushes.White};Canvas.SetLeft(head,11);Canvas.SetTop(head,6);canvas.Children.Add(head);
        var body=new Path{Data=Geometry.Parse("M6,26 C6,15 26,15 26,26 Z"),Fill=Brushes.White};canvas.Children.Add(body);
        return canvas;
    }

    private static FrameworkElement DeviceMark()
    {
        var canvas=new Canvas{Width=62,Height=54};
        var shell=new Rectangle{Width=47,Height=26,RadiusX=5,RadiusY=5,Fill=new LinearGradientBrush(Color.FromRgb(154,174,197),Color.FromRgb(65,86,113),90),Stroke=Tone("#7288A4"),StrokeThickness=1};
        Canvas.SetLeft(shell,7);Canvas.SetTop(shell,19);canvas.Children.Add(shell);
        var plug=new Rectangle{Width=17,Height=20,RadiusX=2,RadiusY=2,Fill=Tone("#C6D6E8"),Stroke=Tone("#8399B4"),StrokeThickness=1};
        Canvas.SetLeft(plug,42);Canvas.SetTop(plug,5);canvas.Children.Add(plug);
        var stripe=new Rectangle{Width=24,Height=4,RadiusX=2,RadiusY=2,Fill=Tone("#DCE8F5")};
        Canvas.SetLeft(stripe,13);Canvas.SetTop(stripe,27);canvas.Children.Add(stripe);
        return new Border{Width=72,Height=64,CornerRadius=new CornerRadius(9),Background=Tone("#E7F1FF"),Child=canvas};
    }

    private static TextBlock SectionTitle(string title)
    {
        // Text remains accessible and selectable; decorative glyphs never carry state.
        return new TextBlock{Text=title,FontSize=16,FontWeight=FontWeights.SemiBold,Foreground=Brush("Ink"),Margin=new Thickness(0,4,0,8)};
    }

    private static Grid SearchField(TextBox input,string placeholder)
    {
        var grid=new Grid{Width=input.Width};
        input.Width=double.NaN;input.Padding=new Thickness(10,7,28,7);
        grid.Children.Add(input);
        var hint=new TextBlock{Text=placeholder,FontSize=12,Foreground=Brush("Muted"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(10,0,24,0),TextTrimming=TextTrimming.CharacterEllipsis,IsHitTestVisible=false};
        var icon=new TextBlock{Text="\uE721",FontFamily=new FontFamily("Segoe MDL2 Assets"),FontSize=14,Foreground=Brush("Muted"),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,9,0),IsHitTestVisible=false};
        grid.Children.Add(hint);grid.Children.Add(icon);
        void Refresh()=>hint.Visibility=input.Text.Length==0&&!input.IsKeyboardFocused?Visibility.Visible:Visibility.Collapsed;
        input.TextChanged+=(_,_)=>Refresh();input.IsKeyboardFocusWithinChanged+=(_,_)=>Refresh();Refresh();
        return grid;
    }

    private static void StatusColumn(DataGrid grid, int index, string property)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty,new CornerRadius(4));
        border.SetValue(Border.PaddingProperty,new Thickness(7,3,7,3));
        border.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Left);
        var style=new Style(typeof(Border));
        style.Setters.Add(new Setter(Border.BackgroundProperty,Tone("#E5EBF4")));
        var text=new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding(property));
        text.SetValue(TextBlock.FontSizeProperty,12d);
        text.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
        text.SetValue(TextBlock.ForegroundProperty,Brush("Ink"));
        border.SetBinding(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding(property));
        foreach(var (value,color) in new[]{("检测中","#DCEAFF"),("检测完成","#DDF1E6"),("审批通过","#DDF1E6"),("已导出","#DDF1E6"),("待审批","#FFF0D6"),("待检测","#FFF0D6"),("检测不完整","#FFF0D6"),("已驳回","#FCE2E3"),("待核对","#FFF0D6")})
        {
            var trigger=new DataTrigger { Binding=new System.Windows.Data.Binding(property),Value=value };
            trigger.Setters.Add(new Setter(Border.BackgroundProperty,Tone(color)));style.Triggers.Add(trigger);
        }
        border.SetValue(FrameworkElement.StyleProperty,style);border.AppendChild(text);
        var previous=grid.Columns[index];grid.Columns.RemoveAt(index);
        grid.Columns.Insert(index,new DataGridTemplateColumn{Header=previous.Header,Width=previous.Width,MinWidth=previous.MinWidth,CellTemplate=new DataTemplate{VisualTree=border},SortMemberPath=property});
    }

    private sealed class ScanRing : Grid
    {
        private readonly Path arc = new() { StrokeThickness=8, StrokeStartLineCap=PenLineCap.Round, StrokeEndLineCap=PenLineCap.Round };
        private readonly TextBlock label = new() { FontSize=21,FontWeight=FontWeights.Bold,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center };
        internal ScanRing()
        {
            Width=88;Height=88;
            Children.Add(new Ellipse { Stroke=Tone("#E2EAF4"),StrokeThickness=8,Margin=new Thickness(4) });
            Children.Add(arc);Children.Add(label);
            Set(0,false);
        }
        internal void Set(double value,bool incomplete)
        {
            value=Math.Clamp(value,0,100);
            arc.Stroke=incomplete?Brush("Warning"):Brush("Accent");
            label.Foreground=Brush("Ink");label.Text=$"{value:0}%";
            if(value<=0){arc.Data=null;return;}
            if(value>=100){arc.Data=new EllipseGeometry(new Point(44,44),36,36);return;}
            double a=value/100*2*Math.PI;
            var figure=new PathFigure { StartPoint=new Point(44,8) };
            figure.Segments.Add(new ArcSegment(new Point(44+36*Math.Sin(a),44-36*Math.Cos(a)),new Size(36,36),0,value>50,SweepDirection.Clockwise,true));
            arc.Data=new PathGeometry(new[]{figure});
        }
    }
}
