// 开发时用。shots：跑小测试，把每一页画成图片；loop：连测试服务器，自动点同意，真的跑命令、看文件。这两样不显示窗口、不截屏、不动键鼠。
// 要真桌面的在 Stage.cs。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FoxranAssist
{
    /// <summary>代替界面点头的人：标题里有“拒绝”、文件夹叫 secret 的不同意，别的都同意。</summary>
    class Robot : IConsent
    {
        public readonly List<string> Asked = new List<string>();
        void Note(string what) { lock (Asked) Asked.Add(what); }
        public Task<bool> Allow(Op op, CancellationToken stop) { Note("allow:" + op.Said + (op.Place.Length > 0 ? " → " + op.Place : "") + (op.Warning.Length > 0 ? "，" + op.Warning : "")); return Task.FromResult(!op.Said.Contains("拒绝")); }
        public Task<bool> AllowFolder(Op op, string folder, CancellationToken stop) { Note("folder:" + folder); return Task.FromResult(!folder.EndsWith("secret")); }
        public Task<byte[]> Screenshot(Op op, View view, CancellationToken stop) { Note("shot:" + view.Mode); return Task.FromResult(Tests.Demo()); }
        public Task<bool> AllowList(Op op, CancellationToken stop) { Note("list"); return Task.FromResult(true); }
        public Task<bool> AllowLive(string title, bool control, Aim aim, CancellationToken stop) { Note("live:" + control + (aim.One ? ":" + aim.Title : "")); return Task.FromResult(!title.Contains("拒绝")); }
        public Task<Dictionary<string, string>> Grant(Op op, string[] want, CancellationToken stop)
        {
            Note("grant:" + string.Join("+", want));
            return Task.FromResult(want.ToDictionary(kind => kind, kind => kind == Permits.Control ? Permits.Never : Permits.Ask));
        }
    }

    static class Tests
    {
        static int bad;
        static void Check(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("FAIL " + what); } }

        [STAThread]
        static int Main(string[] args)
        {
            Neighbors.Shut();
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            switch (args[0])
            {
                case "loop": return Loop(args[1], args[2]).Result;
                case "ui": return Clicker.Run(args[1], args[2], args[3] == "hidden");
                case "run": Program.Main(args.Skip(1).ToArray()); return 0;
                case "target": return Target.Run(args[1]);
                case "poke": return Target.Poke(args.Skip(1).ToArray());
                case "island": return IslandShots.Run(args[1]);
                case "card": return CardChecks.Run();
                case "speed": return Bench.Run(args.Length > 1 ? args[1] : "测速结果.txt");
            }
            Units();
            Wire();
            OneWindow();
            Guards();
            News();
            try { Sealed(); } catch (Exception odd) { Check(false, "加密 " + odd.GetType().FullName + " " + odd.HResult.ToString("x") + " " + odd.StackTrace); }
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
            Check(Shell.Quote("a\"b\\") == "\"a\\\"b\\\\\"", "引号");
        }

        /// <summary>版本说明的签名、更新日志、换文件。不连网。</summary>
        static void News()
        {
            string real = Updates.Modulus;
            using (var key = new RSACryptoServiceProvider(2048))
            {
                byte[] program = Encoding.UTF8.GetBytes("新的程序");
                string sum;
                using (SHA256 sha = SHA256.Create()) sum = BitConverter.ToString(sha.ComputeHash(program)).Replace("-", "").ToLower();
                Func<string, string, string, string> made = (app, version, size) => Pick.Write(new Dictionary<string, object> { { "app", app }, { "version", version }, { "sha256", sum }, { "size", size }, { "log", "## 9.9 · 2030-01-01\n- 好用" } });
                Func<string, string> signed = body => Pick.Write(new Dictionary<string, object> { { "body", body }, { "sign", Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(body), "SHA256")) } });
                string size9 = program.Length.ToString(), good = signed(made("FoxranAssist", "9.9", size9));
                Check(Fails(() => Updates.Read(good)).Contains("签名不对"), "别人的钥匙签的不认");
                Updates.Modulus = Convert.ToBase64String(key.ExportParameters(false).Modulus);
                Release release = Updates.Read(good);
                Check(release.Newer && release.Version == "9.9" && release.Size == program.Length && release.Log.Contains("好用"), "签过名的版本说明");
                Check(Fails(() => Updates.Read(good.Replace("9.9", "9.8"))).Contains("签名不对"), "改过的不认");
                foreach (string wrong in new[] { "", "<html>", "{}", "[1]", "{\"body\":\"a\",\"sign\":\"?\"}", "{\"body\":1}", signed(made("别的程序", "9.9", size9)), signed(made("FoxranAssist", "新", size9)), signed(made("FoxranAssist", "9.9", "0")), signed(made("FoxranAssist", "9.9", "99999999")) })
                    Check(Fails(() => Updates.Read(wrong)).Length > 0, "不对的版本说明 " + wrong);
                Check(!Updates.Read(signed(made("FoxranAssist", "3.2", size9))).Newer && Updates.Compare("3.10", "3.9") > 0, "旧版本不算新的，版本号按数字比");

                string spot = Path.Combine(Path.GetTempPath(), "assist" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(spot);
                string at = Path.Combine(spot, "Foxran-Assist@help.example.com.exe");
                File.WriteAllText(at, "旧的程序");
                Check(Fails(() => Updates.Replace(at, Encoding.UTF8.GetBytes("别的程序"), release)).Contains("对不上") && File.ReadAllText(at) == "旧的程序", "校验值不对就不换");
                using (File.Open(at, FileMode.Open, FileAccess.Read, FileShare.None)) Check(Fails(() => Updates.Replace(at, program, release)).Contains("换不了"), "挪不开就说出来");
                Check(File.ReadAllText(at) == "旧的程序" && Directory.GetFiles(spot).Length == 1, "没换成的原样留着，不留多余的文件");
                Updates.Replace(at, program, release);
                Check(File.ReadAllText(at) == "新的程序" && File.ReadAllText(at + ".old") == "旧的程序" && Directory.GetFiles(spot).Length == 2, "换上新的，名字不变");
                Updates.Sweep(at);
                Check(!File.Exists(at + ".old") && File.Exists(at), "旧的扫掉");
                Directory.Delete(spot, true);
            }
            Updates.Modulus = real;
            List<Changes> log = Updates.Parse(Updates.OwnLog());
            Check(log.Count > 3 && log[0].Version == Session.Version && log.All(one => one.Date.Length == 10 && one.Lines.Count > 0), "更新日志第一条就是这一版");
            Check(typeof(Updates).Assembly.GetName().Version.ToString(2) == Session.Version, "两处版本号一样");
        }

        static Dictionary<string, object> J(string text) { return Pick.Parse(text.Replace('\'', '"')); }

        static string Fails(Action act) { try { act(); } catch (Wrong wrong) { return wrong.Step + wrong.Message; } return ""; }

        static Act Steps(string steps) { return Act.Parse(J("{'seq':1,'on':1,'steps':[" + steps + "]}")); }

        /// <summary>只操作一个窗口的场次：哪些键不许、什么时候该松手、画面固定、转视角怎么拆。</summary>
        static void OneWindow()
        {
            Act act = Steps("{'do':'press','scan':17},{'do':'release','scan':57416},{'do':'turn','dx':300,'dy':-20,'ms':120},{'do':'turn','dx':99999,'dy':0,'ms':99999},{'do':'wait'}");
            Check(act.Steps[0].Scan == 17 && act.Steps[1].Scan == 0xE048 && act.Steps[2].Dx == 300 && act.Steps[2].Dy == -20 && act.Steps[2].Ms == 120 && act.Steps[3].Dx == 10000 && act.Steps[3].Ms == 5000 && act.Steps.All(step => step.Blind), "按键、转视角");
            // Win、睡眠、关机、计算器、截图，不是整数，超出范围
            foreach (string scan in new[] { "0", "-1", "128", "84", "17.5", "'17'", "57435", "57436", "57439", "57438", "57377", "57399", "57344", "61457" })
                Check(Fails(() => Steps("{'do':'wait','ms':1},{'do':'press','scan':" + scan + "}")).StartsWith("1"), "不给按的扫描码 " + scan);
            foreach (string wrong in new[] { "{'do':'press'}", "{'do':'turn'}", "{'do':'turn','dx':0,'dy':0}", "{'do':'turn','dx':'a'}" }) Check(Fails(() => Steps(wrong)).StartsWith("0"), "不对的动作 " + wrong);

            Func<bool, string[], bool> can = (one, keys) => Combo.Why(keys, one).Length == 0;
            foreach (string keys in new[] { "win", "win+d", "alt+tab", "alt+shift+tab", "alt+f4", "ctrl+esc", "ctrl+shift+esc", "alt+esc" }) Check(!can(true, keys.Split('+')) && can(false, keys.Split('+')), "只操作一个窗口时不许 " + keys);
            foreach (string keys in new[] { "win+l", "ctrl+alt+delete", "ctrl+alt+f12" }) Check(!can(true, keys.Split('+')) && !can(false, keys.Split('+')), "什么时候都不许 " + keys);
            foreach (string keys in new[] { "alt", "tab", "esc", "f4", "ctrl+c", "shift+w", "alt+enter", "ctrl+shift+f12" }) Check(can(true, keys.Split('+')), "可以按 " + keys);
            Check(Combo.Why(new[] { Combo.Name(0xE038), Combo.Name(0x0F) }, true).Length > 0 && Combo.Why(new[] { Combo.Name(0x1D), Combo.Name(0x38), Combo.Name(0xE053) }, false).Length > 0 && Combo.Why(new[] { Combo.Name(0x11), Combo.Name(0x1E) }, true).Length == 0, "分开按下凑出来的也算");
            Check(Inject.NameOf(0x73) == "f4" && Inject.NameOf(0x4C) == "l" && Inject.NameOf(0x5B) == "win" && Inject.NameOf(0x1B) == "esc" && Inject.NameOf(0x12) == "alt", "键号换回键名");
            Check(Fails(() => Steps("{'do':'click'},{'do':'type','text':'a'}").OnlyOne()).StartsWith("1") && Fails(() => Steps("{'do':'key','keys':['win']}").OnlyOne()).StartsWith("0") && Fails(() => Steps("{'do':'key','keys':['alt','f4']}").OnlyOne()).StartsWith("0") && Fails(() => Steps("{'do':'key','keys':['m']},{'do':'press','scan':56}").OnlyOne()) == "", "不许打字、不许切走");
            act = Steps("{'do':'front','window':'0x50A2'},{'do':'minimize','window':'0x60'},{'do':'open','app':' 计算器 '}");
            Check(act.Steps[0].Window == 0x50A2 && act.Steps[1].Window == 0x60 && act.Steps[2].Text == "计算器" && act.Steps.All(step => step.Blind), "切换、最小化、打开程序");
            for (int i = 0; i < 3; i++) { string only = new[] { "{'do':'front','window':'0x1'}", "{'do':'minimize','window':'0x1'}", "{'do':'open','app':'a'}" }[i]; Check(Fails(() => Steps(only).OnlyOne()).StartsWith("0"), "只操作一个窗口时不许 " + only); }
            foreach (string wrong in new[] { "{'do':'front'}", "{'do':'front','window':'计算器'}", "{'do':'open'}", "{'do':'open','app':' '}" }) Check(Fails(() => Steps(wrong)).StartsWith("0"), "不对的动作 " + wrong);
            var menu = new[] { "Word", "WordPad", "画图", "画图 3D", "Excel 2016" };
            Check(StartMenu.Which(menu, "word") == 0 && StartMenu.Which(menu, "画图") == 2 && StartMenu.Which(menu, "excel") == 4, "先认一模一样的，再认唯一一个包含的");
            Check(Fails(() => StartMenu.Which(menu, "图")).Contains("画图、画图 3D") && Fails(() => StartMenu.Which(menu, "没有的")).Contains("没有"), "不止一个就列出来");

            // 按着的东西
            var grip = new Grip<string>();
            var let = new List<string>();
            grip.Heard(1000);
            grip.Add("scan 17", "scan17", "松W", 5000, true);
            grip.Add("scan 17", "scan17", "松W", 6000, true);
            grip.Add("mouse left", "", "松左键", 5010, false);
            Check(grip.Count == 2 && grip.Mouse && grip.Owes("scan 17", 5000) == 31 && grip.Owes("scan 17", 5031) == 0 && grip.Owes("没按", 0) == 0, "至少按 30 毫秒，重复按不重算");
            Check(!grip.Silent(7999) && grip.Silent(8000), "按下 3 秒没声音就该松");
            grip.Heard(7900);
            Check(!grip.Silent(10899) && grip.Silent(10900), "说一声还在就再等 3 秒");
            grip.Let(up => false);
            Check(grip.Count == 2, "没发出去的留着");
            grip.Let(up => { let.Add(up); return true; });
            Check(grip.Count == 0 && string.Join(",", let) == "松左键,松W" && !grip.Silent(99999), "后按的先松");
            grip.Add("mouse left", "", "松左键", 0, false);
            Check(!grip.Silent(99999), "操作整台电脑时按住的鼠标可以一直按着");
            grip.Let(up => true, "scan 17");
            Check(grip.Mouse, "只松说的那个");

            // 画面
            foreach (string fine in new[] { "{'fps':5}", "{'mode':'window','window':'0x50A2','max':800}" })
            {
                View view = View.Parse(J(fine)).Pinned(0x50a2);
                Check(view.Mode == "window" && view.Window == 0x50a2, "只换画质 " + fine);
            }
            foreach (string wrong in new[] { "{'mode':'screen'}", "{'mode':'window','window':'0x1'}", "{'mode':'cursor'}" }) Check(Fails(() => View.Parse(J(wrong)).Pinned(0x50a2)).Length > 0, "不能看别处 " + wrong);

            // 转视角：分小段，加起来一点不差
            int x = 0, y = 0, most = 0;
            for (double spent = 0; spent < 128; spent += 8)
            {
                Spot due = Curve.Turned(301, -20, 120, spent);
                most = Math.Max(most, due.X - x);
                x = due.X; y = due.Y;
            }
            Check(x == 301 && y == -20 && most <= 21 && Curve.Turned(50, 5, 0, 0).X == 50, "转视角拆成小段 " + most);
        }

        /// <summary>协议里不碰桌面的部分。</summary>
        static unsafe void Wire()
        {
            // 权限
            var permits = new Permits();
            Check(permits[Permits.Folder] == "ask" && permits[Permits.Picture] == "ask" && permits[Permits.Run] == "never" && permits[Permits.Write] == "never" && permits[Permits.Control] == "never", "默认权限");
            Check(permits["别的"] == "never" && permits.Together(Permits.Picture, Permits.Control) == "never", "没有的权限当不许");
            permits[Permits.Control] = "always";
            Check(permits.Together(Permits.Picture, Permits.Control) == "ask", "有一项要问就问");
            permits[Permits.Picture] = "always";
            Check(permits.Together(Permits.Picture, Permits.Control) == "always" && permits.Copy()[Permits.Control] == "always", "都直接允许就不问");
            string spot = Path.Combine(Path.GetTempPath(), "assist" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(spot);
            Uri here = new Uri("https://help.example.com"), there = new Uri("https://other.example.com");
            var later = new Permits();
            Check(!LastTime.Fill(later, here, spot), "没存过的不填");
            LastTime.Keep(permits.All(), here, spot);
            Check(LastTime.Fill(later, here, spot) && later[Permits.Control] == "always" && later[Permits.Run] == "never" && !LastTime.Fill(new Permits(), there, spot), "记得上次给这台服务器选的，别的服务器不算");
            foreach (string kept in Directory.GetFiles(Path.Combine(spot, "FoxranAssist"))) File.WriteAllText(kept, "run=always");
            Check(!LastTime.Fill(new Permits(), here, spot), "存的内容不全就不用");
            var all = new Permits { Debug = true };
            Check(Permits.Kinds.All(kind => all[kind] == Permits.Always) && all.Copy().Debug, "调试模式：五项全是直接允许");
            LastTime.Keep(all.All(), here, spot, true);
            var again = new Permits();
            Check(LastTime.Fill(again, here, spot) && again.Debug, "调试模式也记得");
            again[Permits.Run] = Permits.Ask;
            Check(!again.Debug && again[Permits.Write] == Permits.Always, "收紧一项就退出调试模式");
            LastTime.Keep(all.All(), here, spot);
            Check(LastTime.Fill(again, here, spot) && !again.Debug, "全部直接允许不等于调试模式");
            var give = new Handover { Server = "https://help.example.com", Sid = "s", Link = Convert.ToBase64String(new byte[32]), Operator = "小林", Calls = 7, Until = DateTime.UtcNow.AddHours(1).Ticks, Have = new[] { "a" } };
            give.Write();
            Handover took = Handover.Take();
            Check(took != null && took.Calls == 7 && took.Have[0] == "a" && Handover.Take() == null, "交给管理员身份的新进程，读一次就没了");
            give.Until = 1;
            give.Write();
            Check(Handover.Take() == null, "到时间的不接");
            Directory.Delete(spot, true);
            bool refused = false;
            try { permits[Permits.Run] = "yes"; } catch (ArgumentException) { refused = true; }
            Check(refused, "权限只有三种");

            // 画面选择
            View view = View.Parse(J("{'mode':'screen','screen':'1','fps':99,'max':99999,'quality':1}"));
            Check(view.Fps == 30 && view.Max == 2560 && view.Quality == 30 && view.Screen == "1", "超出范围的收回来");
            Check(View.Parse(null).Max == 1280 && View.Parse(null, true).Max == 0 && View.Parse(J("{'max':800}"), true).Max == 800, "单张截图默认不缩小");
            Check(View.Parse(J("{'mode':'window','window':'0x50a2'}")).Window == 0x50a2, "窗口编号");
            foreach (string wrong in new[] { "{'mode':'window','window':'50a2'}", "{'mode':'window'}", "{'mode':'region'}", "{'mode':'region','rect':[1,2,3]}", "{'mode':'region','rect':[1,2,0,5]}", "{'mode':'target','rect':['a',2,3,4]}", "{'mode':'x'}", "{'mode':3}", "{'fps':'快'}" })
                Check(Fails(() => View.Parse(J(wrong))).Length > 0, "画面选择 " + wrong);
            Check(View.Parse(J("{'mode':'target','rect':[1,2,30,40]}")).Same(View.Parse(J("{'mode':'target','rect':[1,2,30,40],'margin':40}"))) && !View.Parse(J("{'max':640}")).Same(View.Parse(null)), "同一块画面");
            int wide, high;
            View.Fit(1920, 1080, 1280, out wide, out high);
            Check(wide == 1280 && high == 720, "缩小");
            View.Fit(300, 200, 1280, out wide, out high);
            Check(wide == 300 && high == 200, "不放大");

            // 帧头和坐标，屏幕在主屏左边时是负数
            var frame = new Frame { N = 7, At = 1766999999123, W = 1280, H = 720, Rect = new Box(-1920, 0, 1920, 1080), Cursor = new Spot(-1920 + 960, 540) };
            byte[] head = frame.Head();
            int length = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
            Dictionary<string, object> read = Pick.Parse(System.Text.Encoding.UTF8.GetString(head, 4, head.Length - 4));
            Check(length == head.Length - 4 && Convert.ToInt32(read["n"]) == 7 && Convert.ToInt64(read["at"]) == 1766999999123 && string.Join(",", (object[])read["rect"]) == "-1920,0,1920,1080" && string.Join(",", (object[])read["cursor"]) == "640,360", "帧头");
            frame.Cursor = new Spot(5, 5);
            Check(Pick.Parse(System.Text.Encoding.UTF8.GetString(frame.Head(), 4, frame.Head().Length - 4))["cursor"] == null, "鼠标不在图里");
            Spot left = frame.ToDesktop(0, 0), right = frame.ToDesktop(1279, 719), over = frame.ToDesktop(1280, 720);
            Check(left.X == -1920 && left.Y == 0 && right.X == -1 && right.Y == 1079 && over.X == -1 && over.Y == 1079, "坐标换算 " + right.X + "," + right.Y);
            Check(Fails(() => frame.ToDesktop(1281, 0)).Length > 0 && Fails(() => frame.ToDesktop(-1, 0)).Length > 0, "出界");
            for (int x = 0; x < 1280; x += 37)
            {
                Spot at = frame.ToDesktop(x, x / 2);
                Check(Math.Abs((at.X - frame.Rect.X + 0.5) * 1280 / 1920 - x - 0.5) <= 0.5, "换过去再换回来");
            }

            // 记住发过的帧：至少 120 帧，并且至少 60 秒
            var history = new History();
            for (int i = 1; i <= 2000; i++) history.Add(new Frame { N = i, Tick = i * 33 });
            Check(history.Find(2000).N == 2000 && history.Find(2000 - 60000 / 33).N > 0 && history.Count < 2000, "60 秒内的都在 " + history.Count);
            Check(Fails(() => history.Find(1)).Length > 0, "太早的没了");
            var slow = new History();
            for (int i = 1; i <= 121; i++) slow.Add(new Frame { N = i, Tick = i * 1000 });
            Check(slow.Find(2).N == 2, "很慢的时候也留 120 帧");

            // 丢帧：最多 6 帧没确认；等久了只留 2 帧
            var flow = new Flow();
            int sent = 0;
            while (flow.CanSend(sent) && sent < 20) flow.Sent(new Frame { N = ++sent, Tick = sent });
            Check(sent == 6, "没确认的最多 6 帧");
            flow.Ack(4);
            Check(flow.CanSend(10) && !flow.CanSend(2000) && flow.Oldest(2000) == 1995, "确认了就接着发，等久了不攒");
            flow.Ack(5);
            Check(flow.CanSend(2000), "只剩一帧还能发");
            Check(flow.Ack(6, 306) == 300 && flow.Ack(6, 400) == -1, "知道这一帧等了多久");

            // 网络跟不上就压小一点，好了再慢慢加回来
            var ease = new Ease();
            long clock = 0;
            for (int i = 0; i < 30; i++) ease.Took(300, clock += 100);
            Check(ease.Quality(80) == 80, "一直是这个来回时间，是离得远，不降");
            for (int i = 0; i < 100; i++) { ease.Took(1000, clock += 100); ease.Quality(80); }
            Check(ease.Quality(80) == 45 && ease.Quality(40) == 40, "堵了往下降，有个底；本来就低的不动");
            for (int i = 0; i < 400; i++) ease.Took(310, clock += 100);
            Check(ease.Quality(80) == 80, "通了加回来");

            // 暂停
            var pauses = new Pauses();
            Check(pauses.Why(0) == "", "一开始不停");
            pauses.User(1000);
            Check(pauses.Why(1001) == "user" && pauses.Why(3999) == "user" && pauses.Why(4000) == "", "停手 3 秒");
            pauses.Button = true; pauses.User(5000);
            Check(pauses.Why(5001) == "button" && pauses.Why(99999) == "button", "点了暂停要自己点继续");
            pauses.Secure = true;
            Check(pauses.Why(5001) == "secure", "管理员确认最优先");

            // 动作校验
            Act act = Steps("{'do':'move','x':1,'y':2},{'do':'click','x':1.5,'y':2,'button':'right','count':2},{'do':'down'},{'do':'up'},{'do':'drag','path':[[1,2],[3,4]]},{'do':'scroll','dy':-3},{'do':'type','text':'a\\r\\n你好'},{'do':'key','keys':['Control','S']},{'do':'wait'},{'do':'until_change','rect':[1,2,3,4]}");
            Check(act.Steps.Count == 10 && act.Steps[1].Button == "right" && act.Steps[1].X == 1.5 && act.Steps[4].Ms == 500 && act.Steps[6].Text == "a\n你好" && string.Join("+", act.Steps[7].Keys) == "ctrl+s" && act.Steps[9].Ms == 3000, "动作");
            foreach (string wrong in new[] { "{'do':'fly'}", "{'do':'move'}", "{'do':'click','x':1}", "{'do':'click','button':'side'}", "{'do':'drag','path':[[1,2]]}", "{'do':'drag','path':[[1],[2]]}", "{'do':'scroll'}", "{'do':'type'}", "{'do':'type','text':5}", "{'do':'key','keys':[]}", "{'do':'key','keys':['确定']}", "{'do':'key','keys':['win','l']}", "{'do':'key','keys':['windows','L']}", "{'do':'key','keys':['ctrl','alt','del']}", "{'do':'key','keys':['alt','ctrl','f12']}", "{'do':'until_change'}", "{'do':'click','part':0}", "{'do':'click','part':3,'x':1,'y':1}", "{'do':'type','part':3,'text':'a'}", "5", "{'do':'move','x':'1','y':2}" })
                Check(Fails(() => Steps("{'do':'wait','ms':1}," + wrong)).StartsWith("1"), "不对的动作 " + wrong);
            Check(Fails(() => Steps(string.Join(",", Enumerable.Repeat("{'do':'wait','ms':1}", 201)))).Length > 0, "太多步");
            Check(Fails(() => Steps(string.Join(",", Enumerable.Repeat("{'do':'wait','ms':5000}", 7)))).StartsWith("6"), "太长");
            Check(Fails(() => Act.Parse(J("{'seq':1}"))).Length > 0, "没有动作");
            Check(Act.Named.Length == 22 && Inject.CodesOf(new[] { "ctrl", "s" }).SequenceEqual(new[] { 0x11, 0x53 }) && Inject.CodesOf(new[] { "f12" })[0] == 0x7B && Inject.CodesOf(new[] { "menu" })[0] == 0x5D, "键号");

            // 轨迹：先快后慢，起点终点准，弯得不多
            Spot from = new Spot(100, 100), to = new Spot(1100, 700);
            Spot first = Curve.At(from, to, 0, 1), half = Curve.At(from, to, 0.5, 1), last = Curve.At(from, to, 1, 1);
            Check(first.X == 100 && first.Y == 100 && last.X == 1100 && last.Y == 700, "起点终点");
            Check(Curve.Far(from, half) > Curve.Far(half, to) * 2, "先快后慢");
            for (double t = 0.05; t < 1; t += 0.05)
            {
                Spot at = Curve.At(from, to, t, 1), before = Curve.At(from, to, t - 0.05, 1);
                double off = Math.Abs((to.X - from.X) * (double)(at.Y - from.Y) - (to.Y - from.Y) * (double)(at.X - from.X)) / Curve.Far(from, to);
                Check(off <= 62 && at.X >= before.X && at.Y >= before.Y - 3, "弯得不多，不往回走");
            }
            Check(Curve.Time(0) == 0 && Curve.Time(100) < Curve.Time(1000) && Curve.Time(1e6) == 900, "时间按距离");
            var path = new[] { new Spot(0, 0), new Spot(100, 0), new Spot(100, 100) };
            Spot corner = Curve.Along(path, 0.5);
            Check(corner.X == 100 && corner.Y == 0 && Curve.Along(path, 1).Y == 100 && Curve.Along(path, 0).X == 0, "沿路径");

            // 找目标：一张花图，目标挪到别处还能找到；换了样子就找不到
            var random = new Random(3);
            Gray area = Noise(random, 500, 400), look = Cut(area, 210, 150, 90, 60);
            Spot found;
            var seeker = new Seeker(look);
            foreach (var guess in new[] { new Spot(210, 150), new Spot(100, 90), new Spot(0, 0), new Spot(410, 340) })
                Check(seeker.Find(area, guess, out found) && found.X == 210 && found.Y == 150, "找目标 从 " + guess.X + "," + guess.Y);
            Gray dim = Cut(area, 0, 0, 500, 400);
            for (int i = 0; i < dim.D.Length; i++) dim.D[i] = (byte)Math.Max(0, Math.Min(255, dim.D[i] + random.Next(-3, 4)));
            Check(seeker.Find(dim, new Spot(150, 100), out found) && found.X == 210 && found.Y == 150, "有点噪声也找得到");
            Check(!seeker.Find(Noise(random, 500, 400), new Spot(5, 6), out found) && found.X == 5 && found.Y == 6, "没有就说没有");
            Gray paper = new Gray(300, 200), words = new Gray(300, 200);
            for (int i = 0; i < paper.D.Length; i++) paper.D[i] = words.D[i] = 250;
            for (int y = 80; y < 92; y++) for (int x = 100; x < 160; x += 5) words.D[y * 300 + x] = 20;
            Gray label = Cut(words, 90, 70, 80, 32);
            Check(new Seeker(label).Find(words, new Spot(60, 60), out found) && found.X == 90 && found.Y == 70 && !new Seeker(label).Find(paper, new Spot(60, 60), out found), "白底上的几个字，和空白分得开");
            Check(new Seeker(Cut(paper, 0, 0, 50, 50)).Plain, "空白的不用找");

            // 缩小图：平均亮度不变，纯色还是纯色
            var big = new uint[640 * 480];
            var little = new uint[200 * 150];
            for (int i = 0; i < big.Length; i++) big[i] = (i % 2 == 0) ? 0xFFFFFFu : 0u;
            fixed (uint* a = big, b = little) Shrink.Do((byte*)a, 640 * 4, 640, 480, (byte*)b, 200 * 4, 200, 150);
            Check(little.All(one => (one & 255) > 115 && (one & 255) < 140), "细条纹缩小成灰");
            for (int i = 0; i < big.Length; i++) big[i] = 0x336699;
            fixed (uint* a = big, b = little) Shrink.Do((byte*)a, 640 * 4, 640, 480, (byte*)b, 200 * 4, 200, 150);
            Check(little.All(one => one == 0x336699), "纯色不变");

            Check(Live.AddressOf(new Uri("https://help.example.com")).ToString() == "wss://help.example.com/remote-assist/live" && Live.AddressOf(new Uri("http://192.168.1.5:2323")).ToString() == "ws://192.168.1.5:2323/remote-assist/live", "实时地址");
            Check(Live.Clean(" 正在\n找  设置 ", 40) == "正在 找 设置" && Live.Clean(new string('长', 50), 40).Length == 40, "状态文字");
        }

        /// <summary>防坏人的那些：文字、地址、写到哪里、歇多久、编号文件、命令收干净。</summary>
        /// <summary>照着节奏空跑十秒：系统每秒出 source 张新画面，每张要忙 work 毫秒，算出每秒发几张。</summary>
        static double Paced(int fps, double source, double work)
        {
            var pace = new Pace(0);
            double now = 0;
            int sent = 0;
            for (long last = -1; now < 10000; )
            {
                long newest = (long)(now * source / 1000);
                bool fresh = newest != last;
                if (pace.Early(fresh, true, now)) { now += 2; continue; }
                if (fresh) { last = newest; sent++; now += sent % 10 == 0 ? work * 2 : work; }
                now += Math.Max(0, pace.Next(1000.0 / fps, now));
            }
            return sent / 10.0;
        }

        /// <summary>数是用服务器那边的代码算出来的，两边要一样；改一位、换个位置都要解不开。</summary>
        static void Sealed()
        {
            byte[] key = Seal.Stretch("ABCDEFGHJKMN");
            Check(Seal.Hex(key) == "f8abe1c69127a3b1104e7b7794c435f4d7df7e4555f3b29195b5c162aa192d55" && Seal.Tag(key) == "9dba7e72d77edb10076896eb6205ddd2", "配对码的钥匙");
            var box = new SealedBox(Seal.Sub(key, "look"));
            Check(box.OpenText("look|1", "v8fOW05fL10Z7AGu1h+Dh84D7bc0umRgqbm20Tij60XvNkZC2NlYNM9j3YhYPq+1X0euD3HiuEOhVJOw2hkvLyUFenvrbEIrc+fZQOlKNsc=") == "{\"operator\": \"小林\"}", "解开服务器封的");
            string made = box.CloseText("a|1", "你好");
            Check(box.OpenText("a|1", made).TrimEnd() == "你好" && made != box.CloseText("a|1", "你好"), "自己封自己解");
            Check(Broken(() => box.OpenText("a|2", made)) && Broken(() => new SealedBox(key).OpenText("a|1", made)) && Broken(() => box.OpenText("a|1", "AAAA")) && Broken(() => box.OpenText("a|1", "不是")), "换了编号、换了钥匙都解不开");
            byte[] raw = Convert.FromBase64String(made);
            Check(Enumerable.Range(0, raw.Length).All(i => { var other = (byte[])raw.Clone(); other[i] ^= 1; return Broken(() => box.OpenText("a|1", Convert.ToBase64String(other))); }), "改任何一位都解不开");
            using (var a = new Seal.Fresh())
            using (var b = new Seal.Fresh())
            {
                Check(Convert.FromBase64String(a.Public).Length == 65 && a.Agree(key, b.Public).Length == 32, "换钥匙");
                foreach (string wrong in new[] { "", "AAAA", "不是", Convert.ToBase64String(new byte[65]), Convert.ToBase64String(new byte[] { 4 }.Concat(new byte[64]).ToArray()), Convert.ToBase64String(new byte[] { 4 }.Concat(Enumerable.Repeat((byte)7, 64)).ToArray()) }) Check(Broken(() => a.Agree(key, wrong)), "假公钥");
            }
            var line = new Channel(key, "s", "l", "a", "b");
            Check(Encoding.UTF8.GetString(line.Open(Convert.FromBase64String("ikR+Uk/BpOTfw4BYN9ircasN6rPRVjasYPjAnToiIDraV/MB61JGYVoOKZmcJrzsgMqgl0IVPQaEJBNLxJ1eEQ=="))) == "\0一" && Encoding.UTF8.GetString(line.Open(Convert.FromBase64String("iZCCpLMLBCG9WJBvncX0DtXJFakiUXDgVmFEPecpx1CL4nDMOeaVDKazRXkeN8PfUqfrskVIntMOJXmUgXNZiA=="))) == "\0二", "实时通道按顺序");
            Check(Broken(() => new Channel(key, "s", "l", "a", "b").Open(Convert.FromBase64String("iZCCpLMLBCG9WJBvncX0DtXJFakiUXDgVmFEPecpx1CL4nDMOeaVDKazRXkeN8PfUqfrskVIntMOJXmUgXNZiA=="))) && Broken(() => new Channel(key, "s", "l", "a", "c").Open(Convert.FromBase64String("ikR+Uk/BpOTfw4BYN9ircasN6rPRVjasYPjAnToiIDraV/MB61JGYVoOKZmcJrzsgMqgl0IVPQaEJBNLxJ1eEQ=="))), "少一条、别的连接的都解不开");
            Check(Broken(() => line.Open(line.Close(0, new byte[] { 1 }, 1))), "自己发的送回来不认");
            var spent = System.Diagnostics.Stopwatch.StartNew();
            var frame = new byte[160000];
            for (int i = 0; i < 100; i++) line.Close(1, frame, frame.Length);
            Console.WriteLine("ok   封一帧 160 KB 要 " + (spent.Elapsed.TotalMilliseconds / 100).ToString("0.00") + " 毫秒");
        }

        static bool Broken(Action what)
        {
            try { what(); return false; }
            catch (Forged) { return true; }
            catch (Exception other) { Console.WriteLine("没料到的 " + other.GetType().FullName + " " + other.HResult.ToString("x")); return false; }
        }

        static void Guards()
        {
            double fast = Paced(30, 60, 22), slow = Paced(30, 50, 22), usual = Paced(15, 60, 22), heavy = Paced(30, 60, 45), few = Paced(30, 12, 5);
            Check(fast >= 29 && fast <= 30.3 && slow >= 28 && slow <= 30.3 && usual >= 14.9 && usual <= 15.2 && heavy > 15 && heavy < 23 && few >= 11.5 && few <= 12.2, "快慢节奏 " + string.Join(" ", new[] { fast, slow, usual, heavy, few }));

            // 文字
            Check(Plain.Line("好\u202Egpj.exe\u200B\n\n第二行\t\u0007完", 60) == "好gpj.exe 第二行 完", "标题去掉换行、颠倒文字的字和看不见的字");
            Check(Plain.Line(new string('长', 99), 10, "…") == new string('长', 10) + "…" && Plain.Line("abc🦊", 4) == "abc" && Plain.Line(null, 5) == "", "太长就截断，不切坏表情");
            Check(Plain.Show("a\r\nb\tc\u202Ed\u0000") == "a\nb\tc‹U+202E›d‹U+0000›", "命令里看不见的字写出来");
            Func<string, string> main = host => host.Substring(Plain.MainDomain(host));
            Check(main("help.example.com") == "example.com" && main("microsoft.com.evil.example") == "evil.example" && main("a.b.com.cn") == "b.com.cn" && main("example.com") == "example.com" && main("192.168.1.5") == "192.168.1.5" && main("localhost") == "localhost", "突出主域名");

            // 连着被拒就歇着
            var cool = new Cooling();
            cool.Answer("run", false, 0);
            Check(cool.Left("run", 1) == 0, "拒一次还能问");
            cool.Answer("run", false, 1000);
            Check(cool.Left("run", 1000) == 60 && cool.Left("folder", 1000) == 0 && cool.Left("run", 61000) == 0, "拒两次歇一分钟，别的不受影响");
            cool.Answer("run", false, 61000);
            Check(cool.Left("run", 61000) == 300, "再拒歇五分钟");
            cool.Answer("run", true, 400000);
            cool.Answer("run", false, 400000);
            Check(cool.Left("run", 400000) == 0, "同意过就从头算");

            // 会自动运行的位置
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows), home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string path in new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "a.cmd"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "a.vbs"),
                @"C:\Users\别人\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\a.cmd", windows + @"\System32\Tasks\更新", (windows + @"\Tasks\a.job").ToUpperInvariant(), windows + @"\win.ini",
                home + @"\Documents\WindowsPowerShell\profile.ps1", home + @"\Documents\PowerShell\Microsoft.PowerShell_profile.ps1", home + @"\Documents\WindowsPowerShell\Modules\a\a.psm1", home + @"\AppData\Roaming\Microsoft\Word\STARTUP\a.dotm" })
                Check(AutoRun.Why(path).Length > 0, "会自动运行 " + path);
            foreach (string path in new[] { home + @"\Desktop\a.BAT", home + @"\Documents\x.ps1", home + @"\.ssh\authorized_keys", home + @"\AppData\Roaming\discord\settings.json", Path.Combine(Path.GetTempPath(), "a.exe") }) Check(AutoRun.Why(path).Length > 0, "能运行别的东西 " + path);
            foreach (string path in new[] { home + @"\Documents\a.txt", home + @"\Desktop\Startup\a.md", @"C:\WindowsOld\a.txt", home + @"\Documents\WindowsPowerShell\a.txt", Path.Combine(Path.GetTempPath(), "a.txt") }) Check(AutoRun.Why(path).Length == 0, "平常的位置 " + path);

            string folder = Path.Combine(Path.GetTempPath(), "assist" + Guid.NewGuid().ToString("N"));
            foreach (string name in new[] { "home", "home2", "home3", "old", "elsewhere", "app" }) Directory.CreateDirectory(Path.Combine(folder, name));
            folder = RealPath.Of(folder);
            Func<string, string> at = name => Path.Combine(folder, name);
            try
            {
                // 编号
                string known = new string('a', 64);
                File.WriteAllText(at(@"old\id.txt"), known + "\r\n");
                Check(DeviceId.Of(at("home"), at(@"old\id.txt")) == known && File.ReadAllText(at(@"home\FoxranAssist\id.txt")) == known, "旧编号沿用，搬到自己的文件夹");
                File.WriteAllText(at(@"old\id.txt"), new string('b', 5000000));
                Check(DeviceId.Of(at("home"), at(@"old\id.txt")) == known, "搬过以后不再看旧的");
                string made = DeviceId.Of(at("home2"), at(@"old\id.txt"));
                Check(made.Length == 64 && made != known && DeviceId.Of(at("home2"), "") == made, "旧文件太大就不读，另外生成");
                Link("/J", at(@"home3\FoxranAssist"), at("elsewhere"));
                Check(DeviceId.Of(at("home3"), "") == "" && Directory.GetFiles(at("elsewhere")).Length == 0, "文件夹被换成链接：不往那边写");
                Directory.Delete(at(@"home3\FoxranAssist"));
                Directory.CreateDirectory(at(@"home3\FoxranAssist"));
                Link("", at(@"home3\FoxranAssist\id.txt"), at(@"elsewhere\id.txt"));
                Check(DeviceId.Of(at("home3"), "").Length == 64 && !File.Exists(at(@"elsewhere\id.txt")), "文件被换成链接：删掉链接，写在自己这里");

                // 写文件不跟着链接走
                Link("", at("dangling.txt"), at(@"elsewhere\new.txt"));
                Check(Refuses(() => RealPath.Write(at("dangling.txt"), true).Dispose()) && !File.Exists(at(@"elsewhere\new.txt")), "断掉的链接：不会在那边新建");
                File.WriteAllText(at(@"elsewhere\real.txt"), "原来的");
                Link("", at("swapped.txt"), at(@"elsewhere\real.txt"));
                Check(Refuses(() => RealPath.Write(at("swapped.txt"), false).Dispose()) && File.ReadAllText(at(@"elsewhere\real.txt")) == "原来的", "同意以后才换成链接：不写");
                Check(RealPath.Likely(at("swapped.txt")) == at(@"elsewhere\real.txt") && RealPath.Likely(at(@"没有\这个\a.txt")) == at(@"没有\这个\a.txt"), "真正的位置");

                // 旁边的可疑文件
                string program = at(@"app\FoxranAssist.exe");
                File.WriteAllText(at(@"app\随便什么.dll"), "");
                Check(Neighbors.Suspicious(program) == "", "不相干的 DLL 不管");
                File.WriteAllText(at(@"app\VERSION.dll"), "");
                Check(Neighbors.Suspicious(program).ToLowerInvariant() == "version.dll", "和系统同名的 DLL");
                File.Delete(at(@"app\VERSION.dll"));
                File.WriteAllText(program + ".config", "");
                Check(Neighbors.Suspicious(program) == "FoxranAssist.exe.config", "冒出来的设置文件");

                // 命令留在后台的程序，协助一结束就没了
                var bag = new Bag();
                string text;
                try { text = Shell.Run("(Start-Process waitfor -ArgumentList '/t 90 foxranassisttest' -NoNewWindow -PassThru).Id", 30, CancellationToken.None, bag).Result; }
                catch (AggregateException odd) { Check(false, "跑命令：" + odd.InnerException.Message); return; }
                using (var left = System.Diagnostics.Process.GetProcessById(int.Parse(text.Trim())))
                {
                    Check(!left.HasExited, "命令跑完，它开的程序还在");
                    bag.Dispose();
                    Check(left.WaitForExit(3000), "协助结束，它开的程序也结束");
                }
                bool refused = false;
                try { Shell.Run("Set-Content '" + at("late.txt") + "' x", 30, CancellationToken.None, bag).Wait(); } catch (AggregateException) { refused = true; }
                Check(refused && !File.Exists(at("late.txt")), "结束以后不能再开命令");
            }
            finally { Directory.Delete(at("home3"), true); try { Directory.Delete(folder, true); } catch (IOException) { } }
        }

        static bool Refuses(Action act) { try { act(); } catch (InvalidOperationException) { return true; } return false; }

        static void Link(string kind, string from, string to)
        {
            var info = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink " + kind + " \"" + from + "\" \"" + to + "\"") { UseShellExecute = false, RedirectStandardOutput = true };
            using (var made = System.Diagnostics.Process.Start(info)) { made.StandardOutput.ReadToEnd(); made.WaitForExit(); Check(made.ExitCode == 0, "建链接 " + from); }
        }

        static Gray Noise(Random random, int w, int h)
        {
            var made = new Gray(w, h);
            for (int y = 0; y < h; y += 6) for (int x = 0; x < w; x += 6)
            {
                byte one = (byte)random.Next(256);
                for (int j = y; j < Math.Min(h, y + 6); j++) for (int i = x; i < Math.Min(w, x + 6); i++) made.D[j * w + i] = one;
            }
            return made;
        }

        static Gray Cut(Gray from, int x, int y, int w, int h)
        {
            var made = new Gray(w, h);
            for (int j = 0; j < h; j++) Array.Copy(from.D, (y + j) * from.W + x, made.D, j * w, w);
            return made;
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
            window.ShowCode("");
            Check(!Words(Shown(window)).Contains("有新版"), "没查过不说有新版");
            window.ShowAbout();
            Snap(window, folder, "7-about");
            Check(Shows(window, "检查更新") && Words(Shown(window)).Contains("还没查到"), "没查过");
            window.Uncover();
            window.Heard(new Release { Version = Session.Version, Log = "" });
            window.ShowAbout();
            Snap(window, folder, "7-about-latest");
            Check(Shows(window, "检查更新") && Words(Shown(window)).Contains("已经是最新版"), "已经是最新");
            window.Uncover();
            window.Heard(new Release { Version = "9.9", Log = "## 9.9 · 2030-01-01\n更好用了。\n- 画面更快\n" + Updates.OwnLog() });
            Snap(window, folder, "7-news");
            window.ShowAbout();
            Snap(window, folder, "7-about-news");
            foreach (int tall in new[] { 460, 770 }) { Snap(window, folder, "7-about-" + tall, tall); foreach (string name in new[] { "关闭", "更新到 9.9", "发布页" }) Check(Seen(window, name, tall), "按钮看得见 " + name + " " + tall); }
            Check(Words(Shown(window)).Contains("画面更快"), "先看得到新版改了什么");
            window.Uncover();
            window.Preview(new Session(new Uri("https://microsoft.com.a-very-long-name-that-does-not-fit-on-one-line.support.example.com:8443"), window), new Offer { Operator = "微软官方技术支持中心客服", Minutes = 60 });
            window.ShowOffer("K7M29QXD");
            Snap(window, folder, "2-offer-long");
            window.Preview(session, new Offer { Operator = "小林", Minutes = 120 });
            window.ShowOffer("K7M29QXD");
            Snap(window, folder, "2-offer");
            var demo = new[] { new[] { "查看系统信息", "完成" }, new[] { "查看打印机和打印任务", "完成" }, new[] { "重启打印服务", "你已同意" }, new[] { "截取屏幕", "你已拒绝" } };
            foreach (var item in demo) session.Ops.Add(new Op { Title = item[0], Status = item[1], Finished = true, Reason = "", Impact = "", Kind = "run", Changed = item[1] == "你已同意" });
            window.ShowWork();
            Snap(window, folder, "3-idle");
            Check(Words(Shown(window)).Contains("对方没在看你的屏幕") && !Shows(window, "停止共享"), "没在看就写没在看");
            foreach (string how in new[] { "look", "control", "offline" })
            {
                var live = new Live(new Uri("http://127.0.0.1:1"), new byte[32], "", "x", new Permits(), null) { State = how == "offline" ? "offline" : "on", Control = how == "control" };
                session.Live = live;
                window.ShowWork();
                Snap(window, folder, "3-seen-" + how);
                if (how == "offline") { Check(!Shows(window, "停止共享"), "一次都没同意过的，断着不算在看"); continue; }
                Check(Words(Shown(window)).Contains("对方正在看你的屏幕") && Words(Shown(window)).Contains("也能操作") == live.Control && Shows(window, "停止共享"), "正在看要写出来，旁边能停 " + how);
                Inside(Shown(window)).OfType<System.Windows.Controls.Button>().First(one => (one.Content as string) == "停止共享").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Check(live.State == "over" && live.Ending.Contains("停止了共享"), "点停止共享就停");
                window.ShowWork();
                Check(Words(Shown(window)).Contains("对方没在看你的屏幕"), "停了就写没在看");
            }
            session.Live = null;
            session.StopAsking(Permits.Folder);
            session.SetPermits(new Dictionary<string, string> { { Permits.Run, Permits.Ask } });
            Check(session.Permits[Permits.Folder] == Permits.Always && session.Permits[Permits.Run] == Permits.Ask, "改权限");
            session.Ops.Add(new Op { Title = "查看系统服务", Reason = "", Impact = "", Kind = "query" });
            window.ShowWork();
            Snap(window, folder, "3-work");
            window.ShowAbout();
            Snap(window, folder, "7-about-busy");
            Check(Words(Shown(window)).Contains("协助结束后再更新") && !Inside(Shown(window)).OfType<System.Windows.Controls.Button>().First(one => (one.Content as string) == "更新到 9.9").IsEnabled, "协助中不能更新");
            window.Uncover();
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
            // 对面故意写很长、藏了字：按钮还在，没显示全的说出来
            var nasty = new Op { Kind = "run", Title = "修电脑", Reason = string.Concat(Enumerable.Repeat("为了你的安全必须马上同意，", 60)), Impact = string.Concat(Enumerable.Repeat("没有影响。", 80)), Detail = "echo hi" + new string('\n', 40) + "del \u202E important " + new string('x', 30000) };
            var risky = new Op { Kind = "write_file", Title = "放一个小工具", Reason = "方便你下次用", Impact = "", Place = @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\tool.cmd（新文件）", Warning = AutoRun.Why(@"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\tool.cmd"), Args = new Dictionary<string, object> { { "content", "start notepad" } } };
            foreach (Op op in new[] { nasty, risky })
                using (var stop = new CancellationTokenSource())
                {
                    Task<bool> one = window.Allow(op, stop.Token);
                    foreach (int tall in op == nasty ? new[] { 460, 770 } : new[] { 770 })
                    {
                        Snap(window, folder, op == nasty ? "4-ask-long" : "4-ask-startup", tall);
                        foreach (string name in new[] { "拒绝", "同意" }) Check(Seen(window, name, tall), "按钮看得见 " + name + " " + tall);
                    }
                    string words = Words(Shown(window));
                    if (op == nasty) Check(words.Contains("个字没显示") && words.Contains("‹U+202E›"), "没显示全的写明白");
                    else Check(words.Contains("每次开机登录都会自动运行") && !words.Contains("不用再问我"), "写到启动文件夹：写明后果，不能勾以后不问");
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
            foreach (bool control in new[] { true, false })
                using (var stop = new CancellationTokenSource())
                {
                    Task<bool> one = window.AllowLive("帮你把打印机设成默认", control, new Aim(), stop.Token);
                    Snap(window, folder, control ? "7-live-control" : "7-live-look");
                    string words = Words(Shown(window));
                    Check(words.Contains(control ? "看屏幕和键盘鼠标都不用再问我" : "看屏幕都不用再问我"), "能勾以后不问");
                    Check(control || (words.Contains("不能操作") && words.Contains("传到协助人的服务器") && words.Contains("管不到")), "只看的说清楚画面去哪、谁能看、保证不了什么");
                    stop.Cancel();
                    Pump(300);
                    Check(one.IsCompleted && !one.Result, "实时操控结束时当拒绝");
                }
            var game = new Aim { Window = 0x50a2, Title = "星穹铁道", App = "StarRail.exe", Game = true };
            using (var stop = new CancellationTokenSource())
            {
                Task<bool> one = window.AllowLive("清体力", true, game, stop.Token);
                Snap(window, folder, "7-live-game");
                string words = Words(Shown(window));
                Check(words.Contains("让对方操作这个窗口吗") && words.Contains("星穹铁道") && words.Contains("StarRail.exe") && words.Contains("只能动这一个窗口") && words.Contains("账号可能被处罚") && words.Contains("操作整台电脑也不问"), "只操作一个窗口：写明是哪个、游戏有风险");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && !one.Result, "操作窗口结束时当拒绝");
            }
            window.TellAdmin(game);
            Snap(window, folder, "7-live-admin");
            Check(Words(Shown(window)).Contains("用管理员身份开的"), "管理员开的窗口要告诉对方怎么办");
            Inside(Shown(window)).OfType<System.Windows.Controls.Button>().First(one => (one.Content as string) == "知道了").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump(300);
            window.TellAdmin(game);
            Pump(300);
            Check(window.Asked == null, "同一个程序只说一次");
            using (var stop = new CancellationTokenSource())
            {
                var want = new Op { Kind = "request", Title = "请你放开几项权限", Reason = "要改打印机设置，得运行命令，还要点几下设置窗口", Impact = "" };
                Task<Dictionary<string, string>> one = window.Grant(want, new[] { Permits.Run, Permits.Control }, stop.Token);
                Snap(window, folder, "8-grant");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && one.Result == null && session.Permits[Permits.Control] == Permits.Never, "没点确定，权限不变");
            }
            using (var stop = new CancellationTokenSource())
            {
                Task<bool> one = window.AllowList(new Op { Reason = "找找打印机设置窗口" }, stop.Token), two = window.AllowLive("第二个", true, new Aim(), stop.Token);
                Snap(window, folder, "9-windows");
                stop.Cancel();
                Pump(300);
                Check(one.IsCompleted && two.IsCompleted && !two.Result, "两个弹窗排队");
            }
            BitmapSource shot = BitmapFrame.Create(new MemoryStream(Demo())), covered = Screen.Cover(shot, new List<Rect> { new Rect(400, 200, 50, 50) });
            var pixel = new byte[4];
            covered.CopyPixels(new Int32Rect(420, 220, 1, 1), pixel, 4, 0);
            Check(pixel[0] == 0 && pixel[1] == 0 && pixel[2] == 0, "涂抹要画进像素里");
            window.ShowEnd("你断开了连接");
            Snap(window, folder, "6-end");
            string end = Words((DependencyObject)window.Content);
            Check(end.Contains("可能留下") && !end.Contains("无法再访问"), "跑过命令的，不说没事了");
            lock (session.Ops) foreach (Op op in session.Ops) op.Changed = false;
            window.ShowEnd("你断开了连接");
            Snap(window, folder, "6-end-clean");
            Check(!Words((DependencyObject)window.Content).Contains("可能留下"), "什么都没动过就不吓人");
        }

        public static void Pump(int milliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
            timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        static IEnumerable<DependencyObject> Inside(DependencyObject root)
        {
            yield return root;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (DependencyObject one in Inside(VisualTreeHelper.GetChild(root, i))) yield return one;
        }

        /// <summary>页面上所有的字。</summary>
        static string Words(DependencyObject root)
        {
            return string.Join("\n", Inside(root).Select(one => one is System.Windows.Controls.TextBlock ? new System.Windows.Documents.TextRange(((System.Windows.Controls.TextBlock)one).ContentStart, ((System.Windows.Controls.TextBlock)one).ContentEnd).Text : one is System.Windows.Controls.TextBox ? ((System.Windows.Controls.TextBox)one).Text : ""));
        }

        static bool Shows(MainWindow window, string name) { return Inside(Shown(window)).OfType<System.Windows.Controls.Button>().Any(one => (one.Content as string) == name && one.Visibility == Visibility.Visible); }

        /// <summary>那个按钮整个都在窗口里，也没有被上面的滚动区裁掉。</summary>
        static bool Seen(MainWindow window, string name, int tall)
        {
            var root = Shown(window);
            var button = Inside(root).OfType<System.Windows.Controls.Button>().Last(one => (one.Content as string) == name);
            Rect at = button.TransformToAncestor(root).TransformBounds(new Rect(0, 0, button.ActualWidth, button.ActualHeight));
            for (DependencyObject up = button; up != null; up = VisualTreeHelper.GetParent(up)) if (up is System.Windows.Controls.ScrollViewer) return false;
            return at.Height > (name == "发布页" ? 12 : 30) && at.Top >= 0 && at.Bottom <= tall && at.Right <= 420;
        }

        /// <summary>有弹窗看弹窗，没有就看主窗口。</summary>
        static FrameworkElement Shown(MainWindow window) { return (FrameworkElement)(window.Asked ?? window).Content; }

        static void Snap(MainWindow window, string folder, string name, int tall = 770)
        {
            Pump(1100);
            FrameworkElement root = Shown(window);
            if (window.Asked != null) { root.Measure(new Size(420, tall)); tall = (int)Math.Ceiling(root.DesiredSize.Height); }  // 弹窗有多高算多高
            Draw(root, window.Background, 420, tall, System.IO.Path.Combine(folder, name + ".png"));
        }

        public static void Draw(FrameworkElement content, Brush back, int w, int h, string file)
        {
            content.Measure(new Size(w, h));
            content.Arrange(new Rect(0, 0, w, h));
            content.UpdateLayout();
            var visual = new DrawingVisual();
            using (DrawingContext draw = visual.RenderOpen())
            {
                draw.DrawRectangle(back, null, new Rect(0, 0, w, h));
                draw.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, w, h));
            }
            var made = new RenderTargetBitmap(w * 3 / 2, h * 3 / 2, 144, 144, PixelFormats.Pbgra32);
            made.Render(visual);
            Save(made, file);
        }

        public static void Save(BitmapSource image, string file)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (FileStream to = File.Create(file)) encoder.Save(to);
        }

        static async Task<int> Loop(string server, string code)
        {
            var robot = new Robot();
            var session = new Session(new Uri(server), robot);
            var ended = new TaskCompletionSource<string>();
            session.Ended += reason => ended.TrySetResult(reason);
            Offer offer;
            try { offer = await session.Look(code); }
            catch (ServerSaid said) { Console.WriteLine("said " + said.Message); return 1; }
            Console.WriteLine("offer " + offer.Operator + " " + offer.Minutes);
            // 环境变量里写着这次的权限，比如 run=ask,write_file=always
            foreach (string item in (Environment.GetEnvironmentVariable("PERMITS") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) session.Permits[item.Split('=')[0]] = item.Split('=')[1];
            try { await session.Join(code); }
            catch (ServerSaid said) { Console.WriteLine("said " + said.Message); return 1; }
            if (await Task.WhenAny(ended.Task, Task.Delay(80000)) != ended.Task) await session.Leave("测试超时");
            Console.WriteLine("ended " + await ended.Task);
            foreach (string item in robot.Asked) Console.WriteLine("asked " + item);
            Console.WriteLine(session.Report(offer.Operator));
            return 0;
        }
    }
}
