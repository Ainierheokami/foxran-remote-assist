// 用显卡干活：把抓来的画面留在显卡里，先缩小，只把缩好的小图读回来。
// 接口按函数表里的位置来叫（和 Duplicate.cs 一样），不用装任何运行库。哪一步不行就返回 false，由调用的地方退回普通办法。
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FoxranAssist
{
    /// <summary>按位置叫 COM 接口里的函数。</summary>
    static class Com
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetFn(IntPtr self, out IntPtr made);

        public static T Slot<T>(IntPtr thing, int index) where T : class
        {
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(thing), index * IntPtr.Size), typeof(T));
        }

        /// <summary>换成另一个接口，没有就是空。</summary>
        public static IntPtr As(IntPtr thing, string id)
        {
            var wanted = new Guid(id);
            IntPtr found;
            return thing != IntPtr.Zero && Marshal.QueryInterface(thing, ref wanted, out found) >= 0 ? found : IntPtr.Zero;
        }

        public static void Free(ref IntPtr thing) { if (thing != IntPtr.Zero) Marshal.Release(thing); thing = IntPtr.Zero; }
    }

    sealed unsafe class Card : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct TextureDesc { public int Width, Height, Mips, Array, Format, Samples, Quality, Usage, Bind, Cpu, Misc; }
        [StructLayout(LayoutKind.Sequential)]
        struct BufferDesc { public int Bytes, Usage, Bind, Cpu, Misc, Stride; }
        [StructLayout(LayoutKind.Sequential)]
        struct Mapped { public IntPtr Data; public int Row, Depth; }
        [StructLayout(LayoutKind.Sequential)]
        struct Region { public int Left, Top, Front, Right, Bottom, Back; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct AdapterDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name; public int Vendor, Device, SubSys, Revision; public UIntPtr Video, System, Shared; public long Luid; }
        /// <summary>给显卡程序的参数，顺序和下面 Source 里的一致。</summary>
        [StructLayout(LayoutKind.Sequential)]
        struct Plan { public int X, Y, HalfW, HalfH, Wide, High, Twice, None; }

        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int kind, IntPtr software, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)] static extern int D3DCompile(byte[] source, UIntPtr size, string name, IntPtr defines, IntPtr include, string entry, string target, int flags, int more, out IntPtr code, out IntPtr errors);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DescFn(IntPtr self, out AdapterDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int TextureFn(IntPtr self, ref TextureDesc desc, IntPtr data, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int BufferFn(IntPtr self, ref BufferDesc desc, IntPtr data, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ViewFn(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ShaderFn(IntPtr self, IntPtr code, UIntPtr size, IntPtr linkage, out IntPtr made);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyFn(IntPtr self, IntPtr to, int part, int x, int y, int z, IntPtr from, int fromPart, ref Region region);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UpdateFn(IntPtr self, IntPtr to, int part, IntPtr region, ref Plan data, int row, int depth);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr resource, int part, int how, int flags, out Mapped mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr resource, int part);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UseFn(IntPtr self, IntPtr shader, IntPtr classes, int count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetFn(IntPtr self, int first, int count, ref IntPtr one);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetOutFn(IntPtr self, int first, int count, ref IntPtr one, IntPtr counts);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void RunFn(IntPtr self, int x, int y, int z);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr CodeFn(IntPtr self);

        // 和 Shrink.Do 是同一套算法：差两倍以上先按方块平均，再插值。写出来的四个字节正好是蓝绿红空
        const string Source = @"
Texture2D<float4> from : register(t0);
RWTexture2D<unorm float4> to : register(u0);
cbuffer plan : register(b0) { int2 corner; int2 half_; int2 size; int twice; int none; };
float3 One(int2 at)
{
    at = corner + min(at, half_ - 1) * twice;
    float3 sum = 0;
    for (int y = 0; y < twice; y++) for (int x = 0; x < twice; x++) sum += from.Load(int3(at + int2(x, y), 0)).rgb;
    return sum / (twice * twice);
}
[numthreads(16, 16, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (any((int2)id.xy >= size)) return;
    float2 at = clamp((id.xy + 0.5) * half_ / size - 0.5, 0, max(half_ - 1.001, 0));
    int2 left = (int2)at;
    float2 part = at - left;
    float3 color = lerp(lerp(One(left), One(left + int2(1, 0)), part.x), lerp(One(left + int2(0, 1)), One(left + int2(1, 1)), part.x), part.y);
    to[id.xy] = float4(color.b, color.g, color.r, 0);
}";
        static byte[] compiled;
        static readonly object compiling = new object();

        IntPtr device, context, shader, plan;
        IntPtr kept, keptView, target, targetView, small, whole;
        int smallW, smallH, wholeW, wholeH;
        bool direct;  // kept 能直接读，不用再倒一次手
        CopyFn copy;
        MapFn map;
        UnmapFn unmap;

        public IntPtr Device { get { return device; } }
        public string Name = "";
        /// <summary>真显卡。软件模拟的缩小比我们自己算还慢，不划算。</summary>
        public bool Real { get; private set; }
        /// <summary>能在显卡上缩小。</summary>
        public bool Shrinks { get { return shader != IntPtr.Zero; } }
        public int KeptW, KeptH;
#if TESTS
        /// <summary>测试用：null 按真显卡来，true 软件模拟的也硬用，false 不用；Broken 装成显卡掉了。</summary>
        public static bool? Force;
        public static bool Broken;
        public static int Shrunk;
#endif

        /// <summary>adapter 是空的就用系统默认那块。</summary>
        public static Card Open(IntPtr adapter)
        {
            var card = new Card();
            try { if (card.Start(adapter)) return card; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            card.Dispose();
            return null;
        }

        bool Start(IntPtr adapter)
        {
            int level;
            if (D3D11CreateDevice(adapter, adapter == IntPtr.Zero ? 1 : 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context) < 0) return false;
            Describe();
            copy = Com.Slot<CopyFn>(context, 46);
            map = Com.Slot<MapFn>(context, 14);
            unmap = Com.Slot<UnmapFn>(context, 15);
            bool want = Real;
#if TESTS
            if (Force.HasValue) want = Force.Value;
#endif
            if (want && level >= 0xB000) Prepare();
            return true;
        }

        void Describe()
        {
            IntPtr one = Com.As(device, "54ec77fa-1377-44e6-8c32-88fd5f44c84c"), adapter = IntPtr.Zero;
            AdapterDesc desc;
            if (one != IntPtr.Zero && Com.Slot<Com.GetFn>(one, 7)(one, out adapter) >= 0 && Com.Slot<DescFn>(adapter, 8)(adapter, out desc) >= 0)
            {
                Name = desc.Name;
                Real = !(desc.Vendor == 0x1414 && desc.Device == 0x8C);
            }
            Com.Free(ref adapter);
            Com.Free(ref one);
        }

        /// <summary>编好缩小用的那段。编不了就不在显卡上缩。</summary>
        void Prepare()
        {
            byte[] code = Compile();
            if (code == null) return;
            var desc = new BufferDesc { Bytes = sizeof(Plan), Bind = 4 };
            fixed (byte* at = code)
                if (Com.Slot<ShaderFn>(device, 18)(device, (IntPtr)at, (UIntPtr)(uint)code.Length, IntPtr.Zero, out shader) < 0) { shader = IntPtr.Zero; return; }
            if (Com.Slot<BufferFn>(device, 3)(device, ref desc, IntPtr.Zero, out plan) < 0) { plan = IntPtr.Zero; Com.Free(ref shader); }
        }

        static byte[] Compile()
        {
            lock (compiling)
            {
                if (compiled != null) return compiled.Length > 0 ? compiled : null;
                compiled = new byte[0];
                IntPtr code = IntPtr.Zero, errors = IntPtr.Zero;
                try
                {
                    byte[] text = Encoding.ASCII.GetBytes(Source);
                    if (D3DCompile(text, (UIntPtr)(uint)text.Length, null, IntPtr.Zero, IntPtr.Zero, "main", "cs_5_0", 1 << 15, 0, out code, out errors) >= 0)
                    {
                        var made = new byte[(int)Com.Slot<CodeFn>(code, 4)(code)];
                        Marshal.Copy(Com.Slot<CodeFn>(code, 3)(code), made, 0, made.Length);
                        compiled = made;
                    }
#if TESTS
                    else Console.WriteLine("显卡程序编不过：" + Marshal.PtrToStringAnsi(Com.Slot<CodeFn>(errors, 3)(errors)));
#endif
                }
                catch (DllNotFoundException) { }  // 很老的系统没有编译器
                catch (EntryPointNotFoundException) { }
                finally { Com.Free(ref code); Com.Free(ref errors); }
                return compiled.Length > 0 ? compiled : null;
            }
        }

        bool Texture(int w, int h, int format, int usage, int bind, int cpu, out IntPtr made)
        {
            var desc = new TextureDesc { Width = w, Height = h, Mips = 1, Array = 1, Format = format, Samples = 1, Usage = usage, Bind = bind, Cpu = cpu };
            if (Com.Slot<TextureFn>(device, 5)(device, ref desc, IntPtr.Zero, out made) >= 0) return true;
            made = IntPtr.Zero;
            return false;
        }

        /// <summary>把抓到的那张留一份，原来的好马上还给系统。</summary>
        public bool Keep(IntPtr texture, int w, int h)
        {
            if (kept == IntPtr.Zero || KeptW != w || KeptH != h)
            {
                Com.Free(ref keptView);
                Com.Free(ref kept);
                direct = !Shrinks;
                if (!(direct ? Texture(w, h, 87, 3, 0, 0x20000, out kept) : Texture(w, h, 87, 0, 8, 0, out kept))) return false;
                if (!direct && Com.Slot<ViewFn>(device, 7)(device, kept, IntPtr.Zero, out keptView) < 0) { keptView = IntPtr.Zero; Com.Free(ref kept); return false; }
                KeptW = w;
                KeptH = h;
            }
            var all = new Region { Right = w, Bottom = h, Back = 1 };
            copy(context, kept, 0, 0, 0, 0, texture, 0, ref all);
            return true;
        }

        /// <summary>读出 part 那块，缩成 wide×high。缩不了的（没有显卡程序）只能原样读。</summary>
        public bool Read(Box part, int wide, int high, Surface to)
        {
            if (kept == IntPtr.Zero || part.X < 0 || part.Y < 0 || part.Right > KeptW || part.Bottom > KeptH) return false;
            if (direct) return part.W == wide && part.H == high && Take(kept, part, to);
            if (part.W == wide && part.H == high)
            {
                if (whole == IntPtr.Zero || wholeW < wide || wholeH < high)
                {
                    Com.Free(ref whole);
                    if (!Texture(wide, high, 87, 3, 0, 0x20000, out whole)) return false;
                    wholeW = wide;
                    wholeH = high;
                }
                var region = new Region { Left = part.X, Top = part.Y, Right = part.Right, Bottom = part.Bottom, Back = 1 };
                copy(context, whole, 0, 0, 0, 0, kept, 0, ref region);
                return Take(whole, new Box(0, 0, wide, high), to);
            }
            return Shrink(part, wide, high) && Take(small, new Box(0, 0, wide, high), to);
        }

        bool Shrink(Box part, int wide, int high)
        {
            if (small == IntPtr.Zero || smallW != wide || smallH != high)
            {
                Com.Free(ref targetView);
                Com.Free(ref target);
                Com.Free(ref small);
                if (!Texture(wide, high, 28, 0, 0x80, 0, out target) || !Texture(wide, high, 28, 3, 0, 0x20000, out small)) return false;
                if (Com.Slot<ViewFn>(device, 8)(device, target, IntPtr.Zero, out targetView) < 0) { targetView = IntPtr.Zero; Com.Free(ref small); return false; }
                smallW = wide;
                smallH = high;
            }
            int twice = 1;
            while (part.W / (twice * 2) >= wide && part.H / (twice * 2) >= high) twice *= 2;
            var how = new Plan { X = part.X, Y = part.Y, HalfW = part.W / twice, HalfH = part.H / twice, Wide = wide, High = high, Twice = twice };
            Com.Slot<UpdateFn>(context, 48)(context, plan, 0, IntPtr.Zero, ref how, 0, 0);
            IntPtr none = IntPtr.Zero;
            var input = Com.Slot<SetFn>(context, 67);
            var output = Com.Slot<SetOutFn>(context, 68);
            Com.Slot<UseFn>(context, 69)(context, shader, IntPtr.Zero, 0);
            Com.Slot<SetFn>(context, 71)(context, 0, 1, ref plan);
            input(context, 0, 1, ref keptView);
            output(context, 0, 1, ref targetView, IntPtr.Zero);
            Com.Slot<RunFn>(context, 41)(context, (wide + 15) / 16, (high + 15) / 16, 1);
            input(context, 0, 1, ref none);
            output(context, 0, 1, ref none, IntPtr.Zero);
            var all = new Region { Right = wide, Bottom = high, Back = 1 };
            copy(context, small, 0, 0, 0, 0, target, 0, ref all);
#if TESTS
            Shrunk++;
#endif
            return true;
        }

        /// <summary>等显卡做完，把像素拿到内存里。显卡掉了、换了驱动，会在这里报错。</summary>
        bool Take(IntPtr from, Box part, Surface to)
        {
            Mapped mapped;
#if TESTS
            if (Broken) return false;
#endif
            if (map(context, from, 0, 1, 0, out mapped) < 0) return false;
            for (int y = 0; y < part.H; y++) Win.memcpy(to.Bits + (long)y * to.Stride, (byte*)mapped.Data + (long)(part.Y + y) * mapped.Row + part.X * 4, (UIntPtr)(uint)(part.W * 4));
            unmap(context, from, 0);
            return true;
        }

        public void Dispose()
        {
            Com.Free(ref keptView); Com.Free(ref kept);
            Com.Free(ref targetView); Com.Free(ref target); Com.Free(ref small); Com.Free(ref whole);
            Com.Free(ref plan); Com.Free(ref shader);
            Com.Free(ref context); Com.Free(ref device);
        }
    }

    /// <summary>显卡那边有没有新画面。No 是这次用不了，退回普通办法。</summary>
    enum Got { No, Same, New }

    /// <summary>接连用不了就隔一会儿再试，试几次都不行就算了。</summary>
    sealed class Retry
    {
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        int failures;
        long at;
        public bool Ready { get { return failures < 5 && clock.ElapsedMilliseconds >= at; } }
        public void Fail(bool ever = false) { failures = ever ? 99 : failures + 1; at = clock.ElapsedMilliseconds + 1500; }
        public void Good() { failures = 0; }
    }
}
