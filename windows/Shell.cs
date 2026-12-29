// 跑 PowerShell，和那几项写死在程序里的只读查询。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FoxranAssist
{
    public static class Shell
    {
        const int Keep = 200000;

        public static async Task<string> Run(string command, int seconds, CancellationToken stop, Bag bag)
        {
            if (command.IndexOf('\0') >= 0) throw new InvalidOperationException("命令里有看不见的结束符，跑的会和显示的不一样，不运行");
            string script = "$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding $false;$OutputEncoding=[Console]::OutputEncoding;" + command;
            var info = new ProcessStartInfo {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " + Quote(script),
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (info.Arguments.Length > 32000) throw new InvalidOperationException("命令太长，拆成几条");
            using (var process = new Process { StartInfo = info, EnableRaisingEvents = true })
            {
                var output = new StringBuilder();
                var exited = new TaskCompletionSource<bool>();
                DataReceivedEventHandler take = delegate(object sender, DataReceivedEventArgs e) {
                    if (e.Data != null) lock (output) if (output.Length < Keep) output.AppendLine(e.Data);
                };
                process.OutputDataReceived += take;
                process.ErrorDataReceived += take;
                process.Exited += delegate { exited.TrySetResult(true); };
                process.Start();
                bag.Take(process);
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                bool done = await Task.WhenAny(exited.Task, Task.Delay(seconds * 1000, stop)).ConfigureAwait(false) == exited.Task;
                if (!done) KillTree(process);
                stop.ThrowIfCancellationRequested();
                // 命令留下的后台程序会一直占着输出，不等它
                await Task.WhenAny(Task.Run(() => process.WaitForExit()), Task.Delay(1500)).ConfigureAwait(false);
                string text;
                lock (output) text = output.ToString().TrimEnd();
                if (!done) throw new InvalidOperationException("超过 " + seconds + " 秒，已经停掉\n" + text);
                if (process.ExitCode != 0) throw new InvalidOperationException("退出码 " + process.ExitCode + "\n" + text);
                return text;
            }
        }

        static void KillTree(Process process)
        {
            try
            {
                if (process.HasExited) return;
                var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe"), "/T /F /PID " + process.Id) { UseShellExecute = false, CreateNoWindow = true };
                using (Process kill = Process.Start(info)) kill.WaitForExit(5000);
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        /// <summary>按 Windows 的规则把整段脚本包成一个参数。</summary>
        public static string Quote(string text)
        {
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in text)
            {
                if (c == '\\') { slashes++; continue; }
                quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
                slashes = 0;
            }
            return quoted.Append('\\', slashes * 2).Append('"').ToString();
        }
    }

    public static class Queries
    {
        // 名字 -> 标题、脚本。服务器只能点名字，脚本在这里写死
        static readonly Dictionary<string, string[]> All = new Dictionary<string, string[]> {
            { "system", new[] { "查看系统信息", "$o=Get-CimInstance Win32_OperatingSystem;$c=Get-CimInstance Win32_ComputerSystem;[pscustomobject]@{System=$o.Caption;Build=$o.Version;Arch=$o.OSArchitecture;LastBoot=$o.LastBootUpTime;Maker=$c.Manufacturer;Model=$c.Model;MemoryGB=[math]::Round($c.TotalPhysicalMemory/1GB,1);FreeMemoryGB=[math]::Round($o.FreePhysicalMemory/1MB,1);CPU=(Get-CimInstance Win32_Processor).Name -join '; ';GPU=(Get-CimInstance Win32_VideoController | ForEach-Object {$_.Name+' '+$_.DriverVersion}) -join '; '} | Format-List" } },
            { "disks", new[] { "查看磁盘空间", "Get-CimInstance Win32_LogicalDisk | Select-Object DeviceID,VolumeName,FileSystem,@{n='SizeGB';e={[math]::Round($_.Size/1GB,1)}},@{n='FreeGB';e={[math]::Round($_.FreeSpace/1GB,1)}} | Format-Table -AutoSize | Out-String -Width 200" } },
            { "processes", new[] { "查看正在运行的程序", "Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 80 Id,ProcessName,@{n='MemoryMB';e={[math]::Round($_.WorkingSet64/1MB)}},@{n='CPUSeconds';e={[math]::Round($_.CPU)}},Responding | Format-Table -AutoSize | Out-String -Width 200" } },
            { "services", new[] { "查看系统服务", "Get-CimInstance Win32_Service | Where-Object {$_.State -eq 'Running' -or $_.StartMode -eq 'Auto'} | Sort-Object State,Name | Select-Object Name,DisplayName,State,StartMode,ExitCode | Format-Table -AutoSize | Out-String -Width 220" } },
            { "network", new[] { "查看网络设置", "ipconfig /all; 'Proxy:'; Get-ItemProperty 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings' | Select-Object ProxyEnable,ProxyServer,AutoConfigURL | Format-List; Get-NetAdapter -ErrorAction SilentlyContinue | Format-Table Name,Status,LinkSpeed,InterfaceDescription -AutoSize | Out-String -Width 200" } },
            { "printers", new[] { "查看打印机和打印任务", "Get-Service Spooler | Format-Table Name,Status,StartType -AutoSize; Get-CimInstance Win32_Printer | Format-Table Name,Default,WorkOffline,PrinterStatus,DetectedErrorState,PortName,DriverName -AutoSize | Out-String -Width 220; Get-CimInstance Win32_PrintJob | Format-Table Name,Document,JobStatus,TotalPages,TimeSubmitted -AutoSize | Out-String -Width 220" } },
            { "events", new[] { "查看最近的系统错误", "Get-WinEvent -FilterHashtable @{LogName='System','Application';Level=1,2;StartTime=(Get-Date).AddDays(-3)} -MaxEvents 60 -ErrorAction SilentlyContinue | ForEach-Object {$_.TimeCreated.ToString('MM-dd HH:mm:ss')+' ['+$_.ProviderName+' '+$_.Id+'] '+(($_.Message -split \"`n\")[0])}" } },
            { "software", new[] { "查看装了哪些软件", "Get-ItemProperty 'HKLM:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*','HKLM:\\Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*','HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*' -ErrorAction SilentlyContinue | Where-Object DisplayName | Sort-Object DisplayName -Unique | Format-Table DisplayName,DisplayVersion,Publisher,InstallDate -AutoSize | Out-String -Width 220" } },
        };

        public static string Title(string name) { return All.ContainsKey(name) ? All[name][0] : "不认识的查询"; }

        public static string Script(string name)
        {
            if (!All.ContainsKey(name)) throw new InvalidOperationException("这个版本的程序不会查这一项");
            return All[name][1] + "; exit 0";
        }

        public static bool IsAdmin() { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }

        public static Dictionary<string, string> Info()
        {
            string system = "Windows";
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                if (key != null)
                {
                    int build;
                    int.TryParse(Convert.ToString(key.GetValue("CurrentBuildNumber")), out build);
                    string name = Convert.ToString(key.GetValue("ProductName"));
                    system = (build >= 22000 ? name.Replace("Windows 10", "Windows 11") : name) + "（" + build + "）";  // Win11 的注册表里还写着 10
                }
            return new Dictionary<string, string> {
                { "os", system }, { "computer", Environment.MachineName }, { "user", Environment.UserName }, { "admin", IsAdmin() ? "是" : "否" }, { "version", Session.Version }
            };
        }
    }

    /// <summary>打开开始菜单里的程序，和点一下它一样：只按名字找，不收路径和参数。</summary>
    public static class StartMenu
    {
        static object Call(object on, string name, params object[] with)
        {
            return on.GetType().InvokeMember(name, BindingFlags.InvokeMethod | BindingFlags.GetProperty, null, on, with);
        }

        /// <summary>第几个是要找的。先认一模一样的，再认唯一一个包含它的。</summary>
        public static int Which(IList<string> names, string wanted)
        {
            var close = new List<int>();
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], wanted, StringComparison.OrdinalIgnoreCase)) return i;
                if (names[i].IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0) close.Add(i);
            }
            if (close.Count == 1) return close[0];
            if (close.Count == 0) throw new Wrong("开始菜单里没有「" + wanted + "」");
            var some = new List<string>();
            foreach (int i in close) if (some.Count < 6) some.Add(names[i]);
            throw new Wrong("开始菜单里叫这个的不止一个，写全名：" + string.Join("、", some));
        }

        /// <summary>开始菜单里所有的程序，商店装的也在里面。系统的这套接口只能在单线程套间里用。</summary>
        public static void Open(string wanted)
        {
            string problem = "";
            var work = new Thread(delegate() {
                try
                {
                    object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true));
                    object items = Call(Call(shell, "NameSpace", "shell:AppsFolder"), "Items");
                    var names = new List<string>();
                    var paths = new List<string>();
                    for (int i = 0, count = (int)Call(items, "Count"); i < count; i++)
                    {
                        object item = Call(items, "Item", i);
                        names.Add((string)Call(item, "Name"));
                        paths.Add((string)Call(item, "Path"));
                    }
                    // 交给资源管理器去开：协助程序是管理员身份时，开出来的也不会带着管理员身份
                    string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    using (Process.Start(new ProcessStartInfo(explorer, "\"shell:AppsFolder\\" + paths[Which(names, wanted)] + "\"") { UseShellExecute = false })) { }
                }
                catch (Wrong wrong) { problem = wrong.Message; }
                catch (Exception error) { problem = "没打开：" + error.Message; }
            }) { IsBackground = true, Name = "开始菜单" };
            work.SetApartmentState(ApartmentState.STA);
            work.Start();
            if (!work.Join(8000)) throw new Wrong("开始菜单一直没有回应");
            if (problem.Length > 0) throw new Wrong(problem);
        }
    }
}
