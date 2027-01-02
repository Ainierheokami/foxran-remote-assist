// 协议第 2 版里不碰桌面的部分：权限、画面选择、动作校验、坐标换算、轨迹、丢帧、找目标。
// 说明在 docs/protocol.md。服务器发来的东西一律当成不可信的，先在这里查过再用。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace FoxranAssist
{
    /// <summary>服务器发来的东西不对。里面的话能直接回过去。</summary>
    public class Wrong : Exception
    {
        public int Step = -1;
        public Wrong(string message) : base(message) { }
    }

    /// <summary>桌面上的一块地方，物理像素，多屏时可以是负数。</summary>
    public struct Box
    {
        public int X, Y, W, H;
        public Box(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
        public int Right { get { return X + W; } }
        public int Bottom { get { return Y + H; } }
        public bool Empty { get { return W <= 0 || H <= 0; } }
        public bool Has(Spot at) { return at.X >= X && at.X < Right && at.Y >= Y && at.Y < Bottom; }
        public Box Grow(int by) { return new Box(X - by, Y - by, W + by * 2, H + by * 2); }
        public Box Shift(int dx, int dy) { return new Box(X + dx, Y + dy, W, H); }
        public Box Cut(Box other)
        {
            int x = Math.Max(X, other.X), y = Math.Max(Y, other.Y);
            return new Box(x, y, Math.Max(0, Math.Min(Right, other.Right) - x), Math.Max(0, Math.Min(Bottom, other.Bottom) - y));
        }
        public bool Same(Box other) { return X == other.X && Y == other.Y && W == other.W && H == other.H; }
        public int[] List() { return new[] { X, Y, W, H }; }
        public override string ToString() { return X + "," + Y + "," + W + "," + H; }
    }

    public struct Spot
    {
        public int X, Y;
        public Spot(int x, int y) { X = x; Y = y; }
    }

    /// <summary>从 JSON 里取值，类型不对就报错，不猜。</summary>
    public static class Pick
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32000000, RecursionLimit = 20 };

        public static Dictionary<string, object> Parse(string text)
        {
            object data = null;
            try { data = Json.DeserializeObject(text); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return data as Dictionary<string, object>;
        }

        public static string Write(object data) { return Json.Serialize(data); }

        public static object Any(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        public static string Text(Dictionary<string, object> data, string key, string other = "")
        {
            object value = Any(data, key);
            if (value == null) return other;
            if (value is string) return (string)value;
            throw new Wrong(key + " 要写成文字");
        }

        public static double Number(object value, string name)
        {
            if (value is int || value is long || value is decimal || value is double)
            {
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (Math.Abs(number) <= 1e9) return number;
            }
            throw new Wrong(name + " 要写成数字");
        }

        public static double Number(Dictionary<string, object> data, string key, double other)
        {
            object value = Any(data, key);
            return value == null ? other : Number(value, key);
        }

        public static int Whole(Dictionary<string, object> data, string key, int other, int least, int most)
        {
            return (int)Math.Max(least, Math.Min(most, Math.Round(Number(data, key, other))));
        }

        public static double[] Numbers(object value, int count, string name)
        {
            var list = value as object[];
            if (list == null || list.Length != count) throw new Wrong(name + " 要写成 " + count + " 个数字");
            return list.Select(one => Number(one, name)).ToArray();
        }

        public static Box Rect(Dictionary<string, object> data, string key)
        {
            double[] four = Numbers(Any(data, key), 4, key);
            if (four[2] < 1 || four[3] < 1) throw new Wrong(key + " 的宽和高要大于 0");
            return new Box((int)Math.Round(four[0]), (int)Math.Round(four[1]), (int)Math.Round(four[2]), (int)Math.Round(four[3]));
        }
    }

    /// <summary>电脑主人定的五项权限。只有他自己在界面上能改。</summary>
    public class Permits
    {
        public const string Folder = "folder", Picture = "screenshot", Run = "run", Write = "write_file", Control = "control";
        public const string Ask = "ask", Always = "always", Never = "never";
        public static readonly string[] Kinds = { Folder, Picture, Run, Write, Control };

        readonly Dictionary<string, string> now = new Dictionary<string, string>();

        public Permits() { foreach (string kind in Kinds) now[kind] = kind == Folder || kind == Picture ? Ask : Never; }

        public string this[string kind]
        {
            get { lock (now) { string value; return now.TryGetValue(kind, out value) ? value : Never; } }
            set
            {
                if (!Kinds.Contains(kind) || (value != Ask && value != Always && value != Never)) throw new ArgumentException(kind + "=" + value);
                lock (now) { now[kind] = value; if (value != Always) debug = false; }
            }
        }

        bool debug;

        /// <summary>调试模式：五项全是直接允许，连写到开机启动那种地方也不再单独问。收紧任何一项就自己关掉。</summary>
        public bool Debug
        {
            get { lock (now) return debug; }
            set { lock (now) { debug = value; if (value) foreach (string kind in Kinds) now[kind] = Always; } }
        }

        public Dictionary<string, string> All() { lock (now) return new Dictionary<string, string>(now); }
        public void Take(Dictionary<string, string> other) { foreach (var item in other) this[item.Key] = item.Value; }
        public Permits Copy() { var made = new Permits(); made.Take(All()); made.Debug = Debug; return made; }

        /// <summary>看屏幕和动键鼠一起要的时候，合起来是什么：不许 > 要问 > 直接允许。</summary>
        public string Together(params string[] kinds)
        {
            string[] each = kinds.Select(kind => this[kind]).ToArray();
            return each.Contains(Never) ? Never : each.Contains(Ask) ? Ask : Always;
        }
    }

    /// <summary>要看哪里。</summary>
    public class View
    {
        public string Mode = "screen", Screen = "";
        public Box Rect;
        public long Window;
        public int Margin = 40, Wide = 640, High = 360, Fps = 15, Max = 1280, Quality = 60;
        bool named;  // 写了要看哪种

        /// <summary>still：单张截图，没写 max 就不缩小。</summary>
        public static View Parse(Dictionary<string, object> data, bool still = false)
        {
            var view = new View();
            if (still) view.Max = 0;
            if (data == null) return view;
            view.named = Pick.Any(data, "mode") != null;
            view.Mode = Pick.Text(data, "mode", "screen");
            view.Fps = Pick.Whole(data, "fps", 15, 1, 30);
            if (Pick.Any(data, "max") != null) view.Max = Pick.Whole(data, "max", 1280, 320, 2560);
            view.Quality = Pick.Whole(data, "quality", 60, 30, 90);
            switch (view.Mode)
            {
                case "screen":
                    view.Screen = Convert.ToString(Pick.Any(data, "screen") ?? "", CultureInfo.InvariantCulture);
                    break;
                case "region":
                    view.Rect = Pick.Rect(data, "rect");
                    break;
                case "target":
                    view.Rect = Pick.Rect(data, "rect");
                    view.Margin = Pick.Whole(data, "margin", 40, 0, 1000);
                    break;
                case "window":
                    view.Window = IdOf(Pick.Text(data, "window"));
                    break;
                case "cursor":
                    if (Pick.Any(data, "size") != null)
                    {
                        double[] size = Pick.Numbers(Pick.Any(data, "size"), 2, "size");
                        view.Wide = (int)Math.Max(64, Math.Min(3840, size[0]));
                        view.High = (int)Math.Max(64, Math.Min(2160, size[1]));
                    }
                    break;
                default:
                    throw new Wrong("不认识这种画面选择：" + view.Mode);
            }
            return view;
        }

        /// <summary>窗口编号，写成 0x50a2 这样。</summary>
        public static long IdOf(string text)
        {
            long id;
            if (!text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || !long.TryParse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id) || id == 0) throw new Wrong("窗口编号不对");
            return id;
        }

        /// <summary>只操作一个窗口的场次，画面固定在那个窗口上，只能换快慢和画质。</summary>
        public View Pinned(long window)
        {
            if (named && (Mode != "window" || Window != window)) throw new Wrong("这一场只能看选定的那个窗口");
            return Pin(window);
        }
        public View Pin(long window) { Mode = "window"; Window = window; return this; }

        /// <summary>和另一个要的是不是同一块、同样的画质。</summary>
        public bool Same(View other)
        {
            return Mode == other.Mode && Screen == other.Screen && Rect.Same(other.Rect) && Window == other.Window && Margin == other.Margin && Wide == other.Wide && High == other.High && Fps == other.Fps && Max == other.Max && Quality == other.Quality;
        }

        /// <summary>按长边上限缩小，不放大。</summary>
        public static void Fit(int w, int h, int max, out int wide, out int high)
        {
            double by = max <= 0 ? 1 : Math.Min(1.0, (double)max / Math.Max(w, h));
            wide = Math.Max(1, (int)Math.Round(w * by));
            high = Math.Max(1, (int)Math.Round(h * by));
        }
    }

    /// <summary>发出去的一帧：头里的内容，加上当时看的是哪个窗口、哪个目标。</summary>
    public class Frame
    {
        public int N, W, H;
        public long At, Tick;
        public Box Rect;
        public Spot? Cursor;  // 桌面上的位置
        public bool Same, Lost;
        public int View;      // 第几次换的画面
        public long Window;   // 看窗口时是它的编号
        public Box? Target;   // 跟着目标走时，目标当时在哪里

        /// <summary>4 字节长度 + JSON 头。图接在后面。</summary>
        public byte[] Head()
        {
            object cursor = null;
            if (Cursor.HasValue && Rect.Has(Cursor.Value)) cursor = new[] { (int)((Cursor.Value.X - Rect.X + 0.5) * W / Rect.W), (int)((Cursor.Value.Y - Rect.Y + 0.5) * H / Rect.H) };
            byte[] text = Encoding.UTF8.GetBytes(Pick.Write(new Dictionary<string, object> { { "n", N }, { "at", At }, { "w", W }, { "h", H }, { "rect", Rect.List() }, { "cursor", cursor }, { "same", Same }, { "lost", Lost } }));
            var made = new byte[4 + text.Length];
            for (int i = 0; i < 4; i++) made[i] = (byte)(text.Length >> (24 - i * 8));
            Buffer.BlockCopy(text, 0, made, 4, text.Length);
            return made;
        }

        /// <summary>图里的像素换成桌面上的位置，取那个像素盖住的中间。</summary>
        public Spot ToDesktop(double x, double y)
        {
            if (x < 0 || y < 0 || x > W || y > H) throw new Wrong("位置不在这一帧画面里");
            return new Spot(Math.Min(Rect.Right - 1, Rect.X + (int)Math.Floor((x + 0.5) * Rect.W / W)), Math.Min(Rect.Bottom - 1, Rect.Y + (int)Math.Floor((y + 0.5) * Rect.H / H)));
        }

        public Box ToDesktop(Box part)
        {
            Spot from = ToDesktop(part.X, part.Y), to = ToDesktop(Math.Min(W - 1, part.Right - 1), Math.Min(H - 1, part.Bottom - 1));
            return new Box(from.X, from.Y, Math.Max(1, to.X - from.X + 1), Math.Max(1, to.Y - from.Y + 1));
        }
    }

    /// <summary>记住发过的帧在哪里。模型想一次可能要几十秒，所以至少留 60 秒、至少 120 帧。</summary>
    public class History
    {
        const int Least = 120, KeepMs = 65000;
        readonly Queue<Frame> frames = new Queue<Frame>();

        public void Add(Frame frame)
        {
            lock (frames)
            {
                frames.Enqueue(frame);
                while (frames.Count > Least && frame.Tick - frames.Peek().Tick > KeepMs) frames.Dequeue();
            }
        }

        public Frame Find(int n)
        {
            lock (frames)
                foreach (Frame frame in frames) if (frame.N == n) return frame;
            throw new Wrong("这一帧太早了，看一眼新的画面再来");
        }

        public int Count { get { lock (frames) return frames.Count; } }
    }

    /// <summary>服务器没确认的最多 6 帧。对面慢的时候宁可少发，也不让画面越来越旧。</summary>
    public class Flow
    {
        const int Most = 6, SlowMs = 700;
        readonly Queue<Frame> waiting = new Queue<Frame>();

        public bool CanSend(long now)
        {
            lock (waiting) return waiting.Count < Most && (waiting.Count < 2 || now - waiting.Peek().Tick < SlowMs);
        }
        public void Sent(Frame frame) { lock (waiting) waiting.Enqueue(frame); }
        /// <summary>返回这一帧从发出到确认用了多久，早就确认过的是 -1。</summary>
        public long Ack(int n, long now = 0)
        {
            long took = -1;
            lock (waiting) while (waiting.Count > 0 && waiting.Peek().N <= n) took = now - waiting.Dequeue().Tick;
            return took;
        }
        /// <summary>最早那帧等了多久。</summary>
        public long Oldest(long now) { lock (waiting) return waiting.Count == 0 ? 0 : now - waiting.Peek().Tick; }
        public void Clear() { lock (waiting) waiting.Clear(); }
    }

    /// <summary>网络跟不上时把图压小一点：宁可糊一点，也要动得起来。看的是比最快的时候多等了多久，离得远的不吃亏。</summary>
    public class Ease
    {
        const int Least = 45, Cut = 10, Back = 5, LateMs = 250, FineMs = 100;
        readonly object gate = new object();
        double late, best = double.MaxValue;
        long next;
        int less;

        public void Clear() { lock (gate) { late = 0; best = double.MaxValue; next = 0; } }
        public void Took(long ms, long now)
        {
            lock (gate)
            {
                best = Math.Min(best, ms);
                late = late * 0.7 + (ms - best) * 0.3;
                if (now < next) return;
                if (late > LateMs && less < 100) { less += Cut; next = now + 1000; }
                else if (late < FineMs && less > 0) { less = Math.Max(0, less - Back); next = now + 3000; }
            }
        }
        public int Quality(int wanted)
        {
            lock (gate)
            {
                less = Math.Min(less, Math.Max(0, wanted - Least));
                return wanted - less;
            }
        }
    }

    /// <summary>为什么停着。管理员确认 > 点了暂停 > 对方在用键鼠（停手 3 秒算用完）。</summary>
    public class Pauses
    {
        public const int QuietMs = 3000;
        public volatile bool Button, Secure;
        long lastUser = long.MinValue / 2;

        public void User(long now) { System.Threading.Interlocked.Exchange(ref lastUser, now); }
        public string Why(long now)
        {
            if (Secure) return "secure";
            if (Button) return "button";
            return now - System.Threading.Interlocked.Read(ref lastUser) < QuietMs ? "user" : "";
        }
    }

    /// <summary>一步动作。坐标还是图里的像素。</summary>
    public class Step
    {
        public string Do, Button = "left", Text = "";  // open 时 Text 是程序名
        public long Window;  // front、minimize 要动的窗口
        public bool Placed;
        public double X, Y, Cps = 25;
        public int Ms = -1, Count = 1, Dx, Dy;
        public double[][] Path;
        public string[] Keys;
        public Box Rect;
        public int Part;  // 控件编号，用它就不用坐标
        public int Scan;  // 按键的扫描码，扩展键带 0xE000
        /// <summary>不看画面，也就不用管是哪一帧。</summary>
        public bool Blind { get { return Do == "press" || Do == "release" || Do == "turn" || Do == "wait" || Desk; } }
        /// <summary>切换窗口、最小化、打开程序。</summary>
        public bool Desk { get { return Do == "front" || Do == "minimize" || Do == "open"; } }
        /// <summary>只是等和松手，窗口在不在前面都能做。</summary>
        public bool Idle { get { return Do == "release" || Do == "up" || Do == "wait" || Do == "until_change"; } }
    }

    /// <summary>这一场要操作什么。标题和程序名是自己查的，不听服务器的。Window 是 0 就是整台电脑。</summary>
    public class Aim
    {
        public long Window;
        public string Title = "", App = "";
        public bool Game;
        public bool One { get { return Window != 0; } }
        public string Name { get { return "「" + Plain.Line(Title, 24, "…") + "」"; } }
    }

    /// <summary>哪些键不许一起按。先按住一个再按另一个也算一起。</summary>
    public static class Combo
    {
        /// <summary>方向键、右边的 Ctrl、Alt 这些带 0xE000 的。没列的是 Win、截图、睡眠、关机、打开计算器之类，会跑到窗口外面去，不给按。</summary>
        static readonly int[] Extended = { 0x1C, 0x1D, 0x35, 0x38, 0x47, 0x48, 0x49, 0x4B, 0x4D, 0x4F, 0x50, 0x51, 0x52, 0x53, 0x5D };

        public static bool Allowed(int scan)
        {
            return (scan & 0xFF00) == 0xE000 ? Extended.Contains(scan & 0xFF) : scan >= 1 && scan <= 0x7F && scan != 0x54;  // 0x54 是 Alt+截图
        }

        /// <summary>扫描码是哪个键。只认下面要用到的，别的都写成编号。</summary>
        public static string Name(int scan)
        {
            switch (scan)
            {
                case 0x1D: case 0xE01D: return "ctrl";
                case 0x38: case 0xE038: return "alt";
                case 0x2A: case 0x36: return "shift";
                case 0x01: return "esc";
                case 0x0F: return "tab";
                case 0x26: return "l";
                case 0x3E: return "f4";
                case 0x58: return "f12";
                case 0x53: case 0xE053: return "delete";
                default: return "scan" + scan;
            }
        }

        /// <summary>这些键一起按着为什么不行，空的就是可以。one：只操作一个窗口的场次，切走、关掉窗口的也不许。</summary>
        public static string Why(IEnumerable<string> keys, bool one)
        {
            var down = new HashSet<string>(keys);
            bool ctrl = down.Contains("ctrl"), alt = down.Contains("alt"), win = down.Contains("win");
            if (win && down.Contains("l")) return "不能锁屏";
            if (ctrl && alt && down.Contains("delete")) return "不能按 Ctrl+Alt+Del";
            if (ctrl && alt && down.Contains("f12")) return "Ctrl+Alt+F12 留给对方，用来随时停下";
            if (!one) return "";
            if (win) return "这一场只能操作选定的窗口，不能按 Win 键";
            if (alt && (down.Contains("tab") || down.Contains("esc") || down.Contains("f4"))) return "这一场只能操作选定的窗口，不能按 Alt+Tab、Alt+Esc、Alt+F4";
            if (ctrl && down.Contains("esc")) return "这一场只能操作选定的窗口，不能按 Ctrl+Esc、Ctrl+Shift+Esc";
            return "";
        }
    }

    /// <summary>现在按着什么、按了多久、对面多久没说话。只记账，真正按和松在 Input.cs。</summary>
    public class Grip<T>
    {
        public const int SilentMs = 3000, LeastMs = 30;
        class Held { public string Id, Name; public T Up; public long At; public bool Watched; }
        readonly List<Held> all = new List<Held>();
        long heard;

        public int Count { get { return all.Count; } }
        public string[] Names { get { return all.Select(one => one.Name).ToArray(); } }
        /// <summary>对面来了新的动作，或者说了一声还在。</summary>
        public void Heard(long now) { heard = now; }
        public bool Holds(string id) { return all.Any(one => one.Id == id); }
        /// <summary>按着鼠标没有。</summary>
        public bool Mouse { get { return all.Any(one => one.Id.StartsWith("mouse", StringComparison.Ordinal)); } }

        /// <summary>up：松开它要发什么。watched：对面没声音就要松开的那种。</summary>
        public void Add(string id, string name, T up, long now, bool watched)
        {
            if (!Holds(id)) all.Add(new Held { Id = id, Name = name, Up = up, At = now, Watched = watched });
        }

        /// <summary>按得太短游戏认不出来：还要按几毫秒才能松。</summary>
        public long Owes(string id, long now)
        {
            Held held = all.FirstOrDefault(one => one.Id == id);
            return held == null ? 0 : Math.Max(0, held.At + LeastMs + 1 - now);
        }

        /// <summary>有东西按了 3 秒，这 3 秒里对面一点声音都没有。</summary>
        public bool Silent(long now) { return all.Any(one => one.Watched && now - Math.Max(one.At, heard) >= SilentMs); }

        /// <summary>松开，后按的先松。send 说没发出去的留着，以后再松。id 不写就是全部。</summary>
        public void Let(Func<T, bool> send, string id = null)
        {
            for (int i = all.Count - 1; i >= 0; i--)
                if ((id == null || all[i].Id == id) && send(all[i].Up)) all.RemoveAt(i);
        }
    }

    /// <summary>一串动作。整串先查一遍，有一步不对就一步都不做。</summary>
    public class Act
    {
        public const int MostSteps = 200, MostMs = 30000;
        public int Seq, On;
        public List<Step> Steps = new List<Step>();

        static readonly Dictionary<string, string> Alias = new Dictionary<string, string> {
            { "control", "ctrl" }, { "return", "enter" }, { "escape", "esc" }, { "del", "delete" }, { "ins", "insert" }, { "pgup", "pageup" }, { "pgdn", "pagedown" },
            { "windows", "win" }, { "meta", "win" }, { "super", "win" }, { "option", "alt" }, { "arrowup", "up" }, { "arrowdown", "down" }, { "arrowleft", "left" }, { "arrowright", "right" }, { " ", "space" }
        };
        public static readonly string[] Named = { "ctrl", "shift", "alt", "win", "enter", "esc", "tab", "space", "backspace", "delete", "insert", "home", "end", "pageup", "pagedown", "up", "down", "left", "right", "capslock", "printscreen", "menu" };

        public static Act Parse(Dictionary<string, object> data)
        {
            var act = new Act { Seq = (int)Pick.Number(data, "seq", 0), On = (int)Pick.Number(data, "on", 0) };
            var list = Pick.Any(data, "steps") as object[];
            if (list == null || list.Length == 0) throw new Wrong("没有动作");
            if (list.Length > MostSteps) throw new Wrong("动作太多，一次最多 " + MostSteps + " 步");
            double total = 0;
            for (int i = 0; i < list.Length; i++)
                try
                {
                    Step step = One(list[i] as Dictionary<string, object>);
                    act.Steps.Add(step);
                    total += Cost(step);
                    if (total > MostMs) throw new Wrong("动作太长，一次最多 30 秒，拆成几次");
                }
                catch (Wrong wrong) { wrong.Step = i; throw; }
            return act;
        }

        /// <summary>只操作一个窗口的场次不许做的，动手之前就挡掉。先后按住凑出来的，按的时候再查。</summary>
        public void OnlyOne()
        {
            for (int i = 0; i < Steps.Count; i++)
            {
                string no = Steps[i].Desk ? "这一场只能操作选定的窗口，不能切换窗口、打开程序" : Steps[i].Do == "type" ? "这一场只能操作选定的窗口，不能打字" : Steps[i].Do == "key" ? Combo.Why(Steps[i].Keys, true) : "";
                if (no.Length > 0) throw new Wrong(no) { Step = i };
            }
        }

        static double Cost(Step step)
        {
            if (step.Do == "type") return step.Text.Length * 1000.0 / step.Cps;
            if (step.Do == "until_change") return 0;  // 变了就往下走，用不满；真做的时候另外按 30 秒截止
            return Math.Max(0, step.Ms);
        }

        static Step One(Dictionary<string, object> data)
        {
            if (data == null) throw new Wrong("动作的写法不对");
            var step = new Step { Do = Pick.Text(data, "do") };
            if (Pick.Any(data, "ms") != null) step.Ms = Pick.Whole(data, "ms", 0, 0, MostMs);
            bool x = Pick.Any(data, "x") != null, y = Pick.Any(data, "y") != null;
            if (x != y) throw new Wrong("x 和 y 要一起写");
            step.Placed = x;
            if (Pick.Any(data, "part") != null)
            {
                step.Part = Pick.Whole(data, "part", 0, 0, int.MaxValue);
                if (step.Part == 0) throw new Wrong("控件编号不对");
                if (x) throw new Wrong("part 和 x、y 只写一样");
                if (step.Do != "click" && step.Do != "move" && step.Do != "scroll") throw new Wrong(step.Do + " 不能写 part");
            }
            step.X = Pick.Number(data, "x", 0);
            step.Y = Pick.Number(data, "y", 0);
            switch (step.Do)
            {
                case "move":
                    if (!x && step.Part == 0) throw new Wrong("要写移动到哪里");
                    break;
                case "click":
                    step.Count = Pick.Whole(data, "count", 1, 1, 3);
                    step.Button = Which(data);
                    break;
                case "down":
                case "up":
                    step.Button = Which(data);
                    break;
                case "drag":
                    step.Button = Which(data);
                    if (step.Ms < 0) step.Ms = 500;
                    var path = Pick.Any(data, "path") as object[];
                    if (path == null || path.Length < 2 || path.Length > 500) throw new Wrong("拖动的路径要 2 到 500 个点");
                    step.Path = path.Select(point => Pick.Numbers(point, 2, "path")).ToArray();
                    break;
                case "scroll":
                    step.Dx = Pick.Whole(data, "dx", 0, -100, 100);
                    step.Dy = Pick.Whole(data, "dy", 0, -100, 100);
                    if (step.Dx == 0 && step.Dy == 0) throw new Wrong("要写滚动几格");
                    break;
                case "type":
                    step.Text = Pick.Text(data, "text").Replace("\r\n", "\n").Replace('\r', '\n');
                    step.Cps = Math.Max(1, Math.Min(200, Pick.Number(data, "cps", 25)));
                    if (step.Text.Length == 0) throw new Wrong("没有要输入的文字");
                    break;
                case "key":
                    var keys = Pick.Any(data, "keys") as object[];
                    if (keys == null || keys.Length == 0 || keys.Length > 5) throw new Wrong("一次按 1 到 5 个键");
                    step.Keys = keys.Select(key => Key(key as string)).ToArray();
                    if (step.Ms < 0) step.Ms = 40;
                    string no = Combo.Why(step.Keys, false);
                    if (no.Length > 0) throw new Wrong(no);
                    break;
                case "press":
                case "release":
                    double scan = Pick.Number(data, "scan", 0);
                    step.Scan = (int)scan;
                    if (step.Scan != scan || !Combo.Allowed(step.Scan)) throw new Wrong("不能按这个扫描码：" + scan.ToString(CultureInfo.InvariantCulture));
                    break;
                case "turn":
                    step.Dx = Pick.Whole(data, "dx", 0, -10000, 10000);
                    step.Dy = Pick.Whole(data, "dy", 0, -10000, 10000);
                    step.Ms = Pick.Whole(data, "ms", 0, 0, 5000);
                    if (step.Dx == 0 && step.Dy == 0) throw new Wrong("要写转多少");
                    break;
                case "wait":
                    step.Ms = Pick.Whole(data, "ms", 300, 0, 5000);
                    break;
                case "until_change":
                    step.Rect = Pick.Rect(data, "rect");
                    if (step.Ms < 0) step.Ms = 3000;
                    break;
                case "front":
                case "minimize":
                    step.Window = View.IdOf(Pick.Text(data, "window"));
                    break;
                case "open":
                    step.Text = Plain.Line(Pick.Text(data, "app"), 100).Trim();
                    if (step.Text.Length == 0) throw new Wrong("要写打开哪个程序");
                    break;
                default:
                    throw new Wrong("不会做这个动作：" + step.Do);
            }
            return step;
        }

        static string Which(Dictionary<string, object> data)
        {
            string button = Pick.Text(data, "button", "left");
            if (button != "left" && button != "right" && button != "middle") throw new Wrong("鼠标键只有 left、right、middle");
            return button;
        }

        static string Key(string name)
        {
            string key = (name ?? "").Length == 1 ? name.ToLowerInvariant() : (name ?? "").Trim().ToLowerInvariant();
            if (Alias.ContainsKey(key)) key = Alias[key];
            if (Named.Contains(key) || Regex.IsMatch(key, "^f([1-9]|1[0-9]|2[0-4])$") || (key.Length == 1 && key[0] > 32 && key[0] < 127)) return key;
            throw new Wrong("不认识这个键：" + name);
        }
    }

    /// <summary>鼠标怎么走：一条微微弯的线，起步快，快到的时候慢下来。</summary>
    public static class Curve
    {
        public static double Far(Spot a, Spot b) { double x = a.X - b.X, y = a.Y - b.Y; return Math.Sqrt(x * x + y * y); }

        /// <summary>没写时间时按距离算，远的多花一点。</summary>
        public static int Time(double far) { return far < 2 ? 0 : (int)Math.Max(80, Math.Min(900, 110 + 90 * Math.Log(1 + far / 40, 2))); }

        public static double Ease(double t) { return t <= 0 ? 0 : t >= 1 ? 1 : 1 - Math.Pow(1 - t, 2.6); }

        /// <summary>bend 在 -1 到 1 之间，决定往哪边弯、弯多少。起点和终点一定准。</summary>
        public static Spot At(Spot from, Spot to, double t, double bend)
        {
            double s = Ease(t), far = Far(from, to);
            if (s >= 1 || far < 1) return to;
            double side = Math.Min(60, far * 0.09) * bend * 4 * s * (1 - s);
            double dx = (to.X - from.X) / far, dy = (to.Y - from.Y) / far;
            return new Spot((int)Math.Round(from.X + (to.X - from.X) * s - dy * side), (int)Math.Round(from.Y + (to.Y - from.Y) * s + dx * side));
        }

        /// <summary>转视角：一共要转 dx、dy，用 ms 毫秒匀速转完，过了 spent 毫秒时该转到哪了。</summary>
        public static Spot Turned(int dx, int dy, int ms, double spent)
        {
            double t = ms <= 0 ? 1 : Math.Max(0, Math.Min(1, spent / ms));
            return new Spot((int)Math.Round(dx * t), (int)Math.Round(dy * t));
        }

        /// <summary>沿一串点走到 t（0 到 1，按总长度算）。</summary>
        public static Spot Along(Spot[] path, double t)
        {
            double total = 0;
            for (int i = 1; i < path.Length; i++) total += Far(path[i - 1], path[i]);
            double left = total * Math.Max(0, Math.Min(1, t));
            for (int i = 1; i < path.Length; i++)
            {
                double far = Far(path[i - 1], path[i]);
                if (left <= far && far > 0) return new Spot((int)Math.Round(path[i - 1].X + (path[i].X - path[i - 1].X) * left / far), (int)Math.Round(path[i - 1].Y + (path[i].Y - path[i - 1].Y) * left / far));
                left -= far;
            }
            return path[path.Length - 1];
        }
    }

    /// <summary>一张灰度图，找目标用。</summary>
    public class Gray
    {
        public readonly int W, H;
        public readonly byte[] D;
        public Gray(int w, int h) { W = w; H = h; D = new byte[w * h]; }

        public static unsafe Gray From(byte* bits, int stride, int w, int h)
        {
            var made = new Gray(w, h);
            fixed (byte* start = made.D)
                for (int y = 0; y < h; y++)
                {
                    byte* from = bits + (long)y * stride, to = start + y * w;
                    for (int x = 0; x < w; x++, from += 4) to[x] = (byte)((from[0] * 29 + from[1] * 150 + from[2] * 77) >> 8);
                }
            return made;
        }

        public Gray Shrink(int by)
        {
            if (by <= 1) return this;
            var made = new Gray(W / by, H / by);
            for (int y = 0; y < made.H; y++)
                for (int x = 0; x < made.W; x++)
                {
                    int sum = 0;
                    for (int j = 0; j < by; j++)
                        for (int i = 0, at = (y * by + j) * W + x * by; i < by; i++) sum += D[at + i];
                    made.D[y * made.W + x] = (byte)(sum / (by * by));
                }
            return made;
        }

        /// <summary>花不花：每个像素离平均值多远。</summary>
        public double Contrast()
        {
            double mean = D.Average(one => (double)one);
            return D.Average(one => Math.Abs(one - mean));
        }
    }

    /// <summary>记住一块画面的样子，之后在附近找它。先在缩小的图上粗找，再在原图上对准。</summary>
    public class Seeker
    {
        const int Keep = 6;
        readonly Gray full, small;
        readonly int by, skip;
        readonly double limit;
        /// <summary>一片空白，没有能认的东西。</summary>
        public readonly bool Plain;

        public Seeker(Gray look)
        {
            full = look;
            by = Math.Max(1, Math.Min(Math.Min(8, Math.Min(look.W, look.H) / 4), (int)Math.Round(Math.Sqrt((double)look.W * look.H) / 40)));
            small = look.Shrink(by);
            skip = Math.Max(1, (int)Math.Sqrt(look.W * look.H / 6000.0));
            double contrast = look.Contrast();
            Plain = contrast < 1.5;
            limit = Math.Min(14, 1.5 + contrast * 0.35);
        }

        double Off(Gray area, int x, int y)
        {
            long sum = 0;
            int count = 0;
            for (int j = 0; j < full.H; j += skip)
                for (int i = j / skip % skip, a = (y + j) * area.W + x, b = j * full.W; i < full.W; i += skip, count++) sum += Math.Abs(area.D[a + i] - full.D[b + i]);
            return (double)sum / Math.Max(1, count);
        }

        /// <summary>area 是附近那一片，guess 是估计它在里面的位置。找到就把位置放进 at。</summary>
        public bool Find(Gray area, Spot guess, out Spot at)
        {
            at = guess;
            int farX = area.W - full.W, farY = area.H - full.H;
            if (farX < 0 || farY < 0 || Plain) return false;
            if (guess.X >= 0 && guess.Y >= 0 && guess.X <= farX && guess.Y <= farY && Off(area, guess.X, guess.Y) < Math.Min(1.5, limit)) return true;  // 多半没动

            Gray rough = area.Shrink(by);
            var best = new List<KeyValuePair<long, Spot>>();
            for (int y = 0; y + small.H <= rough.H; y++)
                for (int x = 0; x + small.W <= rough.W; x++)
                {
                    long sum = 0, stop = best.Count < Keep ? long.MaxValue : best[Keep - 1].Key;
                    for (int j = 0; j < small.H && sum < stop; j++)
                        for (int i = 0, a = (y + j) * rough.W + x, b = j * small.W; i < small.W; i++) sum += Math.Abs(rough.D[a + i] - small.D[b + i]);
                    if (sum >= stop) continue;
                    int put = best.Count;
                    while (put > 0 && best[put - 1].Key > sum) put--;
                    best.Insert(put, new KeyValuePair<long, Spot>(sum, new Spot(x, y)));
                    if (best.Count > Keep) best.RemoveAt(Keep);
                }

            double least = double.MaxValue;
            foreach (var one in best)
                for (int y = Math.Max(0, (one.Value.Y - 1) * by); y <= Math.Min(farY, (one.Value.Y + 1) * by); y++)
                    for (int x = Math.Max(0, (one.Value.X - 1) * by); x <= Math.Min(farX, (one.Value.X + 1) * by); x++)
                    {
                        // 一样像的取近的那个
                        double off = Off(area, x, y) + Curve.Far(new Spot(x, y), guess) * 0.002;
                        if (off >= least) continue;
                        least = off;
                        at = new Spot(x, y);
                    }
            if (least <= limit) return true;
            at = guess;
            return false;
        }
    }
}
