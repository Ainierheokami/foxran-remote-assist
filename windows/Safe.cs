// 对面可能是坏人：文字怎么显示才不骗人、文件到底在哪、写到哪里会自动运行、命令怎么收干净、被拒绝后歇多久。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FoxranAssist
{
    /// <summary>服务器给的文字，显示之前先过这里。</summary>
    public static class Plain
    {
        /// <summary>看不见的，或者能把前后文字颠倒过来的。</summary>
        static bool Hidden(char c)
        {
            UnicodeCategory kind = char.GetUnicodeCategory(c);
            return kind == UnicodeCategory.Control || kind == UnicodeCategory.Format || kind == UnicodeCategory.LineSeparator || kind == UnicodeCategory.ParagraphSeparator
                || c == '\u115F' || c == '\u1160' || c == '\u3164' || c == '\uFFA0' || c == '\u2800';
        }

        /// <summary>收成一行：换行当空格，看不见的字去掉，太长就截断并加上 cut。</summary>
        public static string Line(string text, int most, string cut = "")
        {
            var made = new StringBuilder();
            foreach (char c in text ?? "")
            {
                UnicodeCategory kind = char.GetUnicodeCategory(c);
                if (kind == UnicodeCategory.Control || kind == UnicodeCategory.LineSeparator || kind == UnicodeCategory.ParagraphSeparator) made.Append(' ');
                else if (!Hidden(c)) made.Append(c);
            }
            string line = Regex.Replace(made.ToString(), @"\s+", " ").Trim();
            if (line.Length <= most) return line;
            return line.Substring(0, char.IsHighSurrogate(line[most - 1]) ? most - 1 : most) + cut;
        }

        /// <summary>命令和文件内容：一个字不少，看不见的字写成 ‹U+202E› 这样给人看见。</summary>
        public static string Show(string text)
        {
            var made = new StringBuilder();
            foreach (char c in (text ?? "").Replace("\r\n", "\n"))
                if (c != '\n' && c != '\t' && Hidden(c)) made.Append("‹U+").Append(((int)c).ToString("X4")).Append('›');
                else made.Append(c);
            return made.ToString();
        }

        /// <summary>主域名从第几个字开始，好突出它：help.example.com 里的 example.com。IP 整个都算。</summary>
        public static int MainDomain(string host)
        {
            string[] part = host.Split('.');
            if (part.Length < 3 || Regex.IsMatch(host, @"^[\d.]+$|:")) return 0;
            // com.cn、co.uk 这种要多带一段
            bool two = part[part.Length - 1].Length == 2 && Regex.IsMatch(part[part.Length - 2], "^(com|net|org|gov|edu|ac|co|or|ne|go|mil)$", RegexOptions.IgnoreCase);
            int keep = Math.Min(part.Length, two ? 3 : 2);
            return host.Length - string.Join(".", part.Skip(part.Length - keep)).Length;
        }
    }

    /// <summary>同一类弹窗连着被拒，就先不弹了。拒两次歇一分钟，再拒歇五分钟；点过同意就从头算。</summary>
    public class Cooling
    {
        readonly Dictionary<string, int> times = new Dictionary<string, int>();
        readonly Dictionary<string, long> until = new Dictionary<string, long>();

        /// <summary>还要歇几秒。</summary>
        public int Left(string kind, long now)
        {
            long end;
            lock (times) return until.TryGetValue(kind, out end) && end > now ? (int)((end - now + 999) / 1000) : 0;
        }

        public void Answer(string kind, bool yes, long now)
        {
            lock (times)
            {
                int before;
                times.TryGetValue(kind, out before);
                times[kind] = yes ? 0 : before + 1;
                until[kind] = yes || before == 0 ? 0 : now + (before == 1 ? 60000 : 300000);
            }
        }

        public void Clear() { lock (times) { times.Clear(); until.Clear(); } }
    }

    /// <summary>解开链接以后的真正位置，和不会被链接带跑的读写。</summary>
    static class RealPath
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

        static SafeFileHandle Open(string path, uint access, uint share, uint mode, uint flags)
        {
            SafeFileHandle handle = CreateFile(path, access, share, IntPtr.Zero, mode, flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new InvalidOperationException("打不开：" + new Win32Exception(error).Message);
        }

        static string Of(SafeFileHandle handle)
        {
            var found = new StringBuilder(4096);
            uint length = GetFinalPathNameByHandle(handle, found, (uint)found.Capacity, 0);
            string real = found.ToString();
            if (length == 0 || length >= found.Capacity || !Regex.IsMatch(real, @"^\\\\\?\\[A-Za-z]:\\")) throw new InvalidOperationException("不是这台电脑上的位置");
            return real.Substring(4);
        }

        public static string Of(string path)
        {
            // 不要任何读写权限，只问位置；BACKUP_SEMANTICS 才能打开文件夹
            using (SafeFileHandle handle = Open(path, 0, 7, 3, 0x02000000)) return Of(handle);
        }

        /// <summary>还没有的文件：从上面找到第一层有的文件夹，解开它，后面照抄。</summary>
        public static string Likely(string path)
        {
            string rest = "";
            for (string at = path; at != null; at = Path.GetDirectoryName(at))
            {
                try { return Path.Combine(Of(at), rest); }
                catch (InvalidOperationException) { }
                rest = rest.Length == 0 ? Path.GetFileName(at) : Path.Combine(Path.GetFileName(at), rest);
            }
            return path;
        }

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        /// <summary>打开来写，位置必须正好是 path：同意以后才换成链接的不算。fresh 是新建，已经有了（包括断掉的链接）就不写。</summary>
        public static FileStream Write(string path, bool fresh)
        {
            SafeFileHandle handle = Open(path, 0xC0000000, 1, fresh ? 1u : 3u, 0x80);
            try
            {
                string real = Of(handle);
                if (!Same(real, path))
                {
                    if (fresh) { handle.Dispose(); File.Delete(real); }
                    throw new InvalidOperationException("位置变了，没有写");
                }
                return new FileStream(handle, FileAccess.ReadWrite);
            }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>读一个很小的文件。是链接、太大、没有，都当没有。</summary>
        public static string Small(string path, int most)
        {
            try
            {
                using (SafeFileHandle handle = Open(path, 0x80000000, 7, 3, 0x00200000))  // 是链接就打开链接本身，不跟过去
                {
                    if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return "";
                    using (var file = new FileStream(handle, FileAccess.Read))
                    {
                        if (file.Length > most) return "";
                        var raw = new byte[most];
                        int length = file.Read(raw, 0, most);
                        return Encoding.ASCII.GetString(raw, 0, length);
                    }
                }
            }
            catch (InvalidOperationException) { return ""; }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (ArgumentException) { return ""; }  // 不是普通文件
        }
    }

    /// <summary>让服务器认出是同一台电脑：随机生成的编号，和硬件无关。删掉文件就当新电脑。</summary>
    static class DeviceId
    {
        /// <summary>每台服务器拿到的都不一样，几家对不到一起。存不下来就不带，不影响协助。</summary>
        public static string For(Uri server)
        {
            string id = Of(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FoxranAssist", "id.txt"));
            if (id.Length == 0) return "";
            using (SHA256 hash = SHA256.Create()) return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(id + "|" + server.Authority.ToLowerInvariant())));
        }

        /// <summary>编号放在 home 下面自己的文件夹里；没有就沿用 old（2.0 以前放的地方，谁都能写，所以只读不写）。</summary>
        public static string Of(string home, string old)
        {
            try
            {
                string folder = Path.Combine(RealPath.Of(home), "FoxranAssist"), file = Path.Combine(folder, "id.txt");
                string id = Good(RealPath.Small(file, 100));
                if (id.Length > 0) return id;
                id = Good(RealPath.Small(old, 100));
                if (id.Length == 0)
                {
                    var random = new byte[32];
                    using (var source = RandomNumberGenerator.Create()) source.GetBytes(random);
                    id = Hex(random);
                }
                Directory.CreateDirectory(folder);
                File.Delete(file);  // 内容不对的、是链接的，删的都是它自己
                using (FileStream to = RealPath.Write(file, true)) to.Write(Encoding.ASCII.GetBytes(id), 0, id.Length);
                return id;
            }
            catch (InvalidOperationException) { return ""; }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (ArgumentException) { return ""; }
        }

        static string Good(string text) { return Regex.IsMatch(text.Trim(), "^[0-9a-f]{64}$") ? text.Trim() : ""; }
        static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
    }

    /// <summary>上次给这台服务器选的权限，下次连的时候先照着填好。只是填好，还是要点「同意」才算。</summary>
    public static class LastTime
    {
        static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }

        static string FileFor(string home, Uri server)
        {
            using (SHA256 hash = SHA256.Create())
                return Path.Combine(RealPath.Of(home), "FoxranAssist", "choices-" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(server.Authority.ToLowerInvariant())), 0, 8).Replace("-", "").ToLowerInvariant() + ".txt");
        }

        /// <summary>填进 permits，填了返回 true。存的内容不对就不用。</summary>
        public static bool Fill(Permits permits, Uri server, string home = null)
        {
            string text = "";
            Try(delegate { text = RealPath.Small(FileFor(home ?? Home, server), 200).Trim(); });
            var chosen = new Dictionary<string, string>();
            bool debug = false;
            foreach (string item in text.Split(','))
            {
                string[] pair = item.Split('=');
                if (item == "debug=on") { debug = true; continue; }
                if (pair.Length != 2 || !Permits.Kinds.Contains(pair[0]) || (pair[1] != Permits.Ask && pair[1] != Permits.Always && pair[1] != Permits.Never)) return false;
                chosen[pair[0]] = pair[1];
            }
            if (chosen.Count != Permits.Kinds.Length) return false;
            permits.Take(chosen);
            if (debug && chosen.Values.All(value => value == Permits.Always)) permits.Debug = true;
            return true;
        }

        public static void Keep(Dictionary<string, string> chosen, Uri server, string home = null, bool debug = false)
        {
            Try(delegate {
                string file = FileFor(home ?? Home, server);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.Delete(file);
                byte[] text = Encoding.ASCII.GetBytes(string.Join(",", chosen.Select(item => item.Key + "=" + item.Value)) + (debug ? ",debug=on" : ""));
                using (FileStream to = RealPath.Write(file, true)) to.Write(text, 0, text.Length);
            });
        }

        /// <summary>存不下、读不到都不影响协助。</summary>
        static void Try(Action act)
        {
            try { act(); }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }
    }

    /// <summary>协助中换成管理员身份重新打开时，把这次连接交给新的进程。加密存一下，只有这台电脑上的同一个人解得开，读过就删。</summary>
    public class Handover
    {
        public string Server = "", Sid = "", Link = "", Operator = "";
        public long Calls, Until, Made;
        public string[] Have = new string[0];

        static string Place { get { return Path.Combine(RealPath.Of(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), "FoxranAssist", "resume.txt"); } }

        /// <summary>存不下就抛 Wrong，这次连接照旧。</summary>
        public void Write()
        {
            Made = DateTime.UtcNow.Ticks;
            try
            {
                byte[] kept = ProtectedData.Protect(Encoding.UTF8.GetBytes(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(this)), null, DataProtectionScope.CurrentUser);
                byte[] text = Encoding.ASCII.GetBytes(Convert.ToBase64String(kept));
                string file = Place;
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.Delete(file);
                using (FileStream to = RealPath.Write(file, true)) to.Write(text, 0, text.Length);
            }
            catch (InvalidOperationException error) { throw new Wrong("没能把这次连接交过去：" + error.Message); }
            catch (IOException error) { throw new Wrong("没能把这次连接交过去：" + error.Message); }
            catch (UnauthorizedAccessException error) { throw new Wrong("没能把这次连接交过去：" + error.Message); }
            catch (CryptographicException error) { throw new Wrong("没能把这次连接交过去：" + error.Message); }
        }

        /// <summary>取出来并删掉。没有、解不开、放了五分钟以上的、到时间的都是 null。</summary>
        public static Handover Take()
        {
            Handover found = null;
            try
            {
                string text = RealPath.Small(Place, 20000);
                Drop();
                if (text.Length == 0) return null;
                found = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Handover>(Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), null, DataProtectionScope.CurrentUser)));
                if (found == null || Session.ParseServer(found.Server) == null || Convert.FromBase64String(found.Link).Length != 32) return null;
            }
            catch (InvalidOperationException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (CryptographicException) { return null; }
            long now = DateTime.UtcNow.Ticks;
            return now - found.Made > TimeSpan.FromMinutes(5).Ticks || found.Until <= now ? null : found;
        }

        public static void Drop()
        {
            try { File.Delete(Place); }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>写到这些地方，以后会自己运行。</summary>
    public static class AutoRun
    {
        static string Folder(Environment.SpecialFolder which) { return Environment.GetFolderPath(which); }

        /// <summary>会有什么后果，没有就是空的。path 要是解开链接以后的。</summary>
        public static string Why(string path)
        {
            string low = path.ToLowerInvariant();
            foreach (var which in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
                if (Under(path, Folder(which))) return Boot;
            if (low.Contains(@"\start menu\programs\startup\")) return Boot;
            string windows = Folder(Environment.SpecialFolder.Windows);
            if (Under(path, Path.Combine(windows, "Tasks")) || Under(path, Path.Combine(windows, @"System32\Tasks")) || Under(path, Path.Combine(windows, @"SysWOW64\Tasks")))
                return "这里放的是计划任务：以后到时间就自动运行，协助结束了也一样";
            if (Under(path, windows)) return "这是 Windows 自己的文件夹：改了可能开机就自动运行，也可能让系统出问题";
            if (Regex.IsMatch(low, @"\\(windowspowershell|powershell)\\([^\\]*\\)*[^\\]*(profile[^\\]*\.ps1|\.psm1|\.psd1)$")) return "以后每次打开 PowerShell 都会自动运行它，协助结束了也一样";
            if (Regex.IsMatch(low, @"\\(word\\startup|excel\\xlstart|microsoft\\addins|office\d*\\(startup|xlstart))\\")) return "以后每次打开 Office 都会自动运行它，协助结束了也一样";
            if (Regex.IsMatch(low, @"\.(exe|com|scr|pif|dll|ocx|cpl|sys|msi|msp|bat|cmd|ps1|psm1|psd1|vbs|vbe|js|jse|mjs|cjs|wsf|wsh|hta|reg|lnk|url|jar|py|pyw|sh|asar|node|gadget|inf|application|appref-ms|chm|docm|dotm|xlsm|xltm|xlam|pptm|ppam)$")) return "这是能运行的文件：以后有人或者别的程序打开它，就等于运行了对方写的东西";
            if (Regex.IsMatch(low, @"\\\.(ssh|git|aws|kube|docker)\\")) return "这里放的是登录凭据或者工具的设置：改了可能让别人登录，也可能自动运行东西";
            if (low.Contains(@"\appdata\") && !Under(path, Path.GetTempPath())) return "这里放的是别的程序的数据和设置：改了可能让那些程序运行对方写的东西";
            return "";
        }
        const string Boot = "以后每次开机登录都会自动运行它，协助结束了也一样";

        static bool Under(string path, string folder)
        {
            if (folder.Length == 0) return false;
            try { folder = RealPath.Of(folder); }
            catch (InvalidOperationException) { }
            return Session.Inside(path, folder);
        }
    }

    /// <summary>这场协助开的命令和它们再开的程序都装在一起，一关全结束；我们自己意外没了，Windows 也会替我们关。</summary>
    public sealed class Bag : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Limits
        {
            public long ProcessTime, JobTime; public int Flags; public UIntPtr Least, Most; public int Count; public UIntPtr Affinity; public int Priority, Schedule;
            public long R, W, O, Rb, Wb, Ob;
            public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeWaitHandle CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(SafeWaitHandle job, int what, ref Limits limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(SafeWaitHandle job, IntPtr process);
        [DllImport("kernel32.dll")] static extern bool TerminateJobObject(SafeWaitHandle job, uint code);

        readonly SafeWaitHandle job;

        public Bag()
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var limits = new Limits { Flags = 0x2000 };  // 句柄一关就全结束
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(Limits)))) throw new Win32Exception();
        }

        /// <summary>刚开起来就装进去：PowerShell 自己要先忙几十毫秒才会开别的。装不进去就不许跑。</summary>
        public void Take(Process process)
        {
            try { if (AssignProcessToJobObject(job, process.Handle)) return; }
            catch (ObjectDisposedException) { }  // 协助刚好结束
            catch (InvalidOperationException) { return; }  // 已经跑完了
            int error = Marshal.GetLastWin32Error();
            try { if (process.HasExited) return; process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            throw new InvalidOperationException("管不住这个命令，没有运行：" + new Win32Exception(error).Message);
        }

        public void Dispose()
        {
            try { if (!job.IsClosed) TerminateJobObject(job, 1); }
            catch (ObjectDisposedException) { }
            job.Dispose();
        }
    }

    /// <summary>不让放在旁边的文件混进来。</summary>
    static class Neighbors
    {
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetDefaultDllDirectories(int where);

        /// <summary>只从 System32 找 DLL。程序多半在“下载”里直接打开，那里谁都可能放东西。</summary>
        public static void Shut() { SetDefaultDllDirectories(0x800); }

        /// <summary>旁边有没有和系统同名的 DLL，或者替这个程序准备的设置文件。.NET 在我们的第一行代码之前就会找一些，只能先看清楚再提权。</summary>
        public static string Suspicious(string program)
        {
            string folder = Path.GetDirectoryName(program), system = Environment.GetFolderPath(Environment.SpecialFolder.System), net = RuntimeEnvironment.GetRuntimeDirectory();
            foreach (string more in new[] { ".config", ".local", ".manifest" })
                if (File.Exists(program + more) || Directory.Exists(program + more)) return Path.GetFileName(program) + more;
            foreach (string file in Directory.GetFiles(folder, "*.dll"))
            {
                string name = Path.GetFileName(file);
                if (File.Exists(Path.Combine(system, name)) || File.Exists(Path.Combine(net, name)) || File.Exists(Path.Combine(net, "WPF", name))) return name;
            }
            return "";
        }
    }
}
