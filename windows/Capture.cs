// 看桌面：有哪些屏幕和窗口，把其中一块抓下来、缩小、压成 JPEG。图只在内存里，不写磁盘。
using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace FoxranAssist
{
    /// <summary>屏幕和窗口的清单。</summary>
    static class Desktop
    {
        public class Monitor { public string Id; public Box Rect, Work; public bool Primary; public double Scale; }

        public static List<Monitor> Screens()
        {
            var all = new List<Monitor>();
            Win.EachMonitor each = delegate(IntPtr monitor, IntPtr dc, ref Win.Edges rect, IntPtr data) {
                var info = new Win.MonitorInfo { Size = Marshal.SizeOf(typeof(Win.MonitorInfo)) };
                if (!Win.GetMonitorInfo(monitor, ref info)) return true;
                int x, y;
                if (Win.GetDpiForMonitor(monitor, 0, out x, out y) != 0) x = 96;
                all.Add(new Monitor { Id = (all.Count + 1).ToString(), Rect = info.Monitor.Box, Work = info.Work.Box, Primary = (info.Flags & 1) != 0, Scale = x / 96.0 });
                return true;
            };
            Win.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, each, IntPtr.Zero);
            return all;
        }

        /// <summary>所有屏幕合起来的外框。</summary>
        public static Box Whole()
        {
            List<Monitor> all = Screens();
            if (all.Count == 0) return new Box();
            int x = all.Min(one => one.Rect.X), y = all.Min(one => one.Rect.Y);
            return new Box(x, y, all.Max(one => one.Rect.Right) - x, all.Max(one => one.Rect.Bottom) - y);
        }

        /// <summary>任务栏上能看到的那些窗口，不含我们自己的。</summary>
        static List<object> Windows()
        {
            var all = new List<object>();
            IntPtr front = Win.GetForegroundWindow();
            Win.EachWindow each = delegate(IntPtr window, IntPtr data) {
                if (!Win.IsWindowVisible(window) || all.Count >= 200) return true;
                int style = Win.GetWindowLong(window, -20), cloaked;
                if ((style & 0x80) != 0 && (style & 0x40000) == 0) return true;  // 工具小窗
                if (Win.DwmGetWindowAttribute(window, 14, out cloaked, 4) == 0 && cloaked != 0) return true;  // 别的虚拟桌面上的，或者挂起的应用
                int owner = Win.Owner(window);
                if (owner == Win.Self) return true;
                var title = new StringBuilder(300);
                var kind = new StringBuilder(100);
                Win.GetWindowText(window, title, title.Capacity);
                Win.GetClassName(window, kind, kind.Capacity);
                if (title.Length == 0 || kind.ToString() == "Progman" || kind.ToString() == "WorkerW") return true;
                all.Add(new Dictionary<string, object> {
                    { "id", "0x" + window.ToInt64().ToString("x") }, { "title", title.ToString() }, { "app", Win.ProgramOf(owner) }, { "rect", Win.Bounds(window).List() },
                    { "minimized", Win.IsIconic(window) }, { "focused", window == front }
                });
                return true;
            };
            Win.EnumWindows(each, IntPtr.Zero);
            return all;
        }

        /// <summary>最前面的窗口；最前面是我们自己或者桌面时，取它后面那个。</summary>
        public static IntPtr Front()
        {
            IntPtr front = Win.GetForegroundWindow();
            List<object> all = Windows();
            string id = "0x" + front.ToInt64().ToString("x");
            if (all.Any(one => (string)((Dictionary<string, object>)one)["id"] == id)) return front;
            var next = all.Cast<Dictionary<string, object>>().FirstOrDefault(one => !(bool)one["minimized"]);
            return next == null ? IntPtr.Zero : new IntPtr(Convert.ToInt64(((string)next["id"]).Substring(2), 16));
        }

        public static string Title(IntPtr window)
        {
            var title = new StringBuilder(300);
            Win.GetWindowText(window, title, title.Capacity);
            return title.ToString();
        }

        /// <summary>这个窗口弹出来的菜单、下拉列表，最后是它自己。</summary>
        public static List<IntPtr> Popups(IntPtr window)
        {
            var all = new List<IntPtr>();
            int owner = Win.Owner(window);
            Win.EachWindow each = delegate(IntPtr one, IntPtr data) {
                int cloaked;
                if (one == window || all.Count >= 8 || !Win.IsWindowVisible(one) || Win.Owner(one) != owner || (Win.GetWindowLong(one, -16) & 0xC00000) == 0xC00000) return true;
                if (Win.DwmGetWindowAttribute(one, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                Box rect = Win.Bounds(one);
                if (rect.W > 1 && rect.H > 1) all.Add(one);
                return true;
            };
            Win.EnumWindows(each, IntPtr.Zero);
            all.Add(window);
            return all;
        }

        public static Dictionary<string, object> List()
        {
            var screens = Screens().Select(one => (object)new Dictionary<string, object> { { "id", one.Id }, { "rect", one.Rect.List() }, { "primary", one.Primary }, { "scale", one.Scale } }).ToList();
            return new Dictionary<string, object> { { "screens", screens }, { "windows", Windows() } };
        }

        /// <summary>选的那块屏幕、那片区域在桌面上的位置。窗口和目标另外跟踪。</summary>
        public static Box Where(View view)
        {
            Box whole = Whole();
            if (view.Mode == "region" || view.Mode == "target")
            {
                Box inside = view.Rect.Cut(whole);
                if (inside.Empty) throw new Wrong("那块地方不在屏幕上");
                return inside;
            }
            if (view.Mode == "cursor")
            {
                // 跟着鼠标走，到屏幕边上就停住，大小不变
                Spot at;
                if (!Win.GetCursorPos(out at)) at = new Spot(whole.X, whole.Y);
                int w = Math.Min(view.Wide, whole.W), h = Math.Min(view.High, whole.H);
                return new Box(Math.Max(whole.X, Math.Min(whole.Right - w, at.X - w / 2)), Math.Max(whole.Y, Math.Min(whole.Bottom - h, at.Y - h / 2)), w, h);
            }
            List<Monitor> all = Screens();
            Monitor found = view.Screen.Length == 0 ? all.FirstOrDefault(one => one.Primary) ?? all.FirstOrDefault() : all.FirstOrDefault(one => one.Id == view.Screen);
            if (found == null) throw new Wrong("没有这块屏幕");
            return found.Rect;
        }

        public static IntPtr WindowOf(View view)
        {
            var window = new IntPtr(view.Window);
            if (!Win.IsWindow(window)) throw new Wrong("没有这个窗口");
            if (Win.Owner(window) == Win.Self) throw new Wrong("这是协助程序自己的窗口");
            return window;
        }
    }

    /// <summary>一块能直接读写像素的内存图，每个像素 4 字节。</summary>
    sealed unsafe class Surface : IDisposable
    {
        public readonly int W, H, Stride;
        public byte* Bits;
        public IntPtr Dc;
        IntPtr bitmap, before;

        public Surface(int w, int h)
        {
            W = w; H = h; Stride = w * 4;
            var info = new Win.BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
            IntPtr bits;
            Dc = Win.CreateCompatibleDC(IntPtr.Zero);
            bitmap = Win.CreateDIBSection(IntPtr.Zero, ref info, 0, out bits, IntPtr.Zero, 0);
            if (Dc == IntPtr.Zero || bitmap == IntPtr.Zero) { Dispose(); throw new InvalidOperationException("抓屏要的内存不够"); }
            before = Win.SelectObject(Dc, bitmap);
            Bits = (byte*)bits;
        }

        public void Fill(Box part, uint color)
        {
            part = part.Cut(new Box(0, 0, W, H));
            for (int y = part.Y; y < part.Bottom; y++)
            {
                uint* row = (uint*)(Bits + (long)y * Stride);
                for (int x = part.X; x < part.Right; x++) row[x] = color;
            }
        }

        public void Dispose()
        {
            if (before != IntPtr.Zero) Win.SelectObject(Dc, before);
            if (bitmap != IntPtr.Zero) Win.DeleteObject(bitmap);
            if (Dc != IntPtr.Zero) Win.DeleteDC(Dc);
            before = bitmap = Dc = IntPtr.Zero;
            Bits = null;
            GC.SuppressFinalize(this);
        }

        ~Surface() { Dispose(); }
    }

    /// <summary>我们自己的状态条在哪里、系统肯不肯把它排除在画面外。</summary>
    static class Own
    {
        static readonly object gate = new object();
        static Box island;
        static bool excluded;

        public static void Place(Box where, bool hidden) { lock (gate) { island = where; excluded = hidden; } }
        public static Box Island { get { lock (gate) return island; } }
        /// <summary>有弹窗在等电脑主人选，这时不能替他把窗口收起来。</summary>
        public static volatile bool Asking;
        /// <summary>老系统排除不了，只能在抓到的图里涂掉。</summary>
        public static Box MustPaint { get { lock (gate) return excluded ? new Box() : island; } }
    }

    /// <summary>抓一块画面。留着上一张发出去的，用来比有没有变。不能几个线程一起用。</summary>
    sealed unsafe class Eye : IDisposable
    {
        const uint Unpainted = 0x00FD01FE;
        readonly Duplicate desk;
        readonly Peek peek;
        Surface now, last, small;
        Box lastRect;
        /// <summary>这次是系统现成给的，再问一次几乎不花力气。</summary>
        public bool Cheap { get; private set; }
        bool still;          // 显卡说没变，这次没有重新抓
        Box part, lastPart;  // 真正要的那块在图里的位置
        public Box Rect;     // 它在桌面上的位置
        public int Wide, High;
        readonly MemoryStream packed = new MemoryStream(400000);
        static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(one => one.FormatID == ImageFormat.Jpeg.Guid);

#if TESTS
        /// <summary>测试用：关掉某种抓法，看实际用的是哪种。</summary>
        public static bool NoDesk, NoPeek;
        public string How = "";
        public Peek Peeking { get { return peek; } }
#endif

        /// <summary>steady：要一直看着的，先试从显卡和系统直接拿；只抓一两张的不值得开。</summary>
        public Eye(bool steady = false)
        {
            if (!steady) return;
            desk = new Duplicate();
            peek = new Peek();
#if TESTS
            if (NoDesk) desk = null;
            if (NoPeek) peek = null;
#endif
        }

        [System.Diagnostics.Conditional("TESTS")]
        void Note(string how)
        {
#if TESTS
            How = how;
#endif
        }

        /// <summary>读回来之前先在显卡上缩到多大。显卡不会缩，或者还要在原图上涂东西，就不缩。</summary>
        void Size(Card card, Box box, int max, out int wide, out int high)
        {
            wide = box.W;
            high = box.H;
            if (max > 0 && card.Shrinks && Own.MustPaint.Empty) View.Fit(box.W, box.H, max, out wide, out high);
        }

        void Ready(int w, int h)
        {
            if (now != null && now.W == w && now.H == h) return;
            if (now != null) now.Dispose();
            now = null;
            now = new Surface(w, h);
        }

        /// <summary>
        /// 桌面上的一块，看到什么是什么。抓不到（多半是锁屏）返回 false。
        /// mayRest：没变就不用给像素，Changed 会说没变。max：反正要缩到这么大，能先缩就先缩。
        /// </summary>
        public bool Screen(Box box, bool mayRest = false, int max = 0)
        {
            still = false;
            if (peek != null) peek.Close();  // 不看那个窗口了，黄框也该跟着没
            Box cover = Own.MustPaint;
            Got got = desk == null ? Got.No : desk.Next(box);
            Cheap = got != Got.No;
#if TESTS
            if (got != Got.No) Speed.Card++;
#endif
            if (got == Got.Same && mayRest && cover.Empty && !lastPart.Empty && lastRect.Same(box))
            {
                still = true;
                Rect = box;
                return true;
            }
            Rect = box;
            if (got != Got.No)
            {
                int wide, high;
                Size(desk.Card, box, max, out wide, out high);
                Ready(wide, high);
                part = new Box(0, 0, wide, high);
                if (desk.Read(box, wide, high, now))
                {
                    Note(wide < box.W ? "显卡拿桌面，显卡缩" : "显卡拿桌面");
                    if (!cover.Empty) now.Fill(cover.Shift(-box.X, -box.Y), 0xFF8A8A8E);
                    return true;
                }
            }
            Ready(box.W, box.H);
            part = new Box(0, 0, box.W, box.H);
            if (!Blit(box)) return false;
            Note("BitBlt");
            if (!cover.Empty) now.Fill(cover.Shift(-box.X, -box.Y), 0xFF8A8A8E);
            return true;
        }

        bool Blit(Box box)
        {
            IntPtr screen = Win.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return false;
            bool ok;
            try { ok = Win.BitBlt(now.Dc, 0, 0, box.W, box.H, screen, box.X, box.Y, 0x00CC0020); }
            finally { Win.ReleaseDC(IntPtr.Zero, screen); }
            Win.GdiFlush();
            return ok;
        }

        /// <summary>只要那个窗口自己的内容，被挡住也不会带进别的窗口。先问系统要现成的，没有就让窗口重画一份。</summary>
        public bool Window(IntPtr window, int max = 0)
        {
            Win.Edges outer;
            still = Cheap = false;
            if (!Win.IsWindow(window)) { if (peek != null) peek.Close(); throw new Wrong("窗口已经关了"); }
            if (peek != null && !Win.IsIconic(window))
            {
                Box bounds = Win.Bounds(window);
                Got got = peek.Next(window, bounds);
                Cheap = got != Got.No;
                if (got == Got.Same && !lastPart.Empty && lastRect.Same(bounds))
                {
                    still = true;
                    Rect = bounds;
                    return true;
                }
                if (got != Got.No)
                {
                    int wide, high;
                    Size(peek.Card, bounds, max, out wide, out high);
                    Ready(wide, high);
                    if (peek.Read(new Box(0, 0, bounds.W, bounds.H), wide, high, now))
                    {
                        Note(wide < bounds.W ? "窗口抓取，显卡缩" : "窗口抓取");
                        part = new Box(0, 0, wide, high);
                        Rect = bounds;
                        return true;
                    }
                }
            }
            if (Win.IsIconic(window) || Win.IsHungAppWindow(window) || !Win.GetWindowRect(window, out outer) || outer.Box.Empty) return false;  // 卡住的窗口会把我们也拖住
            Box all = outer.Box, seen = Win.Bounds(window).Cut(all);
            if (seen.Empty) return false;
            Ready(all.W, all.H);
            // 老程序在高缩放比例的屏幕上可能按原来的小尺寸画，先涂个底色，看它画到了哪里
            int dpi, monitor, other;
            if (Win.GetDpiForMonitor(Win.MonitorFromWindow(window, 2), 0, out monitor, out other) != 0) monitor = 96;
            try { dpi = Win.GetDpiForWindow(window); }
            catch (EntryPointNotFoundException) { dpi = monitor; }
            bool maybeSmall = dpi > 0 && dpi < monitor;
            if (maybeSmall) now.Fill(new Box(0, 0, all.W, all.H), Unpainted);
            bool ok = Win.PrintWindow(window, now.Dc, 2) || Win.PrintWindow(window, now.Dc, 0);
            Win.GdiFlush();
            if (!ok) return false;
            part = new Box(seen.X - all.X, seen.Y - all.Y, seen.W, seen.H);
            if (maybeSmall && Untouched(all.W * dpi / monitor + 2, all.H * dpi / monitor + 2)) part = new Box(part.X * dpi / monitor, part.Y * dpi / monitor, Math.Max(1, part.W * dpi / monitor), Math.Max(1, part.H * dpi / monitor));
            Rect = seen;
            Note("PrintWindow");
            return true;
        }

        bool Untouched(int fromX, int fromY)
        {
            for (int y = 0; y < now.H; y += 7)
                for (int x = y < fromY ? fromX : 0; x < now.W; x += 7)
                    if ((((uint*)(now.Bits + (long)y * now.Stride))[x] & 0xFFFFFF) != Unpainted) return false;
            return true;
        }

        /// <summary>在抓到的图里只要其中一块（找到目标之后用）。</summary>
        public void Narrow(Box desktop)
        {
            Box inside = desktop.Cut(Rect);
            part = new Box(part.X + inside.X - Rect.X, part.Y + inside.Y - Rect.Y, inside.W, inside.H);
            Rect = inside;
        }

        byte* Start(Surface image, Box where, int y) { return image.Bits + (long)(where.Y + y) * image.Stride + where.X * 4; }

        public Gray Look() { return Gray.From(Start(now, part, 0), now.Stride, part.W, part.H); }

        /// <summary>和留下的那张一不一样。</summary>
        public bool Changed()
        {
            if (still) return false;
            if (last == null || lastPart.W != part.W || lastPart.H != part.H) return true;
            for (int y = 0; y < part.H; y++)
                if (Win.memcmp(Start(now, part, y), Start(last, lastPart, y), (UIntPtr)(uint)(part.W * 4)) != 0) return true;
            return false;
        }

        /// <summary>有多少像素和留下的那张不一样，数到 enough 就停。</summary>
        public int Different(int enough)
        {
            if (last == null || lastPart.W != part.W || lastPart.H != part.H) return enough;
            int count = 0;
            for (int y = 0; y < part.H && count < enough; y++)
            {
                uint* a = (uint*)Start(now, part, y);
                uint* b = (uint*)Start(last, lastPart, y);
                for (int x = 0; x < part.W; x++) if (((a[x] ^ b[x]) & 0xF8F8F8) != 0) count++;
            }
            return count;
        }

        /// <summary>这一张留下来，下次和它比。</summary>
        public void Remember()
        {
            Surface free = last;
            last = now;
            lastPart = part;
            lastRect = Rect;
            now = free;
        }

        public void Forget() { lastPart = new Box(); }

        /// <summary>缩到长边不超过 max，压成 JPEG。返回的流下次还要用，别留着。</summary>
        public MemoryStream Pack(int max, int quality)
        {
            int stride;
            byte* from = Shrunk(max, out stride);
            packed.SetLength(0);
            using (var image = new System.Drawing.Bitmap(Wide, High, stride, PixelFormat.Format32bppRgb, (IntPtr)from))
            using (var how = new EncoderParameters(1))
            {
                how.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                image.Save(packed, Jpeg, how);
            }
            return packed;
        }

        byte* Shrunk(int max, out int stride)
        {
            View.Fit(part.W, part.H, max, out Wide, out High);
            stride = now.Stride;
            if (Wide == part.W && High == part.H) return Start(now, part, 0);
            if (small == null || small.W != Wide || small.H != High)
            {
                if (small != null) small.Dispose();
                small = null;
                small = new Surface(Wide, High);
            }
            Shrink.Do(Start(now, part, 0), stride, part.W, part.H, small.Bits, small.Stride, Wide, High);
            stride = small.Stride;
            return small.Bits;
        }

        /// <summary>给单张截图用：原样拿出像素（可以先缩小）。</summary>
        public byte[] Pixels(int max)
        {
            int stride;
            byte* from = Shrunk(max, out stride);
            var all = new byte[Wide * 4 * High];
            for (int y = 0; y < High; y++) Marshal.Copy((IntPtr)(from + (long)y * stride), all, y * Wide * 4, Wide * 4);
            return all;
        }

        public void Dispose()
        {
            foreach (Surface one in new[] { now, last, small }) if (one != null) one.Dispose();
            now = last = small = null;
            if (desk != null) desk.Dispose();
            if (peek != null) peek.Dispose();
        }
    }

    static unsafe class Shrink
    {
        /// <summary>缩小。差两倍以上时先按方块平均，再插值，小字不会缺笔画。</summary>
        public static void Do(byte* from, int fromStride, int w, int h, byte* to, int toStride, int wide, int high)
        {
            int twice = 1;
            while (w / (twice * 2) >= wide && h / (twice * 2) >= high) twice *= 2;
            int halfW = w / twice, halfH = h / twice;
            var left = new int[wide];
            var part = new uint[wide];
            for (int x = 0; x < wide; x++)
            {
                double at = halfW == 1 ? 0 : Math.Max(0, Math.Min(halfW - 1.001, (x + 0.5) * halfW / wide - 0.5));
                left[x] = (int)at;
                part[x] = (uint)((at - left[x]) * 256);
            }
            // 每个原图行先横着缩好，相邻两行再混起来。原图行常常会用到两次，缩一次就够
            uint[] rowA = new uint[wide], rowB = new uint[wide], line = twice > 1 ? new uint[halfW] : null;
            int haveA = -1, haveB = -1;
            for (int y = 0; y < high; y++)
            {
                double at = halfH == 1 ? 0 : Math.Max(0, Math.Min(halfH - 1.001, (y + 0.5) * halfH / high - 0.5));
                int top = (int)at, below = Math.Min(halfH - 1, top + 1);
                uint down = (uint)((at - top) * 256), up = 256 - down;
                if (top == haveB) { uint[] swap = rowA; rowA = rowB; rowB = swap; haveA = haveB; haveB = -1; }
                if (haveA != top) { Across(from, fromStride, top, twice, halfW, line, left, part, rowA); haveA = top; }
                if (haveB != below) { Across(from, fromStride, below, twice, halfW, line, left, part, rowB); haveB = below; }
                uint* output = (uint*)(to + (long)y * toStride);
                fixed (uint* a = rowA, b = rowB)
                    for (int x = 0; x < wide; x++)
                    {
                        uint p = a[x], q = b[x];
                        output[x] = ((((p & 0xFF00FF) * up + (q & 0xFF00FF) * down) >> 8) & 0xFF00FF) | ((((p & 0xFF00) * up + (q & 0xFF00) * down) >> 8) & 0xFF00);
                    }
            }
        }

        static void Across(byte* from, int stride, int y, int twice, int halfW, uint[] line, int[] left, uint[] part, uint[] to)
        {
            int wide = to.Length;
            fixed (uint* halved = line)
            {
                uint* row = (uint*)(from + (long)y * twice * stride);
                if (twice > 1)
                {
                    uint count = (uint)(twice * twice);
                    int words = stride / 4;
                    for (int x = 0; x < halfW; x++)
                    {
                        uint red = 0, green = 0, blue = 0;
                        for (int j = 0; j < twice; j++)
                        {
                            uint* p = row + j * words + x * twice;
                            for (int i = 0; i < twice; i++) { uint c = p[i]; red += (c >> 16) & 255; green += (c >> 8) & 255; blue += c & 255; }
                        }
                        halved[x] = red / count << 16 | green / count << 8 | blue / count;
                    }
                    row = halved;
                }
                fixed (int* l = left)
                fixed (uint* r = part, output = to)
                    for (int x = 0; x < wide; x++)
                    {
                        uint b = r[x], a = 256 - b, p = row[l[x]], q = b == 0 ? p : row[l[x] + 1];
                        output[x] = ((((p & 0xFF00FF) * a + (q & 0xFF00FF) * b) >> 8) & 0xFF00FF) | ((((p & 0xFF00) * a + (q & 0xFF00) * b) >> 8) & 0xFF00);
                    }
            }
        }
    }
}
