// 一场实时操控：连 WebSocket、发画面、收动作，对方一动就停。约定在 docs/protocol.md 第二节。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FoxranAssist
{
    /// <summary>隔多久看一次。</summary>
    sealed class Pace
    {
        double due, changed = -1000;
        public Pace(double now) { due = now; }

        /// <summary>画面正在动，只是这一刻刚好还没有新的：过两毫秒再问，别空过一拍。cheap：再问一次不费力气的才这样。</summary>
        public bool Early(bool fresh, bool cheap, double now)
        {
            if (fresh) changed = now;
            return !fresh && cheap && now - changed < 200;
        }

        /// <summary>看完一次，离下一次还有几毫秒。慢了一点下一拍赶上，慢多了就算了，平均不会超过说好的速度。</summary>
        public double Next(double gap, double now)
        {
            due = Math.Max(due + gap, now - gap / 2);
            return due - now;
        }
    }

    /// <summary>正在看的那块画面，窗口挪了、目标动了都跟着。</summary>
    sealed class Viewer
    {
        public readonly View Spec;
        public readonly int Serial;
        public readonly IntPtr Window;
        readonly object gate = new object();
        Seeker seeker;
        Box target, anchorAt;
        IntPtr anchor;  // 目标在哪个窗口里，窗口挪了先跟着挪再细找
        bool lost;

        public Viewer(View spec, int serial)
        {
            Spec = spec;
            Serial = serial;
            if (spec.Mode == "window") Window = Desktop.WindowOf(spec);
            else target = Desktop.Where(spec);
        }

        public Box Target { get { lock (gate) return target; } }
        public bool Lost { get { lock (gate) return lost; } set { lock (gate) lost = value; } }

        public bool Grab(Eye eye)
        {
#if TESTS
            // 测试里的假锁屏只是换了个桌面，窗口还抓得到；这样装得和真锁屏一样
            if (Environment.GetEnvironmentVariable("BLIND") == "1" && Win.SecureDesktop()) return false;
#endif
            if (Window != IntPtr.Zero)
            {
                bool ok = false;
                try { ok = eye.Window(Window, Spec.Max); }
                finally { Lost = !ok; }
                return ok;
            }
            return Spec.Mode == "target" ? Follow(eye) : eye.Screen(Desktop.Where(Spec), true, Spec.Max);
        }

        bool Follow(Eye eye)
        {
            Box where = Target, whole = Desktop.Whole();
            if (seeker == null)
            {
                if (!eye.Screen(where)) return false;
                seeker = new Seeker(eye.Look());
                anchor = Win.GetAncestor(Win.WindowFromPoint(new Spot(where.X + where.W / 2, where.Y + where.H / 2)), 2);
                anchorAt = Win.Bounds(anchor);
            }
            else if (Win.IsWindow(anchor) && !Win.IsIconic(anchor))
            {
                Box now = Win.Bounds(anchor);
                where = where.Shift(now.X - anchorAt.X, now.Y - anchorAt.Y);
                anchorAt = now;
            }
            int reach = Math.Max(Lost ? 320 : 160, Spec.Margin);
            Box area = where.Grow(reach).Cut(whole);
            if (area.Empty || !eye.Screen(area)) return false;
            bool found = true;
            if (!seeker.Plain)
            {
                Spot at;
                found = seeker.Find(eye.Look(), new Spot(where.X - area.X, where.Y - area.Y), out at);
                if (found) where = new Box(area.X + at.X, area.Y + at.Y, where.W, where.H);
            }
            Box show = where.Grow(Spec.Margin).Cut(area);
            if (show.Empty) return false;
            lock (gate) { target = where; lost = !found; }
            eye.Narrow(show);
            return true;
        }
    }

    public class Live
    {
        const int DeadMs = 15000, SteadyMs = 20000, SendBuffer = 65536, Part = 32000;
        static readonly int[] Again = { 1000, 2000, 4000, 8000, 15000 };  // 断了隔多久再连；服务器只等 60 秒

        readonly Uri address;
        readonly byte[] link;
        readonly string sid;
        readonly Permits permits;
        readonly Func<string, bool, Aim, CancellationToken, Task<bool>> agree;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly ManualResetEvent stopped = new ManualResetEvent(false);
        readonly AutoResetEvent acked = new AutoResetEvent(false);
        readonly ConcurrentQueue<View> wanted = new ConcurrentQueue<View>();
        readonly History history = new History();
        readonly Parts parts = new Parts();
        readonly Flow flow = new Flow();
        readonly Ease ease = new Ease();
        readonly Pauses pauses = new Pauses();
        readonly object sending = new object(), allowing = new object();
        readonly SemaphoreSlim beginning = new SemaphoreSlim(1, 1);
        static readonly Stopwatch clock = Stopwatch.StartNew();

        Task tail = Task.FromResult(true);  // 发送一个接一个，这是最后一个
        volatile ClientWebSocket socket;
        volatile Channel channel;  // 和 socket 一起换
        ClientWebSocket begun;  // 这条连接已经说过 start 了
        volatile Viewer viewer;
        Hands hands;
        Guard guard;
        Fence fence;  // 只操作一个窗口的场次才有
        int over, frames, views, listing;
        bool agreed, agreedControl, aimed;
        bool asked;  // 这一场弹窗问过
        volatile string broke = "";  // 上次为什么断的，连回去时告诉服务器
        long upAt;

        public readonly string Id;
        /// <summary>界面上要显示的。State：connecting、asking、on、offline、over。Why：对方在用、点了暂停、系统在问。</summary>
        public volatile string Title = "", Status = "", State = "connecting", Why = "", Ending = "";
        public volatile bool Control;
        /// <summary>这一场操作什么。第一次 start 就定下来，重连也不能换。</summary>
        public volatile Aim Aim = new Aim();
        /// <summary>那个窗口是用管理员身份开的，我们动不了，界面上要告诉对方。</summary>
        public volatile bool NeedsAdmin;
        public bool Began { get { return agreed; } }
        public event Action Changed = delegate { };
        /// <summary>状态条挡住了要点的地方。</summary>
        public Action<Spot> Dodge = delegate { };
        public bool TheirMouse { get { Guard now = guard; return now == null || now.TheirMouse; } }

        public Live(Uri server, byte[] link, string sid, string id, Permits permits, Func<string, bool, Aim, CancellationToken, Task<bool>> agree)
        {
            address = AddressOf(server);
            this.link = link;
            this.sid = sid;
            this.permits = permits;
            this.agree = agree;
            Id = id;
        }

        /// <summary>和普通接口同一台服务器：https 对应 wss，局域网的 http 对应 ws。</summary>
        public static Uri AddressOf(Uri server)
        {
            return new Uri((server.Scheme == "https" ? "wss://" : "ws://") + server.Authority + "/remote-assist/live");
        }

        static long Now { get { return clock.ElapsedMilliseconds; } }
        static long UnixNow { get { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; } }

        void Show(string state) { State = state; Changed(); }

        // ---- 连接 ----

        public async Task Run()
        {
            for (int tries = 0; over == 0; )
            {
                upAt = long.MaxValue;
                try { await Once().ConfigureAwait(false); }
                catch (Exception wrong) { Broke("连接", wrong); }  // 连不上、断了、超时都一样：再连，连不上就算了
                if (upAt != long.MaxValue && Now - upAt >= SteadyMs) tries = 0;  // 好好连过一阵的，次数重新算，不然看久了断几次就不连了
                socket = null;
                if (hands != null) hands.Cancel("连接断了");  // 断开那一刻就松开所有按键
                if (over != 0) break;
                if (tries++ >= Again.Length) { End("连接断了，实时操作停了", false); break; }
                Show("offline");
                try { await Task.Delay(Again[tries - 1], stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            stopped.Set();
            if (guard != null) guard.Dispose();
            if (hands != null) hands.Dispose();
        }

        /// <summary>只记最先出的那个错，后面的都是它带出来的。只说错误种类，不带内容。</summary>
        void Broke(string where, Exception wrong)
        {
            if (broke.Length > 0) return;
            var all = wrong as AggregateException;
            if (all != null) wrong = all.Flatten().InnerException ?? wrong;
            var kinds = new List<string>();
            for (Exception one = wrong; one != null && kinds.Count < 4; one = one.InnerException)
            {
                var web = one as WebSocketException;
                var net = one as System.Net.Sockets.SocketException;
                kinds.Add(one.GetType().Name + (web != null ? " " + web.WebSocketErrorCode : net != null ? " " + net.SocketErrorCode : ""));
            }
            broke = where + "：" + string.Join(" < ", kinds);
        }

        async Task Once()
        {
            using (var ws = new ClientWebSocket())
            {
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                ws.Options.SetBuffer(16384, SendBuffer);
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    limit.CancelAfter(12000);
                    await ws.ConnectAsync(address, limit.Token).ConfigureAwait(false);
                }
                flow.Clear();
                string a = Seal.Hex(Seal.Random(16));
                byte[] hello = Encoding.UTF8.GetBytes(Pick.Write(new Dictionary<string, object> { { "t", "hello" }, { "sid", sid }, { "id", Id }, { "a", a } }));
                await ws.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Text, true, stop.Token).ConfigureAwait(false);
                var part = new ArraySegment<byte>(new byte[16384]);
                using (var whole = new MemoryStream())
                    while (over == 0)
                    {
                        WebSocketReceiveResult got = await ws.ReceiveAsync(part, stop.Token).ConfigureAwait(false);
                        if (got.MessageType == WebSocketMessageType.Close)
                        {
                            if (ws.CloseStatus == WebSocketCloseStatus.PolicyViolation) End("服务器没有接受这次连接", false);
                            if (broke.Length == 0) broke = "对面关的 " + (int)(ws.CloseStatus ?? 0);
                            return;
                        }
                        whole.Write(part.Array, 0, got.Count);
                        if (whole.Length > 2000000) throw new InvalidOperationException("太长");
                        if (!got.EndOfMessage) continue;
                        byte[] data = whole.ToArray();
                        whole.SetLength(0);
                        if (socket != ws)
                        {
                            // 第一句是对面的随机数，之后的都要解得开；解不开就断掉重连
                            string b = Pick.Text(Pick.Parse(Encoding.UTF8.GetString(data)), "b");
                            if (got.MessageType != WebSocketMessageType.Text || b.Length != 32) throw new Forged();
                            channel = new Channel(link, sid, Id, a, b);
                            socket = ws;
                            upAt = Now;
                            ease.Clear();
                            Task ignored = broke.Length > 0 ? Say("here", "text", broke) : Say("here");
                            broke = "";
                            continue;
                        }
                        if (got.MessageType != WebSocketMessageType.Binary) throw new Forged();
                        byte[] plain = channel.Open(data);
                        if (plain.Length > 0 && plain[0] == 0) Take(ws, Pick.Parse(Encoding.UTF8.GetString(plain, 1, plain.Length - 1)));
                    }
            }
        }

        Task Queue(ClientWebSocket ws, byte[] data, int length, byte kind)
        {
            Channel way = channel;
            if (socket != ws) return Task.FromResult(true);
            lock (sending)
                return tail = tail.ContinueWith(before => {
                    // 编号跟着发送的顺序走，所以排到了才封
                    return ws.State == WebSocketState.Open ? InParts(ws, way.Close(kind, data, length)) : Task.FromResult(true);
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }

        /// <summary>
        /// 一条消息切成几段发，每段都比发送缓冲小。一次交出去的比缓冲大，系统自己会分几次写；
        /// 这时刚好要回应对面的心跳，.NET Framework 会把回应插进数据中间，对面当成坏数据断开。网越慢越容易撞上。
        /// </summary>
        async Task InParts(ClientWebSocket ws, byte[] data)
        {
            for (int at = 0; at < data.Length; at += Part)
            {
                int length = Math.Min(Part, data.Length - at);
                await ws.SendAsync(new ArraySegment<byte>(data, at, length), WebSocketMessageType.Binary, at + length == data.Length, stop.Token).ConfigureAwait(false);
            }
        }

        Task Say(Dictionary<string, object> data)
        {
            ClientWebSocket ws = socket;
            if (ws == null) return Task.FromResult(true);
            byte[] text = Encoding.UTF8.GetBytes(Seal.Even(Pick.Write(data)));
            return Queue(ws, text, text.Length, 0);
        }

        Task Say(string what, string key = null, object value = null)
        {
            var data = new Dictionary<string, object> { { "t", what } };
            if (key != null) data[key] = value;
            return Say(data);
        }

        /// <summary>对方停的：先松手，再告诉服务器。</summary>
        public void Stop(string reason) { End(reason, true); }

        /// <summary>电脑的主人亲手停的。以后再要看，得重新问，见 Session.OpenLive。</summary>
        public void Halt(string reason)
        {
            if (over == 0) ByOwner = true;
            End(reason, true);
        }
        public volatile bool ByOwner;

        void End(string reason, bool tell)
        {
            if (Interlocked.Exchange(ref over, 1) != 0) return;
            Ending = reason;
            stopped.Set();
            Hands now = hands;
            if (now != null) now.Block("已经停了");
            if (tell) Say("bye", "text", reason);
            Task last;
            lock (sending) last = tail;  // 排着的话（比如刚说的 refused）发完再关
            Show("over");
            Task.Run(async delegate {
                await Task.WhenAny(last, Task.Delay(1500)).ConfigureAwait(false);
                ClientWebSocket ws = socket;
                if (ws != null)
                    try { using (var limit = new CancellationTokenSource(1000)) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token).ConfigureAwait(false); }
                    catch (Exception) { }  // 已经断了
                stop.Cancel();
            });
        }

        // ---- 服务器说的 ----

        void Take(ClientWebSocket ws, Dictionary<string, object> data)
        {
            if (data == null) return;
            try
            {
                switch (Pick.Text(data, "t"))
                {
                    case "start":
                        // 一条连接只认一次：重复说不会多开画面，也不能拿来绕过收回的权限
                        if (begun == ws) break;
                        begun = ws;
                        Task.Run(() => Begin(ws, data));
                        break;
                    case "view":
                        if (wanted.Count >= 20) throw new Wrong("换得太快了");
                        wanted.Enqueue(View.Parse(Pick.Any(data, "view") as Dictionary<string, object>));
                        acked.Set();
                        break;
                    case "act":
                        Do(data);
                        break;
                    case "hold":
                        if (hands != null) hands.Heard();
                        break;
                    case "cancel":
                        if (hands != null) hands.Cancel("取消了");
                        break;
                    case "windows":
                        if (agreed && Interlocked.Exchange(ref listing, 1) == 0)
                            Task.Run(delegate { try { Dictionary<string, object> list = Desktop.List(); list["t"] = "windows"; Say(list); } finally { listing = 0; } });
                        break;
                    case "parts":
                        string which = Pick.Text(data, "window");
                        View one = which.Length > 0 ? View.Parse(new Dictionary<string, object> { { "mode", "window" }, { "window", which } }) : null;
                        Task.Run(() => TellParts(one == null ? IntPtr.Zero : new IntPtr(one.Window)));
                        break;
                    case "status":
                        Status = Clean(Pick.Text(data, "text"), 40);
                        Changed();
                        break;
                    case "ack":
                        long took = flow.Ack((int)Pick.Number(data, "n", 0), Now);
                        if (took >= 0) ease.Took(took, Now);
                        acked.Set();
                        break;
                    case "stop":
                        End("对方说：" + Clean(Pick.Text(data, "reason", "操作结束了"), 60), false);
                        break;
                }
            }
            catch (Wrong wrong) { Say(new Dictionary<string, object> { { "t", "view" }, { "ok", false }, { "text", wrong.Message } }); }
        }

        /// <summary>和看屏幕是同一项权限：同意看了才读，收回了就不读。</summary>
        void TellParts(IntPtr window)
        {
            Dictionary<string, object> said;
            try
            {
                if (!agreed || permits[Permits.Picture] == Permits.Never) throw new Wrong("对方没有开放看屏幕");
                if (Aim.One)
                {
                    if (window != IntPtr.Zero && window.ToInt64() != Aim.Window) throw new Wrong("这一场只能读选定的那个窗口");
                    window = new IntPtr(Aim.Window);
                }
                if (window != IntPtr.Zero && Control && Why.Length == 0 && Win.IsWindow(window) && Win.IsIconic(window) && Win.Owner(window) != Win.Self) { Win.ShowWindow(window, 9); stopped.WaitOne(350); }
                said = parts.List(window);
                said["ok"] = true;
            }
            catch (Wrong wrong) { said = new Dictionary<string, object> { { "ok", false }, { "text", wrong.Message } }; }
            said["t"] = "parts";
            if (over == 0) Say(said);
        }

        public static string Clean(string text, int most)
        {
            return Plain.Line(text, most);
        }

        void Do(Dictionary<string, object> data)
        {
            int seq = 0;
            try
            {
                seq = (int)Pick.Number(data, "seq", 0);
                Act act = Act.Parse(data);
                Hands now = hands;
                if (!Control || now == null) throw new Wrong("对方没有开放键盘鼠标");
                if (Aim.One) act.OnlyOne();
                now.Add(act);
            }
            catch (Wrong wrong) { Finished(seq, false, Math.Max(0, wrong.Step), wrong.Message); }
        }

        void Finished(int seq, bool ok, int step, string text)
        {
            var data = new Dictionary<string, object> { { "t", "done" }, { "seq", seq }, { "ok", ok }, { "at", UnixNow } };
            if (!ok) { data["step"] = step; data["text"] = text; }
            Say(data);
        }

        /// <summary>要开始了：先看权限，该问就问。重连后再来一次 start，同意过的不再问。</summary>
        async Task Begin(ClientWebSocket ws, Dictionary<string, object> data)
        {
            // 问着的时候断线又连上，等前一个弹窗有了结果再说，不叠着弹
            try { await beginning.WaitAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { if (socket == ws) await Start(ws, data).ConfigureAwait(false); }
            finally { beginning.Release(); }
        }

        async Task Start(ClientWebSocket ws, Dictionary<string, object> data)
        {
            bool control;
            View first = null;
            string badView = "";
            Aim wish;
            try
            {
                // only 写得不对就整场不开，不能当成没写、变成操作整台电脑
                wish = new Aim { Window = Pick.Any(data, "only") == null ? 0 : View.IdOf(Pick.Text(data, "only")), Game = Pick.Any(data, "game") as bool? == true };
                Title = Clean(Pick.Text(data, "title"), 60);
                control = Pick.Any(data, "control") as bool? == true && permits[Permits.Control] != Permits.Never;
                try { first = View.Parse(Pick.Any(data, "view") as Dictionary<string, object>); }
                catch (Wrong wrong) { badView = wrong.Message; }
            }
            catch (Wrong wrong) { Refuse(wrong.Message); return; }
            if (permits[Permits.Picture] == Permits.Never) { Refuse("对方没有开放看屏幕"); return; }
            if (wish.One && !control && Pick.Any(data, "control") as bool? == true) { Refuse("对方没有开放键盘鼠标"); return; }
            if (!aimed)
            {
                if (wish.One)
                    try
                    {
                        fence = new Fence(new IntPtr(wish.Window));
                        wish.App = Plain.Line(fence.App, 60, "…");
                        wish.Title = Plain.Line(Desktop.Title(fence.Window), 80, "…");
                        if (wish.Title.Length == 0) wish.Title = wish.App.Length > 0 ? wish.App : "没有标题的窗口";
                    }
                    catch (Wrong wrong) { Refuse(wrong.Message); return; }
                Aim = wish;
                aimed = true;
            }
            else if (Aim.Window != wish.Window || Aim.Game != wish.Game) { Refuse("重连以后要的和这一场定好的不一样"); return; }
            if (control && fence != null && fence.Above)
            {
                NeedsAdmin = true;
                Refuse("那个窗口是用管理员身份开的，Windows 不让普通程序操作它。要对方用管理员身份重新打开协助程序");
                return;
            }
            if (fence != null) first = (first ?? new View()).Pin(Aim.Window);
            if (!agreed || (control && !agreedControl))
            {
                string verdict = control ? permits.Together(Permits.Picture, Permits.Control) : permits[Permits.Picture];
                if (verdict != Permits.Always)
                {
                    Show("asking");
                    bool yes = false;
                    string why = "对方没有同意，或者 60 秒内没有选择";
                    try { yes = await agree(Title, control, Aim, stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Wrong cooled) { why = cooled.Message; }  // 刚连着拒绝过，没有再问
                    if (!yes) { Refuse(why, true); return; }
                    asked = true;
                }
                lock (allowing)
                {
                    // 问的这会儿也可能刚好改了权限
                    string picture = permits[Permits.Picture];
                    if (picture != Permits.Never && (verdict != Permits.Always || picture == Permits.Always)) agreed = true;
                    string touch = permits[Permits.Control];
                    control &= touch != Permits.Never && (verdict != Permits.Always || touch == Permits.Always);
                    agreedControl |= control;
                }
                if (!agreed) { Refuse("对方没有开放看屏幕"); return; }
            }
            if (over != 0) return;
            if (fence != null && fence.Gone) { Refuse("窗口已经关了"); return; }
            if (guard == null)
            {
                guard = new Guard();
                guard.Emergency = delegate { Halt("对方按了停止"); };
                new Thread(Watch) { IsBackground = true, Name = "看着", Priority = ThreadPriority.AboveNormal }.Start();
            }
            // 分不清是不是对方在动，就不敢替他动
            if (control && !guard.Working) control = false;
            if (control && hands == null) hands = new Hands { Fence = fence, Find = history.Find, Part = parts.Find, Drift = Drift, Dodge = at => Dodge(at), Done = Finished };
            lock (allowing) Control = control &= agreedControl;
            pauses.Secure = Win.SecureDesktop();  // 一连上就锁着屏，马上告诉服务器
            if (pauses.Secure) Why = "secure";
            if (control) { if (Why.Length > 0) hands.Block(Reason(Why)); else hands.Unblock(); }
            if (over != 0) { if (hands != null) hands.Dispose(); return; }  // 刚好这时候停了
            if (socket != ws) return;  // 问的这会儿断了，重连后会再来
            Dictionary<string, object> ready = Desktop.List();
            ready["t"] = "ready";
            ready["control"] = control;
            ready["can"] = new[] { "parts", "game", "windows" };
            Task ignored = Say(ready);
            if (Why.Length > 0) ignored = Say("paused", "why", Why);
            if (badView.Length > 0) ignored = Say(new Dictionary<string, object> { { "t", "view" }, { "ok", false }, { "text", badView } });
            new Thread(delegate() { Pump(ws, first); }) { IsBackground = true, Name = "画面" }.Start();
            Show("on");
        }

        /// <summary>asked：是主人看着弹窗没同意。别的是程序自己回绝的，原因没了马上能再要。</summary>
        void Refuse(string text, bool asked = false)
        {
            if (over != 0) return;
            Say(asked ? new Dictionary<string, object> { { "t", "refused" }, { "text", text } } : new Dictionary<string, object> { { "t", "refused" }, { "text", text }, { "by", "program" } });
            End(text, false);
        }

        /// <summary>对方改了权限。收回去的马上生效；新放开的等下一场。lookAgain、touchAgain：看屏幕、键盘鼠标从直接允许改成了每次问我。</summary>
        public void PermitsChanged(bool lookAgain, bool touchAgain)
        {
            bool blind = permits[Permits.Picture] == Permits.Never, mayControl = permits[Permits.Control] != Permits.Never;
            if (!agreed)
            {
                if (blind && State == "asking") Refuse("对方没有开放看屏幕");  // 弹窗也跟着收走
                return;
            }
            if (blind) { Stop("对方收回了看屏幕的权限"); return; }
            // 没问过就开了的这一场停掉，对方再要就会弹窗；问过的接着用
            if (!asked && (lookAgain || (touchAgain && agreedControl))) { Stop("对方把权限改成了每次都要问"); return; }
            if (mayControl) return;
            lock (allowing)
            {
                agreedControl = false;  // 以后改回“每次问我”，也要重新问
                if (!Control) return;
                Control = false;
            }
            hands.Block("对方收回了键盘鼠标的权限");
            Changed();
        }

        // ---- 对方说了算 ----

        public void Pause(bool on) { pauses.Button = on; Guard now = guard; if (now != null) now.Nudge.Set(); }

        static string Reason(string why)
        {
            return why == "user" ? "对方正在用键盘鼠标，停手 3 秒后继续" : why == "button" ? "对方点了暂停" : "电脑上弹出了管理员确认或锁了屏，等对方处理";
        }

        void Watch()
        {
            var signals = new WaitHandle[] { guard.Acted, guard.Nudge, stopped };
            long checkedAt = -1000;
            while (over == 0)
            {
                int which = WaitHandle.WaitAny(signals, 100);
                if (which == 2) return;
                long now = Now;
                if (which == 0) pauses.User(now);
                if (now - checkedAt >= 150) { pauses.Secure = Win.SecureDesktop(); checkedAt = now; }
                string why = pauses.Why(now);
                if (!Control && why == "user") why = "";  // 只是看，不碍事
                if (fence != null && fence.Gone) { Say(new Dictionary<string, object> { { "t", "bye" }, { "text", "那个窗口关了" }, { "by", "program" } }); End("那个窗口关了", false); return; }
                Hands doing = hands;
                if (doing != null && why != "secure") doing.ReleaseStuck();
                if (doing != null) doing.Mind();
                if (why == Why) continue;
                if (doing != null) { if (why.Length > 0) doing.Block(Reason(why)); else if (Control) doing.Unblock(); }
                Why = why;
                if (why.Length > 0) Say("paused", "why", why); else Say("resumed");
                Changed();
            }
        }

        // ---- 画面 ----

        /// <summary>发那一帧之后，窗口或目标挪了多少。</summary>
        Spot Drift(Frame frame)
        {
            if (frame.Window != 0)
            {
                var window = new IntPtr(frame.Window);
                if (!Win.IsWindow(window)) throw new Wrong("窗口已经关了");
                if (Win.IsIconic(window)) throw new Wrong("窗口收到任务栏里去了");
                Box now = Win.Bounds(window);
                return new Spot(now.X - frame.Rect.X, now.Y - frame.Rect.Y);
            }
            Viewer looking = viewer;
            if (!frame.Target.HasValue || looking == null || looking.Serial != frame.View) return new Spot();
            if (looking.Lost && !frame.Lost) throw new Wrong("画面里跟着的那块现在找不到了");
            Box target = looking.Target;
            return new Spot(target.X - frame.Target.Value.X, target.Y - frame.Target.Value.Y);
        }

        void Pump(ClientWebSocket ws, View first)
        {
            try
            {
                using (var eye = new Eye(true))
                using (var beat = new Beat())
                {
                    if (first == null) first = new View();
                    Pump(ws, eye, beat, first);
                }
            }
            catch (Exception wrong) { if (over == 0) { if (socket == ws) Broke("画面", wrong); ws.Abort(); } }  // 断开重连，重新来过
        }

        void Pump(ClientWebSocket ws, Eye eye, Beat beat, View first)
        {
            // 重连后要的还是断线前那块，就接着跟，不重新取样
            Viewer now = viewer != null && first.Same(viewer.Spec) ? viewer : null;
            if (now != null) first = null;
            Frame last = null;
            Spot pointer = new Spot();
            bool fresh = true;  // 连上、换画面后的第一帧一定带图
            long busyAt = Now, sentAt = 0, excusedAt = -10000;
            var pace = new Pace(Now);
            byte[] packet = new byte[300000];
            while (over == 0 && socket == ws && ws.State == WebSocketState.Open)
            {
                if (!flow.CanSend(Now))
                {
                    if (flow.Oldest(Now) > DeadMs) { if (broke.Length == 0) broke = "15 秒没有回音"; ws.Abort(); return; }  // 对面早就没了
                    WaitHandle.WaitAny(new WaitHandle[] { acked, stopped }, 20);
                    continue;
                }
                bool seen = false;
#if TESTS
                double grabbing = clock.Elapsed.TotalMilliseconds;
#endif
                View want = first;
                if (first != null || wanted.TryDequeue(out want))
                {
                    bool starting = first != null;
                    first = null;
                    try
                    {
                        if (fence != null) want.Pinned(Aim.Window);
                        var tried = new Viewer(want, ++views);
                        if (tried.Window != IntPtr.Zero && Win.IsIconic(tried.Window))
                        {
                            if ((!Control || Why.Length > 0) && !(starting && fence != null)) throw new Wrong("窗口收在任务栏里，看不到");
                            if (Control && Why.Length == 0) { Win.ShowWindow(tried.Window, 9); stopped.WaitOne(350); }
                        }
                        eye.Forget();
                        // 锁着屏，等回来了从要的那块开始；只看一个窗口的，抓不到也不能换成看整个屏幕
                        if (starting && (Why == "secure" || fence != null)) { viewer = now = tried; continue; }
                        if (!tried.Grab(eye)) { if (starting) throw new Wrong(""); throw new Wrong("现在抓不到那块画面"); }
                        viewer = now = tried;
                        fresh = seen = true;
#if TESTS
                        Console.WriteLine("speed " + Speed.Say());
#endif
                        if (!starting) Say(new Dictionary<string, object> { { "t", "view" }, { "ok", true }, { "n", frames + 1 } });
                    }
                    catch (Wrong wrong)
                    {
                        if (wrong.Message.Length > 0) Say(new Dictionary<string, object> { { "t", "view" }, { "ok", false }, { "text", wrong.Message } });
                        if (now == null && fence != null) { Say(new Dictionary<string, object> { { "t", "bye" }, { "text", "那个窗口关了" }, { "by", "program" } }); End("那个窗口关了", false); return; }
                        if (now == null) viewer = now = new Viewer(new View { Fps = want.Fps, Max = want.Max, Quality = want.Quality }, ++views);  // 一开始就没有能看的，先看主屏
                    }
                }
                if (!seen)
                {
                    try { seen = now.Grab(eye); }
                    catch (Wrong) { now.Lost = true; }  // 窗口关了、屏幕拔了，停在最后那张
                }
                if (last == null && !seen && Now - excusedAt >= 5000)
                {
                    // 一张都还没发出去：隔几秒说一声还在等，不然服务器以为断了
                    excusedAt = Now;
                    Say("paused", "why", Why.Length > 0 ? Why : "secure");
                }
                else if (last == null && seen && excusedAt >= 0 && Why.Length == 0) Say("resumed");
                Spot at;
                bool hasPointer = Win.GetCursorPos(out at);
                bool changed = seen && (fresh || last == null || !eye.Rect.Same(last.Rect) || eye.Changed()), moved = hasPointer && (at.X != pointer.X || at.Y != pointer.Y);
                long tick = Now;
                // 两秒没动静就看得慢一点，省电；一有变化马上回到原来的速度
                double gap = tick - busyAt > 2000 ? Math.Max(125, 1000.0 / now.Spec.Fps) : 1000.0 / now.Spec.Fps;
                if (pace.Early(changed, eye.Cheap && now.Spec.Mode != "target", tick) && tick - sentAt < gap * 2)
                {
                    if (wanted.IsEmpty) beat.Wait(2, stopped);
                    continue;
                }
#if TESTS
                grabbing = clock.Elapsed.TotalMilliseconds - grabbing;
                double packing = clock.Elapsed.TotalMilliseconds;
#endif
                if (last != null && last.Lost != now.Lost) moved = true;  // 只是找到或找不到，也说一声
                if (changed || (!fresh && (moved || tick - sentAt >= 1000)))
                {
                    var frame = new Frame { N = ++frames, At = UnixNow, Tick = tick, Same = !changed, Lost = now.Lost, View = now.Serial, Window = now.Window.ToInt64(), Cursor = hasPointer ? at : (Spot?)null };
                    if (now.Spec.Mode == "target") frame.Target = now.Target;
                    int length = 0;
                    if (changed)
                    {
                        MemoryStream image = eye.Pack(now.Spec.Max, ease.Quality(now.Spec.Quality));
                        length = (int)image.Length;
                        frame.W = eye.Wide; frame.H = eye.High; frame.Rect = eye.Rect;
                        eye.Remember();
                        byte[] head = frame.Head();
                        if (packet.Length < head.Length + length) packet = new byte[(head.Length + length) * 3 / 2];
                        Buffer.BlockCopy(head, 0, packet, 0, head.Length);
                        Buffer.BlockCopy(image.GetBuffer(), 0, packet, head.Length, length);
                        length += head.Length;
                    }
                    else
                    {
                        frame.W = last.W; frame.H = last.H; frame.Rect = last.Rect;
                        byte[] head = frame.Head();
                        Buffer.BlockCopy(head, 0, packet, 0, head.Length);
                        length = head.Length;
                    }
                    history.Add(frame);
                    flow.Sent(frame);
#if TESTS
                    packing = clock.Elapsed.TotalMilliseconds - packing;
                    double waiting = clock.Elapsed.TotalMilliseconds;
#endif
                    Queue(ws, packet, length, 1).Wait();
#if TESTS
                    if (changed) Speed.Note(grabbing, packing, clock.Elapsed.TotalMilliseconds - waiting, length);
#endif
                    last = frame;
                    pointer = at;
                    fresh = false;
                    sentAt = tick;
                    if (changed || moved) busyAt = tick;
                }
                double left = pace.Next(gap, Now);
                if (wanted.IsEmpty && left > 1) beat.Wait(left, stopped);
            }
        }
    }

#if TESTS
    /// <summary>测速用：每帧花在哪里。</summary>
    static class Speed
    {
        static int count;
        /// <summary>从显卡拿到了几次。</summary>
        public static int Card;
        /// <summary>系统合成了几帧。</summary>
        public static int Composed;
        static double grab, pack, send;
        static long bytes;
        public static void Note(double see, double work, double wait, int size) { count++; grab += see; pack += work; send += wait; bytes += size; }
        public static string Say()
        {
            int n = Math.Max(1, count);
            string text = count + " 帧（问显卡 " + Card + " 次，系统合成 " + Composed + " 帧），每帧抓屏和比较 " + (grab / n).ToString("0.0") + " ms，缩小和压缩 " + (pack / n).ToString("0.0") + " ms，发送 " + (send / n).ToString("0.0") + " ms，" + bytes / n / 1024 + " KB";
            count = Card = Composed = 0; grab = pack = send = 0; bytes = 0;
            return text;
        }
    }
#endif
}
