// 开发时用：shots 把每一页画成图片检查样子；loop 连一台测试服务器，自动点同意，真的跑命令、看文件。
// 不会显示窗口，也不会截真的屏幕。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FoxranAssist
{
    class Robot : IConsent
    {
        public readonly List<string> Asked = new List<string>();
        public Task<bool> Allow(Op op, CancellationToken stop) { lock (Asked) Asked.Add("allow:" + op.Title); return Task.FromResult(!op.Title.Contains("拒绝")); }
        public Task<bool> AllowFolder(Op op, string folder, CancellationToken stop) { lock (Asked) Asked.Add("folder:" + folder); return Task.FromResult(!folder.EndsWith("secret")); }
        public Task<byte[]> Screenshot(Op op, CancellationToken stop) { lock (Asked) Asked.Add("shot"); return Task.FromResult(Tests.Demo()); }
    }

    /// <summary>在一个看不见的桌面上打开真的程序，照客户的样子输码、点按钮。</summary>
    static class Hidden
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Startup { public int size; public string a, desktop, title; public int x, y, w, h, cx, cy, fill, flags; public short show, b; public IntPtr c, i, o, e; }
        [StructLayout(LayoutKind.Sequential)]
        struct Started { public IntPtr process, thread; public int id, threadId; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcess(string file, string command, IntPtr a, IntPtr b, bool inherit, int flags, IntPtr environment, string folder, ref Startup startup, out Started started);

        static AutomationElement window;

        static AutomationElement Find(string name, int seconds = 15)
        {
            for (DateTime until = DateTime.Now.AddSeconds(seconds); DateTime.Now < until; Thread.Sleep(150))
            {
                AutomationElement found = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, name));
                if (found != null) { Console.WriteLine("看到 " + name); return found; }
            }
            throw new Exception("没看到「" + name + "」");
        }

        static void Click(string name)
        {
            AutomationElement button = Find(name);
            for (int i = 0; i < 30 && !button.Current.IsEnabled; i++) Thread.Sleep(100);
            Thread.Sleep(200);
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            Console.WriteLine("点了 " + name);
        }

        static void Pick(string name)
        {
            ((TogglePattern)Find(name).GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            Console.WriteLine("勾了一下 " + name);
        }

        static void Check(string name, bool on)
        {
            if ((((TogglePattern)Find(name).GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On) != on) throw new Exception("「" + name + "」勾得不对");
        }

        static void Type(string text) { ((ValuePattern)Find("配对码").GetCurrentPattern(ValuePattern.Pattern)).SetValue(text); }

        public static int Run(string program, string code, string how)
        {
            int result = 1;
            var thread = new Thread(delegate() {
                System.Diagnostics.Process process = null;
                try
                {
                    IntPtr desktop = CreateDesktop("FoxranAssistTest", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
                    if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new Exception("开不了测试桌面 " + Marshal.GetLastWin32Error());
                    var startup = new Startup { size = Marshal.SizeOf(typeof(Startup)), desktop = "FoxranAssistTest" };
                    Started started;
                    if (!CreateProcess(program, how == "all" ? "x --server http://127.0.0.1:" + Session.ServerFromFileName(program).Port + " --code " + code : null, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out started)) throw new Exception("打不开程序 " + Marshal.GetLastWin32Error());
                    process = System.Diagnostics.Process.GetProcessById(started.id);
                    for (int i = 0; i < 100 && window == null; i++)
                    {
                        Thread.Sleep(100);
                        window = AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, started.id));
                    }
                    if (how == "all")
                    {
                        Find("允许远程协助这台电脑？");  // 带着配对码打开，也要停在这里等人点
                        Thread.Sleep(1500);
                        foreach (string name in new[] { "看文件夹", "截取屏幕", "运行命令" }) Check(name, true);  // 协助人先勾好的
                        Pick("修改文件");
                        Click("同意并连接");
                        Find("全部允许，更改");
                        Find("已自动允许", 25);
                    }
                    else
                    {
                        Type("AAAA-AAAA");
                        Click("连接");
                        Find("配对码不对或已过期，请重新索取");
                        Type(code.ToLowerInvariant());
                        Click("连接");
                        Find("允许远程协助这台电脑？");
                        Find("127.0.0.1:" + Session.ServerFromFileName(program).Port);
                        Click("同意并连接");
                        Find("每次都问我，更改");
                        Find("要第一件吗？");
                        Click("查看具体命令");
                        ((TogglePattern)Find("这次协助里，运行命令都不用再问我").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
                        Click("同意");
                        Find("你已同意");
                        Find("已自动允许");
                        Find("要第三件吗？");  // 只放开了命令，改文件还要问
                        Click("拒绝");
                        Find("你已拒绝");
                        Click("部分不用问，更改");
                        Check("看文件夹", false);
                        Pick("运行命令");
                        Click("确定");
                        Find("要第四件吗？", 25);  // 改回来之后又会问
                        Click("拒绝");
                    }
                    Click("断开连接");
                    Find("协助已结束");
                    Click("关闭");
                    if (!process.WaitForExit(8000)) throw new Exception("关了窗口程序没退出");
                    Console.WriteLine("界面走完了");
                    result = 0;
                }
                catch (Exception error) { Console.WriteLine("FAIL " + error.Message); }
                finally { if (process != null && !process.HasExited) process.Kill(); }
            });
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            return result;
        }
    }

    static class Tests
    {
        static int bad;
        static void Check(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("FAIL " + what); } }

        [STAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            if (args[0] == "loop") return Loop(args[1], args[2]).Result;
            if (args[0] == "ui") return Hidden.Run(args[1], args[2], args[3]);
            Units();
            Shots(args[1]);
            Console.WriteLine(bad == 0 ? "OK" : bad + " 项没过");
            return bad;
        }

        static void Units()
        {
            Func<string, string> named = name => Convert.ToString(Session.ServerFromFileName(@"C:\下载\" + name));
            Check(named("Foxran-Assist@help.example.com.exe") == "https://help.example.com/", "文件名");
            Check(named("Foxran-Assist@help.example.com (1).exe") == "https://help.example.com/", "重复下载");
            Check(named("Foxran-Assist@http+192.168.1.5+2323.exe") == "http://192.168.1.5:2323/", "局域网");
            Check(named("Foxran-Assist@http+8.8.8.8.exe") == "", "公网不许不加密");
            Check(named("FoxranAssist.exe") == "", "没有地址");
            Check(Convert.ToString(Session.ParseServer("help.example.com/x/y")) == "https://help.example.com/", "只留域名");
            foreach (string wrong in new[] { "http://help.example.com", "ftp://a", "https://u:p@a", "", "a b" }) Check(Session.ParseServer(wrong) == null, wrong);
            foreach (string wrong in new[] { @"\\server\share\a", @"\\?\C:\a", @"\\.\pipe\a", "a.txt", @"C:a", @"C:\a.txt:stream", "/etc" })
            {
                bool refused = false;
                try { Session.FullPath(wrong); } catch (Exception) { refused = true; }
                Check(refused, "路径 " + wrong);
            }
            Check(Session.Inside(@"C:\a\b", @"C:\A") && !Session.Inside(@"C:\ab", @"C:\a") && !Session.Inside(@"C:\", @"C:\a"), "文件夹包含");
            string one = DeviceId.For(new Uri("https://a.example")), two = DeviceId.For(new Uri("https://b.example"));
            Check(one.Length == 64 && one == DeviceId.For(new Uri("https://A.example/")) && one != two, "电脑编号：同一台服务器不变，不同服务器不一样");
            BitmapSource real = Screen.Capture();  // 只看抓不抓得到，不保存
            Check(real.PixelWidth >= SystemParameters.PrimaryScreenWidth && real.PixelHeight > 0, "抓屏");
            Check(Shell.Quote("a\"b\\") == "\"a\\\"b\\\\\"", "引号");
        }

        public static byte[] Demo()
        {
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.DrawRectangle(MainWindow.Of("#DCE5EB"), null, new Rect(0, 0, 1600, 900));
                draw.DrawRectangle(Brushes.White, null, new Rect(300, 120, 1100, 640));
                draw.DrawRectangle(Brushes.Black, null, new Rect(700, 300, 500, 120));
            }
            var made = new RenderTargetBitmap(1600, 900, 96, 96, PixelFormats.Pbgra32);
            made.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(made));
            using (var memory = new MemoryStream()) { encoder.Save(memory); return memory.ToArray(); }
        }

        static void Shots(string folder)
        {
            new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new MainWindow(new Uri("https://help.example.com"));
            var session = new Session(new Uri("https://help.example.com"), window) { Started = DateTime.Now.AddMinutes(-18), Until = DateTime.Now.AddSeconds(6139) };
            Snap(window, folder, "1-code");
            Snap(new MainWindow(null), folder, "1-code-no-server");
            window.ShowCode("配对码不对或已过期，请重新索取");
            Snap(window, folder, "1-code-error");
            window.Preview(session, new Offer { Operator = "小林", Minutes = 120, Scope = "edit", Auto = new[] { Session.Folders, Session.Shots } });
            window.ShowOffer("K7M29QXD");
            Snap(window, folder, "2-offer");
            window.Preview(session, new Offer { Operator = "小林", Minutes = 30, Scope = "view" });
            window.ShowOffer("K7M29QXD");
            Snap(window, folder, "2-offer-view");
            var demo = new[] { new[] { "查看系统信息", "完成" }, new[] { "查看打印机和打印任务", "完成" }, new[] { "重启打印服务", "你已同意" }, new[] { "截取屏幕", "你已拒绝" } };
            foreach (var item in demo) session.Ops.Add(new Op { Title = item[0], Status = item[1], Finished = true, Reason = "", Impact = "", Kind = "run", Changed = item[1] == "你已同意" });
            window.ShowWork();
            Snap(window, folder, "3-idle");
            foreach (string kind in new[] { Session.Commands, Session.Files }) session.StopAsking(kind);
            Check(session.Auto.Length == 2, "不再问");
            session.Ops.Add(new Op { Title = "查看系统服务", Reason = "", Impact = "", Kind = "query" });
            window.ShowWork();
            Snap(window, folder, "3-work");
            Snap(window, folder, "3-work");
            window.ChangeRule();
            Snap(window, folder, "3-rule");
            window.ShowWork();
            window.Uncover();
            var ask = new Op { Kind = "run", Title = "重启打印服务", Reason = "打印任务卡住了，重启后会清掉卡住的任务", Impact = "正在打印的文件需要重新打印", Detail = "Restart-Service Spooler" };
            using (var stop = new CancellationTokenSource())
            {
                Task<bool> one = window.Allow(ask, stop.Token);
                Snap(window, folder, "4-ask");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && !one.Result, "结束时当拒绝");
            }
            using (var stop = new CancellationTokenSource())
            {
                Task<bool> one = window.AllowFolder(ask, @"C:\Windows\System32\spool\PRINTERS", stop.Token);
                Snap(window, folder, "4-folder");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && !one.Result, "文件夹结束时当拒绝");
            }
            using (var stop = new CancellationTokenSource())
            {
                Task<byte[]> one = window.AskPicture(new Op { Reason = "" }, BitmapFrame.Create(new MemoryStream(Demo())), stop.Token);
                Snap(window, folder, "5-picture");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && one.Result == null, "截图结束时不发");
            }
            BitmapSource shot = BitmapFrame.Create(new MemoryStream(Demo())), covered = Screen.Cover(shot, new List<Rect> { new Rect(400, 200, 50, 50) });
            var pixel = new byte[4];
            covered.CopyPixels(new Int32Rect(420, 220, 1, 1), pixel, 4, 0);
            Check(pixel[0] == 0 && pixel[1] == 0 && pixel[2] == 0, "涂抹要画进像素里");
            window.ShowEnd("你断开了连接");
            Snap(window, folder, "6-end");
        }

        static void Pump(int milliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
            timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        static void Snap(MainWindow window, string folder, string name)
        {
            var content = (FrameworkElement)window.Content;
            Pump(1100);
            content.Measure(new Size(420, 640));
            content.Arrange(new Rect(0, 0, 420, 640));
            content.UpdateLayout();
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.DrawRectangle(window.Background, null, new Rect(0, 0, 420, 640));
                draw.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, 420, 640));
            }
            var made = new RenderTargetBitmap(630, 960, 144, 144, PixelFormats.Pbgra32);
            made.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(made));
            using (FileStream file = File.Create(System.IO.Path.Combine(folder, name + ".png"))) encoder.Save(file);
        }

        static async Task<int> Loop(string server, string code)
        {
            var robot = new Robot();
            var session = new Session(new Uri(server), robot);
            var ended = new TaskCompletionSource<string>();
            session.Ended += reason => ended.TrySetResult(reason);
            Offer offer = await session.Look(code);
            Console.WriteLine("offer " + offer.Operator + " " + offer.Scope + " " + offer.Minutes);
            await session.Join(code, offer.Scope);
            if (await Task.WhenAny(ended.Task, Task.Delay(80000)) != ended.Task) await session.Leave("测试超时");
            Console.WriteLine("ended " + await ended.Task);
            foreach (string item in robot.Asked) Console.WriteLine("asked " + item);
            Console.WriteLine(session.Report(offer.Operator));
            return 0;
        }
    }
}
