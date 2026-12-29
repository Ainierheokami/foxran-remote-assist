// 替对方动鼠标和键盘，还有分清哪些是对方自己动的。
// Hands 一步步做动作，随时能停，停了就松开所有按着的键；Guard 只看“对方动没动”，不记按了什么。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FoxranAssist
{
    /// <summary>准的定时。系统默认的睡眠一格要 15 毫秒，鼠标会走得一顿一顿。</summary>
    sealed class Beat : IDisposable
    {
        [DllImport("kernel32.dll")] static extern IntPtr CreateWaitableTimerEx(IntPtr security, IntPtr name, int flags, int access);
        [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr done, IntPtr data, bool resume);

        readonly EventWaitHandle timer;

        public Beat()
        {
            IntPtr handle = CreateWaitableTimerEx(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003);  // 2：高精度，Windows 10 1803 起有
            if (handle == IntPtr.Zero) return;
            timer = new EventWaitHandle(false, EventResetMode.AutoReset);
            timer.SafeWaitHandle.Dispose();
            timer.SafeWaitHandle = new SafeWaitHandle(handle, true);
        }

        /// <summary>等一会儿。中途 wake 响了就马上回来，返回 true。</summary>
        public bool Wait(double milliseconds, WaitHandle wake)
        {
            if (milliseconds <= 0) return wake.WaitOne(0);
            if (timer == null) return wake.WaitOne((int)Math.Ceiling(milliseconds));
            long due = -(long)(milliseconds * 10000);
            SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
            return WaitHandle.WaitAny(new[] { wake, timer }) == 0;
        }

        public void Dispose() { if (timer != null) timer.Dispose(); }
    }

    [SuppressUnmanagedCodeSecurity]
    static class Inject
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Mouse { public int X, Y, Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        public struct Key { public short Code, Scan; public int Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)]
        public struct Either { [FieldOffset(0)] public Mouse Mouse; [FieldOffset(0)] public Key Key; }
        [StructLayout(LayoutKind.Sequential)]
        public struct Item { public int Kind; public Either What; }

        [DllImport("user32.dll")] static extern int SendInput(int count, Item[] items, int size);
        [DllImport("user32.dll")] static extern int MapVirtualKey(int code, int kind);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern short VkKeyScan(char letter);

        /// <summary>盖在自己发出去的输入上的记号。</summary>
        public static readonly IntPtr Mark = new IntPtr(0x464F58);

        public static bool Send(IntPtr mark, params Item[] items)
        {
            for (int i = 0; i < items.Length; i++)
                if (items[i].Kind == 0) items[i].What.Mouse.Extra = mark; else items[i].What.Key.Extra = mark;
            return SendInput(items.Length, items, Marshal.SizeOf(typeof(Item))) == items.Length;
        }

        public static Item Move(Spot to)
        {
            // 换成 0 到 65535 的比例，往上取整，换回来正好是那个像素
            long x = Win.GetSystemMetrics(76), y = Win.GetSystemMetrics(77), w = Math.Max(1, Win.GetSystemMetrics(78)), h = Math.Max(1, Win.GetSystemMetrics(79));
            var item = new Item();
            item.What.Mouse.X = (int)(((to.X - x) * 65536 + w - 1) / w);
            item.What.Mouse.Y = (int)(((to.Y - y) * 65536 + h - 1) / h);
            item.What.Mouse.Flags = 0x8000 | 0x4000 | 0x0001;
            return item;
        }

        /// <summary>从现在的位置再挪多少。游戏转视角看的是这个，不看鼠标停在哪。</summary>
        public static Item Turn(int dx, int dy)
        {
            var item = new Item();
            item.What.Mouse.X = dx;
            item.What.Mouse.Y = dy;
            item.What.Mouse.Flags = 0x2000 | 0x0001;
            return item;
        }

        public static Item Button(string button, bool down)
        {
            if (Win.GetSystemMetrics(23) != 0 && button != "middle") button = button == "left" ? "right" : "left";  // 对方把左右键换过来了
            var item = new Item();
            item.What.Mouse.Flags = button == "left" ? (down ? 2 : 4) : button == "right" ? (down ? 8 : 16) : (down ? 32 : 64);
            return item;
        }

        public static Item Wheel(int notches, bool across)
        {
            var item = new Item();
            item.What.Mouse.Data = notches * 120;
            item.What.Mouse.Flags = across ? 0x1000 : 0x0800;
            return item;
        }

        public static Item Letter(char letter, bool down)
        {
            var item = new Item { Kind = 1 };
            item.What.Key.Scan = (short)letter;
            item.What.Key.Flags = 4 | (down ? 0 : 2);
            return item;
        }

        public static Item Press(int code, bool down)
        {
            var item = new Item { Kind = 1 };
            item.What.Key.Code = (short)code;
            item.What.Key.Scan = (short)MapVirtualKey(code, 0);
            bool extended = (code >= 0x21 && code <= 0x28) || code == 0x2C || code == 0x2D || code == 0x2E || code == 0x5B || code == 0x5D;
            item.What.Key.Flags = (extended ? 1 : 0) | (down ? 0 : 2);
            return item;
        }

        /// <summary>按扫描码。很多游戏只认这个，不认键号。</summary>
        public static Item Scan(int scan, bool down)
        {
            var item = new Item { Kind = 1 };
            item.What.Key.Scan = (short)(scan & 0xFF);
            item.What.Key.Flags = 8 | ((scan & 0xFF00) == 0xE000 ? 1 : 0) | (down ? 0 : 2);
            return item;
        }

        /// <summary>现在真按着的 Ctrl、Alt、Shift、Win，不管是谁按的：对方按着 Alt 时，我们一按 Tab 也会切走。</summary>
        public static List<string> Modifiers()
        {
            var all = new List<string>();
            foreach (int code in new[] { 0x11, 0x12, 0x10, 0x5B, 0x5C }) if (Win.GetAsyncKeyState(code) < 0) all.Add(code == 0x5C ? "win" : NameOf(code));
            return all;
        }

        /// <summary>键号对应的键名。</summary>
        public static string NameOf(int code)
        {
            int at = Array.IndexOf(Codes, code);
            if (at >= 0) return Act.Named[at];
            return code >= 0x70 && code <= 0x87 ? "f" + (code - 0x6F) : ((char)code).ToString().ToLowerInvariant();
        }

        static readonly int[] Codes = { 0x11, 0x10, 0x12, 0x5B, 0x0D, 0x1B, 0x09, 0x20, 0x08, 0x2E, 0x2D, 0x24, 0x23, 0x21, 0x22, 0x26, 0x28, 0x25, 0x27, 0x14, 0x2C, 0x5D };

        /// <summary>键名换成系统的键号，顺序就是按下的顺序。要按着 Shift 才打得出的符号，自动补上。</summary>
        public static List<int> CodesOf(string[] keys)
        {
            var all = new List<int>();
            foreach (string key in keys)
            {
                int at = Array.IndexOf(Act.Named, key), code;
                if (at >= 0) code = Codes[at];
                else if (key.Length > 1) code = 0x6F + int.Parse(key.Substring(1));
                else
                {
                    short found = VkKeyScan(key[0]);
                    if (found == -1) throw new Wrong("对方的键盘上没有这个键：" + key);
                    code = found & 0xFF;
                    if ((found & 0x100) != 0 && !all.Contains(0x10)) all.Add(0x10);
                }
                if (!all.Contains(code)) all.Add(code);
            }
            return all;
        }
    }

    /// <summary>只操作一个窗口的场次：每次把鼠标键盘发出去之前都问它，由它说行不行。</summary>
    sealed class Fence
    {
        public readonly IntPtr Window;
        readonly int owner;

        public Fence(IntPtr window)
        {
            Window = Desktop.WindowOf(new View().Pin(window.ToInt64()));
            owner = Win.Owner(window);
            if (Win.GetAncestor(window, 2) != window || !Win.IsWindowVisible(window) || Shell(window)) throw new Wrong("不能选这个窗口");
        }

        /// <summary>关掉了。编号以后可能给别的窗口用，所以连程序一起对。</summary>
        public bool Gone { get { return !Win.IsWindow(Window) || Win.Owner(Window) != owner; } }
        public bool Above { get { return Win.Above(owner); } }
        public string App { get { return Win.ProgramOf(owner); } }

        /// <summary>桌面和任务栏。它们和资源管理器的窗口是同一个程序，不能跟着放行。</summary>
        static bool Shell(IntPtr window)
        {
            var kind = new System.Text.StringBuilder(100);
            Win.GetClassName(window, kind, kind.Capacity);
            string name = kind.ToString();
            return name == "Progman" || name == "WorkerW" || name == "Shell_TrayWnd" || name == "Shell_SecondaryTrayWnd";
        }

        bool Mine(IntPtr top) { return top == Window || (top != IntPtr.Zero && Hands.Belongs(top, Window) && !Shell(top)); }

        /// <summary>现在为什么不能动，空的就是可以。at：鼠标要落在哪，不用鼠标就不写。</summary>
        public string Why(Spot? at)
        {
            if (Gone) return "窗口已经关了";
            if (!Mine(Win.GetForegroundWindow())) return "最前面的不是选定的那个窗口";
            if (at.HasValue && !Mine(Win.GetAncestor(Win.WindowFromPoint(at.Value), 2))) return "那个位置不在选定的窗口上";
            return "";
        }

        /// <summary>提到最前面，键盘也交给它。Windows 只让刚发过输入的程序这么做，所以先发一个什么都不动的鼠标事件。</summary>
        public void Raise()
        {
            Hands.Raise(Window);
            Inject.Send(Inject.Mark, new Inject.Item());
            Win.SetForegroundWindow(Window);
        }
    }

    /// <summary>做动作的那双手。一个线程按顺序做，别处随时能叫停。</summary>
    sealed class Hands : IDisposable
    {
        class Halted : Exception { }

        readonly object gate = new object();
        readonly Queue<Act> queue = new Queue<Act>();
        readonly AutoResetEvent bell = new AutoResetEvent(false);
        readonly ManualResetEvent halt = new ManualResetEvent(false);
        readonly Grip<Inject.Item> grip = new Grip<Inject.Item>();  // 按着的东西。用它要先拿 gate
        static readonly Stopwatch since = Stopwatch.StartNew();
        readonly Beat beat = new Beat();
        readonly Random random = new Random();
        readonly Stopwatch clock = new Stopwatch();
        readonly Eye eye = new Eye();
        string blocked = "", why = "";
        bool over, raised;  // raised：这一串动作里已经把窗口提到前面过

        /// <summary>只操作一个窗口的场次才有。</summary>
        public Fence Fence;
        /// <summary>按帧号找那一帧；那一帧之后窗口或目标挪了多少。都由 Live 回答，答不了就抛 Wrong。</summary>
        public Func<int, Frame> Find;
        public Func<Frame, Spot> Drift;
        /// <summary>控件现在在哪。</summary>
        public Func<int, Parts.Place> Part;
        /// <summary>状态条压着要点的地方，让它挪开。</summary>
        public Action<Spot> Dodge = delegate { };
        /// <summary>做完一串：编号、成没成、停在第几步、为什么。</summary>
        public Action<int, bool, int, string> Done = delegate { };

        public Hands()
        {
            // 程序不管怎么退出，按着的键都要松开
            AppDomain.CurrentDomain.ProcessExit += Leaving;
            AppDomain.CurrentDomain.UnhandledException += Leaving;
            new Thread(Work) { IsBackground = true, Name = "动作", Priority = ThreadPriority.AboveNormal }.Start();
        }

        void Leaving(object sender, EventArgs e) { lock (gate) { halt.Set(); Release(); } }

        public void Add(Act act)
        {
            string no;
            lock (gate)
            {
                grip.Heard(Now);
                no = over ? "已经停了" : blocked.Length > 0 ? blocked : queue.Count >= 50 ? "排着的动作太多了" : "";
                if (no.Length == 0) queue.Enqueue(act);
            }
            if (no.Length > 0) Done(act.Seq, false, 0, no); else bell.Set();
        }

        static long Now { get { return since.ElapsedMilliseconds; } }

        /// <summary>对面说还在，按着的接着按。</summary>
        public void Heard() { lock (gate) grip.Heard(Now); }

        /// <summary>隔一会儿来看一眼按着的：对面没声音了，或者选定的窗口不在前面了，就全松开。</summary>
        public void Mind()
        {
            string wrong;
            lock (gate)
            {
                if (grip.Count == 0 || halt.WaitOne(0)) return;
                wrong = grip.Silent(Now) ? "3 秒没有新的动作，按着的都松开了" : Fence != null ? Fence.Why(null) : "";
            }
            if (wrong.Length > 0) Cancel(wrong);
        }

        /// <summary>不许动，直到 Unblock。正在做的立刻停，排着的都不做了。</summary>
        public void Block(string reason) { lock (gate) blocked = reason; Cancel(reason); }
        public void Unblock() { lock (gate) blocked = ""; }

        public void Cancel(string reason)
        {
            Act[] dropped;
            lock (gate)
            {
                why = reason;
                halt.Set();
                dropped = queue.ToArray();
                queue.Clear();
                Release();
            }
            foreach (Act act in dropped) Done(act.Seq, false, 0, reason);
        }

        /// <summary>松开所有按着的。锁屏时系统不收，留着等回来再松。</summary>
        public void Release()
        {
            lock (gate) grip.Let(up => Inject.Send(Inject.Mark, up));
        }

        /// <summary>该松没松掉的（上面说的锁屏那种），再试一次。</summary>
        public void ReleaseStuck() { lock (gate) if (grip.Count > 0 && halt.WaitOne(0)) Release(); }

        public void Dispose()
        {
            lock (gate) over = true;
            Cancel("已经停了");
            bell.Set();
            // 锁着屏的时候停的，松不掉：等回到桌面再松，不能就这么按着走了
            bool stuck;
            lock (gate) stuck = grip.Count > 0;
            if (stuck) new Thread(delegate() { while (true) { Thread.Sleep(300); lock (gate) { Release(); if (grip.Count == 0) return; } } }) { IsBackground = true, Name = "松手" }.Start();
            AppDomain.CurrentDomain.ProcessExit -= Leaving;
            AppDomain.CurrentDomain.UnhandledException -= Leaving;
        }

        void Work()
        {
            while (true)
            {
                bell.WaitOne();
                while (true)
                {
                    Act act;
                    lock (gate)
                    {
                        if (over) { eye.Dispose(); return; }
                        if (queue.Count == 0) break;
                        act = queue.Dequeue();
                        halt.Reset();
                    }
                    int at = 0;
                    string problem = "";
                    try { Perform(act, ref at); }
                    catch (Halted) { lock (gate) problem = why; }
                    catch (Wrong wrong) { problem = wrong.Message; }
                    catch (Exception error) { problem = "没做成：" + error.Message; }
                    if (problem.Length > 0) Release();
                    Done(act.Seq, problem.Length == 0, at, problem);
                }
            }
        }

        // ---- 一串动作 ----

        void Perform(Act act, ref int at)
        {
            clock.Restart();
            bool placed = act.Steps.Any(step => step.Placed || step.Path != null || step.Do == "until_change");
            Frame frame = placed || (act.On > 0 && !act.Steps.All(step => step.Blind)) ? Find(act.On) : null;
            Frame into = frame;  // 打的字、按的键要进哪个窗口
            bool switched = false;  // into 是刚切过去的窗口
            raised = false;
            if (Fence != null && !act.Steps.All(step => step.Idle)) Front(null);
            for (at = 0; at < act.Steps.Count; at++)
            {
                Step step = act.Steps[at], next = at + 1 < act.Steps.Count ? act.Steps[at + 1] : null;
                if (step.Do != "until_change") { if (next != null && next.Do == "until_change") Look(frame, next.Rect, true); }
                else if (at == 0 || act.Steps[at - 1].Do == "until_change") Look(frame, step.Rect, true);
                if (step.Part > 0)
                {
                    Parts.Place part = Part(step.Part);
                    var its = new Frame { Window = part.Window.ToInt64() };
                    One(step, its, () => Part(step.Part).Middle);
                    if (into == null) into = its;  // 接下来打的字要进同一个程序
                }
                else if (step.Desk)
                {
                    into = null;
                    switched = step.Do == "front";
                    if (step.Do == "open") OpenApp(step.Text);
                    else if (step.Do == "minimize") Tuck(new IntPtr(step.Window));
                    else { Switch(new IntPtr(step.Window)); into = new Frame { Window = step.Window }; }
                }
                else
                {
                    One(step, step.Do == "type" || step.Do == "key" || step.Do == "press" ? into : frame, () => Place(frame, step.X, step.Y));
                    if (switched && step.Do == "click") { switched = false; into = null; }  // 点了以后可能开出别的窗口，不再认定是它
                }
            }
        }

        void One(Step step, Frame frame, Func<Spot> where)
        {
            switch (step.Do)
            {
                case "move":
                    if (Fence != null) Front(where());
                    Go(where, step.Ms);
                    break;
                case "click":
                    if (step.Placed || step.Part > 0) { MayTouch(where(), frame); Go(where, step.Ms); }
                    for (int i = 0; i < step.Count; i++)
                    {
                        if (i > 0) Wait(70); else Wait(25);
                        MayTouch(Here(), frame);
                        Hold(step.Button);
                        Wait(45);
                        Let("mouse " + step.Button);
                    }
                    break;
                case "down":
                    MayTouch(Here(), frame);
                    Hold(step.Button);
                    break;
                case "up":
                    Let("mouse " + step.Button);
                    break;
                case "drag":
                    Drag(step, frame);
                    break;
                case "scroll":
                    if (step.Placed || step.Part > 0) { if (Fence != null) Front(where()); Go(where, step.Ms); }
                    MayTouch(Here(), frame);
                    foreach (bool across in new[] { false, true })
                        for (int left = across ? step.Dx : step.Dy; left != 0; left -= Math.Sign(left)) { Emit(Here(), Inject.Wheel(Math.Sign(left), across)); Wait(30); }
                    break;
                case "type":
                    Type(step, frame);
                    break;
                case "key":
                    MayType(frame);
                    List<int> codes = Inject.CodesOf(step.Keys);
                    foreach (int code in codes) { Hold("key " + code, Inject.NameOf(code), Inject.Press(code, true), Inject.Press(code, false), Fence != null); Wait(8); }
                    Wait(step.Ms);
                    for (int i = codes.Count - 1; i >= 0; i--) Let("key " + codes[i]);
                    break;
                case "press":
                    MayType(frame);
                    Hold("scan " + step.Scan, Combo.Name(step.Scan), Inject.Scan(step.Scan, true), Inject.Scan(step.Scan, false), true);
                    break;
                case "release":
                    Let("scan " + step.Scan);
                    break;
                case "turn":
                    MayTouch(Here(), frame);
                    Turn(step);
                    break;
                case "wait":
                    Wait(step.Ms);
                    break;
                case "until_change":
                    int enough = Math.Max(4, Math.Min(60, step.Rect.W * step.Rect.H / 50));  // 光标闪一下不算
                    for (long until = clock.ElapsedMilliseconds + step.Ms; ; )
                    {
                        if (Look(frame, step.Rect, false) && eye.Different(enough) >= enough) return;
                        if (clock.ElapsedMilliseconds >= until) throw new Wrong("等了 " + (step.Ms / 1000.0).ToString("0.#") + " 秒，那块画面没有变");
                        Wait(50);
                    }
            }
        }

        static Spot Here() { Spot at; Win.GetCursorPos(out at); return at; }

        /// <summary>图里的位置现在在桌面哪里：窗口或目标挪过就跟着挪。</summary>
        Spot Place(Frame frame, double x, double y)
        {
            Spot at = frame.ToDesktop(x, y), by = Drift(frame);
            return new Spot(at.X + by.X, at.Y + by.Y);
        }

        void Go(Func<Spot> where, int ms)
        {
            Spot from = Here(), to = where();
            if (ms < 0) ms = Curve.Time(Curve.Far(from, to));
            double bend = (random.NextDouble() * 0.7 + 0.3) * (random.Next(2) == 0 ? -1 : 1);
            var walked = Stopwatch.StartNew();
            for (double t = 0; ms > 0 && t < 1; t = walked.Elapsed.TotalMilliseconds / ms)
            {
                Spot at = Curve.At(from, to, t, bend);
                bool dragging;
                lock (gate) dragging = grip.Mouse;
                Emit(dragging ? at : (Spot?)null, Inject.Move(at));  // 没按着鼠标时，路上经过别的窗口不要紧
                Wait(8);
            }
            to = where();  // 走的这会儿窗口可能又挪了，最后按现在的位置落下
            Emit(to, Inject.Move(to));
        }

        /// <summary>转视角。游戏常把鼠标锁在中间反复拉回去，所以只发挪了多少，不管鼠标现在在哪。</summary>
        void Turn(Step step)
        {
            var done = new Spot();
            for (var spent = Stopwatch.StartNew(); ; Wait(8))
            {
                Spot due = Curve.Turned(step.Dx, step.Dy, step.Ms, spent.Elapsed.TotalMilliseconds);
                if (due.X != done.X || due.Y != done.Y) Emit(Here(), Inject.Turn(due.X - done.X, due.Y - done.Y));
                done = due;
                if (due.X == step.Dx && due.Y == step.Dy) return;
            }
        }

        void Drag(Step step, Frame frame)
        {
            Spot by = Drift(frame);
            Spot[] path = step.Path.Select(point => { Spot at = frame.ToDesktop(point[0], point[1]); return new Spot(at.X + by.X, at.Y + by.Y); }).ToArray();
            foreach (Spot at in path) NotOurs(at);
            MayTouch(path[0], frame);
            Go(() => path[0], -1);
            MayTouch(path[0], frame);
            Hold(step.Button);
            Wait(60);
            var walked = Stopwatch.StartNew();
            for (double t = 0; step.Ms > 0 && t < 1; t = walked.Elapsed.TotalMilliseconds / step.Ms)
            {
                Spot at = Curve.Along(path, t * t * (3 - 2 * t));
                Emit(at, Inject.Move(at));
                Wait(8);
            }
            Emit(path[path.Length - 1], Inject.Move(path[path.Length - 1]));
            Wait(60);
            Let("mouse " + step.Button);
        }

        void Type(Step step, Frame frame)
        {
            double gap = 1000 / step.Cps;
            var typed = Stopwatch.StartNew();
            int count = 0;
            for (int i = 0; i < step.Text.Length; i++)
            {
                MayType(frame);  // 每个字之前都看一眼，免得半路弹出同意窗口，字打到那里去
                char letter = step.Text[i];
                if (letter == '\n' || letter == '\t')
                {
                    int code = letter == '\n' ? 0x0D : 0x09;
                    Emit(null, Inject.Press(code, true), Inject.Press(code, false));
                }
                else if (char.IsHighSurrogate(letter) && i + 1 < step.Text.Length)
                {
                    char second = step.Text[++i];
                    Emit(null, Inject.Letter(letter, true), Inject.Letter(second, true), Inject.Letter(letter, false), Inject.Letter(second, false));
                }
                else Emit(null, Inject.Letter(letter, true), Inject.Letter(letter, false));
                count++;
                Wait(count * gap - typed.Elapsed.TotalMilliseconds);
            }
        }

        /// <summary>抓 until_change 看的那块。keep：留作以后比较的样子。</summary>
        bool Look(Frame frame, Box part, bool keep)
        {
            Box where = frame.ToDesktop(part);
            Spot by = Drift(frame);
            where = where.Shift(by.X, by.Y);
            bool ok;
            if (frame.Window != 0) { ok = eye.Window(new IntPtr(frame.Window)); if (ok) eye.Narrow(where); }
            else ok = eye.Screen(where.Cut(Desktop.Whole()));
            if (keep) { if (ok) eye.Remember(); else throw new Wrong("现在看不到那块画面"); }
            return ok;
        }

        // ---- 能不能碰 ----

        void NotOurs(Spot at)
        {
            if (Own.Island.Has(at))
            {
                Dodge(at);
                if (!Until(800, () => !Own.Island.Has(at))) throw new Wrong("那里压着协助程序的状态条，它没能让开，过一会儿再点");
            }
            if (Win.Owner(Win.WindowFromPoint(at)) == Win.Self) throw new Wrong("那里是协助程序自己的窗口，不能点");
        }

        void MayTouch(Spot at, Frame frame)
        {
            NotOurs(at);
            if (Fence != null) { Front(at); return; }
            IntPtr top = Win.GetAncestor(Win.WindowFromPoint(at), 2);
            if (frame != null && frame.Window != 0 && !Belongs(top, new IntPtr(frame.Window)))
            {
                Raise(new IntPtr(frame.Window));
                Wait(80);
                NotOurs(at);
                top = Win.GetAncestor(Win.WindowFromPoint(at), 2);
                if (!Belongs(top, new IntPtr(frame.Window))) throw new Wrong("那个位置被别的窗口挡住了");
            }
            if (Win.Above(Win.Owner(top))) throw new Wrong("那个窗口是用管理员身份开的，要对方用管理员身份重新打开协助程序才能点");
        }

        /// <summary>
        /// 只操作一个窗口的场次，动手前先看窗口在不在前面，不在就提一次，还不行就算了。
        /// 按着东西的时候不提：半路换了窗口，说明有人在用别的，直接停下松手。
        /// </summary>
        void Front(Spot? at)
        {
            string why = Fence.Why(at);
            if (why.Length == 0) return;
            bool holding;
            lock (gate) holding = grip.Count > 0;
            if (!raised && !holding && !Fence.Gone)
            {
                if (Win.IsHungAppWindow(Fence.Window)) throw new Wrong("那个程序现在没有响应");
                Wait(0);  // 刚被叫停就别再去抢前台
                raised = true;
                Fence.Raise();
                for (int i = 0; i < 10 && why.Length > 0; i++) { Wait(50); why = Fence.Why(at); }
            }
            if (why.Length > 0) throw new Wrong(why);
        }

        /// <summary>就是那个窗口，或者它弹出来的菜单、对话框。同一个程序的另一个大窗口不算。</summary>
        public static bool Belongs(IntPtr top, IntPtr wanted)
        {
            if (top == wanted || Win.GetAncestor(top, 3) == wanted) return true;
            return Win.Owner(top) == Win.Owner(wanted) && (Win.GetWindowLong(top, -16) & 0xC00000) != 0xC00000;
        }

        /// <summary>提到最前面。先置顶再取消，不抢键盘焦点；接下来那一下点击自然会激活它。</summary>
        public static void Raise(IntPtr window)
        {
            const int Still = 0x0001 | 0x0002 | 0x0010;
            if (Win.IsIconic(window)) Win.ShowWindow(window, 9);
            bool always = (Win.GetWindowLong(window, -20) & 8) != 0;
            Win.SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, Still);
            if (!always) Win.SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, Still);
        }

        // ---- 切换窗口、打开程序 ----

        IntPtr Movable(IntPtr window)
        {
            Desktop.WindowOf(new View().Pin(window.ToInt64()));
            if (Win.GetAncestor(window, 2) != window || !Win.IsWindowVisible(window)) throw new Wrong("不能选这个窗口，用 windows 重新列一遍");
            if (Win.IsHungAppWindow(window)) throw new Wrong("那个程序现在没有响应");
            if (Win.Above(Win.Owner(window))) throw new Wrong("那个窗口是用管理员身份开的，要对方用管理员身份重新打开协助程序才能动它");
            return window;
        }

        /// <summary>切到最前面，键盘也交给它。Windows 只让刚发过输入的程序这么做，所以先发一个什么都不动的鼠标事件。</summary>
        void Switch(IntPtr window)
        {
            Movable(window);
            Raise(window);
            Put(new Inject.Item());
            Win.SetForegroundWindow(window);
            if (!Until(1000, () => Hands.Belongs(Win.GetForegroundWindow(), window))) throw new Wrong("没能切到那个窗口，可能有别的窗口拦着，先看看画面");
            Wait(120);  // 还原、换前台的动画走完，键盘焦点才稳
        }

        void Tuck(IntPtr window)
        {
            Movable(window);
            Win.ShowWindow(window, 6);
            if (!Until(1000, () => Win.IsIconic(window))) throw new Wrong("那个窗口收不起来");
            Wait(120);
        }

        void OpenApp(string name)
        {
            IntPtr before = Win.GetForegroundWindow();
            StartMenu.Open(name);
            Until(5000, () => { IntPtr now = Win.GetForegroundWindow(); return now != before && now != IntPtr.Zero && Win.Owner(now) != Win.Self; });
            Wait(300);
        }

        bool Until(int ms, Func<bool> ready)
        {
            for (long until = clock.ElapsedMilliseconds + ms; !ready(); Wait(50)) if (clock.ElapsedMilliseconds >= until) return false;
            return true;
        }

        /// <summary>
        /// 最前面是协助程序的主窗口：收起来，换到后面那个。Alt+Tab、别的窗口关掉以后都可能轮到它。
        /// 有弹窗在等主人选时不动，字也不能打进去。
        /// </summary>
        void StepBack(IntPtr ours)
        {
            if (Own.Asking) return;
            IntPtr next = Desktop.Front();
            if (!Win.IsIconic(ours)) Win.ShowWindow(ours, 6);
            if (next != IntPtr.Zero) { Raise(next); Put(new Inject.Item()); Win.SetForegroundWindow(next); }
            Until(600, () => { IntPtr now = Win.GetForegroundWindow(); return now != IntPtr.Zero && Win.Owner(now) != Win.Self; });
        }

        void MayType(Frame frame)
        {
            if (Fence != null) { Front(null); return; }
            IntPtr front = Win.GetForegroundWindow();
            if (front != IntPtr.Zero && Win.Owner(front) == Win.Self) { StepBack(front); front = Win.GetForegroundWindow(); }
            int owner = front == IntPtr.Zero ? 0 : Win.Owner(front);
            if (owner == Win.Self) throw new Wrong("最前面是协助程序自己的窗口，不能往里打字");
            if (frame != null && frame.Window != 0 && owner != Win.Owner(new IntPtr(frame.Window))) throw new Wrong("要打字的窗口不在最前面，先点它一下");
            if (owner != 0 && Win.Above(owner)) throw new Wrong("最前面的窗口是用管理员身份开的，要对方用管理员身份重新打开协助程序才能输入");
        }

        // ---- 发出去 ----

        void Wait(double ms)
        {
            if (beat.Wait(ms, halt)) throw new Halted();
            if (clock.ElapsedMilliseconds > Act.MostMs + 500) throw new Wrong("做了 30 秒还没做完，停下了");
        }

        void Put(params Inject.Item[] items)
        {
            lock (gate)
            {
                if (halt.WaitOne(0)) throw new Halted();
                if (!Inject.Send(Inject.Mark, items)) throw new Wrong("Windows 现在不让操作，多半是弹出了管理员确认或者锁了屏");
            }
        }

        /// <summary>
        /// 除了松手，都从这里发。at 是鼠标要落在哪。只操作一个窗口的场次，核对和发送在同一把锁里紧挨着，中间只差几微秒；
        /// 前台真的正好在这会儿换了，最多漏过去这一小下，下一小段再核对就会停下松手，按着不动时 Mind 也会看到。
        /// </summary>
        void Emit(Spot? at, params Inject.Item[] items)
        {
            lock (gate)
            {
                string why = Fence == null ? "" : Fence.Why(at);
                if (why.Length > 0) throw new Wrong(why);
                Put(items);
            }
        }

        void Hold(string button)
        {
            lock (gate)
            {
                Emit(Here(), Inject.Button(button, true));
                grip.Add("mouse " + button, "", Inject.Button(button, false), Now, Fence != null);
            }
        }

        /// <summary>按住一个键。和已经按着的凑成不许的组合就不按。</summary>
        void Hold(string id, string name, Inject.Item down, Inject.Item up, bool watched)
        {
            lock (gate)
            {
                string why = Combo.Why(grip.Names.Concat(Inject.Modifiers()).Concat(new[] { name }), Fence != null);
                if (why.Length > 0) throw new Wrong(why);
                Emit(null, down);
                grip.Add(id, name, up, Now, watched);
            }
        }

        /// <summary>松手，不管窗口在不在前面都做。没按着就不用松。</summary>
        void Let(string id)
        {
            long owed;
            lock (gate) owed = grip.Owes(id, Now);
            if (owed > 0) Wait(owed);
            lock (gate) grip.Let(up => { Put(up); return true; }, id);
        }
    }

    /// <summary>看对方有没有自己动键盘鼠标，外加 Ctrl+Alt+F12。只记“动了”，不看也不存按的是什么键。</summary>
    sealed class Guard : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct MouseEvent { public Spot At; public int Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct KeyEvent { public int Code, Scan, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct Message { public IntPtr Window; public int What; public IntPtr A, B; public int Time; public Spot At; public int More; }
        delegate IntPtr Hook(int code, IntPtr what, IntPtr data);

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int kind, Hook hook, IntPtr module, int thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr what, IntPtr data);
        [DllImport("user32.dll")] static extern int GetMessage(out Message message, IntPtr window, int from, int to);
        [DllImport("user32.dll")] static extern bool PostThreadMessage(int thread, int what, IntPtr a, IntPtr b);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, int with, int key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        /// <summary>测试用的程序里，带这个记号的输入当成是人动的。正式的程序里没有这回事。</summary>
        public static readonly IntPtr Pretend = new IntPtr(0x7E57);

        readonly Hook mouse, keyboard;  // 留着引用，不然会被回收
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        int thread, moved, movedAt;

        /// <summary>对方动了就响。在钩子里只做这一件事，不耽误对方的鼠标。</summary>
        public readonly AutoResetEvent Acted = new AutoResetEvent(false);
        /// <summary>点了暂停或继续，叫醒看着的那个线程。</summary>
        public readonly AutoResetEvent Nudge = new AutoResetEvent(false);
        /// <summary>按了 Ctrl+Alt+F12。</summary>
        public Action Emergency = delegate { };
        /// <summary>鼠标最后一次是对方动的，不是我们动的。</summary>
        public volatile bool TheirMouse = true;
        public bool Working;

        public Guard()
        {
            mouse = OnMouse;
            keyboard = OnKey;
            new Thread(Listen) { IsBackground = true, Name = "钩子", Priority = ThreadPriority.Highest }.Start();
            ready.WaitOne(3000);
        }

        void Listen()
        {
            thread = GetCurrentThreadId();
            IntPtr module = GetModuleHandle(null), one = SetWindowsHookEx(14, mouse, module, 0), two = SetWindowsHookEx(13, keyboard, module, 0);
            bool key = RegisterHotKey(IntPtr.Zero, 1, 0x4000 | 1 | 2, 0x7B);
            Working = one != IntPtr.Zero && two != IntPtr.Zero;
            ready.Set();
            Message message;
            while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0) if (message.What == 0x0312) Rescue();
            if (key) UnregisterHotKey(IntPtr.Zero, 1);
            if (one != IntPtr.Zero) UnhookWindowsHookEx(one);
            if (two != IntPtr.Zero) UnhookWindowsHookEx(two);
        }

        void Rescue() { ThreadPool.QueueUserWorkItem(delegate { Emergency(); }); }

        static bool Real(bool injected, IntPtr extra)
        {
            if (extra == Inject.Mark) return false;
#if TESTS
            if (extra == Pretend) return true;
#endif
            // 触摸屏上点一下，系统也会标成“注入”，但那是真人的手指
            return !injected || (extra.ToInt64() & 0xFFFFFF00) == 0xFF515700;
        }

        IntPtr OnMouse(int code, IntPtr what, IntPtr data)
        {
            if (code == 0)
            {
                var one = (MouseEvent)Marshal.PtrToStructure(data, typeof(MouseEvent));
                bool real = Real((one.Flags & 1) != 0, one.Extra);
                TheirMouse = real;
                if (real && (what.ToInt32() != 0x0200 || Far(one))) Acted.Set();
            }
            return CallNextHookEx(IntPtr.Zero, code, what, data);
        }

        /// <summary>桌子震一下鼠标也会跳一两个像素，那种不算。</summary>
        bool Far(MouseEvent one)
        {
            Spot before;
            Win.GetCursorPos(out before);
            if (one.Time - movedAt > 250) moved = 0;
            movedAt = one.Time;
            moved += Math.Abs(one.At.X - before.X) + Math.Abs(one.At.Y - before.Y);
            return moved >= 4;
        }

        IntPtr OnKey(int code, IntPtr what, IntPtr data)
        {
            if (code == 0)
            {
                var one = (KeyEvent)Marshal.PtrToStructure(data, typeof(KeyEvent));
                if (Real((one.Flags & 0x10) != 0, one.Extra))
                {
                    if (one.Code == 0x7B && Win.GetAsyncKeyState(0x11) < 0 && Win.GetAsyncKeyState(0x12) < 0) Rescue();
                    Acted.Set();
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, what, data);
        }

        public void Dispose() { PostThreadMessage(thread, 0x0012, IntPtr.Zero, IntPtr.Zero); }
    }
}
