using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace CodexSwitch
{
    internal static class ProjectSync
    {
        /// <summary>The private snapshot identifies a profile with project sharing enabled.</summary>
        internal static bool Enabled(Profile profile)
        {
            return !profile.IsDefault && File.Exists(Path.Combine(
                Path.GetDirectoryName(profile.Runtime), "independent-projects.json"));
        }

        /// <summary>Use the embedded helper and an isolated interpreter, never the project search path.</summary>
        internal static string Run(Profile profile, bool restore)
        {
            if (profile.IsDefault || StateOwners.Instances(profile).Length != 0)
                throw new IOException("目标窗口仍在运行，请先退出目标账户。");
            string python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Python311\python.exe");
            if (!File.Exists(python)) throw new IOException("本机未找到 Python 3.11，无法同步项目。");
            string args = "-I -X utf8 - \"" + profile.Runtime + "\" " + (restore ? "restore" : "sync");
            var start = new ProcessStartInfo(python, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
            };
            using (var script = Assembly.GetExecutingAssembly().GetManifestResourceStream("project_sync.py"))
            using (var child = Process.Start(start))
            {
                script.CopyTo(child.StandardInput.BaseStream);
                child.StandardInput.Close();
                var error = child.StandardError.ReadToEndAsync();
                var output = child.StandardOutput.ReadToEndAsync();
                if (!child.WaitForExit(30000))
                {
                    child.Kill();
                    throw new IOException("项目同步超时，请检查文件占用。");
                }
                if (child.ExitCode != 0) throw new IOException(error.Result.Trim());
                return output.Result.Trim();
            }
        }
    }
}
