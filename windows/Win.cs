// 要用到的 Windows 接口都放在这里，外加几个小问题的答案：窗口的边、是不是锁屏、程序是谁开的。
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace FoxranAssist
{
    [SuppressUnmanagedCodeSecurity]
    static class Win
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Edges { public int Left, Top, Right, Bottom; public Box Box { get { return new Box(Left, Top, Right - Left, Bottom - Top); } } }
        [StructLayout(LayoutKind.Sequential)]
        public struct MonitorInfo { public int Size; public Edges Monitor, Work; public int Flags; }
        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfo { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, XPels, YPels, Used, Important, Colors; }

        public delegate bool EachMonitor(IntPtr monitor, IntPtr dc, ref Edges rect, IntPtr data);
        public delegate bool EachWindow(IntPtr window, IntPtr data);

        [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EachMonitor each, IntPtr data);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
        [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EachWindow each, IntPtr data);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] public static extern IntPtr AskText(IntPtr window, int message, IntPtr size, StringBuilder text, int flags, int ms, out IntPtr result);
        [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Edges rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, StringBuilder text, int size);
        [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        /// <summary>要刚发过输入的程序才叫得动，见 Input.cs 的 Fence.Raise。</summary>
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, int kind);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Spot at);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out Spot at);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr window, int index, int value);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, int flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
        [StructLayout(LayoutKind.Sequential)] struct FlashInfo { public int Size; public IntPtr Window; public int Flags, Count, Every; }
        [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
        /// <summary>任务栏图标闪，闪到不用闪为止。</summary>
        public static void Flash(IntPtr window, bool on)
        {
            if (window == IntPtr.Zero) return;
            var info = new FlashInfo { Size = Marshal.SizeOf(typeof(FlashInfo)), Window = window, Flags = on ? 2 | 4 : 0 };
            FlashWindowEx(ref info);
        }
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr window, int affinity);
        [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr what);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr what);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fromX, int fromY, int how);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] public static extern unsafe int memcmp(void* a, void* b, UIntPtr size);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] public static extern unsafe IntPtr memcpy(void* to, void* from, UIntPtr size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int what, out Edges value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int what, out int value, int size);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr thing, int what, StringBuilder text, int size, out int need);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int what, out int value, int size, out int need);

        public static readonly int Self = System.Diagnostics.Process.GetCurrentProcess().Id;
        static readonly bool admin = Queries.IsAdmin();

        /// <summary>系统的内部版本号，看注册表最准。</summary>
        public static readonly int Build = ReadBuild();
        static int ReadBuild()
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                int build;
                return key != null && int.TryParse(Convert.ToString(key.GetValue("CurrentBuildNumber")), out build) ? build : 0;
            }
        }

        public static int Owner(IntPtr window) { int id; GetWindowThreadProcessId(window, out id); return id; }

        /// <summary>窗口看得见的边，不含 Windows 在四周留的透明边。</summary>
        public static Box Bounds(IntPtr window)
        {
            Edges edges;
            if (DwmGetWindowAttribute(window, 9, out edges, 16) == 0 && !edges.Box.Empty) return edges.Box;
            return GetWindowRect(window, out edges) ? edges.Box : new Box();
        }

        /// <summary>现在显示的是不是管理员确认、锁屏那种桌面。那里普通程序碰不到，我们也不去碰。</summary>
        public static bool SecureDesktop()
        {
            IntPtr desktop = OpenInputDesktop(0, false, 1);
            if (desktop == IntPtr.Zero) return true;
            try
            {
                var name = new StringBuilder(256);
                int need;
                return GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out need) && name.ToString() != "Default";
            }
            finally { CloseDesktop(desktop); }
        }

        [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(int thread);
        [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
        [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")] static extern bool AskDesktop(IntPtr desktop, int what, out int value, int size, out int need);

        /// <summary>人现在看得到我们这个桌面。锁着屏就不用出声了。</summary>
        public static bool InSight()
        {
            int yes, need;
            return !AskDesktop(GetThreadDesktop(GetCurrentThreadId()), 6, out yes, 4, out need) || yes != 0;
        }

        public static string ProgramOf(int id)
        {
            IntPtr process = OpenProcess(0x1000, false, id);
            if (process == IntPtr.Zero) return "";
            try
            {
                var name = new StringBuilder(1024);
                int size = name.Capacity;
                return QueryFullProcessImageName(process, 0, name, ref size) ? Path.GetFileName(name.ToString()) : "";
            }
            finally { CloseHandle(process); }
        }

        /// <summary>那个程序是用管理员身份开的，而我们不是。Windows 不让普通程序往里面点，点了也没反应。</summary>
        public static bool Above(int id)
        {
            if (admin) return false;
            IntPtr process = OpenProcess(0x1000, false, id), token = IntPtr.Zero;
            if (process == IntPtr.Zero) return false;
            try
            {
                if (!OpenProcessToken(process, 8, out token)) return Marshal.GetLastWin32Error() == 5;
                int elevated, need;
                return GetTokenInformation(token, 20, out elevated, 4, out need) && elevated != 0;
            }
            finally { if (token != IntPtr.Zero) CloseHandle(token); CloseHandle(process); }
        }
    }
}
