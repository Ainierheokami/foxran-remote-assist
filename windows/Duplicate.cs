// 从显卡直接拿桌面（Desktop Duplication）：不用等系统合成，画面没变时几乎不花力气。
// 有的机器用不了（转过的屏幕、双显卡笔记本、虚拟机），那就返回 No，由 Capture.cs 退回 BitBlt。
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FoxranAssist
{
    sealed unsafe class Duplicate : IDisposable
    {
        public enum Got { No, Same, New }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OutputDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public Win.Edges Where; public int Attached, Rotation; public IntPtr Monitor; }
        [StructLayout(LayoutKind.Sequential)]
        struct FrameInfo { public long Presented, MouseMoved; public int Frames, Coalesced, Masked, X, Y, Visible, Metadata, Shape; }
        [StructLayout(LayoutKind.Sequential)]
        struct TextureDesc { public int Width, Height, Mips, Array, Format, Samples, Quality, Usage, Bind, Cpu, Misc; }
        [StructLayout(LayoutKind.Sequential)]
        struct Mapped { public IntPtr Data; public int Row, Depth; }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int kind, IntPtr software, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);

        // COM 接口按函数表里的位置来叫，省得把整套接口都声明一遍
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EachFn(IntPtr self, int index, out IntPtr found);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DescFn(IntPtr self, out OutputDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AcquireFn(IntPtr self, int wait, out FrameInfo info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int TextureFn(IntPtr self, ref TextureDesc desc, IntPtr data, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyFn(IntPtr self, IntPtr to, IntPtr from);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr resource, int part, int how, int flags, out Mapped mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr resource, int part);

        static T Slot<T>(IntPtr thing, int index) where T : class
        {
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(thing), index * IntPtr.Size), typeof(T));
        }

        static void Free(ref IntPtr thing) { if (thing != IntPtr.Zero) Marshal.Release(thing); thing = IntPtr.Zero; }

        IntPtr device, context, copier, staging;
        AcquireFn acquire;
        ReleaseFn release;
        CopyFn copy;
        MapFn map;
        UnmapFn unmap;
        Box screen;
        bool filled;
        int failures;
        long retryAt;
        static readonly Stopwatch clock = Stopwatch.StartNew();

        /// <summary>看看这块地方有没有新画面。Same 和 New 之后都可以用 Read 读。</summary>
        public Got Next(Box box)
        {
            if (copier == IntPtr.Zero || box.Cut(screen).Same(box) == false)
            {
                if (failures >= 5 || clock.ElapsedMilliseconds < retryAt) return Got.No;
                Close();
                if (!Open(box)) { Fail(); return Got.No; }
            }
            FrameInfo info;
            IntPtr resource;
            int result = acquire(copier, filled ? 0 : 200, out info, out resource);
            if (result == unchecked((int)0x887A0027)) return filled ? Got.Same : Got.No;  // 等不到新的，就是没变
            if (result < 0) { Close(); Fail(); return Got.No; }  // 换了分辨率、锁屏、别的程序全屏：这次先退回，过会儿重新开
            bool fresh = info.Presented != 0 || !filled;  // 只是鼠标动了的不算
            if (fresh)
            {
                IntPtr texture;
                var id = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                if (Marshal.QueryInterface(resource, ref id, out texture) == 0) { copy(context, staging, texture); Marshal.Release(texture); filled = true; }
            }
            Marshal.Release(resource);
            release(copier);
            if (filled) failures = 0;
            return !filled ? Got.No : fresh ? Got.New : Got.Same;
        }

        void Fail() { failures++; retryAt = clock.ElapsedMilliseconds + 1500; }

        public bool Read(Box box, Surface to)
        {
            Mapped mapped;
            if (map(context, staging, 0, 1, 0, out mapped) < 0) { Close(); Fail(); return false; }
            byte* from = (byte*)mapped.Data + (long)(box.Y - screen.Y) * mapped.Row + (box.X - screen.X) * 4;
            for (int y = 0; y < box.H; y++) Win.memcpy(to.Bits + (long)y * to.Stride, from + (long)y * mapped.Row, (UIntPtr)(uint)(box.W * 4));
            unmap(context, staging, 0);
            return true;
        }

        bool Open(Box box)
        {
            IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero;
            try
            {
                var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                if (CreateDXGIFactory1(ref id, out factory) < 0) return false;
                for (int i = 0; Slot<EachFn>(factory, 12)(factory, i, out adapter) >= 0; i++, Free(ref adapter))
                    for (int j = 0; Slot<EachFn>(adapter, 7)(adapter, j, out output) >= 0; j++, Free(ref output))
                    {
                        OutputDesc desc;
                        if (Slot<DescFn>(output, 7)(output, out desc) < 0 || !box.Cut(desc.Where.Box).Same(box)) continue;
                        return desc.Rotation <= 1 && Start(adapter, output, desc.Where.Box);
                    }
                return false;  // 跨了两块屏幕
            }
            catch (DllNotFoundException) { failures = 99; return false; }
            catch (EntryPointNotFoundException) { failures = 99; return false; }
            finally { Free(ref output); Free(ref adapter); Free(ref factory); }
        }

        bool Start(IntPtr adapter, IntPtr output, Box where)
        {
            int level;
            if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, out level, out context) < 0) return false;
            IntPtr better;
            var id = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
            if (Marshal.QueryInterface(output, ref id, out better) < 0) { Close(); return false; }
            int made = Slot<DuplicateFn>(better, 22)(better, device, out copier);
            Marshal.Release(better);
            var desc = new TextureDesc { Width = where.W, Height = where.H, Mips = 1, Array = 1, Format = 87, Samples = 1, Usage = 3, Cpu = 0x20000 };
            if (made < 0 || Slot<TextureFn>(device, 5)(device, ref desc, IntPtr.Zero, out staging) < 0) { Close(); return false; }
            acquire = Slot<AcquireFn>(copier, 8);
            release = Slot<ReleaseFn>(copier, 14);
            map = Slot<MapFn>(context, 14);
            unmap = Slot<UnmapFn>(context, 15);
            copy = Slot<CopyFn>(context, 47);
            screen = where;
            filled = false;
            return true;
        }

        void Close()
        {
            Free(ref copier);
            Free(ref staging);
            Free(ref context);
            Free(ref device);
            filled = false;
        }

        public void Dispose() { Close(); }
    }
}
