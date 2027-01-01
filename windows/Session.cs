// 和服务器的一次连接：取要做的事，问过客户再做，把结果送回去。界面在 MainWindow.cs。
// 用系统自带的编译器编，语法只能到 C# 5。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FoxranAssist
{
    public class Op
    {
        public string Id, Kind, Title, Reason, Impact, Detail = "", Output = "", Status = "", Said = "";  // Said：对方起的名字，只在问的时候标明是对方说的
        public string Place = "", Warning = "";  // 写文件：真正的位置；会自动运行之类的后果，有就一定要单独问
        public Dictionary<string, object> Args;
        public DateTime At = DateTime.Now;
        public bool Finished, Changed, Auto;  // Auto：客户把这项设成了直接允许
        public string Arg(string key)
        {
            object value;
            return Args != null && Args.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : "";
        }
    }

    public class Offer { public string Operator; public int Minutes; }

    /// <summary>服务器给出的、能直接给客户看的错误。</summary>
    public class ServerSaid : Exception
    {
        public int Code;
        public ServerSaid(int code, string message) : base(message) { Code = code; }
    }

    /// <summary>要客户点头的事。返回 false 或 null 就是不同意。</summary>
    public interface IConsent
    {
        Task<bool> Allow(Op op, CancellationToken stop);
        Task<bool> AllowFolder(Op op, string folder, CancellationToken stop);
        Task<byte[]> Screenshot(Op op, View view, CancellationToken stop);
        /// <summary>列出屏幕和窗口，窗口标题可能有隐私。</summary>
        Task<bool> AllowList(Op op, CancellationToken stop);
        /// <summary>对方想多要几项权限，逐项选。返回每项新的值。</summary>
        Task<Dictionary<string, string>> Grant(Op op, string[] want, CancellationToken stop);
        /// <summary>aim：操作整台电脑还是一个窗口，是不是游戏。</summary>
        Task<bool> AllowLive(string title, bool control, Aim aim, CancellationToken stop);
    }

    public class Session
    {
        public const string Version = "3.4";
        const int MaxText = 200000, MaxFile = 4000000, MaxReply = 6000000;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32000000 };

        readonly HttpClient http;
        readonly IConsent consent;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly SemaphoreSlim oneAtATime = new SemaphoreSlim(1, 1);
        readonly List<string> have = new List<string>();
        readonly List<string> folders = new List<string>();
        readonly HashSet<string> livesOver = new HashSet<string>();  // 停掉的那一场，服务器再提也不连
        readonly Cooling cooling = new Cooling();
        volatile Bag bag = new Bag();
        int agreedSeconds;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        CancellationTokenSource polling;
        byte[] key, link;  // 配对码算出来的，和这次连接的
        SealedBox up, down;
        string sid = "", keyOf = "", nextLive = "";  // nextLive：上一场还在收尾，收完就开这场
        long calls;
        int ended;

        /// <summary>协助结束就响，还开着的弹窗跟着收走。</summary>
        public CancellationToken Stopping { get { return stop.Token; } }
        public readonly Uri Server;
        public readonly List<Op> Ops = new List<Op>();
        public readonly Permits Permits = new Permits();
        public volatile Live Live;
        public DateTime Started, Until;
        public bool Online = true;
        public event Action Changed = delegate { };
        public event Action<string> Ended = delegate { };
        public event Action<Live> LiveStarted = delegate { };

        readonly TaskCompletionSource<bool> told = new TaskCompletionSource<bool>();

        /// <summary>自己断开以后，接着用原来那次连接，不用再要配对码。这一场先停干净，操作记录接着往下写。</summary>
        public Session(Session old, IConsent consent) : this(old.Server, consent)
        {
            link = old.link; sid = old.sid;
            calls = Interlocked.Read(ref old.calls) + 1;
            agreedSeconds = old.agreedSeconds;
            Permits.Take(old.Permits.All());
            Permits.Debug = old.Permits.Debug;
            Started = old.Started; Until = old.Until;
            lock (old.have) have.AddRange(old.have);
            lock (old.Ops) Ops.AddRange(old.Ops);
        }

        /// <summary>换成管理员身份重新打开的，接着用交过来的那次连接。</summary>
        public Session(Handover from, IConsent consent) : this(ParseServer(from.Server), consent)
        {
            link = Convert.FromBase64String(from.Link); sid = from.Sid;
            calls = from.Calls;
            Started = DateTime.Now;
            Until = new DateTime(from.Until, DateTimeKind.Utc).ToLocalTime();
            have.AddRange(from.Have);
        }

        /// <summary>交给新的进程要带的东西。编号往前跳一段：交过去之前，这边还会再问几次。</summary>
        public Handover Hand(string helper)
        {
            string[] now;
            lock (have) now = have.ToArray();
            return new Handover { Server = Server.GetLeftPart(UriPartial.Authority), Sid = sid, Link = Convert.ToBase64String(link), Operator = helper, Calls = Interlocked.Read(ref calls) + 100000, Until = Until.ToUniversalTime().Ticks, Have = now };
        }

        /// <summary>已经有新的进程接手：这边停下，不告诉服务器断开。</summary>
        public void HandedOver() { Finish("换成管理员身份重新打开了"); }

        /// <summary>交过来的连接，客户不想接着用了：告诉服务器断开。</summary>
        public async Task Refuse()
        {
            up = new SealedBox(Seal.Sub(link, "c2s"));
            down = new SealedBox(Seal.Sub(link, "s2c"));
            await Leave("你没有接着连").ConfigureAwait(false);
        }

        /// <summary>自己断开的，时间还没到，能接着连。</summary>
        public bool CanReturn { get { return link != null && Until > DateTime.Now.AddSeconds(10); } }

        /// <summary>等服务器知道断开了再连回去，不然晚到的「断开」会把刚连上的又断掉。</summary>
        public Task Told { get { return told.Task; } }

        /// <summary>接着原来那次连接。服务器那边已经结束、到时间了的，会说原因。</summary>
        public async Task Back()
        {
            up = new SealedBox(Seal.Sub(link, "c2s"));
            down = new SealedBox(Seal.Sub(link, "s2c"));
            Dictionary<string, object> data;
            try { data = await Call("back", new { info = Queries.Info(), allow = Permits.All() }, stop.Token).ConfigureAwait(false); }
            catch (ServerSaid said)
            {
                if (said.Code == 404 || said.Code == 405) throw new ServerSaid(said.Code, "协助人的服务器还不支持重新连接，向对方要一个新的配对码");
                throw;
            }
            DateTime until = DateTime.Now.AddSeconds(Convert.ToInt32(data["seconds_left"]));
            if (until < Until) Until = until;
            var ignored = Task.Run(new Func<Task>(Listen));
        }

        public Session(Uri server, IConsent consent)
        {
            Server = server;
            this.consent = consent;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            ServicePointManager.DefaultConnectionLimit = 8;  // 默认一台服务器只许两条，长轮询会占住一条
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = MaxReply };
        }

        // ---- 权限（只能由客户在这边改，服务器改不了） ----

        /// <summary>改了马上生效，也马上告诉服务器，不等这次长轮询结束。</summary>
        public void SetPermits(Dictionary<string, string> chosen, bool? debug = null)
        {
            Dictionary<string, string> before = Permits.All();
            Permits.Take(chosen);
            if (debug != null) Permits.Debug = debug.Value;
            if (chosen.Keys.Any(kind => Permits[kind] != before[kind] && Permits[kind] != Permits.Never)) cooling.Clear();  // 自己放开了，就别再拦着问
            if (Permits[Permits.Folder] == Permits.Never) lock (folders) folders.Clear();
            if (Permits[Permits.Run] == Permits.Never && before[Permits.Run] != Permits.Never)
            {
                // 收回以后，正在跑的和留在后台的也停掉
                Bag old = bag;
                bag = new Bag();
                old.Dispose();
                if (ended != 0) bag.Dispose();
            }
            Live now = Live;
            if (now != null) now.PermitsChanged(before[Permits.Picture] == Permits.Always && Permits[Permits.Picture] == Permits.Ask, before[Permits.Control] == Permits.Always && Permits[Permits.Control] == Permits.Ask);
            CancellationTokenSource waiting = polling;
            if (waiting != null) try { waiting.Cancel(); } catch (ObjectDisposedException) { }
            Changed();
        }

        public void StopAsking(params string[] kinds) { SetPermits(kinds.ToDictionary(kind => kind, kind => Permits.Always)); }

        // ---- 服务器地址和配对码 ----

        /// <summary>http 只许用在自己的局域网里：命令和文件内容会原样在网上走。</summary>
        public static Uri ParseServer(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) return null;
            if (!text.Contains("://")) text = "https://" + text;
            Uri uri;
            if (!Uri.TryCreate(text, UriKind.Absolute, out uri) || uri.Host.Length == 0 || uri.UserInfo.Length > 0) return null;
            if (uri.Scheme != "https" && !(uri.Scheme == "http" && IsLocal(uri.Host))) return null;
            return new Uri(uri.GetLeftPart(UriPartial.Authority));
        }

        static bool IsLocal(string host)
        {
            if (host == "localhost") return true;
            IPAddress address;
            if (!IPAddress.TryParse(host.Trim('[', ']'), out address)) return false;
            if (IPAddress.IsLoopback(address)) return true;
            byte[] b = address.GetAddressBytes();
            return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168));
        }

        /// <summary>下载时服务器把地址写在文件名里：Foxran-Assist@help.example.com.exe、…@http+192.168.1.5+2323 (1).exe</summary>
        public static Uri ServerFromFileName(string path)
        {
            Match match = Regex.Match(Path.GetFileNameWithoutExtension(path) ?? "", @"@(http\+)?([A-Za-z0-9.\-]+)(?:\+(\d{1,5}))?");
            if (!match.Success) return null;
            string port = match.Groups[3].Success ? ":" + match.Groups[3].Value : "";
            return ParseServer((match.Groups[1].Success ? "http://" : "https://") + match.Groups[2].Value + port);
        }

        // ---- 连接 ----

        async Task<Dictionary<string, object>> Post(string what, object body, CancellationToken cancel)
        {
            using (var content = new StringContent(Json.Serialize(body), Encoding.UTF8, "application/json"))
            using (HttpResponseMessage reply = await http.PostAsync("/remote-assist/client/" + what, content, cancel).ConfigureAwait(false))
            {
                string text = await reply.Content.ReadAsStringAsync().ConfigureAwait(false);
                Dictionary<string, object> data = null;
                try { data = Json.DeserializeObject(text) as Dictionary<string, object>; }
                catch (ArgumentException) { }
                if (reply.IsSuccessStatusCode && data != null) return data;
                throw new ServerSaid((int)reply.StatusCode, Trouble((int)reply.StatusCode));
            }
        }

        /// <summary>出错的回应没有加密，中间的人能随便写，所以只看状态码，话由这边说。</summary>
        static string Trouble(int code)
        {
            if (code == 404) return "配对码不对或已过期，请重新索取";
            if (code == 400) return "连不上：可能是版本对不上，也可能有人在中间动手脚。先用别的办法问问协助人，别急着重新下载";
            if (code == 410) return "协助已经结束";
            if (code == 429) return "试的次数太多，过十分钟再来";
            if (code == 503) return "服务器正忙，过一会儿再试";
            return "服务器没有正常回应（" + code + "）";
        }

        const string Tampered = "服务器没能证明它知道配对码，可能有人在中间动手脚。先别连，用别的办法问问协助人";

        static Dictionary<string, object> Opened(SealedBox box, string aad, Dictionary<string, object> reply)
        {
            var data = Json.DeserializeObject(box.OpenText(aad, Pick.Text(reply, "box"))) as Dictionary<string, object>;
            if (data == null) throw new Forged();
            return data;
        }

        /// <summary>连上以后的请求：内容加密，编号每次都换，回答只能配这一问。</summary>
        async Task<Dictionary<string, object>> Call(string what, object body, CancellationToken cancel)
        {
            long n = Interlocked.Increment(ref calls);
            string aad = what + "|" + sid + "|" + n;
            Dictionary<string, object> data;
            try { data = Opened(down, aad, await Post(what, new { sid = sid, n = n, box = up.CloseText(aad, Json.Serialize(body)) }, cancel).ConfigureAwait(false)); }
            catch (Forged) { throw new ServerSaid(502, "收到一个假的回应，没有理会"); }  // 当成网络不好，重来
            object over;
            if (data.TryGetValue("over", out over)) throw new ServerSaid(410, Plain.Line(Convert.ToString(over), 200, "…"));
            return data;
        }

        async Task<byte[]> KeyFor(string code)
        {
            if (key == null || keyOf != code) { key = await Task.Run(() => Seal.Stretch(code)).ConfigureAwait(false); keyOf = code; }
            return key;
        }

        public async Task<Offer> Look(string code)
        {
            byte[] mine = await KeyFor(code).ConfigureAwait(false);
            string n = Seal.Hex(Seal.Random(16));
            Dictionary<string, object> reply = await Post("look", new { v = Seal.Version, tag = Seal.Tag(mine), n = n }, stop.Token).ConfigureAwait(false), data;
            try { data = Opened(new SealedBox(Seal.Sub(mine, "look")), "look|" + n, reply); }
            catch (Forged) { throw new ServerSaid(0, Tampered); }
            agreedSeconds = Math.Max(1, Math.Min(1440, Convert.ToInt32(data["minutes"]))) * 60;
            return new Offer { Operator = Plain.Line(Convert.ToString(data["operator"]), 40, "…"), Minutes = agreedSeconds / 60 };
        }

        public async Task Join(string code)
        {
            byte[] mine = await KeyFor(code).ConfigureAwait(false);
            Dictionary<string, object> data;
            using (var fresh = new Seal.Fresh())
            {
                string inside = Json.Serialize(new { info = Queries.Info(), device = DeviceId.For(Server), allow = Permits.All() });
                Dictionary<string, object> reply = await Post("join", new { v = Seal.Version, tag = Seal.Tag(mine), pub = fresh.Public, box = new SealedBox(Seal.Sub(mine, "join")).CloseText("join|" + fresh.Public, inside) }, stop.Token).ConfigureAwait(false);
                try
                {
                    link = fresh.Agree(mine, Pick.Text(reply, "pub"));
                    data = Opened(new SealedBox(Seal.Sub(link, "joined")), "joined", reply);
                }
                catch (Forged) { throw new ServerSaid(0, Tampered); }
            }
            key = null;
            up = new SealedBox(Seal.Sub(link, "c2s"));
            down = new SealedBox(Seal.Sub(link, "s2c"));
            sid = Convert.ToString(data["sid"]);
            Started = DateTime.Now;
            Until = Started.AddSeconds(Math.Min(agreedSeconds, Convert.ToInt32(data["seconds_left"])));  // 不超过同意页上写的
            var ignored = Task.Run(new Func<Task>(Listen));
        }

        async Task Listen()
        {
            while (!stop.IsCancellationRequested)
            {
                bool lost = false;
                var again = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                polling = again;
                try
                {
                    string[] now;
                    lock (have) now = have.ToArray();
                    Dictionary<string, object> data = await Call("poll", new { have = now, allow = Permits.All() }, again.Token).ConfigureAwait(false);
                    SetOnline(true);
                    DateTime until = DateTime.Now.AddSeconds(Convert.ToInt32(data["seconds_left"]));
                    if (until < Until) Until = until;  // 只会变短，延长要客户重新同意
                    var op = data["op"] as Dictionary<string, object>;
                    if (op != null) Take(op);
                    FollowLive(Pick.Any(data, "live") as Dictionary<string, object>);
                }
                catch (ServerSaid said)
                {
                    if (said.Code == 410) { Finish(said.Message); return; }
                    lost = true;
                }
                catch (OperationCanceledException) { lost = !again.IsCancellationRequested; }  // 改了权限会自己取消重来；HttpClient 超时才算断
                catch (Exception) { lost = true; }
                finally { polling = null; again.Dispose(); }
                if (!lost) continue;
                SetOnline(false);
                if (DateTime.Now >= Until) { Finish("到时间了"); return; }
                try { await Task.Delay(3000, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>服务器说要开实时操控，就去连；停过的那一场不再连。旧的没收完就先记着，收完马上开新的，两场不会叠在一起。</summary>
        void FollowLive(Dictionary<string, object> wanted)
        {
            string id = wanted == null ? "" : Convert.ToString(Pick.Any(wanted, "id"));
            if (id.Length == 0) return;  // 连着的时候服务器不再提它，空的不代表结束
            Live now;
            lock (livesOver)
            {
                if (livesOver.Contains(id)) return;
                now = Live;
                if (now == null) { OpenLive(id); return; }
                nextLive = id;
            }
            now.Stop("对方重新开了一场");
        }

        /// <summary>拿着 livesOver 的锁来叫。</summary>
        void OpenLive(string id)
        {
            if (ended != 0) return;
            livesOver.Add(id);
            var op = new Op { Id = "", Kind = "live", Title = "实时操作", Reason = "", Impact = "" };
            var live = new Live(Server, link, sid, id, Permits, AskLive);
            live.Changed += delegate {
                if (live.State == "on" && !op.Finished)
                {
                    op.Title = live.Aim.One ? (live.Control ? "实时操作" : "实时看") + live.Aim.Name : live.Control ? "实时操作电脑" : "实时看屏幕";
                    op.Reason = live.Title;
                    op.Changed |= live.Control;
                }
                Changed();
            };
            lock (Ops) Ops.Add(op);
            Live = live;
            LiveStarted(live);
            Changed();
            Task.Run(async delegate {
                await live.Run().ConfigureAwait(false);
                op.Finished = true;
                op.Status = live.Began ? "已结束" : "没有开始";
                op.Output = live.Ending;
                // 主人刚亲手停掉，不能因为设过「直接允许」就又自己开回来
                if (live.ByOwner && ended == 0)
                {
                    string[] back = new[] { Permits.Picture, Permits.Control }.Where(kind => Permits[kind] == Permits.Always && (live.Control || kind == Permits.Picture)).ToArray();
                    if (back.Length > 0) SetPermits(back.ToDictionary(kind => kind, kind => Permits.Ask));
                }
                lock (livesOver)
                {
                    Live = null;
                    string next = nextLive;
                    nextLive = "";
                    if (next.Length > 0) OpenLive(next);
                }
                Changed();
            });
        }

        void SetOnline(bool value)
        {
            if (Online == value) return;
            Online = value;
            Changed();
        }

        const string Cut = "……（太长，后面没显示）";

        void Take(Dictionary<string, object> data)
        {
            var op = new Op {
                Id = Convert.ToString(data["id"]), Kind = Convert.ToString(data["kind"]), Title = Plain.Line(Convert.ToString(data["title"]), 60, Cut),
                Reason = Plain.Line(Convert.ToString(data["reason"]), 200, Cut), Impact = Plain.Line(Convert.ToString(data["impact"]), 200, Cut), Args = data["args"] as Dictionary<string, object>
            };
            lock (have)
            {
                if (have.Contains(op.Id)) return;  // 回应丢在路上时同一件会再来一次
                have.Add(op.Id);
                if (have.Count > 20) have.RemoveAt(0);
            }
            var ignored = Task.Run(() => Do(op));
        }

        /// <summary>客户按了断开、关了窗口，或者到时间：正在跑的命令一起停掉。</summary>
        public async Task Leave(string reason)
        {
            if (!Finish(reason)) return;
            try { using (var limit = new CancellationTokenSource(4000)) await Call("leave", new { }, limit.Token).ConfigureAwait(false); }
            catch (Exception) { }  // 告诉不到也没关系，这边已经停了
            told.TrySetResult(true);
        }

        bool Finish(string reason)
        {
            if (Interlocked.Exchange(ref ended, 1) == 1) return false;
            Live now = Live;
            if (now != null) now.Stop("协助结束了");
            stop.Cancel();
            bag.Dispose();  // 命令留在后台的程序也一起结束
            Ended(reason);
            return true;
        }

        // ---- 做事 ----

        async Task Do(Op op)
        {
            string state = "failed", text = "", image = "";
            try
            {
                await oneAtATime.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    Describe(op);
                    lock (Ops) Ops.Add(op);
                    Changed();
                    try
                    {
                        object result = await Perform(op).ConfigureAwait(false);
                        var picture = result as byte[];
                        if (picture != null) image = Convert.ToBase64String(picture);
                        else text = (string)result;
                        state = "done";
                        op.Status = op.Kind == "run" || op.Kind == "write_file" || op.Kind == "screenshot" || op.Kind == "windows" || op.Kind == "request" ? (op.Auto ? "已自动允许" : "你已同意") : "完成";
                    }
                    catch (Refused refused) { state = "refused"; text = refused.Message; op.Status = refused.Status; }
                    catch (OperationCanceledException) { op.Status = "已停止"; throw; }
                    catch (Exception error) { text = error.Message; op.Status = "没做成"; }
                    if (text.Length > MaxText) text = text.Substring(0, MaxText) + "\n（太长，后面的没有传）";
                    op.Output = image.Length > 0 ? "（截图）" : text;
                }
                finally { op.Finished = true; oneAtATime.Release(); Changed(); }
                for (int left = 5; left > 0; left--)
                {
                    try { await Call("result", new { op_id = op.Id, state = state, text = text, image = image }, stop.Token).ConfigureAwait(false); return; }
                    catch (ServerSaid said) { if (said.Code < 500) return; }
                    catch (HttpRequestException) { }
                    await Task.Delay(2000, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        class Refused : Exception
        {
            public readonly string Status;  // 记录里怎么写
            public Refused(string message, string status = "你已拒绝") : base(message) { Status = status; }
        }

        /// <summary>只看不改的几种，标题由这边写：服务器说在“查系统信息”不等于真的在查系统信息。</summary>
        static void Describe(Op op)
        {
            op.Said = op.Title;
            if (op.Kind == "query") op.Title = Queries.Title(op.Arg("name"));
            else if (op.Kind == "list_dir") { op.Title = "查看文件夹 " + op.Arg("path"); op.Detail = op.Arg("path"); }
            else if (op.Kind == "read_file") { op.Title = "读取文件 " + Path.GetFileName(op.Arg("path")); op.Detail = op.Arg("path"); }
            else if (op.Kind == "screenshot") op.Title = "截取屏幕";
            else if (op.Kind == "windows") op.Title = "看看开着哪些窗口";
            else if (op.Kind == "request") op.Title = "请你放开几项权限";
            else if (op.Kind == "run")
            {
                // 记录里写真的命令，不写对方起的名字
                op.Detail = op.Arg("command");
                op.Title = "运行命令：" + op.Detail.TrimStart();
            }
            else if (op.Kind == "write_file") { op.Detail = op.Arg("path") + "\n\n" + op.Arg("content"); op.Title = "修改文件 " + op.Arg("path"); }
            op.Title = Plain.Line(op.Title, 80, "…");
        }

        async Task<object> Perform(Op op)
        {
            switch (op.Kind)
            {
                case "query":
                    return await Shell.Run(Queries.Script(op.Arg("name")), 50, stop.Token, bag).ConfigureAwait(false);
                case "list_dir":
                    return ListFolder(await Permitted(op, false).ConfigureAwait(false));
                case "read_file":
                    return ReadText(await Permitted(op, true).ConfigureAwait(false));
                case "screenshot":
                    op.Auto = Allowed(Permits.Picture);
                    View look = View.Parse(op.Args, true);
                    byte[] picture = null;
                    if (op.Auto) picture = await consent.Screenshot(op, look, stop.Token).ConfigureAwait(false);
                    else await Asking("screenshot", async delegate { picture = await consent.Screenshot(op, look, stop.Token).ConfigureAwait(false); return picture != null; }).ConfigureAwait(false);
                    if (picture == null) throw new Refused("对方没有发送截图");
                    return picture;
                case "windows":
                    op.Auto = Allowed(Permits.Picture);
                    if (!op.Auto && !await Asking("windows", () => consent.AllowList(op, stop.Token)).ConfigureAwait(false)) throw new Refused("对方没有同意，或者 60 秒内没有选择");
                    return Pick.Write(Desktop.List());
                case "request":
                    var asked = (Pick.Any(op.Args, "want") as object[] ?? new object[0]).Select(Convert.ToString).ToArray();
                    string[] want = Permits.Kinds.Where(asked.Contains).ToArray();
                    if (want.Length == 0) throw new InvalidOperationException("没有写要哪几项权限");
                    Dictionary<string, string> given = null;
                    bool some = await Asking("request", async delegate {
                        given = await consent.Grant(op, want, stop.Token).ConfigureAwait(false);
                        return given != null && given.Values.Any(value => value != Permits.Never);
                    }).ConfigureAwait(false);
                    if (given != null) SetPermits(given);
                    if (!some) throw new Refused("对方没有放开这几项");
                    return Pick.Write(Permits.All());
                case "run":
                    await MustAgree(op).ConfigureAwait(false);
                    op.Changed = true;
                    return await Shell.Run(op.Arg("command"), Math.Max(1, Math.Min(600, Convert.ToInt32(op.Args["timeout"]))), stop.Token, bag).ConfigureAwait(false);
                case "write_file":
                    string path = RealPath.Likely(FullPath(op.Arg("path")));  // 显示和判断都按解开链接后的位置
                    bool fresh = !File.Exists(path);
                    op.Place = path + (fresh ? "（新文件）" : "（会换掉原来的内容）");
                    op.Warning = AutoRun.Why(path);
                    op.Detail = op.Place + "\n\n" + op.Arg("content");
                    await MustAgree(op).ConfigureAwait(false);
                    op.Changed = true;
                    WriteText(path, op.Arg("content"), fresh);
                    return "写好了";
                default:
                    throw new InvalidOperationException("这个版本的程序不会做这件事");
            }
        }

        /// <summary>直接允许返回 true，要问返回 false，不许就直接拒绝。服务器说什么都不算。</summary>
        bool Allowed(string kind)
        {
            string value = Permits[kind];
            if (value == Permits.Never) throw new Refused("对方没有开放这项权限", "你没有开放");
            return value == Permits.Always;
        }

        async Task MustAgree(Op op)
        {
            op.Auto = Allowed(op.Kind) && (op.Warning.Length == 0 || Permits.Debug);
            if (!op.Auto && !await Asking(op.Kind, () => consent.Allow(op, stop.Token)).ConfigureAwait(false)) throw new Refused("对方没有同意，或者 60 秒内没有选择");
            stop.Token.ThrowIfCancellationRequested();
        }

        /// <summary>弹窗问。同一类刚连着被拒过就不弹，直接当拒绝。</summary>
        async Task<bool> Asking(string kind, Func<Task<bool>> ask)
        {
            int left = cooling.Left(kind, clock.ElapsedMilliseconds);
            if (left > 0) throw new Refused("对方连着拒绝了几次，" + left + " 秒以后才能再问。先在聊天里说清楚", "刚拒绝过，没再问你");
            bool yes = await ask().ConfigureAwait(false);
            stop.Token.ThrowIfCancellationRequested();
            cooling.Answer(kind, yes, clock.ElapsedMilliseconds);
            return yes;
        }

        async Task<bool> AskLive(string title, bool control, Aim aim, CancellationToken cancel)
        {
            int left = cooling.Left("live", clock.ElapsedMilliseconds);
            if (left > 0) throw new Wrong("对方连着拒绝了几次，" + left + " 秒以后才能再问。先在聊天里说清楚");
            bool yes = await consent.AllowLive(title, control, aim, cancel).ConfigureAwait(false);
            if (!cancel.IsCancellationRequested) cooling.Answer("live", yes, clock.ElapsedMilliseconds);
            return yes;
        }

        // ---- 文件 ----

        /// <summary>网络路径不碰：光是打开一下，Windows 就会把登录凭据送给对面。</summary>
        public static string FullPath(string path)
        {
            path = Environment.ExpandEnvironmentVariables(path.Trim());
            if (!Regex.IsMatch(path, @"^[A-Za-z]:[\\/]")) throw new InvalidOperationException("要写完整的本机路径，如 C:\\Users\\…");
            string full = Path.GetFullPath(path);
            if (!Regex.IsMatch(full, @"^[A-Za-z]:\\") || full.IndexOf(':', 2) >= 0) throw new InvalidOperationException("路径不对");
            if (new DriveInfo(full.Substring(0, 1)).DriveType == DriveType.Network) throw new InvalidOperationException("不看网络盘");
            return full;
        }

        async Task<string> Permitted(Op op, bool isFile)
        {
            bool free = Allowed(Permits.Folder);
            // 用系统解析出来的真实位置：允许的文件夹里可能有通往别处的链接。
            // 有没有、是文件还是文件夹，都等对方同意了再说，不然不用同意就能一个个试出来
            string asked = FullPath(op.Arg("path")), shown = RealPath.Likely(asked);
            op.Detail = shown;
            string folder = isFile ? Path.GetDirectoryName(shown) ?? shown : shown;
            bool known = free;
            lock (folders) known |= folders.Any(allowed => Inside(folder, allowed));
            if (!known)
            {
                if (!await Asking("folder", () => consent.AllowFolder(op, folder, stop.Token)).ConfigureAwait(false)) throw new Refused("对方不同意看这个文件夹");
                lock (folders) folders.Add(folder);
            }
            string path = RealPath.Of(asked);
            if (!string.Equals(path, shown, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("位置刚刚变了，再试一次");
            if (isFile == Directory.Exists(path)) throw new InvalidOperationException(isFile ? "这是个文件夹" : "这不是文件夹");
            return path;
        }

        public static bool Inside(string folder, string allowed)
        {
            return (folder.TrimEnd('\\') + "\\").StartsWith(allowed.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static string ListFolder(string path)
        {
            var lines = new List<string>();
            foreach (FileSystemInfo item in new DirectoryInfo(path).EnumerateFileSystemInfos().Take(1000))
            {
                var file = item as FileInfo;
                lines.Add(item.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "  " + (file == null ? "<文件夹>" : file.Length.ToString()).PadLeft(12) + "  " + item.Name);
            }
            return lines.Count == 0 ? "（空）" : string.Join("\n", lines) + (lines.Count == 1000 ? "\n（只列了前 1000 个）" : "");
        }

        static string ReadText(string path)
        {
            if (new FileInfo(path).Length > MaxFile) throw new InvalidOperationException("文件太大");
            byte[] raw;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))  // 正在写的日志也能看
            using (var memory = new MemoryStream()) { file.CopyTo(memory); raw = memory.ToArray(); }
            bool marked = raw.Length > 1 && ((raw[0] == 0xFF && raw[1] == 0xFE) || (raw[0] == 0xFE && raw[1] == 0xFF));
            if (!marked && raw.Take(8000).Contains((byte)0)) throw new InvalidOperationException("不是文本文件");
            Encoding encoding = new UTF8Encoding(false, true);
            if (!marked) try { encoding.GetString(raw); } catch (ArgumentException) { encoding = Encoding.Default; }
            using (var reader = new StreamReader(new MemoryStream(raw), encoding, true)) return reader.ReadToEnd();
        }

        static void WriteText(string path, string content, bool fresh)
        {
            if (Directory.Exists(path)) throw new InvalidOperationException("这是个文件夹");
            using (FileStream file = RealPath.Write(path, fresh))
            {
                bool mark = file.ReadByte() == 0xEF && file.ReadByte() == 0xBB;  // 原来带记号的照样带
                file.SetLength(0);
                using (var writer = new StreamWriter(file, new UTF8Encoding(mark))) writer.Write(content);
            }
        }

        // ---- 记录 ----

        public string Report(string helper)
        {
            var text = new StringBuilder();
            text.AppendLine("Foxran 远程协助记录").AppendLine("协助人：" + helper).AppendLine("服务器：" + Server.Authority)
                .AppendLine("开始：" + Started.ToString("yyyy-MM-dd HH:mm:ss")).AppendLine();
            lock (Ops)
                foreach (Op op in Ops)
                {
                    text.AppendLine("[" + op.At.ToString("HH:mm:ss") + "] " + op.Title + " —— " + op.Status);
                    if (op.Reason.Length > 0) text.AppendLine("  对方说的原因：" + op.Reason);
                    if (op.Impact.Length > 0) text.AppendLine("  对方说的影响：" + op.Impact);
                    if (op.Detail.Length > 0) text.AppendLine("  内容：").AppendLine(Indent(op.Detail));
                    if (op.Output.Length > 0) text.AppendLine("  结果：").AppendLine(Indent(op.Output));
                    text.AppendLine();
                }
            return text.ToString();
        }

        static string Indent(string text) { return "    " + Plain.Show(text).TrimEnd().Replace("\n", "\r\n    "); }
    }
}
