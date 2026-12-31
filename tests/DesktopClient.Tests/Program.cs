using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FileExport.DesktopClient;
using FileExport.MediaPolicy;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DesktopClient;component/Theme.xaml", UriKind.Relative)
        });
        bool capture = Environment.GetEnvironmentVariable("FILEEXPORT_UI_PREVIEW") == "1";
        if (capture) System.IO.Directory.CreateDirectory("ui-previews");
        if (capture)
        using (var loginGateway = new Gateway(new Uri("https://localhost:7443/")))
        {
            var login = new MainWindow(loginGateway);
            SaveImage((FrameworkElement)login.Content, "desktop-login");
        }
        for(int mask=0;mask<16;mask++)
        {
            var names=new[]{"Applicant","Approver","Auditor","Admin"};
            var roles=names.Where((_,i)=>(mask&(1<<i))!=0).ToArray();
            var expected=new List<string>();
            if((mask&1)!=0){expected.Add("workbench");expected.Add("output");}
            if((mask&2)!=0)expected.Add("reviews");
            if((mask&4)!=0)expected.Add("audit");
            if((mask&8)!=0){expected.Add("accounts");expected.Add("media-admin");expected.Add("media");}
            if((mask&3)!=0)expected.Add("notifications");
            Assert(MainWindow.VisiblePages(roles).SequenceEqual(expected),"Role navigation mask "+mask);
        }
        var fitted=MainWindow.FitColumnWidths(900,[150,120,80],[0,1,2]);
        Assert(Math.Abs(fitted.Sum()-900)<.01 && fitted[0]==150 && fitted[2]>fitted[1],"Table fills viewport and reserves ID width");
        var narrow=MainWindow.FitColumnWidths(240,[150,120,80],[0,1,2]);
        Assert(narrow.SequenceEqual(new double[]{150,120,80}),"Narrow table keeps readable minimum widths");
        var actual = new MainWindow.BindingCandidateRow(new BindingCandidate(
            @"USB\VID_3535&PID_6300\819F32A7C030E663", "819F32A7C030E663", "test", "USB Mass Storage Device", 0, true));
        Assert(actual.Vid == "3535" && actual.Pid == "6300", "Hardware ID parsing");
        Assert(actual.Capacity == "尚未读取" && actual.Details.Contains(actual.Device.DeviceInstanceId), "Unknown capacity and full device instance");
        var unknown = new MainWindow.BindingCandidateRow(actual.Device with { DeviceInstanceId = "unknown" });
        Assert(unknown.Vid == "未知" && unknown.Pid == "未知", "Invalid ID must not produce invented values");
        var office = Guid.NewGuid();
        var otherOffice = Guid.NewGuid();
        var exportDisk = @"USB\VID_3535&PID_6300\819F32A7C030E663";
        var ready = new ActiveBinding(office, exportDisk, "819F32A7C030E663", FileExport.MediaPolicy.MediaState.Available, null);
        var inserted = new MediaObservation(exportDisk, "819F32A7C030E663", true, null);
        Assert(MediaInsertionPolicy.Evaluate(otherOffice, ready, inserted) == InsertionDecision.AwaitApprovedClaim, "Cross-station claim");
        Assert(MediaInsertionPolicy.Evaluate(Guid.Empty, ready, inserted) == InsertionDecision.Isolate, "Empty station isolates");
        Assert(MediaInsertionPolicy.Evaluate(otherOffice, null, inserted) == InsertionDecision.Isolate, "Missing binding isolates");
        Assert(MediaInsertionPolicy.Evaluate(otherOffice, ready, inserted with { HardwareSerial = "OTHER" }) == InsertionDecision.Isolate, "Serial mismatch isolates");
        Assert(MediaInsertionPolicy.Evaluate(otherOffice, ready, inserted with { VerifiedExportDisk = false }) == InsertionDecision.Isolate, "Unverified disk isolates");
        var loan = Guid.NewGuid();
        var borrowed = ready with { StationId = office, State = FileExport.MediaPolicy.MediaState.CheckedOut, CheckoutId = loan };
        Assert(MediaInsertionPolicy.Evaluate(otherOffice, borrowed, inserted with { ReinsertedAfterCheckoutId = loan }) == InsertionDecision.RequestReturnCleaning, "Cross-station return");
        var ordinary = @"USB\VID_0781&PID_5581\ORDINARYSTICK";
        Assert(ExportDeviceIdentity.TryParse(exportDisk, out var vid, out var pid, out var serial) && vid == "3535" && pid == "6300" && serial == "819F32A7C030E663", "Export instance parse");
        Assert(!ExportDeviceIdentity.TargetExposesOrdinaryDisk(exportDisk, [ordinary]), "Another USB disk stays usable");
        Assert(ExportDeviceIdentity.TargetExposesOrdinaryDisk(exportDisk, [ordinary, exportDisk]), "The export disk's own volume is refused");
        Assert(ExportDeviceIdentity.TargetExposesOrdinaryDisk("not-a-device", []), "Missing device policy is refused");

        var ink = (SolidColorBrush)app.FindResource("Ink");
        var muted = (SolidColorBrush)app.FindResource("Muted");
        var accent = (SolidColorBrush)app.FindResource("Accent");
        Assert(Contrast(ink.Color, Colors.White) >= 7, "Main text contrast");
        Assert(Contrast(muted.Color, Colors.White) >= 4.5, "Auxiliary text contrast");
        Assert(Contrast(Colors.White, accent.Color) >= 4.5, "Primary button contrast");

        var text = new TextBlock { Text = "当前绑定介质" };
        var tab = new TabItem { Header = "设置", Content = new StackPanel { Children = { text } } };
        var tabs = new TabControl { Items = { tab }, SelectedIndex = 0 };
        var window = new Window { Content = tabs, Width = 900, Height = 600, Foreground = ink };
        tabs.ApplyTemplate();
        tabs.Measure(new Size(900, 600));
        tabs.Arrange(new Rect(0, 0, 900, 600));
        tabs.UpdateLayout();
        var presenter = tabs.Template.FindName("PART_SelectedContentHost", tabs) as ContentPresenter;
        Assert(presenter is not null, "Selected content host");
        Assert(Contrast(((SolidColorBrush)text.Foreground).Color, Colors.White) >= 4.5, "Selected tab content text contrast");
        Assert(Contrast(((SolidColorBrush)tab.Foreground).Color, Colors.White) >= 4.5, "Selected tab header text contrast");
        using var gateway = new Gateway(new Uri("https://localhost:7443/"));
        var main = new MainWindow(gateway);
        Assert(main.Icon != null, "Unified client icon");
        var auditFile=new AuditFileRow("技术资料.zip",1024,"检测不完整","部分成员无法检测","[]",[1,2]);
        Assert(auditFile.OutputState.Contains("第 1、2 次") && auditFile.Evidence.Contains("部分成员"),"Audit file evidence and verification attempts");
        var auditFixture=new AuditDetailRow("20261211-applicant-0001","applicant","reviewer","合作单位","设备联调","同意外发","李强",DateTime.UtcNow,
            Enumerable.Range(1,52).Select(i=>auditFile with {Name=$"资料{i:D2}.zip"}).ToArray(),
            [new AuditEventRow(DateTime.UtcNow,"确认安全弹出","applicant","USB-001",1,"")]);
        var auditPane=main.BuildAuditDetail(auditFixture,"资料52");
        var auditGrid=Descendants(auditPane).OfType<DataGrid>().First();
        Assert(auditGrid.Items.Count==50 && auditGrid.SelectedItem is AuditFileRow {Name:"资料52.zip"},"Audit detail pagination and locate file");
        if(capture)SaveImage(auditPane,"desktop-audit-expanded");
        foreach (var (owner, name, required) in new (MainWindow, string, string[])[]
        {
            (main, "RequestScreen", ["新建申请","提交审批","添加文件","查看检测结果"]),
            (main, "ReviewScreen", ["批准","驳回","查看文件","工作台预览"]),
            (main, "AccountScreen", ["新增用户","编辑用户","Excel 导入","下载模板"]),
            (main, "MediaAdministrationScreen", ["恢复待核对","挂失并解除绑定","隔离退役并解除绑定"]),
            (main, "AuditScreen", ["查询","清除筛选"]),
            (main, "NotificationsScreen", ["标为已读"]),
            (main, "OutputScreen", ["安全弹出 U 盘","导出所选申请"]),
            (main, "BindingScreen", ["绑定介质","解除绑定","安全弹出 U 盘"])
        })
        {
            var method = typeof(MainWindow).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var args = name == "NotificationsScreen" ? new object[] { new TabItem() } : Array.Empty<object>();
            var screen = ((FrameworkElement, Func<Task>))method.Invoke(owner,args)!;
            // Test the content width available after the 164-pixel navigation and margins.
            screen.Item1.Measure(new Size(980, 640));
            screen.Item1.Arrange(new Rect(0, 0, 980, 640));
            screen.Item1.UpdateLayout();
            Assert(screen.Item1.ActualWidth<=981, name+" narrow layout");
            screen.Item1.Measure(new Size(1480, 840));
            screen.Item1.Arrange(new Rect(0,0,1480,840));
            screen.Item1.UpdateLayout();
            var buttons = Descendants(screen.Item1).OfType<Button>().Select(b => b.Content?.ToString()).ToArray();
            foreach (var caption in required)
                Assert(buttons.Contains(caption), name + " missing " + caption);
            if (!capture) continue;
            var grids = Descendants(screen.Item1).OfType<DataGrid>().ToArray();
            var id = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var time = new DateTime(2026,12,11,9,30,0,DateTimeKind.Local);
            var files = new FileRow[] {
                new(id,"设备检测报告.html",3376412,"Complete",null,"[]",0),
                new(Guid.NewGuid(),"项目说明.txt",840,"Complete",null,"[{\"marker\":\"内部\",\"location\":\"文件名\"}]",0)
            };
            var request = new RequestRow(id,"张明","李强","合作单位","设备联调资料","Review",null,time,files,null,null,"FX-20261211-0008");
            if (name is "RequestScreen" or "ReviewScreen")
            {
                grids[0].ItemsSource = new[] { request, request with { Id = Guid.NewGuid(), Number="FX-20261211-0007", Recipient = "检测中心", Purpose = "送检资料", Status = "Review" } };
                grids[0].SelectedIndex = 0;
            }
            else if (name == "OutputScreen")
            {
                grids[0].ItemsSource = new[] { new ExportRow(id,"合作单位","设备联调资料",time,"FX-20261211-0008") };
                grids[0].SelectedIndex = 0;
            }
            else if (name == "AuditScreen")
                grids[0].ItemsSource = new[] { new AuditRecordRow(id,"20261211-applicant-0001",time,"applicant","合作单位","USB-001",2,3390000,2,"已完成","已安全弹出，待归还",time,"",0),new AuditRecordRow(null,"",time,"admin","","USB-001",0,0,0,"介质操作","绑定专用盘",time,"",1) };
            else if (name is "AccountScreen" or "NotificationsScreen" or "MediaAdministrationScreen")
            {
                string record = name == "AccountScreen" ? "AccountRow" : name == "NotificationsScreen" ? "NotificationRow" : "MediaRow";
                var type = typeof(MainWindow).GetNestedType(record,System.Reflection.BindingFlags.NonPublic)!;
                string json = name == "AccountScreen" ? "[{\"login\":\"admin\",\"enabled\":true,\"roles\":[\"Admin\",\"Auditor\"]},{\"login\":\"applicant\",\"enabled\":true,\"roles\":[\"Applicant\"]},{\"login\":\"reviewer\",\"enabled\":true,\"roles\":[\"Approver\"]}]" :
                    name == "NotificationsScreen" ? "[{\"requestId\":\"00000000-0000-0000-0000-000000000001\",\"kind\":\"Approved\",\"requestState\":\"Approved\",\"createdAt\":\"2026-12-11T09:30:00Z\"}]" :
                    "[{\"stationId\":\"00000000-0000-0000-0000-000000000001\",\"bindingId\":\"00000000-0000-0000-0000-000000000002\",\"assetTag\":\"USB-001\",\"state\":\"Available\"}]";
                grids[0].ItemsSource = (System.Collections.IEnumerable)System.Text.Json.JsonSerializer.Deserialize(json,type.MakeArrayType(),Gateway.Json)!;
            }
            // The actual production screen is rendered by WPF, not re-created in a drawing.
            // This preview uses fixture data and does not run a live server or USB operations.
            var host = new TabControl { Items = { new TabItem { Header = name switch {
                "RequestScreen"=>"我的申请","ReviewScreen"=>"待我审批","AccountScreen"=>"用户管理",
                "MediaAdministrationScreen"=>"介质处置","AuditScreen"=>"审计","NotificationsScreen"=>"通知",
                "OutputScreen"=>"输出领取",_=>"设置"}, Content = screen.Item1 } }, SelectedIndex = 0 };
            screen.Item1.SetValue(System.Windows.Documents.TextElement.FontWeightProperty, FontWeights.Normal);
            SaveImage(host, "desktop-"+name);
        }
        var qualityNotice = new FileRow(Guid.NewGuid(), "scan.pdf", 123, "Complete", "第 3 页 OCR：请人工核对。", "[]", 3);
        Assert(qualityNotice.Result.Contains("OCR 质量提示") && !qualityNotice.Result.Contains("检测不完整"), "OCR advisory is not incomplete");
        var actualIncomplete = qualityNotice with { ScanStatus = "Incomplete" };
        Assert(actualIncomplete.Result.Contains("检测不完整"), "Actual scan failure remains incomplete");
        var preferences = new ClientPreferences { CloseToTray = true, AutoStart = true };
        var restored = System.Text.Json.JsonSerializer.Deserialize<ClientPreferences>(
            System.Text.Json.JsonSerializer.Serialize(preferences));
        Assert(restored is { CloseToTray: true, AutoStart: true }, "Client settings survive JSON round trip");
        var loginFixture = new RememberedLogin("reviewer", "fixture-only-password");
        var encryptedLogin = RememberedLogin.Protect(loginFixture);
        Assert(RememberedLogin.Unprotect(encryptedLogin) == loginFixture, "Current-user encrypted login round trip");
        Assert(!System.Text.Encoding.UTF8.GetString(encryptedLogin).Contains(loginFixture.Password), "Password is not stored as plaintext");
        var marked = new MarkedText("abc ABC abc", ["abc"]);
        Assert(marked.HitCount == 3 && marked.SelectHit(0) && marked.Selection.Text == "abc" &&
            marked.SelectHit(1) && marked.Selection.Text == "ABC", "Jump to detected keyword selects exact occurrence");
        var (count,spans) = MainWindow.FindPreviewMatches("机密 和 机密★ ABC abc", ["机密","机密★","abc"]);
        Assert(count==4 && spans[1].Length==3 && spans[3].Length==3,"Keyword highlight, longest literal and case-insensitive search");
        var limited = MainWindow.FindPreviewMatches("AAA",["a"],2);
        Assert(limited.Count==3 && limited.Spans.Length==2,"Highlight rendering limit preserves total matches");
        Assert(MainWindow.PreviewTypeIcon("nested.tar.xz")=="ZIP" && MainWindow.PreviewTypeIcon("report.xlsx")=="XLS" &&
            MainWindow.PreviewTypeIcon("a",true)=="DIR","Archive type icons");
        Console.WriteLine("Desktop UI: PASS (eight actual screen layouts, button presence, hardware IDs, text contrast and preview search)");
        app.Shutdown();
    }

    private static void SaveImage(FrameworkElement root, string filename)
    {
        var surface = root.Parent is null ? new Border { Background = Brushes.White, Child = root } : root;
        surface.Measure(new Size(1280, 800));
        surface.Arrange(new Rect(0, 0, 1280, 800));
        surface.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1280,800,96,96,PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create("ui-previews/"+filename+".png");
        encoder.Save(file);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var element in Descendants(child)) yield return element;
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            double n = value / 255d;
            return n <= 0.04045 ? n / 12.92 : Math.Pow((n + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Desktop UI check failed: " + message);
    }
}
