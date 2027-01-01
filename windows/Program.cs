using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;

[assembly: AssemblyTitle("Foxran 远程协助")]
[assembly: AssemblyProduct("Foxran 远程协助")]
[assembly: AssemblyDescription("让别人在你同意后帮你检查电脑")]
[assembly: AssemblyVersion("3.4.0.0")]
[assembly: AssemblyFileVersion("3.4.0.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]  // 旁边放着同名的 DLL 也不会用
[assembly: TargetFramework(".NETFramework,Version=v4.7.2")]

namespace FoxranAssist
{
    static class Program
    {
        [STAThread]
        internal static void Main(string[] args)
        {
            Neighbors.Shut();  // 要在用到任何界面的东西之前
            Start(args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Start(string[] args)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += delegate(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e) {
                var window = app.MainWindow as MainWindow;
                if (window != null) window.StopNow();  // 先松手断开，再说出了什么事
                MessageBox.Show("程序出错，已经断开：\n" + e.Exception.Message, "Foxran 远程协助");
                Environment.Exit(1);  // 不带着不明状态继续连着
            };
            // 换成管理员身份重新打开时，由自己带上这两样。只省得再输一遍，到同意页就停
            int at = Array.IndexOf(args, "--server"), code = Array.IndexOf(args, "--code");
            Uri server = at >= 0 && at + 1 < args.Length ? Session.ParseServer(args[at + 1]) : null;
            Updates.Sweep(Assembly.GetExecutingAssembly().Location);
            var main = new MainWindow(server ?? Session.ServerFromFileName(Assembly.GetExecutingAssembly().Location), server != null && code >= 0 && code + 1 < args.Length ? args[code + 1] : "");
            if (args.Contains("--resume")) main.Resume(Handover.Take());  // 协助中换成管理员身份的，到同意页停下，还要客户自己点
            app.Run(main);
        }
    }
}
