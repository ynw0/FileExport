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
    private static Border WorkbenchBanner(string title, string subtitle)
    {
        var grid = new Grid { Height = 72, ClipToBounds = true };
        var canvas = new Canvas { Width = 355, Height = 90, HorizontalAlignment = HorizontalAlignment.Right, IsHitTestVisible = false };
        canvas.Children.Add(new Path { Data = Geometry.Parse("M0,90 C95,8 189,100 355,16 L355,90 Z"), Fill = Tone("#B8D8F7") });
        var documents = new Canvas { Width = 135, Height = 90 };
        Canvas.SetLeft(documents,190);
        var back = new Rectangle { Width = 84, Height = 76, RadiusX = 7, RadiusY = 7, Fill = Tone("#8EB9EB"), RenderTransform = new RotateTransform(9,42,38) };
        Canvas.SetLeft(back,24); documents.Children.Add(back);
        var front = new Rectangle { Width = 84, Height = 76, RadiusX = 7, RadiusY = 7, Fill = Tone("#E7F2FF"), Stroke = Brushes.White, StrokeThickness = 2, RenderTransform = new RotateTransform(9,42,38) };
        Canvas.SetTop(front,8);documents.Children.Add(front);
        for(int i=0;i<4;i++)
        {
            var rule = new Rectangle { Width=48, Height=4, RadiusX=2, RadiusY=2, Fill=Tone("#8FB7E1"), RenderTransform=new RotateTransform(9) };
            Canvas.SetLeft(rule,17);Canvas.SetTop(rule,27+i*11);documents.Children.Add(rule);
        }
        var shield = ShieldMark(52); Canvas.SetLeft(shield,-23);Canvas.SetTop(shield,29);documents.Children.Add(shield);
        canvas.Children.Add(documents);
        var orbit = new Ellipse { Width=248, Height=37, Stroke=Tone("#CFFFFFFF"), StrokeThickness=2, RenderTransform=new RotateTransform(-8,124,18) };
        Canvas.SetTop(orbit,34);Canvas.SetLeft(orbit,52);canvas.Children.Add(orbit);
        grid.Children.Add(canvas);
        var copy = new StackPanel { VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(18,0,0,0) };
        copy.Children.Add(new TextBlock { Text=title, FontSize=23, FontWeight=FontWeights.Bold, Foreground=Brush("Ink") });
        copy.Children.Add(new TextBlock { Text=subtitle, FontSize=12, Foreground=Brush("Muted"), Margin=new Thickness(0,5,0,0), TextWrapping=TextWrapping.Wrap });
        grid.Children.Add(copy);
        return new Border { Background=new LinearGradientBrush(Color.FromRgb(231,240,253),Color.FromRgb(201,224,250),0),
            CornerRadius=new CornerRadius(8), Child=grid, Margin=new Thickness(0,0,0,10) };
    }

    private static Grid FlowStrip(string[] labels, int active, bool terminal = false)
    {
        var grid=new Grid { Margin=new Thickness(0,4,0,12) };
        for(int i=0;i<labels.Length*2-1;i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = i%2==0 ? new GridLength(84) : new GridLength(1,GridUnitType.Star) });
        for(int i=0;i<labels.Length;i++)
        {
            bool done=i<active || terminal;
            bool current=i==active && !terminal;
            var circle=new Border { Width=30, Height=30, CornerRadius=new CornerRadius(15),
                Background=done?Tone("#DDF1E6"):current?Brush("Accent"):Tone("#E4EBF4"),
                Child=new TextBlock { Text=done?"✓":(i+1).ToString(), FontWeight=FontWeights.SemiBold,
                    Foreground=done?Brush("Success"):current?Brushes.White:Brush("Muted"), HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center } };
            var item=new StackPanel { HorizontalAlignment=HorizontalAlignment.Center };
            item.Children.Add(circle);
            item.Children.Add(new TextBlock { Text=labels[i], FontSize=11, Margin=new Thickness(0,5,0,0), Foreground=current?Brush("Accent"):Brush("Muted"), HorizontalAlignment=HorizontalAlignment.Center });
            Grid.SetColumn(item,i*2);grid.Children.Add(item);
            if(i<labels.Length-1)
            {
                var line=new Border { Height=2, VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(0,14,0,0), Background=done?Brush("Accent"):Brush("Line") };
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

    private static TextBlock SectionTitle(string title,string glyph)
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
