// 让系统把一个窗口的画面直接送过来（Windows.Graphics.Capture，Windows 10 2004 起）。
// 只有那个窗口自己的内容，被挡住也不会带进别的窗口；比让窗口重画一遍（PrintWindow）快得多。
// 用不了就返回 No，由 Capture.cs 退回 PrintWindow。接口按函数表里的位置来叫，不用装任何运行库。
using System;
using System.Runtime.InteropServices;

namespace FoxranAssist
{
    sealed class Peek : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Size { public int W, H; }

        [DllImport("combase.dll")] static extern int RoInitialize(int kind);
        [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string text, int length, out IntPtr made);
        [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr text);
        [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr name, ref Guid id, out IntPtr factory);
        [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr made);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ForWindowFn(IntPtr self, IntPtr window, ref Guid id, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SizeFn(IntPtr self, out Size size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PoolFn(IntPtr self, IntPtr device, int format, int count, Size size, out IntPtr pool);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AgainFn(IntPtr self, IntPtr device, int format, int count, Size size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SessionFn(IntPtr self, IntPtr item, out IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DoFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PutFn(IntPtr self, byte value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AskFn(IntPtr self, out byte value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int InsideFn(IntPtr self, ref Guid id, out IntPtr texture);

        const int Format = 87, Buffers = 2;
        readonly Retry retry = new Retry();
        readonly Beat beat = new Beat();
        Card card;
        IntPtr window, wrapped, pool, session;
        Com.GetFn next;
        Size size;
        bool filled;
        int odd;

        public Card Card { get { return card; } }
        /// <summary>系统的黄框关掉了没有。Windows 11 才关得掉，关不掉就留着。</summary>
        public bool Borderless { get; private set; }

        /// <summary>看看窗口有没有新画面，最多等 wait 毫秒。box 是窗口现在看得见的范围，大小对不上就不用。</summary>
        public Got Next(IntPtr wanted, Box box, int wait)
        {
            if (session == IntPtr.Zero || window != wanted)
            {
                if (window != wanted) odd = 0;
                if (!retry.Ready) return Got.No;
                Close();
                if (!Open(wanted)) { Close(); retry.Fail(); return Got.No; }
            }
            bool fresh = false;
            for (double left = wait; ; left -= 2)
            {
                for (IntPtr frame; next(pool, out frame) >= 0 && frame != IntPtr.Zero; )
                {
                    // 攒着的都取出来，只留最新的
                    bool resized, ok = Take(frame, out resized);
                    Shut(frame);
                    if (!ok) { Close(); retry.Fail(); return Got.No; }
                    if (resized) { filled = false; return Got.No; }  // 正在改大小，等下一张
                    fresh = true;
                }
                if (fresh || left <= 0 || !filled) break;
                beat.Wait(2, never);
            }
            if (!filled) return Got.No;
            if (Math.Abs(size.W - box.W) > 0 || Math.Abs(size.H - box.H) > 0)
            {
                // 刚改大小时会差一下；一直对不上的（少数自己画边框的窗口）就不用这个办法了
                if (++odd > 60) { Close(); retry.Fail(true); }
                return Got.No;
            }
            odd = 0;
            return fresh ? Got.New : Got.Same;
        }
        static readonly System.Threading.ManualResetEvent never = new System.Threading.ManualResetEvent(false);

        public bool Read(Box part, int wide, int high, Surface to)
        {
            if (card.Read(part, wide, high, to)) { retry.Good(); return true; }
            Close();
            retry.Fail();
            return false;
        }

        bool Take(IntPtr frame, out bool resized)
        {
            Size now;
            resized = false;
            if (Com.Slot<SizeFn>(frame, 8)(frame, out now) < 0) return false;
            if (now.W != size.W || now.H != size.H)
            {
                resized = true;
                if (now.W < 1 || now.H < 1) return true;
                size = now;
                return Com.Slot<AgainFn>(pool, 6)(pool, wrapped, Format, Buffers, size) >= 0;
            }
            IntPtr surface, access = IntPtr.Zero, texture = IntPtr.Zero;
            if (Com.Slot<Com.GetFn>(frame, 6)(frame, out surface) < 0) return false;
            try
            {
                access = Com.As(surface, "a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
                var id = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                if (access == IntPtr.Zero || Com.Slot<InsideFn>(access, 3)(access, ref id, out texture) < 0) return false;
                return filled = card.Keep(texture, size.W, size.H);
            }
            finally { Com.Free(ref texture); Com.Free(ref access); Com.Free(ref surface); }
        }

        static IntPtr Factory(string name, string id)
        {
            IntPtr text, factory;
            var wanted = new Guid(id);
            if (WindowsCreateString(name, name.Length, out text) < 0) return IntPtr.Zero;
            try { return RoGetActivationFactory(text, ref wanted, out factory) >= 0 ? factory : IntPtr.Zero; }
            finally { WindowsDeleteString(text); }
        }

        bool Open(IntPtr wanted)
        {
            window = wanted;
            if (Win.Build < 19041) return false;  // 再早的去不掉画面里的鼠标，和别的画面不一致
            IntPtr inside = IntPtr.Zero, makers = IntPtr.Zero, item = IntPtr.Zero, plain = IntPtr.Zero, some = IntPtr.Zero, cursor = IntPtr.Zero, border = IntPtr.Zero;
            try
            {
                RoInitialize(1);  // 已经初始化过就算了
                inside = Factory("Windows.Graphics.Capture.GraphicsCaptureItem", "3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
                makers = Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", "589b103f-6bbc-5df5-a991-02e28b3b66d5");
                if (inside == IntPtr.Zero || makers == IntPtr.Zero) return false;
                var id = new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
                if (Com.Slot<ForWindowFn>(inside, 3)(inside, window, ref id, out item) < 0 || item == IntPtr.Zero) return false;  // 这个窗口不让抓
                if (Com.Slot<SizeFn>(item, 7)(item, out size) < 0 || size.W < 1 || size.H < 1) return false;
                card = Card.Open(IntPtr.Zero);
                if (card == null) return false;
                plain = Com.As(card.Device, "54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                if (CreateDirect3D11DeviceFromDXGIDevice(plain, out some) < 0) return false;
                wrapped = Com.As(some, "a37624ab-8d5f-4650-9d3e-9eae3d9bc670");
                if (wrapped == IntPtr.Zero || Com.Slot<PoolFn>(makers, 6)(makers, wrapped, Format, Buffers, size, out pool) < 0) return false;
                if (Com.Slot<SessionFn>(pool, 10)(pool, item, out session) < 0) { session = IntPtr.Zero; return false; }
                cursor = Com.As(session, "2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
                if (cursor == IntPtr.Zero || Com.Slot<PutFn>(cursor, 7)(cursor, 0) < 0) return false;
                border = Com.As(session, "f2cdd966-22ae-5ea1-9596-3a289344c3be");
                byte still;
                Borderless = border != IntPtr.Zero && Com.Slot<PutFn>(border, 7)(border, 0) >= 0 && Com.Slot<AskFn>(border, 6)(border, out still) >= 0 && still == 0;
                next = Com.Slot<Com.GetFn>(pool, 7);
                return Com.Slot<DoFn>(session, 6)(session) >= 0;
            }
            catch (DllNotFoundException) { retry.Fail(true); return false; }
            catch (EntryPointNotFoundException) { retry.Fail(true); return false; }
            finally { foreach (IntPtr one in new[] { inside, makers, item, plain, some, cursor, border }) if (one != IntPtr.Zero) Marshal.Release(one); }
        }

        /// <summary>系统的东西要先说“用完了”再放手，不然黄框和抓取会拖到以后才停。</summary>
        static void Shut(IntPtr thing)
        {
            if (thing == IntPtr.Zero) return;
            IntPtr closer = Com.As(thing, "30d5a829-7fa4-4026-83bb-d75bae4ea99e");
            if (closer != IntPtr.Zero) Com.Slot<DoFn>(closer, 6)(closer);
            Com.Free(ref closer);
            Marshal.Release(thing);
        }

        public void Close()
        {
            Shut(session);
            Shut(pool);
            session = pool = IntPtr.Zero;
            Com.Free(ref wrapped);
            if (card != null) card.Dispose();
            card = null;
            filled = Borderless = false;
        }

        public void Dispose() { Close(); beat.Dispose(); }
    }
}
