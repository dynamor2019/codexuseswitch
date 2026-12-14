using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexSwitch
{
    /// <summary>Check process ownership without querying or changing the SQLite contents.</summary>
    internal static class StateOwners
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Owner
        {
            internal int Pid;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Started;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Service;
            internal uint Type, Status, Session;
            internal int Restartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint session, uint count, string[] files,
            uint appCount, IntPtr apps, uint serviceCount, IntPtr services);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint session, out uint needed, ref uint count,
            [In, Out] Owner[] entries, ref uint reasons);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint session);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            out IoStatus status, [Out] byte[] buffer, uint length, int infoClass);
        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus { internal IntPtr Status, Size; }

        /// <summary>Query the NTFS handle list directly. Restart Manager can miss shared SQLite handles.</summary>
        private static int[] IndexUsers(string root)
        {
            var path = Path.Combine(root, "state_5.sqlite");
            if (!File.Exists(path)) return new int[0];
            try
            {
                using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    IoStatus status;
                    byte[] data = new byte[8192];
                    const int fileProcessIdsUsingFileInformation = 47;
                    int result = NtQueryInformationFile(file.SafeFileHandle, out status, data,
                        (uint)data.Length, fileProcessIdsUsingFileInformation);
                    int count = BitConverter.ToInt32(data, 0);
                    if (result == 0 && count >= 0 && count <= data.Length / IntPtr.Size - 1)
                        return Enumerable.Range(1, count).Select(i => BitConverter.ToInt32(data, i * IntPtr.Size)).ToArray();
                }
            }
            catch (EntryPointNotFoundException) { }
            catch (IOException) { }
            return Owners(root);
        }

        /// <summary>Do not request shutdown or restart from Restart Manager.</summary>
        private static int[] Owners(string root)
        {
            string[] files = new[] { "state_5.sqlite", "state_5.sqlite-wal", "state_5.sqlite-shm" }
                .Select(name => Path.Combine(root, name)).Where(File.Exists).ToArray();
            if (files.Length == 0) return new int[0];
            uint session, needed, count = 32, reasons = 0;
            int code = RmStartSession(out session, 0, new StringBuilder(33));
            if (code != 0) throw new Win32Exception(code);
            try
            {
                code = RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, IntPtr.Zero);
                if (code != 0) throw new Win32Exception(code);
                var owners = new Owner[count];
                code = RmGetList(session, out needed, ref count, owners, ref reasons);
                if (code != 0) throw new Win32Exception(code);
                return owners.Take((int)count).Select(o => o.Pid).Distinct().ToArray();
            }
            finally { RmEndSession(session); }
        }

        /// <summary>Identify only the app server under the chosen desktop process tree.</summary>
        internal static bool IsConnected(Profile profile, int desktopPid)
        {
            var parents = new Dictionary<int, int>();
            var servers = new List<int>();
            const string sql = "SELECT Name,ProcessId,ParentProcessId,CommandLine FROM Win32_Process " +
                "WHERE Name='ChatGPT.exe' OR Name='codex.exe'";
            using (var query = new ManagementObjectSearcher(sql))
            using (var rows = query.Get())
            foreach (ManagementObject row in rows)
            using (row)
            {
                int pid = Convert.ToInt32(row["ProcessId"]);
                parents[pid] = Convert.ToInt32(row["ParentProcessId"]);
                if (String.Equals((string)row["Name"], "codex.exe", StringComparison.OrdinalIgnoreCase) &&
                    Convert.ToString(row["CommandLine"]).Contains(" app-server")) servers.Add(pid);
            }
            if (servers.Count == 0) return false;
            var owners = IndexUsers(profile.StateRoot);
            foreach (int pid in servers.Intersect(owners))
            {
                int parent = pid;
                for (int i = 0; i < 5 && parents.TryGetValue(parent, out parent); i++)
                    if (parent == desktopPid) return true;
            }
            return false;
        }

        /// <summary>Find only real Codex backends using this index, including an exiting desktop's server.</summary>
        internal static int[] Writers(string root)
        {
            var users = new HashSet<int>(IndexUsers(root));
            var result = new List<int>();
            foreach (var p in Process.GetProcessesByName("codex"))
            using (p) if (users.Contains(p.Id)) result.Add(p.Id);
            return result.ToArray();
        }

        /// <summary>Return only the desktop parent for a selected directory, never a Chromium helper.</summary>
        internal static int[] Instances(Profile profile)
        {
            int session;
            using (var self = Process.GetCurrentProcess()) session = self.SessionId;
            var ids = new List<int>();
            string sql = "SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process " +
                "WHERE Name='ChatGPT.exe' AND SessionId=" + session;
            string exe = Profile.FindDesktop();
            using (var query = new ManagementObjectSearcher(sql))
            using (var rows = query.Get())
            foreach (ManagementObject row in rows)
            using (row)
            {
                if (String.Equals(row["ExecutablePath"] as string, exe, StringComparison.OrdinalIgnoreCase)
                    && Desktop.Matches(row["CommandLine"] as string, profile))
                    ids.Add(Convert.ToInt32(row["ProcessId"]));
            }
            return ids.ToArray();
        }
    }
}
