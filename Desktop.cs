using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace CodexSwitch
{
    internal static class Desktop
    {
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

        /// <summary>Match a desktop instance by its explicit data directory, never by the chat title.</summary>
        internal static bool Matches(string command, Profile profile)
        {
            if (String.IsNullOrEmpty(command) || command.Contains("--type=")) return false;
            const string arg = "--user-data-dir=";
            int index = command.IndexOf(arg, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return profile.IsDefault;
            if (profile.IsDefault) return false;
            string value = command.Substring(index + arg.Length).TrimStart('"');
            string dir = profile.WebData;
            return value.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
                && (value.Length == dir.Length || value[dir.Length] == '"' || value[dir.Length] == ' ');
        }

        /// <summary>Only consider visible windows from this user's desktop session.</summary>
        private static IntPtr FindWindow(Profile profile, string executable)
        {
            int session;
            using (var self = Process.GetCurrentProcess()) session = self.SessionId;
            string query = "SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process " +
                "WHERE Name='ChatGPT.exe' AND SessionId=" + session;
            using (var search = new ManagementObjectSearcher(query))
            using (var rows = search.Get())
            {
                foreach (ManagementObject row in rows)
                using (row)
                {
                    if (!String.Equals(row["ExecutablePath"] as string, executable, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Matches(row["CommandLine"] as string, profile)) continue;
                    try
                    {
                        using (var process = Process.GetProcessById(Convert.ToInt32(row["ProcessId"])))
                            if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
                    }
                    catch (ArgumentException) { continue; }
                    catch (InvalidOperationException) { continue; }
                }
            }
            return IntPtr.Zero;
        }

        /// <summary>When process discovery is unavailable, let the desktop single-instance handler route activation.</summary>
        private static IntPtr Locate(Profile profile, string executable)
        {
            try { return FindWindow(profile, executable); }
            catch (ManagementException) { return IntPtr.Zero; }
            catch (UnauthorizedAccessException) { return IntPtr.Zero; }
            catch (COMException) { return IntPtr.Zero; }
            catch (Win32Exception) { return IntPtr.Zero; }
        }

        /// <summary>List the selected instance and other windows using the same local history.</summary>
        internal static System.Collections.Generic.Dictionary<int, string> Blockers(Profile target, bool share)
        {
            var result = new System.Collections.Generic.Dictionary<int, string>();
            foreach (var p in Profile.List())
            {
                if (target.Runtime != p.Runtime && !(share && (p.Shared || p.IsDefault))) continue;
                foreach (int id in StateOwners.Instances(p))
                {
                    if (target.Runtime != p.Runtime && !p.IsDefault && StateOwners.IsConnected(p.ForParallelUse(), id))
                        continue;
                    result[id] = p.Label;
                }
            }
            return result;
        }

        /// <summary>Wait for the actual profile and index handles, tolerating shutdown races.</summary>
        internal static async Task WaitForExit(Profile target, bool share, Action<string> report,
            System.Threading.CancellationToken cancel)
        {
            string root = share ? Profile.Original : target.Runtime;
            int clear = 0;
            while (clear < 2)
            {
                cancel.ThrowIfCancellationRequested();
                var apps = await Task.Run(() => Blockers(target, share), cancel);
                string detail = String.Join("、", apps.Select(p => p.Value + " (" + p.Key + ")"));
                if (apps.Count == 0)
                {
                    var writers = await Task.Run(() => StateOwners.Writers(root), cancel);
                    if (writers.Length > 0) detail = "Codex 服务 " + String.Join(", ", writers);
                }
                clear = detail.Length == 0 ? clear + 1 : 0;
                report(clear > 0 ? "正在确认索引已释放…" : "等待退出：" + detail + "\n退出后自动打开「" + target.Label + "」");
                if (clear < 2) await Task.Delay(1200, cancel);
            }
        }

        /// <summary>Activate the exact profile, preserving existing sessions until the user exits.</summary>
        internal static async Task Open(Profile profile, Action<string> report, System.Threading.CancellationToken cancel,
            bool modeChanged)
        {
            var info = profile.StartInfo();
            IntPtr window = await Task.Run(() => Locate(profile, info.FileName));
            bool exclusive = profile.Shared || (profile.IsDefault && Profile.List().Any(p => p.Shared));
            cancel.ThrowIfCancellationRequested();
            if (window != IntPtr.Zero)
            {
                int pid;
                GetWindowThreadProcessId(window, out pid);
                if (!exclusive || !modeChanged || await Task.Run(() => StateOwners.IsConnected(profile, pid)))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (IsIconic(window)) ShowWindowAsync(window, 9);
                    SetForegroundWindow(window);
                    return;
                }
            }
            if (exclusive) await WaitForExit(profile, true, report, cancel);
            cancel.ThrowIfCancellationRequested();
            if (!modeChanged && profile.Shared && ProjectSync.Enabled(profile))
            {
                report("正在更新项目及对话归属…");
                await Task.Run(() => ProjectSync.Run(profile, false), cancel);
                cancel.ThrowIfCancellationRequested();
            }
            report("正在打开 " + profile.Label + " …");
            if (profile.IsDefault)
            {
                using (Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\OpenAI.Codex_2p2nqsd0c76g0!App")
                    { UseShellExecute = true })) { }
                return;
            }
            using (var child = Process.Start(info))
            {
                if (child == null) throw new IOException("桌面应用未启动。");
                await WaitForState(profile, child, report, cancel);
            }
        }

        /// <summary>Confirm the selected app server opened the expected local index, not just its splash window.</summary>
        private static async Task WaitForState(Profile profile, Process child, Action<string> report,
            System.Threading.CancellationToken cancel)
        {
            report(profile.Shared ? "正在检查原有项目索引是否已连接…" : "等待桌面服务启动，首次使用请在新窗口登录");
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1500, cancel);
                IntPtr window = await Task.Run(() => Locate(profile, child.StartInfo.FileName), cancel);
                if (window == IntPtr.Zero) continue;
                int pid;
                GetWindowThreadProcessId(window, out pid);
                if (await Task.Run(() => StateOwners.IsConnected(profile, pid), cancel)) return;
                if (profile.Shared && await Task.Run(() => StateOwners.Writers(profile.Runtime).Length > 0, cancel))
                    throw new IOException("窗口已打开，但后台仍在使用独立索引。请暂停续聊，避免记录分散。");
            }
            throw new IOException(profile.Shared
                ? "未能确认新窗口已打开原账户的项目索引。请核对侧栏，若仍为空，先退出客户端，再切回独立记录。"
                : "尚未确认窗口连接本机索引。若窗口已经可用，无需重新登录。");
        }
    }
}
