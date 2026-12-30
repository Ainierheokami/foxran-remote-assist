// 检查更新：先直连发布页，不通再走加速镜像。镜像谁都能搭，所以什么都不信它：版本说明带签名，程序按签过名的校验值核对，对不上就不用。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FoxranAssist
{
    /// <summary>签过名的版本说明。</summary>
    public class Release
    {
        public string Version, Sha256, Log;
        public int Size;
        public bool Newer { get { return Updates.Compare(Version, Session.Version) > 0; } }
    }

    /// <summary>更新日志里的一版。</summary>
    public class Changes
    {
        public string Version, Date;
        public readonly List<string> Lines = new List<string>();
    }

    public static class Updates
    {
        public const string Page = "https://github.com/Ainierheokami/foxran-remote-assist/releases";
        const string Latest = Page + "/latest/download/latest.json", App = "FoxranAssist";
        const int MaxNote = 400000, MaxProgram = 20000000;

        // 直连排第一。镜像的用法都是把完整地址接在后面
        internal static string[] Sources = { "", "https://gh-proxy.com/", "https://gh-proxy.org/", "https://ghproxy.net/" };
        /// <summary>公钥。私钥只在发布的人手里，见 README「发布」。</summary>
        internal static string Modulus = "7tumSBLQF1BwxgkheoBfD1vxMMLpKZXmOSgqRLJXRpm9pVdIyVNpKSNEhF63lL87jIP9hJpLzGy2nPcNNQNMHbIM63pFwzIrwZoNitg6rsL0j+he9WYzF23nOWKf494z4kNkNe5KuuxQ9C5EpqlEaKFtJzQo3+qVpxKFucd/8+wWuZKWzaLF+ed6Z4AxsUXI1Iz1q0nrx0SCyKVBFmROqJ566e2SY8XmwTnTfItWFhEPBjMwzI0TTbsgjqoFSzOeOlvzxnBKctr7jE7cyda7IkY8QXYVSbXyO+rAzrVMr4J1QyMK2fQZ9VBbt9/ewfzEZ2hCNl94b4GlioaccKDoVd2EtMQV/KKU2SBysBfTMleKq5lR7uFT+xKDxg6wAVrTb9WOBmW6Nh5ypOTyoUL71fhaAjFPE+4JvyerTOleUnp34vUd/1/XiE2XuhdKimy/xk/R7IfCCl5+fxRaeatZobxYZhj1wb3RWbs+IJypGytufWgPFh9xDHvpc7rq1Qo7";
        internal static int Seconds = 8;
#if TESTS
        static Updates()  // 只编进测试程序：连测试服务器，用测试的钥匙
        {
            string there = Environment.GetEnvironmentVariable("UPDATE_SOURCES"), key = Environment.GetEnvironmentVariable("UPDATE_KEY");
            if (!string.IsNullOrEmpty(there)) Sources = there.Split(' ');
            if (!string.IsNullOrEmpty(key)) Modulus = key;
        }
#endif
        static string worked;  // 上次走通的那条路，下载时先走它

        public static int Compare(string one, string two)
        {
            Version a, b;
            if (!Version.TryParse(one, out a) || !Version.TryParse(two, out b)) throw new Wrong("版本号看不懂");
            return a.CompareTo(b);
        }

        /// <summary>核对签名，读出版本说明。签名不对、少东西的都不认。</summary>
        public static Release Read(string text)
        {
            Dictionary<string, object> outer = Pick.Parse(text);
            if (outer == null) throw new Wrong("版本说明读不懂");
            string body = Pick.Text(outer, "body");
            byte[] sign;
            try { sign = Convert.FromBase64String(Pick.Text(outer, "sign")); }
            catch (FormatException) { throw new Wrong("版本说明的签名不对"); }
            using (RSA key = RSA.Create())
            {
                key.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(Modulus), Exponent = new byte[] { 1, 0, 1 } });
                if (body.Length == 0 || !key.VerifyData(Encoding.UTF8.GetBytes(body), sign, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new Wrong("版本说明的签名不对");
            }
            Dictionary<string, object> data = Pick.Parse(body);
            int size;
            var made = new Release { Version = Pick.Text(data, "version"), Sha256 = Pick.Text(data, "sha256"), Log = Pick.Text(data, "log") };
            if (Pick.Text(data, "app") != App || made.Sha256.Length != 64 || !int.TryParse(Pick.Text(data, "size"), out size) || size <= 0 || size > MaxProgram) throw new Wrong("版本说明不完整");
            made.Size = size;
            Compare(made.Version, made.Version);
            return made;
        }

        /// <summary>问一遍有没有新版。都不通才算失败。</summary>
        public static async Task<Release> Check(CancellationToken stop)
        {
            return await Each(Latest, MaxNote, Seconds, data => Read(Encoding.UTF8.GetString(data)), null, stop).ConfigureAwait(false);
        }

        /// <summary>下载那一版，核对过才返回。</summary>
        public static async Task<byte[]> Download(Release release, Action<int> percent, CancellationToken stop)
        {
            return await Each(Page + "/download/v" + release.Version + "/FoxranAssist.exe", release.Size, 90, data => {
                if (!Matches(data, release)) throw new Wrong("下载到的文件和校验值对不上");
                return data;
            }, got => percent((int)(got * 100L / release.Size)), stop).ConfigureAwait(false);
        }

        public static bool Matches(byte[] data, Release release)
        {
            using (SHA256 sum = SHA256.Create())
                return data.Length == release.Size && BitConverter.ToString(sum.ComputeHash(data)).Replace("-", "").Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>一条一条路试，第一条能用的算数；内容不对和连不上一样，换下一条。</summary>
        static async Task<T> Each<T>(string url, int most, int seconds, Func<byte[], T> read, Action<int> got, CancellationToken stop)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            string problem = "";
            foreach (string source in Sources.OrderBy(one => one == worked ? 0 : 1))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                    {
                        limit.CancelAfter(seconds * 1000);
                        T made = read(await Fetch(source + url, most, got, limit.Token).ConfigureAwait(false));
                        worked = source;
                        return made;
                    }
                }
                catch (Wrong wrong) { problem = wrong.Message; }
                catch (HttpRequestException) { }
                catch (IOException) { }
                catch (OperationCanceledException) { }
            }
            stop.ThrowIfCancellationRequested();
            throw new Wrong(problem.Length > 0 ? problem : "发布页和加速镜像都连不上，检查一下网络再试");
        }

        static async Task<byte[]> Fetch(string url, int most, Action<int> got, CancellationToken stop)
        {
            using (var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan })
            {
                http.DefaultRequestHeaders.Add("User-Agent", App);
                using (HttpResponseMessage reply = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false))
                {
                    reply.EnsureSuccessStatusCode();
                    using (Stream from = await reply.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (stop.Register(from.Dispose))  // 这个版本的框架读到一半不理会取消，直接关掉
                    using (var all = new MemoryStream())
                    {
                        var part = new byte[32768];
                        try
                        {
                            for (int n; (n = await from.ReadAsync(part, 0, part.Length, stop).ConfigureAwait(false)) > 0; )
                            {
                                if (all.Length + n > most) throw new Wrong("下载到的内容太大");
                                all.Write(part, 0, n);
                                if (got != null) got((int)all.Length);
                            }
                        }
                        catch (Exception error)
                        {
                            if (stop.IsCancellationRequested && !(error is Wrong)) throw new OperationCanceledException();
                            if (error is ObjectDisposedException || error is WebException) throw new IOException(error.Message);
                            throw;
                        }
                        return all.ToArray();
                    }
                }
            }
        }

        // ---- 换上新的 ----

        /// <summary>正在运行的程序不能改，可以改名：旧的挪开，新的放到原来的位置，文件名里的服务器地址就还在。没换成就放回去。</summary>
        public static void Replace(string program, byte[] data, Release release)
        {
            if (!Matches(data, release)) throw new Wrong("下载到的文件和校验值对不上");
            string old = program + ".old", fresh = program + ".new";
            try
            {
                File.WriteAllBytes(fresh, data);
                File.Delete(old);
                File.Move(program, old);
                try { File.Move(fresh, program); }
                catch { File.Move(old, program); throw; }
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException)) throw;
                try { File.Delete(fresh); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw new Wrong("这个文件夹里换不了文件：" + error.Message);
            }
        }

        /// <summary>打开换好的。自己是管理员身份时交给资源管理器去开，新开的不带管理员身份。</summary>
        public static void Reopen(string program, Uri server)
        {
            try
            {
                if (Queries.IsAdmin()) using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + program + "\"") { UseShellExecute = false })) { }
                else using (Process.Start(new ProcessStartInfo(program, server == null ? "" : "--server " + server.GetLeftPart(UriPartial.Authority)) { UseShellExecute = false })) { }
            }
            catch (System.ComponentModel.Win32Exception error) { throw new Wrong("新版本已经放好了，但没打开：" + error.Message + "。关掉这个窗口，再打开一次就是新的"); }
        }

        /// <summary>上次更新挪开的旧程序，等它退出了就删。</summary>
        public static async void Sweep(string program)
        {
            string old = program + ".old";
            for (int i = 0; i < 20 && File.Exists(old); i++)
            {
                try { File.Delete(old); return; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                await Task.Delay(500);
            }
        }

        // ---- 更新日志 ----

        /// <summary>编进程序里的那份，没网也能看。</summary>
        public static string OwnLog()
        {
            using (Stream stream = typeof(Updates).Assembly.GetManifestResourceStream("CHANGELOG.md"))
            using (var read = new StreamReader(stream, Encoding.UTF8)) return read.ReadToEnd();
        }

        /// <summary>「## 3.3 · 日期」开一版，下面每行一条。</summary>
        public static List<Changes> Parse(string log)
        {
            var all = new List<Changes>();
            foreach (string raw in log.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("## "))
                {
                    string[] head = line.Substring(3).Split('·');
                    all.Add(new Changes { Version = head[0].Trim(), Date = head.Length > 1 ? head[1].Trim() : "" });
                }
                else if (all.Count > 0 && line.Length > 0) all[all.Count - 1].Lines.Add(line.StartsWith("- ") ? "• " + line.Substring(2) : line);
            }
            return all;
        }
    }
}
