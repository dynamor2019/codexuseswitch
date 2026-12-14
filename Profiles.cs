using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace CodexSwitch
{
    internal sealed class Profile
    {
        internal static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexSwitch");
        private readonly string home;
        private readonly bool temporaryPrivate;
        internal readonly string Label;
        internal bool IsDefault { get { return home == null; } }

        /// <summary>Null home represents the original desktop profile.</summary>
        private Profile(string label, string directory, bool independent = false)
        {
            Label = label;
            home = directory;
            temporaryPrivate = independent;
        }

        /// <summary>Use the account's own database for this launch without changing the saved preference.</summary>
        internal Profile ForParallelUse()
        {
            return IsDefault ? this : new Profile(Label, home, true);
        }

        public override string ToString() { return Label; }

        /// <summary>Discover only profiles made by this launcher.</summary>
        internal static IEnumerable<Profile> List()
        {
            string main = Path.Combine(Root, "main.txt");
            yield return new Profile(File.Exists(main) ? File.ReadAllText(main) : "原有账户", null);
            if (!Directory.Exists(Root)) yield break;
            foreach (string dir in Directory.GetDirectories(Root).OrderBy(p => p))
            {
                Guid id;
                if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out id)) continue;
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                string name = Path.Combine(dir, "label.txt");
                if (File.Exists(name)) yield return new Profile(File.ReadAllText(name), dir);
            }
        }

        /// <summary>Reject duplicates even when the account is only being renamed.</summary>
        private static string CheckName(string name, string previous)
        {
            name = name.Trim();
            if (name.Length < 1 || name.Length > 28 || name.Any(Char.IsControl))
                throw new ArgumentException("请填写 1 到 28 个字符的账户备注。");
            if (List().Any(p => p.Label != previous && String.Equals(p.Label, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("这个备注已使用，请换一个。");
            return name;
        }

        /// <summary>Modify the local label only.</summary>
        internal void Rename(string name)
        {
            name = CheckName(name, Label);
            Directory.CreateDirectory(Root);
            File.WriteAllText(IsDefault ? Path.Combine(Root, "main.txt") : Path.Combine(home, "label.txt"),
                name, new UTF8Encoding(false));
        }

        /// <summary>Use an opaque directory name independent of the user-entered label.</summary>
        internal static Profile Create(string name)
        {
            name = CheckName(name, null);
            string folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "label.txt"), name, new UTF8Encoding(false));
            return new Profile(name, folder);
        }

        /// <summary>Find the current installed Store package after app updates.</summary>
        internal static string FindDesktop()
        {
            const string key = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using (RegistryKey packages = Registry.CurrentUser.OpenSubKey(key))
            {
                if (packages != null)
                {
                    foreach (string name in packages.GetSubKeyNames().OrderByDescending(n => n))
                    {
                        if (!name.StartsWith("OpenAI.Codex_") || !name.EndsWith("__2p2nqsd0c76g0")) continue;
                        using (RegistryKey package = packages.OpenSubKey(name))
                        {
                            string root = package == null ? null : package.GetValue("PackageRootFolder") as string;
                            if (String.IsNullOrWhiteSpace(root)) continue;
                            string desktop = Path.Combine(root, @"app\ChatGPT.exe");
                            if (File.Exists(desktop)) return desktop;
                        }
                    }
                }
            }
            throw new FileNotFoundException("未找到 Windows 商店版 ChatGPT，请检查桌面应用安装状态。");
        }

        internal string WebData { get { return IsDefault ? null : Path.Combine(home, "desktop"); } }
        internal static readonly string Original = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        internal string Runtime { get { return IsDefault ? Original : Path.Combine(home, "codex"); } }
        internal bool Shared { get { return !IsDefault && !temporaryPrivate && File.Exists(Path.Combine(home, "share-local.flag")); } }
        internal string StateRoot { get { return Shared ? Original : Runtime; } }
        private static readonly string Request = Path.Combine(Root, "pending-switch.txt");

        /// <summary>Save a restartable selection without storing any sign-in data.</summary>
        internal void Remember(bool? mode)
        {
            Directory.CreateDirectory(Root);
            string key = IsDefault ? "default" : Path.GetFileName(home);
            string next = Request + ".tmp";
            File.WriteAllLines(next, new[] { key, mode.HasValue ? (mode.Value ? "shared" : "private") : "open" });
            if (File.Exists(Request)) File.Replace(next, Request, null);
            else File.Move(next, Request);
        }

        /// <summary>Resume a recent request only for a profile still in the local list.</summary>
        internal static Profile Recall(out bool? mode)
        {
            mode = null;
            if (!File.Exists(Request)) return null;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(Request) > TimeSpan.FromHours(2)) return null;
            string[] saved = File.ReadAllLines(Request);
            if (saved.Length != 2) return null;
            if (saved[1] == "shared") mode = true;
            else if (saved[1] == "private") mode = false;
            else if (saved[1] != "open") return null;
            return List().FirstOrDefault(p => (p.IsDefault ? "default" : Path.GetFileName(p.home)) == saved[0]);
        }

        /// <summary>Clear only the pending request on completion or cancellation.</summary>
        internal static void Forget() { if (File.Exists(Request)) File.Delete(Request); }

        /// <summary>Only the launcher preference changes; keep both existing histories intact.</summary>
        internal void SetShared(bool enabled)
        {
            if (IsDefault) throw new InvalidOperationException("默认账户已使用原始记录。");
            if (Shared == enabled) return;
            string flag = Path.Combine(home, "share-local.flag");
            if (enabled)
            {
                if (!File.Exists(Path.Combine(Original, "state_5.sqlite")))
                    throw new IOException("未找到默认账户的本机项目索引。");
                using (File.Open(flag, FileMode.CreateNew, FileAccess.Write)) { }
            }
            else File.Delete(flag);
        }

        /// <summary>Keep identity and database overrides confined to each new child process.</summary>
        internal ProcessStartInfo StartInfo()
        {
            string app = FindDesktop();
            var info = new ProcessStartInfo(app) { WorkingDirectory = Path.GetDirectoryName(app), UseShellExecute = false };
            var env = info.EnvironmentVariables;
            foreach (string key in new[] { "CODEX_THREAD_ID", "CODEX_TURN_ID", "CODEX_INTERNAL_ORIGINATOR_OVERRIDE",
                "CODEX_ELECTRON_USER_DATA_PATH", "CODEX_HOME", "CODEX_SQLITE_HOME", "ELECTRON_RUN_AS_NODE" })
                env.Remove(key);
            if (!IsDefault)
            {
                // A switcher started inside another client can inherit that client's temporary proxy.
                foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
                {
                    string value = Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.User)
                        ?? Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Machine);
                    if (String.IsNullOrWhiteSpace(value)) env.Remove(key);
                    else env[key] = value;
                }
                if (!Directory.Exists(home)) throw new DirectoryNotFoundException("找不到账户目录，请重新启动。");
                foreach (string key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN",
                    "OPENAI_BASE_URL", "CODEX_SQLITE_HOME", "CODEX_REMOTE", "CODEX_REMOTE_AUTH_TOKEN" })
                    env.Remove(key);
                string runtime = Runtime;
                Directory.CreateDirectory(runtime);
                Directory.CreateDirectory(WebData);
                if (((File.GetAttributes(runtime) | File.GetAttributes(WebData) | File.GetAttributes(home))
                        & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("配置目录包含重定向，已停止打开。");
                env["CODEX_HOME"] = runtime;
                if (Shared) env["CODEX_SQLITE_HOME"] = Original;
                env["CODEX_ELECTRON_USER_DATA_PATH"] = WebData;
                info.Arguments = "--user-data-dir=\"" + WebData + "\"";
            }
            return info;
        }
    }
}
