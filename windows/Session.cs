// 和服务器的一次连接：取要做的事，问过客户再做，把结果送回去。界面在 MainWindow.cs。
// 用系统自带的编译器编，语法只能到 C# 5。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FoxranAssist
{
    public class Op
    {
        public string Id, Kind, Title, Reason, Impact, Detail = "", Output = "", Status = "";
        public Dictionary<string, object> Args;
        public DateTime At = DateTime.Now;
        public bool Finished, Changed, Auto;  // Auto：客户说过这种不用再问
        public string Arg(string key)
        {
            object value;
            return Args != null && Args.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : "";
        }
    }

    public class Offer { public string Operator, Scope; public int Minutes; public string[] Auto = new string[0]; }

    /// <summary>服务器给出的、能直接给客户看的错误。</summary>
    public class ServerSaid : Exception
    {
        public int Code;
        public ServerSaid(int code, string message) : base(message) { Code = code; }
    }

    static class RealPath
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        public static string Of(string path)
        {
            // 不要任何读写权限，只问位置；BACKUP_SEMANTICS 才能打开文件夹
            using (SafeFileHandle handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new InvalidOperationException("打不开：" + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                var found = new StringBuilder(4096);
                uint length = GetFinalPathNameByHandle(handle, found, (uint)found.Capacity, 0);
                string real = found.ToString();
                if (length == 0 || length >= found.Capacity || !Regex.IsMatch(real, @"^\\\\\?\\[A-Za-z]:\\")) throw new InvalidOperationException("不是这台电脑上的位置");
                return real.Substring(4);
            }
        }
    }

    /// <summary>让服务器认出是同一台电脑：随机生成的编号，和硬件无关。删掉文件就当新电脑。</summary>
    static class DeviceId
    {
        static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FoxranAssist", "id.txt");

        /// <summary>每台服务器拿到的都不一样，几家对不到一起。存不下来就不带，不影响协助。</summary>
        public static string For(Uri server)
        {
            string id = "";
            try
            {
                if (File.Exists(FilePath)) id = File.ReadAllText(FilePath).Trim();
                if (!Regex.IsMatch(id, "^[0-9a-f]{64}$"))
                {
                    var random = new byte[32];
                    using (var source = RandomNumberGenerator.Create()) source.GetBytes(random);
                    id = Hex(random);
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    File.WriteAllText(FilePath, id);
                }
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            using (SHA256 hash = SHA256.Create()) return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(id + "|" + server.Authority.ToLowerInvariant())));
        }

        static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
    }

    /// <summary>要客户点头的事。返回 false 或 null 就是不同意。</summary>
    public interface IConsent
    {
        Task<bool> Allow(Op op, CancellationToken stop);
        Task<bool> AllowFolder(Op op, string folder, CancellationToken stop);
        Task<byte[]> Screenshot(Op op, CancellationToken stop);
    }

    public class Session
    {
        public const string Version = "1.2";
        /// <summary>客户可以说「不用再问我」的几种事。</summary>
        public const string Folders = "folder", Shots = "screenshot", Commands = "run", Files = "write_file";
        const int MaxText = 200000, MaxFile = 4000000;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32000000 };

        readonly HttpClient http;
        readonly IConsent consent;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly SemaphoreSlim oneAtATime = new SemaphoreSlim(1, 1);
        readonly List<string> have = new List<string>();
        readonly List<string> folders = new List<string>();
        int ended;

        public readonly Uri Server;
        public readonly List<Op> Ops = new List<Op>();
        readonly HashSet<string> auto = new HashSet<string>();
        public string Scope = "view";
        public DateTime Started, Until;
        public bool Online = true;
        public event Action Changed = delegate { };
        public event Action<string> Ended = delegate { };

        public Session(Uri server, IConsent consent)
        {
            Server = server;
            this.consent = consent;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            ServicePointManager.DefaultConnectionLimit = 8;  // 默认一台服务器只许两条，长轮询会占住一条
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(90) };
        }

        // ---- 哪些不用再问（只能由客户在这边改，服务器改不了） ----

        public string[] Auto
        {
            get { lock (auto) return auto.ToArray(); }
            set { lock (auto) { auto.Clear(); auto.UnionWith(value); } Changed(); }
        }

        public void StopAsking(string kind) { Auto = Auto.Concat(new[] { kind }).ToArray(); }
        bool NoNeedToAsk(string kind) { lock (auto) return auto.Contains(kind); }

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
                object detail = null;
                if (data != null) data.TryGetValue("detail", out detail);
                throw new ServerSaid((int)reply.StatusCode, detail as string ?? "服务器没有正常回应（" + (int)reply.StatusCode + "）");
            }
        }

        public async Task<Offer> Look(string code)
        {
            Dictionary<string, object> data = await Post("look", new { code = code }, stop.Token).ConfigureAwait(false);
            object suggested;
            data.TryGetValue("auto", out suggested);
            var auto = suggested as object[] ?? new object[0];
            return new Offer { Auto = auto.Select(Convert.ToString).ToArray(), Operator = Convert.ToString(data["operator"]), Scope = Convert.ToString(data["scope"]), Minutes = Convert.ToInt32(data["minutes"]) };
        }

        public async Task Join(string code, string agreedScope)
        {
            Dictionary<string, object> data = await Post("join", new { code = code, info = Queries.Info(), device = DeviceId.For(Server) }, stop.Token).ConfigureAwait(false);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Convert.ToString(data["token"]));
            // 以客户看着同意的那份权限为准，服务器后来说什么都不算
            Scope = agreedScope == "edit" && Convert.ToString(data["scope"]) == "edit" ? "edit" : "view";
            Started = DateTime.Now;
            Until = Started.AddSeconds(Convert.ToInt32(data["seconds_left"]));
            var ignored = Task.Run(new Func<Task>(Listen));
        }

        async Task Listen()
        {
            while (!stop.IsCancellationRequested)
            {
                bool lost = false;
                try
                {
                    string[] now;
                    lock (have) now = have.ToArray();
                    Dictionary<string, object> data = await Post("poll", new { have = now, auto = Auto }, stop.Token).ConfigureAwait(false);
                    SetOnline(true);
                    DateTime until = DateTime.Now.AddSeconds(Convert.ToInt32(data["seconds_left"]));
                    if (until < Until) Until = until;  // 只会变短，延长要客户重新同意
                    var op = data["op"] as Dictionary<string, object>;
                    if (op != null) Take(op);
                }
                catch (ServerSaid said)
                {
                    if (said.Code == 410) { Finish(said.Message); return; }
                    lost = true;
                }
                catch (OperationCanceledException) { lost = true; }  // 也包括 HttpClient 自己超时
                catch (Exception) { lost = true; }
                if (!lost) continue;
                SetOnline(false);
                if (DateTime.Now >= Until) { Finish("到时间了"); return; }
                try { await Task.Delay(3000, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        void SetOnline(bool value)
        {
            if (Online == value) return;
            Online = value;
            Changed();
        }

        void Take(Dictionary<string, object> data)
        {
            var op = new Op {
                Id = Convert.ToString(data["id"]), Kind = Convert.ToString(data["kind"]), Title = Convert.ToString(data["title"]),
                Reason = Convert.ToString(data["reason"]), Impact = Convert.ToString(data["impact"]), Args = data["args"] as Dictionary<string, object>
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
            if (Finish(reason))
                try { using (var limit = new CancellationTokenSource(4000)) await Post("leave", new { }, limit.Token).ConfigureAwait(false); }
                catch (Exception) { }  // 告诉不到也没关系，这边已经停了
        }

        bool Finish(string reason)
        {
            if (Interlocked.Exchange(ref ended, 1) == 1) return false;
            stop.Cancel();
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
                        op.Status = op.Kind == "run" || op.Kind == "write_file" || op.Kind == "screenshot" ? (op.Auto ? "已自动允许" : "你已同意") : "完成";
                    }
                    catch (Refused refused) { state = "refused"; text = refused.Message; op.Status = "你已拒绝"; }
                    catch (OperationCanceledException) { op.Status = "已停止"; throw; }
                    catch (Exception error) { text = error.Message; op.Status = "没做成"; }
                    if (text.Length > MaxText) text = text.Substring(0, MaxText) + "\n（太长，后面的没有传）";
                    op.Output = image.Length > 0 ? "（截图）" : text;
                }
                finally { op.Finished = true; oneAtATime.Release(); Changed(); }
                for (int left = 5; left > 0; left--)
                {
                    try { await Post("result", new { op_id = op.Id, state = state, text = text, image = image }, stop.Token).ConfigureAwait(false); return; }
                    catch (ServerSaid said) { if (said.Code < 500) return; }
                    catch (HttpRequestException) { }
                    await Task.Delay(2000, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        class Refused : Exception { public Refused(string message) : base(message) { } }

        /// <summary>只看不改的几种，标题由这边写：服务器说在“查系统信息”不等于真的在查系统信息。</summary>
        static void Describe(Op op)
        {
            if (op.Kind == "query") op.Title = Queries.Title(op.Arg("name"));
            else if (op.Kind == "list_dir") { op.Title = "查看文件夹 " + op.Arg("path"); op.Detail = op.Arg("path"); }
            else if (op.Kind == "read_file") { op.Title = "读取文件 " + Path.GetFileName(op.Arg("path")); op.Detail = op.Arg("path"); }
            else if (op.Kind == "screenshot") op.Title = "截取屏幕";
            else if (op.Kind == "run") op.Detail = op.Arg("command");
            else if (op.Kind == "write_file") op.Detail = op.Arg("path") + "\n\n" + op.Arg("content");
            op.Title = Regex.Replace(op.Title, @"\s+", " ").Trim();
        }

        async Task<object> Perform(Op op)
        {
            switch (op.Kind)
            {
                case "query":
                    return await Shell.Run(Queries.Script(op.Arg("name")), 50, stop.Token).ConfigureAwait(false);
                case "list_dir":
                    return ListFolder(await Permitted(op, false).ConfigureAwait(false));
                case "read_file":
                    return ReadText(await Permitted(op, true).ConfigureAwait(false));
                case "screenshot":
                    op.Auto = NoNeedToAsk(Shots);
                    byte[] picture = await consent.Screenshot(op, stop.Token).ConfigureAwait(false);
                    if (picture == null) throw new Refused("对方没有发送截图");
                    return picture;
                case "run":
                    await MustAgree(op).ConfigureAwait(false);
                    op.Changed = true;
                    return await Shell.Run(op.Arg("command"), Math.Max(1, Math.Min(600, Convert.ToInt32(op.Args["timeout"]))), stop.Token).ConfigureAwait(false);
                case "write_file":
                    string path = FullPath(op.Arg("path"));
                    op.Detail = path + (File.Exists(path) ? "\n（会换掉原来的内容）" : "\n（新文件）") + "\n\n" + op.Arg("content");
                    await MustAgree(op).ConfigureAwait(false);
                    op.Changed = true;
                    WriteText(path, op.Arg("content"));
                    return "写好了";
                default:
                    throw new InvalidOperationException("这个版本的程序不会做这件事");
            }
        }

        async Task MustAgree(Op op)
        {
            if (Scope != "edit") throw new Refused("这次只同意了查看，不能改动");
            op.Auto = NoNeedToAsk(op.Kind);
            if (!op.Auto && !await consent.Allow(op, stop.Token).ConfigureAwait(false)) throw new Refused("对方没有同意，或者 60 秒内没有选择");
            stop.Token.ThrowIfCancellationRequested();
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
            // 用系统解析出来的真实位置：允许的文件夹里可能有通往别处的链接
            string path = RealPath.Of(FullPath(op.Arg("path")));
            if (isFile == Directory.Exists(path)) throw new InvalidOperationException(isFile ? "这是个文件夹" : "这不是文件夹");
            op.Detail = path;
            string folder = isFile ? Path.GetDirectoryName(path) : path;
            if (NoNeedToAsk(Folders) || folders.Any(allowed => Inside(folder, allowed))) return path;
            if (!await consent.AllowFolder(op, folder, stop.Token).ConfigureAwait(false)) throw new Refused("对方不同意看这个文件夹");
            folders.Add(folder);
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

        static void WriteText(string path, string content)
        {
            bool mark = false;
            if (File.Exists(path))
                using (FileStream old = File.OpenRead(path)) mark = old.ReadByte() == 0xEF && old.ReadByte() == 0xBB;
            File.WriteAllText(path, content, new UTF8Encoding(mark));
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
                    if (op.Reason.Length > 0) text.AppendLine("  原因：" + op.Reason);
                    if (op.Impact.Length > 0) text.AppendLine("  影响：" + op.Impact);
                    if (op.Detail.Length > 0) text.AppendLine("  内容：").AppendLine(Indent(op.Detail));
                    if (op.Output.Length > 0) text.AppendLine("  结果：").AppendLine(Indent(op.Output));
                    text.AppendLine();
                }
            return text.ToString();
        }

        static string Indent(string text) { return "    " + text.Replace("\r\n", "\n").TrimEnd().Replace("\n", "\r\n    "); }
    }
}
