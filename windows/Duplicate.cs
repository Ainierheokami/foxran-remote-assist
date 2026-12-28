// 从显卡直接拿桌面（Desktop Duplication）：不用等系统合成，画面没变时几乎不花力气。
// 有的机器用不了（转过的屏幕、双显卡笔记本、虚拟机），那就返回 No，由 Capture.cs 退回 BitBlt。
using System;
using System.Runtime.InteropServices;

namespace FoxranAssist
{
    sealed class Duplicate : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OutputDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public Win.Edges Where; public int Attached, Rotation; public IntPtr Monitor; }
        [StructLayout(LayoutKind.Sequential)]
        struct FrameInfo { public long Presented, MouseMoved; public int Frames, Coalesced, Masked, X, Y, Visible, Metadata, Shape; }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EachFn(IntPtr self, int index, out IntPtr found);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DescFn(IntPtr self, out OutputDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AcquireFn(IntPtr self, int wait, out FrameInfo info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReleaseFn(IntPtr self);

        IntPtr copier;
        AcquireFn acquire;
        ReleaseFn release;
        Box screen;
        bool filled;
        readonly Retry retry = new Retry();

        public Card Card { get; private set; }

        /// <summary>看看这块地方有没有新画面，最多等 wait 毫秒。Same 和 New 之后都可以用 Read 读。</summary>
        public Got Next(Box box, int wait)
        {
            if (copier == IntPtr.Zero || !box.Cut(screen).Same(box))
            {
                if (!retry.Ready) return Got.No;
                Close();
                if (!Open(box)) { retry.Fail(); return Got.No; }
            }
            FrameInfo info;
            IntPtr resource;
            int result = acquire(copier, filled ? wait : 200, out info, out resource);
            if (result == unchecked((int)0x887A0027)) return filled ? Got.Same : Got.No;  // 等不到新的，就是没变
            if (result < 0) { Close(); retry.Fail(); return Got.No; }  // 换了分辨率、锁屏、别的程序全屏：这次先退回，过会儿重新开
#if TESTS
            Speed.Composed += info.Frames;
#endif
            bool fresh = info.Presented != 0 || !filled;  // 只是鼠标动了的不算
            if (fresh)
            {
                IntPtr texture = Com.As(resource, "6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                filled = texture != IntPtr.Zero && Card.Keep(texture, screen.W, screen.H);
                Com.Free(ref texture);
            }
            Marshal.Release(resource);
            release(copier);
            if (!filled) { Close(); retry.Fail(); return Got.No; }
            return fresh ? Got.New : Got.Same;
        }

        public bool Read(Box box, int wide, int high, Surface to)
        {
            if (Card.Read(box.Shift(-screen.X, -screen.Y), wide, high, to)) { retry.Good(); return true; }
            Close();
            retry.Fail();
            return false;
        }

        bool Open(Box box)
        {
            IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero;
            try
            {
                var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                if (CreateDXGIFactory1(ref id, out factory) < 0) return false;
                for (int i = 0; Com.Slot<EachFn>(factory, 12)(factory, i, out adapter) >= 0; i++, Com.Free(ref adapter))
                    for (int j = 0; Com.Slot<EachFn>(adapter, 7)(adapter, j, out output) >= 0; j++, Com.Free(ref output))
                    {
                        OutputDesc desc;
                        if (Com.Slot<DescFn>(output, 7)(output, out desc) < 0 || !box.Cut(desc.Where.Box).Same(box)) continue;
                        return desc.Rotation <= 1 && Start(adapter, output, desc.Where.Box);
                    }
                return false;  // 跨了两块屏幕
            }
            catch (DllNotFoundException) { retry.Fail(true); return false; }
            catch (EntryPointNotFoundException) { retry.Fail(true); return false; }
            finally { Com.Free(ref output); Com.Free(ref adapter); Com.Free(ref factory); }
        }

        bool Start(IntPtr adapter, IntPtr output, Box where)
        {
            Card = Card.Open(adapter);
            IntPtr better = Com.As(output, "00cddea8-939b-4b83-a340-a685226666cc");
            int made = Card == null || better == IntPtr.Zero ? -1 : Com.Slot<DuplicateFn>(better, 22)(better, Card.Device, out copier);
            Com.Free(ref better);
            if (made < 0) { copier = IntPtr.Zero; Close(); return false; }
            acquire = Com.Slot<AcquireFn>(copier, 8);
            release = Com.Slot<ReleaseFn>(copier, 14);
            screen = where;
            filled = false;
            return true;
        }

        void Close()
        {
            Com.Free(ref copier);
            if (Card != null) Card.Dispose();
            Card = null;
            filled = false;
        }

        public void Dispose() { Close(); }
    }
}
