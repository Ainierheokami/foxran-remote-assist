// card：显卡那几条路抓出来的对不对、退不退得回来。speed：测速，只抓屏、缩小、压缩，不动鼠标键盘，大约一分钟。
// 都要真桌面。speed 会在屏幕上开一个全屏的会动的窗口，测完自己关。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FoxranAssist
{
    /// <summary>另开一个进程放测试窗口，它忙不忙不算在我们头上。</summary>
    sealed class Actor : IDisposable
    {
        readonly Process process;
        public readonly IntPtr Window;

        public Actor(string name)
        {
            var info = new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "target " + name) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            process = Process.Start(info);
            Window = new IntPtr(Convert.ToInt64(Wait("ready")[4].Substring(2), 16));
            Tell("", 0);  // 系统会在第一行前面塞一个看不见的记号，先用空行把它带走
        }

        string[] Wait(string what)
        {
            for (string line = process.StandardOutput.ReadLine(); line != null; line = process.StandardOutput.ReadLine())
                if (line.StartsWith(what + " ")) return line.Split(' ');
            throw new Exception("测试窗口没有回话");
        }

        public void Tell(string line, int then = 500)
        {
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
            Wait("did");
            Thread.Sleep(then);
        }

        public void Dispose()
        {
            try { process.StandardInput.Close(); if (!process.WaitForExit(3000)) process.Kill(); }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }

    static class CardChecks
    {
        static int bad;
        static void Check(bool ok, string what) { if (!ok) bad++; Console.WriteLine((ok ? "ok   " : "FAIL ") + what); }

        /// <summary>抓到为止，刚开始的一两张可能还没来。how 是一定要用的那种抓法。</summary>
        static byte[] Shot(Eye eye, IntPtr window, Box box, int max, string how)
        {
            for (int i = 0; i < 40; i++)
            {
                eye.Forget();
                bool ok = window == IntPtr.Zero ? eye.Screen(box, false, max) : eye.Window(window, max);
                if (ok && (how.Length == 0 || eye.How == how)) return eye.Pixels(max);
                Thread.Sleep(50);
            }
            throw new Exception("一直没用上“" + how + "”，用的是 " + eye.How);
        }

        /// <summary>差得超过 much 的像素有多少，最多差多少。</summary>
        static string Compare(byte[] a, byte[] b, int much, out int count, out int most)
        {
            count = most = 0;
            if (a.Length != b.Length) { count = int.MaxValue; return "大小不一样"; }
            for (int i = 0; i < a.Length; i += 4)
            {
                int far = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                most = Math.Max(most, far);
                if (far > much) count++;
            }
            return "差超过 " + much + " 的有 " + count + " 个像素（共 " + a.Length / 4 + "），最多差 " + most;
        }

        public static int Run()
        {
            Box screen = Desktop.Screens().First(one => one.Primary).Rect;
            int count, most;
            string said;
            using (var actor = new Actor("抓取测试"))
            {
                IntPtr window = actor.Window;
                actor.Tell("size 1500 900");
                using (Card card = Card.Open(IntPtr.Zero)) Console.WriteLine("显卡 " + (card == null ? "没有" : card.Name + (card.Real ? "" : "（软件模拟）")));

                // 窗口抓取和 PrintWindow 看到的一样
                Eye.NoPeek = true;
                byte[] old, fresh;
                using (var eye = new Eye(true)) old = Shot(eye, window, new Box(), 0, "PrintWindow");
                Eye.NoPeek = false;
                Card.Force = false;
                using (var eye = new Eye(true))
                {
                    fresh = Shot(eye, window, new Box(), 0, "窗口抓取");
                    said = Compare(old, fresh, 24, out count, out most);
                    Check(eye.Rect.Same(Win.Bounds(window)) && count < old.Length / 4 / 50, "窗口抓取和 PrintWindow 一样：" + said);
                    Console.WriteLine("系统的黄框" + (eye.Peeking.Borderless ? "关掉了" : "关不掉"));

                    // 鼠标不进画面
                    Spot was;
                    Win.GetCursorPos(out was);
                    Inject.Send(Inject.Mark, Inject.Move(new Spot(eye.Rect.X + 700, eye.Rect.Y + 700)));
                    Thread.Sleep(300);
                    said = Compare(fresh, Shot(eye, window, new Box(), 0, "窗口抓取"), 8, out count, out most);
                    Check(count == 0, "鼠标停在窗口上，画面里没有：" + said);
                    Inject.Send(Inject.Mark, Inject.Move(was));

                    // 被挡住
                    using (var over = new Actor("挡着"))
                    {
                        over.Tell("at 200 180", 0); over.Tell("size 1500 900", 0); over.Tell("color Red", 0); over.Tell("top on", 600);
                        said = Compare(fresh, Shot(eye, window, new Box(), 0, "窗口抓取"), 40, out count, out most);
                        Check(count < fresh.Length / 4 / 50, "被别的窗口整个盖住，也不会带进来：" + said);
                    }

                    // 改大小、最小化
                    actor.Tell("size 1100 700", 300);
                    byte[] smaller = Shot(eye, window, new Box(), 0, "窗口抓取");
                    Box now = Win.Bounds(window);
                    Check(eye.Rect.Same(now) && smaller.Length == now.W * now.H * 4, "改了大小跟着变 " + now);
                    actor.Tell("min");
                    Check(!eye.Window(window), "收到任务栏里：说抓不到");
                    actor.Tell("restore");
                    said = Compare(smaller, Shot(eye, window, new Box(), 0, "窗口抓取"), 40, out count, out most);
                    Check(count < smaller.Length / 4 / 50, "放回来接着抓：" + said);
                    actor.Tell("size 1500 900");

                    // 显卡掉了：这一张退回去，过一会儿再用上
                    Card.Broken = true;
                    eye.Forget();
                    Check(eye.Window(window) && eye.How == "PrintWindow" && eye.Screen(screen) && eye.How == "BitBlt", "显卡掉了马上退回普通办法");
                    Card.Broken = false;
                    Thread.Sleep(1700);
                    Shot(eye, window, new Box(), 0, "窗口抓取");
                    Shot(eye, IntPtr.Zero, screen, 0, "显卡拿桌面");
                    Check(true, "过一会儿又用上了");
                }

                // 显卡上缩小，和自己缩的一样；小改动不漏
                foreach (int max in new[] { 1280, 640, 320 })
                {
                    byte[][] pair = new byte[4][];
                    foreach (bool shader in new[] { false, true })
                    {
                        Card.Force = shader;
                        using (var eye = new Eye(true))
                        {
                            pair[shader ? 1 : 0] = Shot(eye, window, new Box(), max, shader ? "窗口抓取，显卡缩" : "窗口抓取");
                            pair[shader ? 3 : 2] = Shot(eye, IntPtr.Zero, screen, max, shader ? "显卡拿桌面，显卡缩" : "显卡拿桌面");
                        }
                    }
                    said = Compare(pair[0], pair[1], 3, out count, out most);
                    Check(count == 0, "窗口缩到 " + max + "，显卡和自己缩的一样：" + said);
                    said = Compare(pair[2], pair[3], 3, out count, out most);
                    Check(count < pair[2].Length / 4 / 200, "整屏缩到 " + max + "，显卡和自己缩的一样：" + said);
                }
                foreach (int max in new[] { 1280, 640 })
                    foreach (bool whole in new[] { true, false })
                        foreach (string change in new[] { "add .", "caret" })
                        {
                            actor.Tell("clear");
                            using (var eye = new Eye(true))
                            {
                                Shot(eye, whole ? IntPtr.Zero : window, screen, max, whole ? "显卡拿桌面，显卡缩" : "窗口抓取，显卡缩");
                                eye.Remember();
                                actor.Tell(change);
                                bool ok = whole ? eye.Screen(screen, true, max) : eye.Window(window, max);
                                Check(ok && eye.Changed(), (whole ? "整屏" : "窗口") + "缩到 " + max + " 再比，小改动也看得出：" + (change == "caret" ? "一像素宽的光标" : "一个点"));
                            }
                        }
                Card.Force = null;

                actor.Dispose();
                bool gone = false;
                using (var eye = new Eye(true)) try { eye.Window(window); } catch (Wrong) { gone = true; }
                Check(gone, "窗口关了：说关了");
            }
            Console.WriteLine(bad == 0 ? "OK" : bad + " 项没过");
            return bad;
        }
    }

    static class Bench
    {
        static double Middle(List<double> all, double where)
        {
            if (all.Count == 0) return 0;
            all.Sort();
            return all[(int)Math.Min(all.Count - 1, all.Count * where)];
        }

        public static int Run(string file)
        {
            var text = new StringBuilder();
            Action<string> say = line => { Console.WriteLine(line); text.AppendLine(line); };
            say("Foxran 远程协助测速 " + Session.Version + "，" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            Dictionary<string, string> info = Queries.Info();
            using (Card card = Card.Open(IntPtr.Zero))
                say("系统 " + info["os"] + "，" + Environment.ProcessorCount + " 个逻辑核，显卡 " + (card == null ? "没有" : card.Name + (card.Real ? "" : "（软件模拟，不是真显卡）")) + "，屏幕 " + string.Join("；", Desktop.Screens().Select(one => one.Rect + " 缩放 " + one.Scale)));
            say("会动的全屏窗口，缩到长边 1280，JPEG 质量 60。时间是中位 / 最慢一成，单位毫秒；CPU 按一个核算 100%");
            using (var actor = new Actor("测速"))
            {
                actor.Tell("top on", 0);
                actor.Tell("movie on", 1000);
                foreach (int fps in new[] { 15, 30 })
                    foreach (bool whole in new[] { true, false })
                        foreach (string way in new[] { "普通办法", "显卡抓、CPU 缩", "显卡抓、显卡缩" })
                        {
                            Eye.NoDesk = Eye.NoPeek = way == "普通办法";
                            Card.Force = way == "显卡抓、显卡缩";
                            One(say, (whole ? "整屏" : "单窗口") + " 要 " + fps + " 帧，" + way, whole ? new View { Fps = fps } : new View { Mode = "window", Window = actor.Window.ToInt64(), Fps = fps });
                        }
            }
            try { File.WriteAllText(file, text.ToString(), new UTF8Encoding(true)); Console.WriteLine("结果在 " + Path.GetFullPath(file)); }
            catch (IOException error) { Console.WriteLine("没存成：" + error.Message); }
            catch (UnauthorizedAccessException error) { Console.WriteLine("没存成：" + error.Message); }
            return 0;
        }

        /// <summary>和真的一样的节奏抓四秒，只是不发出去。</summary>
        static void One(Action<string> say, string what, View view)
        {
            var clock = Stopwatch.StartNew();
            var grabs = new List<double>();
            var packs = new List<double>();
            long bytes = 0;
            string how = "";
            using (var eye = new Eye(true))
            using (var beat = new Beat())
            {
                var viewer = new Viewer(view, 1);
                double started = -1;
                var pace = new Pace(0);
                TimeSpan cpu = TimeSpan.Zero;
                int none = 0;
                while (started < 0 || clock.Elapsed.TotalMilliseconds - started < 3500)
                {
                    double from = clock.Elapsed.TotalMilliseconds;
                    if (started < 0 && from > 700)  // 前面的算热身
                    {
                        started = from;
                        cpu = Process.GetCurrentProcess().TotalProcessorTime;
                        grabs.Clear(); packs.Clear();
                        bytes = none = 0;
                    }
                    bool moving = viewer.Grab(eye) && eye.Changed();
                    double grabbed = clock.Elapsed.TotalMilliseconds;
                    if (moving)
                    {
                        bytes += eye.Pack(view.Max, view.Quality).Length;
                        eye.Remember();
                        how = eye.How;
                        grabs.Add(grabbed - from);
                        packs.Add(clock.Elapsed.TotalMilliseconds - grabbed);
                    }
                    else if (pace.Early(false, eye.Cheap, grabbed)) { beat.Wait(2, never); continue; }
                    else none++;
                    pace.Early(moving, eye.Cheap, grabbed);
                    double left = pace.Next(1000.0 / view.Fps, clock.Elapsed.TotalMilliseconds);
                    if (left > 1) beat.Wait(left, never);
                }
                double spent = clock.Elapsed.TotalMilliseconds - started, used = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
                int n = grabs.Count;
                say(what + "：" + (n * 1000 / spent).ToString("0.0") + " 帧/秒，抓和比较 " + Middle(grabs, 0.5).ToString("0.0") + " / " + Middle(grabs, 0.9).ToString("0.0") + "，缩和压 " + Middle(packs, 0.5).ToString("0.0") + " / " + Middle(packs, 0.9).ToString("0.0") + "，CPU " + (used / spent * 100).ToString("0") + "%，空过 " + none + " 拍，每帧 " + bytes / Math.Max(1, n) / 1024 + " KB（实际用的：" + how + "）");
            }
        }
        static readonly ManualResetEvent never = new ManualResetEvent(false);
    }
}
