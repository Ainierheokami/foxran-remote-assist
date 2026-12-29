// 开发时用，要真桌面的部分。只在专门跑测试的机器上用，别在有人用的电脑上跑：
// target 开一个测试窗口，收到什么鼠标键盘都打印出来；poke 装成真人动一下键鼠；island 给状态条照相。
// ui 按标准输入里的话去找字、点按钮（hidden 时开在看不见的桌面上，不打扰人）。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;

namespace FoxranAssist
{
    static class Clicker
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

        static int id;
        static IntPtr desktop;
        static WinForms.Form extra;

        /// <summary>在同一个桌面上开一个普通窗口，给「只操作一个窗口」用。返回它的编号。</summary>
        static string Open(string title)
        {
            var ready = new ManualResetEvent(false);
            string handle = "";
            var thread = new Thread(delegate() {
                if (desktop != IntPtr.Zero && !SetThreadDesktop(desktop)) { handle = "换不了桌面 " + Marshal.GetLastWin32Error(); ready.Set(); return; }
                extra = new WinForms.Form { Text = title, StartPosition = WinForms.FormStartPosition.Manual, Location = new Point(80, 80), ClientSize = new Size(500, 300) };
                extra.Shown += delegate { handle = "0x" + extra.Handle.ToInt64().ToString("x"); ready.Set(); };
                WinForms.Application.Run(extra);
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.MTA);  // 单线程的那种一开始就带着一个窗口，换不了桌面
            thread.Start();
            if (!ready.WaitOne(8000) || !handle.StartsWith("0x")) throw new Exception("测试窗口没开出来 " + handle);
            return handle;
        }

        static AutomationElement Find(string name, double seconds = 20)
        {
            for (DateTime until = DateTime.Now.AddSeconds(seconds); ; Thread.Sleep(100))
            {
                try
                {
                    foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, id)))
                    {
                        AutomationElement found = window.FindFirst(TreeScope.Subtree, new PropertyCondition(AutomationElement.NameProperty, name));
                        if (found != null) return found;
                    }
                }
                catch (ElementNotAvailableException) { }  // 正好在换页
                if (DateTime.Now > until) return null;
            }
        }

        static AutomationElement Must(string name)
        {
            AutomationElement found = Find(name);
            if (found == null) throw new Exception("没看到「" + name + "」");
            return found;
        }

        static string Do(string verb, string name)
        {
            switch (verb)
            {
                case "find": Must(name); break;
                case "gone":  // 收起来的控件系统也报，只是说看不见
                    AutomationElement still = Find(name, 0.2);
                    if (still != null && !still.Current.IsOffscreen) throw new Exception("不该有「" + name + "」");
                    break;
                case "click":
                    AutomationElement button = Must(name);
                    for (int i = 0; i < 30 && !button.Current.IsEnabled; i++) Thread.Sleep(100);
                    Thread.Sleep(150);
                    ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    break;
                case "off": if (Must(name).Current.IsEnabled) throw new Exception("「" + name + "」不该能点"); break;
                case "bottom":  // 命令那一框翻到底
                    foreach (AutomationElement top in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, id)))
                    foreach (ControlType kind in new[] { ControlType.Document, ControlType.Edit })
                        foreach (AutomationElement box in top.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, kind)))
                        {
                            object scroll;
                            if (box.TryGetCurrentPattern(ScrollPattern.Pattern, out scroll) && ((ScrollPattern)scroll).Current.VerticallyScrollable) { ((ScrollPattern)scroll).SetScrollPercent(ScrollPattern.NoScroll, 100); return ""; }
                        }
                    throw new Exception("没有能翻的");
                case "tick": ((TogglePattern)Must(name).GetCurrentPattern(TogglePattern.Pattern)).Toggle(); break;
                case "pick": ((SelectionItemPattern)Must(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Select(); break;
                case "picked": if (!((SelectionItemPattern)Must(name).GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected) throw new Exception("没选着「" + name + "」"); break;
                case "code": ((ValuePattern)Must("配对码").GetCurrentPattern(ValuePattern.Pattern)).SetValue(name); break;
                case "where":
                    System.Windows.Rect rect = Must(name).Current.BoundingRectangle;
                    return (int)rect.X + " " + (int)rect.Y + " " + (int)rect.Width + " " + (int)rect.Height;
                case "min": ((WindowPattern)Must("Foxran 远程协助").GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Minimized); break;
                case "show":  // 跑到最前面，键盘也归它，和人点了它一下一样
                    AutomationElement main = Must(name);
                    if (name == "Foxran 远程协助") ((WindowPattern)main.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Normal);
                    Inject.Send(Inject.Mark, new Inject.Item());
                    Win.SetForegroundWindow(new IntPtr(main.Current.NativeWindowHandle));
                    break;
                case "small": if (((WindowPattern)Must("Foxran 远程协助").GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState != WindowVisualState.Minimized) throw new Exception("主窗口不该自己出来"); break;
                case "big": if (((WindowPattern)Must("Foxran 远程协助").GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState != WindowVisualState.Normal) throw new Exception("主窗口不该收起来"); break;
                case "popup":  // 右下角、置顶、整个在屏幕里
                    Thread.Sleep(400);
                    AutomationElement popup = Must("Foxran 远程协助：等你选择");
                    var at = new IntPtr(popup.Current.NativeWindowHandle);
                    Win.Edges edges;
                    Win.GetWindowRect(at, out edges);
                    Rectangle area = WinForms.Screen.PrimaryScreen.WorkingArea;
                    if ((Win.GetWindowLong(at, -20) & 8) == 0) throw new Exception("弹窗没有置顶");
                    if (!area.Contains(Rectangle.FromLTRB(edges.Left, edges.Top, edges.Right, edges.Bottom)) || area.Right - edges.Right > 60 || area.Bottom - edges.Bottom > 60 || edges.Bottom - edges.Top < 200)
                        throw new Exception("弹窗位置不对 " + edges.Left + " " + edges.Top + " " + edges.Right + " " + edges.Bottom + "，屏幕 " + area);
                    break;
                case "close": ((WindowPattern)Must(name).GetCurrentPattern(WindowPattern.Pattern)).Close(); break;
                case "open": return Open(name.Replace("\\u202e", "\u202e"));
                case "shut": extra.Invoke(new Action(extra.Close)); break;
                case "exit": if (!System.Diagnostics.Process.GetProcessById(id).WaitForExit(8000)) throw new Exception("程序没退出"); break;
                default: throw new Exception("不会 " + verb);
            }
            return "";
        }

        public static int Run(string program, string arguments, bool hidden)
        {
            Console.InputEncoding = new System.Text.UTF8Encoding(false);
            var thread = new Thread(delegate() {
                System.Diagnostics.Process process = null;
                try
                {
                    var startup = new Startup { size = Marshal.SizeOf(typeof(Startup)) };
                    if (hidden)
                    {
                        desktop = CreateDesktop("FoxranAssistTest", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
                        if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new Exception("开不了测试桌面 " + Marshal.GetLastWin32Error());
                        startup.desktop = "FoxranAssistTest";
                    }
                    Started started;
                    if (!CreateProcess(program, "x " + arguments, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out started)) throw new Exception("打不开程序 " + Marshal.GetLastWin32Error());
                    process = System.Diagnostics.Process.GetProcessById(id = started.id);
                    Console.WriteLine("ok " + id);
                    for (string line = Console.ReadLine(); line != null; line = Console.ReadLine())
                    {
                        string[] parts = line.Trim().Split(new[] { ' ' }, 2);
                        try { Console.WriteLine("ok " + Do(parts[0], parts.Length > 1 ? parts[1] : "")); }
                        catch (Exception error) { Console.WriteLine("FAIL " + error.Message); }
                    }
                }
                catch (Exception error) { Console.WriteLine("FAIL " + error.Message); }
                finally { if (process != null && !process.HasExited) process.Kill(); }
            });
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            return 0;
        }
    }

    /// <summary>被操作的窗口。每收到一件事打印一行：名字 时间 桌面位置 附加。</summary>
    class Target : WinForms.Form
    {
        readonly WinForms.TextBox box = new WinForms.TextBox { Left = 20, Top = 20, Width = 400, Height = 120, Multiline = true, Font = new Font("Segoe UI", 12) };
        readonly WinForms.Label badge = new WinForms.Label { Left = 620, Top = 60, Width = 150, Height = 60, Text = "默认打印机", Font = new Font("Segoe UI", 16, FontStyle.Bold), BackColor = Color.SteelBlue, ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter };
        readonly WinForms.Panel pad = new WinForms.Panel { Left = 20, Top = 160, Width = 560, Height = 300, BackColor = Color.WhiteSmoke };
        readonly WinForms.Label light = new WinForms.Label { Left = 620, Top = 200, Width = 120, Height = 60, BackColor = Color.LightGray, Text = "没点" };
        readonly WinForms.CheckBox tick1 = new WinForms.CheckBox { Left = 620, Top = 290, Width = 150, Text = "自动重试", TabStop = false };
        readonly WinForms.TextBox secret = new WinForms.TextBox { Left = 620, Top = 325, Width = 150, UseSystemPasswordChar = true, Text = "hunter2", AccessibleName = "密码", TabStop = false };
        readonly WinForms.Button gray = new WinForms.Button { Left = 620, Top = 360, Width = 150, Text = "灰的", Enabled = false };
        readonly WinForms.ComboBox paper = new WinForms.ComboBox { Left = 620, Top = 400, Width = 150, DropDownStyle = WinForms.ComboBoxStyle.DropDownList, AccessibleName = "纸张", TabStop = false };
        readonly WinForms.Timer timer = new WinForms.Timer { Interval = 15 };
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        int tick, painted;
        bool moving, locked;
        int turnedX, turnedY, turns;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] static extern bool SwitchDesktop(IntPtr desktop);

        protected override bool ShowWithoutActivation { get { return true; } }

        static void Tell(string what, string more = "")
        {
            Point at = WinForms.Cursor.Position;
            Console.WriteLine(what + " " + clock.Elapsed.TotalMilliseconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " " + at.X + " " + at.Y + " " + more);
        }

        Target(string name)
        {
            Text = name;
            StartPosition = WinForms.FormStartPosition.Manual;
            DoubleBuffered = true;
            AutoScaleMode = WinForms.AutoScaleMode.None;
            Location = new Point(200, 180);
            ClientSize = new Size(800, 480);
            BackColor = Color.White;
            Controls.AddRange(new WinForms.Control[] { box, badge, pad, light });
            paper.Items.AddRange(new object[] { "A4", "B5", "信封" });
            paper.SelectedIndex = 0;
            foreach (WinForms.Control one in new WinForms.Control[] { this, pad, light, badge })
            {
                one.MouseDown += (sender, e) => Tell("down", e.Button.ToString());
                one.MouseUp += (sender, e) => Tell("up", e.Button.ToString());
                one.MouseMove += (sender, e) => Tell("move");
                one.MouseDoubleClick += (sender, e) => Tell("double", e.Button.ToString());
                one.MouseWheel += (sender, e) => { ((WinForms.HandledMouseEventArgs)e).Handled = true; Tell("wheel", e.Delta.ToString()); };  // 不往外层再传一遍
            }
            // 像游戏那样把鼠标锁在中间：每次挪开都记下挪了多少，再拉回去
            pad.MouseMove += delegate {
                if (!locked) return;
                Point middle = pad.PointToScreen(new Point(pad.Width / 2, pad.Height / 2)), at = WinForms.Cursor.Position;
                if (at == middle) return;
                turnedX += at.X - middle.X; turnedY += at.Y - middle.Y; turns++;
                WinForms.Cursor.Position = middle;
            };
            KeyPreview = true;
            KeyUp += (sender, e) => { Tell("loose", e.KeyCode.ToString()); e.Handled |= e.KeyCode == WinForms.Keys.Menu; };  // 单按一下 Alt 会进菜单，后面的键就收不到了
            KeyDown += (sender, e) => Tell("key", e.KeyData.ToString().Replace(" ", ""));
            light.Click += delegate {
                var later = new WinForms.Timer { Interval = 400 };
                later.Tick += delegate { later.Dispose(); light.BackColor = Color.Gold; light.Text = "点到了"; Tell("light"); };
                later.Start();
            };
            timer.Tick += delegate { tick++; Invalidate(); };
        }

        protected override void OnPaint(WinForms.PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!moving) return;
            painted++;
            // 每次都整个窗口重画：滚动的字加会动的色块，差不多是看网页、放视频那种忙
            using (var font = new Font("Segoe UI", 11))
                for (int y = -(tick * 3 % 24); y < ClientSize.Height; y += 24)
                    e.Graphics.DrawString("第 " + (tick * 3 / 24 + y / 24) + " 行  The quick brown fox jumps over the lazy dog 打印机 设置 网络 0123456789 The quick brown fox jumps over the lazy dog", font, Brushes.Black, 10, y);
            for (int i = 0; i < 12; i++)
                using (var brush = new SolidBrush(Color.FromArgb(255, (i * 60 + tick * 5) % 256, (i * 90) % 256, (tick * 3 + i * 30) % 256)))
                    e.Graphics.FillRectangle(brush, 900 + (i * 80 + tick * 7) % 900, i * 80, 120, 60);
        }

        void Obey(string line)
        {
            string[] part = line.Split(' ');
            switch (part[0])
            {
                case "at": Location = new Point(int.Parse(part[1]), int.Parse(part[2])); break;
                case "size": ClientSize = new Size(int.Parse(part[1]), int.Parse(part[2])); break;
                case "text": Tell("text", "=" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(box.Text))); return;
                case "painted": Tell("painted", painted.ToString()); return;
                case "add": box.Text += part[1]; break;
                case "caret": box.Controls.Add(new WinForms.Panel { Left = 200, Top = 50, Width = 1, Height = 16, BackColor = Color.Black }); break;
                case "restore": WindowState = WinForms.FormWindowState.Normal; break;
                case "form": Controls.AddRange(new WinForms.Control[] { tick1, secret, gray, paper }); break;  // 读控件用的，别的测试不要
                case "lock":
                    locked = part[1] == "on";
                    turnedX = turnedY = turns = 0;
                    if (locked) WinForms.Cursor.Position = pad.PointToScreen(new Point(pad.Width / 2, pad.Height / 2));
                    break;
                case "turned": Tell("turned", turnedX + " " + turnedY + " " + turns); return;
                case "front": Inject.Send(Inject.Mark, new Inject.Item()); Win.SetForegroundWindow(Handle); break;  // 自己跳到最前面，不算人动的
                case "clear": box.Text = ""; box.Controls.Clear(); break;
                case "reset": light.BackColor = Color.LightGray; light.Text = "没点"; break;
                case "badge": badge.Visible = part[1] == "on"; break;
                case "color": BackColor = Color.FromName(part[1]); foreach (WinForms.Control one in Controls) one.Visible = false; break;
                case "min": WindowState = WinForms.FormWindowState.Minimized; break;
                case "top": TopMost = part[1] == "on"; break;
                case "movie":
                    moving = part[1] == "on";
                    foreach (WinForms.Control one in Controls) one.Visible = !moving;
                    FormBorderStyle = moving ? WinForms.FormBorderStyle.None : WinForms.FormBorderStyle.Sizable;
                    if (moving) { Bounds = WinForms.Screen.PrimaryScreen.Bounds; timer.Start(); } else { timer.Stop(); Location = new Point(200, 180); ClientSize = new Size(800, 480); }
                    Invalidate();
                    break;
                case "quit": Close(); return;
            }
            Update();
            Tell("did", part[0]);
        }

        public static int Run(string name)
        {
            WinForms.Application.EnableVisualStyles();
            var form = new Target(name);
            form.Shown += delegate {
                Point pad = form.pad.PointToScreen(Point.Empty), box = form.box.PointToScreen(Point.Empty), light = form.light.PointToScreen(Point.Empty), badge = form.badge.PointToScreen(Point.Empty);
                Tell("ready", "0x" + form.Handle.ToInt64().ToString("x") + " " + pad.X + " " + pad.Y + " " + box.X + " " + box.Y + " " + light.X + " " + light.Y + " " + badge.X + " " + badge.Y);
                new Thread(delegate() {
                    for (string line = Console.ReadLine(); line != null; line = Console.ReadLine()) { string one = line; form.BeginInvoke(new Action(delegate { form.Obey(one); })); }
                    form.BeginInvoke(new Action(form.Close));
                }) { IsBackground = true }.Start();
            };
            WinForms.Application.Run(form);
            return 0;
        }

        /// <summary>带着“当成真人”的记号动一下。只有测试程序认这个记号。</summary>
        public static int Poke(string[] args)
        {
            switch (args[0])
            {
                case "move":
                    Spot at;
                    Win.GetCursorPos(out at);
                    for (int i = 1; i <= 10; i++) { Inject.Send(Guard.Pretend, Inject.Move(new Spot(at.X + i * 3, at.Y + i))); Thread.Sleep(10); }
                    break;
                case "to": Inject.Send(Guard.Pretend, Inject.Move(new Spot(int.Parse(args[1]), int.Parse(args[2])))); Thread.Sleep(20); Inject.Send(Guard.Pretend, Inject.Move(new Spot(int.Parse(args[1]) + 6, int.Parse(args[2])))); break;
                case "click": Inject.Send(Guard.Pretend, Inject.Button("left", true)); Thread.Sleep(40); Inject.Send(Guard.Pretend, Inject.Button("left", false)); break;
                case "lock":
                    // 换到另一个空桌面待几秒，和锁屏、管理员确认是一回事：普通桌面的程序看不到也碰不到
                    IntPtr before = OpenInputDesktop(0, false, 0x10000000), other = CreateDesktop("FoxranAssistLock", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
                    if (!SwitchDesktop(other)) { Console.WriteLine("没换成 " + before + " " + other + " " + Marshal.GetLastWin32Error()); return 1; }
                    Thread.Sleep(300);
                    Console.WriteLine("locked " + Win.SecureDesktop());
                    Thread.Sleep(int.Parse(args[1]) * 1000);
                    Console.WriteLine("back " + SwitchDesktop(before) + " " + Marshal.GetLastWin32Error());
                    return 0;
                case "stop":
                    foreach (bool down in new[] { true, false }) { foreach (int code in new[] { 0x11, 0x12, 0x7B }) Inject.Send(Guard.Pretend, Inject.Press(code, down)); Thread.Sleep(60); }
                    break;
            }
            return 0;
        }
    }

    /// <summary>真的把状态条开出来照相，再看它是不是真的不进画面。</summary>
    static class IslandShots
    {
        static int bad;
        static void Check(bool ok, string what) { if (!ok) bad++; Console.WriteLine((ok ? "ok   " : "FAIL ") + what); }

        static BitmapSource Shot(Box where, bool card = false)
        {
            using (var eye = new Eye(card))
            {
                if (!eye.Screen(where)) throw new Exception("抓不到屏幕");
                byte[] pixels = eye.Pixels(0);
                return BitmapSource.Create(where.W, where.H, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, pixels, where.W * 4);
            }
        }

        static int Different(BitmapSource a, BitmapSource b)
        {
            int[] one = new int[a.PixelWidth * a.PixelHeight], two = new int[one.Length];
            a.CopyPixels(one, a.PixelWidth * 4, 0);
            b.CopyPixels(two, b.PixelWidth * 4, 0);
            int count = 0;
            for (int i = 0; i < one.Length; i++) if (((one[i] ^ two[i]) & 0xF0F0F0) != 0) count++;
            return count;
        }

        static Live Make(string state, string why, string status, bool control)
        {
            return new Live(new Uri("http://127.0.0.1:1"), new byte[32], "", "x", new Permits(), null) { State = state, Why = why, Title = "帮你把打印机设成默认", Status = status, Control = control };
        }

        public static int Run(string folder)
        {
            new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            Box screen = new Box();
            foreach (Desktop.Monitor one in Desktop.Screens()) if (one.Primary) screen = one.Rect;
            var top = new Box(screen.X + screen.W / 2 - 330, screen.Y, 660, 90);
            // 底下垫一张浅色的，像平常的窗口
            var under = new System.Windows.Window { WindowStyle = System.Windows.WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Background = MainWindow.Of("#DCE5EB"), Left = 0, Top = 0, Width = System.Windows.SystemParameters.PrimaryScreenWidth, Height = 300 };
            under.Show();
            Tests.Pump(600);
            BitmapSource empty = Shot(top);
            Console.WriteLine("系统版本 " + Win.Build + "，动画" + (System.Windows.SystemParameters.ClientAreaAnimation ? "开着" : "关着"));

            var hiddenIsland = new Island(Make("on", "", "正在找打印机设置", true));
            hiddenIsland.Show();
            Tests.Pump(900);
            Check(!Own.Island.Empty, "状态条在 " + Own.Island);
            Check(Own.MustPaint.Empty, "系统肯把状态条排除在画面外");
            Check(Different(empty, Shot(top)) == 0, "抓到的画面里没有状态条，差 " + Different(empty, Shot(top)) + " 个像素");
            Speed.Card = 0;
            BitmapSource direct = Shot(top, true);
            if (Speed.Card == 0) Console.WriteLine("这台机器从显卡拿不到桌面，用的是 BitBlt");
            else Check(Different(empty, direct) == 0, "从显卡拿的和 BitBlt 一样，也没有状态条，差 " + Different(empty, direct) + " 个像素");
            foreach (bool card in new[] { false, true })
                using (var eye = new Eye(card))
                {
                    eye.Screen(screen);
                    var spent = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 30; i++) { eye.Screen(screen); Thread.Sleep(5); }
                    Console.WriteLine((card ? "先试显卡" : "BitBlt") + "：整屏抓一张 " + (spent.Elapsed.TotalMilliseconds / 30 - 5).ToString("0.0") + " ms（画面不动，含睡眠误差）");
                }
            Box where = Own.Island;
            var middle = new Spot(where.X + where.W / 2, where.Y + where.H / 2);
            Check(Win.WindowFromPoint(middle) == new System.Windows.Interop.WindowInteropHelper(under).Handle, "状态条点得穿");
            hiddenIsland.Live.Dodge(middle);
            Tests.Pump(200);
            Check(!Own.Island.Has(middle) && !Own.Island.Empty, "会让开，挪到 " + Own.Island);
            Own.Place(where, false);  // 假装是排除不了的老系统
            BitmapSource painted = Shot(top);
            var pixel = new byte[4];
            painted.CopyPixels(new System.Windows.Int32Rect(middle.X - top.X, middle.Y - top.Y, 1, 1), pixel, 4, 0);
            Check(pixel[0] == 0x8E && pixel[1] == 0x8A && pixel[2] == 0x8A, "老系统上在图里涂掉");
            hiddenIsland.Close();

            Island.Visible_ = true;
            var looks = new[] {
                new[] { "thin", "on", "", "正在找打印机设置", "1" }, new[] { "open", "on", "", "正在找打印机设置", "1" }, new[] { "look", "on", "", "", "" }, new[] { "look-over", "over", "", "", "" }, new[] { "user", "on", "user", "正在找打印机设置", "1" },
                new[] { "paused", "on", "button", "正在找打印机设置", "1" }, new[] { "secure", "on", "secure", "", "1" }, new[] { "asking", "on", "", "", "1" }, new[] { "offline", "offline", "", "", "1" }, new[] { "over", "over", "", "", "1" },
                new[] { "long", "on", "", "正在打开控制面板里的设备和打印机，找到那台一直显示脱机的打印机再试一次打印测试页", "1" }
            };
            foreach (string[] look in looks)
            {
                var island = new Island(Make(look[1], look[2], look[3], look[4] == "1") );
                if (look[0] == "over") { island.Live.Ending = "对方结束了操作"; island.Refresh(); }
                island.Show();
                island.Asking = look[0] == "asking";
                Tests.Pump(look[0] == "thin" ? 3600 : 900);
                Own.Place(new Box(), true);  // 照相时别把自己涂掉
                BitmapSource shot = Shot(top);
                Check(Different(empty, shot) > 2000, "照到了 " + look[0]);
                if (look[0] == "thin") Check(((System.Windows.FrameworkElement)island.Content).ActualHeight > 40, "一直在说做到哪了，就不收起来");
                if (look[4] == "") Check(((System.Windows.FrameworkElement)island.Content).ActualHeight < 40, "只是看的时候一直是小条");
                Tests.Save(new TransformedBitmap(shot, new System.Windows.Media.ScaleTransform(2, 2)), Path.Combine(folder, "island-" + look[0] + ".png"));
                island.Close();
                Tests.Pump(150);
            }
            // 有动画时要慢慢变宽，停在该停的宽度；系统关了动画就直接变
            foreach (bool on in new[] { true, false })
            {
                Island.Animate = on;
                var island = new Island(Make("on", "", "", true));
                island.Show();
                Tests.Pump(3600);
                var pill = (System.Windows.FrameworkElement)island.Content;
                double thin = pill.ActualWidth;
                island.Live.Why = "button";
                island.Refresh();
                var widths = new List<double>();
                for (int i = 0; i < 12; i++) { Tests.Pump(25); widths.Add(Math.Round(pill.ActualWidth)); }
                double wide = widths[widths.Count - 1];
                Check(wide > thin + 50 && (widths[0] < wide - 5) == on, (on ? "平滑展开 " : "关了动画直接展开 ") + thin + " → " + string.Join(" ", widths));
                island.Leave();
                Tests.Pump(2300);
                Check(!island.IsLoaded || !island.IsVisible, "结束后自己收走");
            }
            under.Close();
            Console.WriteLine(bad == 0 ? "OK" : bad + " 项没过");
            return bad;
        }
    }
}
