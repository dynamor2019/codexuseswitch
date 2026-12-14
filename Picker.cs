using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CodexSwitch
{
    internal sealed class Picker : Form
    {
        private readonly FlowLayoutPanel accounts = new FlowLayoutPanel();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly Label status = new Label();
        private readonly Button add = new Button();
        private readonly Button parallel = new Button();
        private readonly Button finish = new Button();
        private Profile waiting;
        private bool waitingShared;
        private bool confirming;
        private readonly Color ink = Color.FromArgb(29, 39, 52);
        private readonly Color green = Color.FromArgb(0, 108, 88);
        private readonly float scale;
        private bool busy;
        private bool quitting;
        private string recent;
        private Icon avatar;
        private CancellationTokenSource pending;


        /// <summary>Map layout units to the Windows system DPI.</summary>
        private int D(int value) { return (int)Math.Round(value * scale); }

        /// <summary>Build a compact desktop account menu.</summary>
        internal Picker()
        {
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Microsoft YaHei UI", 10);
            Text = "Codex Switch · 本机对话";
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            ForeColor = ink;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(D(388), D(330));
            var title = new Label { Text = "切换账户", Font = new Font(Font.FontFamily, 15, FontStyle.Bold) };
            title.SetBounds(D(20), D(17), D(240), D(36));
            Controls.Add(title);
            Style(parallel, "全部打开", Color.FromArgb(237, 242, 243), green);
            parallel.SetBounds(D(255), D(15), D(107), D(36));
            parallel.Click += (s, e) => OpenAll();
            Controls.Add(parallel);
            accounts.AutoScroll = true;
            accounts.WrapContents = false;
            accounts.FlowDirection = FlowDirection.TopDown;
            Controls.Add(accounts);
            Style(add, "＋   添加账户", green, Color.White);
            add.Click += (s, e) => { if (busy) pending.Cancel(); else Edit(null); };
            Controls.Add(add);
            Style(finish, "处理未退出的窗口", Color.FromArgb(237, 242, 243), ink);
            finish.Visible = false;
            finish.Click += (s, e) => FinishWaiting();
            Controls.Add(finish);
            status.ForeColor = Color.DimGray;
            status.Font = new Font(Font.FontFamily, 9);
            status.TextAlign = ContentAlignment.MiddleCenter;
            Controls.Add(status);
            SetupTray();
            Shown += (s, e) => RestoreRequest();
            FormClosing += OnClosing;
        }

        /// <summary>Keep the selector available after closing its window.</summary>
        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (busy && quitting)
            {
                quitting = false;
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(3500, "切换仍在等待", "已保留托盘切换器。要停止，请先点击取消等待。", ToolTipIcon.Info);
                return;
            }
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        }

        /// <summary>Left-click opens the account picker. Right-click also offers exit.</summary>
        private void SetupTray()
        {
            avatar = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Icon = avatar;
            tray.Icon = avatar;
            tray.Text = "Codex Switch · 切换账户";
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Reveal(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("切换账户", null, (s, e) => Reveal());
            menu.Items.Add("退出切换器", null, (s, e) => { quitting = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            FormClosed += (s, e) => { tray.Visible = false; tray.Dispose(); menu.Dispose(); avatar.Dispose(); };
        }

        /// <summary>Restore the existing picker even if the user launches the EXE twice.</summary>
        internal void Reveal()
        {
            if (!busy) Reload();
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        /// <summary>Set the shared flat button style.</summary>
        private void Style(Button b, string text, Color fill, Color color)
        {
            b.Text = text;
            b.UseMnemonic = false;
            b.BackColor = fill;
            b.ForeColor = color;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Cursor = Cursors.Hand;
            b.AutoEllipsis = true;
        }

        /// <summary>Make the entire account row clickable, with a separate rename button.</summary>
        private Control Row(Profile profile)
        {
            var panel = new Panel { Size = new Size(D(342), D(66)), Margin = new Padding(0, 0, 0, D(6)) };
            Color fill = Color.FromArgb(244, 247, 248);
            var open = new Button { TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(D(12),0,0,0) };
            string detail = profile.IsDefault ? "原有本机对话" : (profile.Shared ? "使用原有本机对话" : "独立对话");
            if (profile.Label == recent) detail += "   ·   上次选择";
            Style(open, profile.Label + Environment.NewLine + detail, fill, ink);
            open.SetBounds(0, 0, D(profile.IsDefault ? 278 : 206), D(66));
            open.Click += (s, e) => SwitchTo(profile);
            panel.Controls.Add(open);
            if (!profile.IsDefault)
            {
                var share = new Button();
                Style(share, profile.Shared ? "改独立" : "共享对话", fill, green);
                share.SetBounds(D(206), 0, D(76), D(profile.Shared ? 33 : 66));
                share.Click += (s, e) => ChangeMode(profile);
                panel.Controls.Add(share);
                if (profile.Shared)
                {
                    var sync = new Button();
                    Style(sync, "同步项目", fill, green);
                    sync.SetBounds(D(206), D(33), D(76), D(33));
                    sync.Click += (s, e) => SyncProjects(profile);
                    panel.Controls.Add(sync);
                }
            }
            var edit = new Button();
            Style(edit, "备注", fill, green);
            edit.SetBounds(D(282), 0, D(60), D(66));
            edit.Click += (s, e) => Edit(profile);
            panel.Controls.Add(edit);
            return panel;
        }

        /// <summary>Refresh the list and keep longer lists scrollable.</summary>
        private void Reload()
        {
            accounts.SuspendLayout();
            try
            {
                while (accounts.Controls.Count > 0) accounts.Controls[0].Dispose();
                foreach (var profile in Profile.List()) accounts.Controls.Add(Row(profile));
                status.Text = "关闭后，点系统托盘的长兽图标切换";
            }
            catch (IOException) { status.Text = "读取账户目录失败，请检查文件是否被占用。"; }
            catch (UnauthorizedAccessException) { status.Text = "当前用户没有权限读取账户目录。"; }
            finally { accounts.ResumeLayout(); }
            int height = 72 * Math.Max(1, Math.Min(5, accounts.Controls.Count));
            ClientSize = new Size(D(388), D(height + 198));
            accounts.SetBounds(D(20), D(62), D(366), D(height));
            add.SetBounds(D(20), D(height + 70), D(342), D(43));
            finish.SetBounds(D(20), D(height + 70), D(188), D(43));
            status.SetBounds(D(6), D(height + 119), D(376), D(68));
        }

        /// <summary>Collect only a display label. The official application handles authentication.</summary>
        private void Edit(Profile profile)
        {
            using (var dialog = new Form { Font = Font, Text = profile == null ? "添加账户" : "修改备注",
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(D(348), D(166)) })
            {
                var hint = new Label { Text = "账户备注（例如：个人、工作）", AutoSize = true };
                hint.Location = new Point(D(18), D(17));
                var box = new TextBox { MaxLength = 28, Text = profile == null ? "" : profile.Label };
                box.SetBounds(D(18), D(51), D(311), D(34));
                var ok = new Button { DialogResult = DialogResult.OK };
                Style(ok, profile == null ? "打开独立窗口登录" : "保存备注", green, Color.White);
                ok.SetBounds(D(18), D(100), D(311), D(43));
                dialog.Controls.AddRange(new Control[] { hint, box, ok });
                dialog.AcceptButton = ok;
                dialog.Shown += (s, e) => box.Focus();
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                SaveLabel(profile, box.Text);
            }
        }

        /// <summary>Switch only after creating a new entry. Renaming never changes the login.</summary>
        private void SaveLabel(Profile profile, string label)
        {
            try
            {
                bool creating = profile == null;
                if (creating) profile = Profile.Create(label);
                else profile.Rename(label);
                Reload();
                if (creating) SwitchTo(profile);
            }
            catch (ArgumentException e) { Warn(e.Message); }
            catch (IOException e) { Warn(e.Message); }
            catch (UnauthorizedAccessException e) { Warn(e.Message); }
        }

        private void Warn(string message)
        {
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>Explain the scope of the common database directory before changing this profile.</summary>
        private async void ChangeMode(Profile profile)
        {
            bool enable = !profile.Shared;
            string message = enable
                ? "让「" + profile.Label + "」使用原有账户的本机对话和项目？\n\n" +
                  "同一目录还包括记忆、任务队列、日志等本机状态。继续对话时，所选账号可处理原对话内容。" +
                  "同步项目会备份并更新目标账户侧栏数据库中的本机项目、排序和对话归属。切回独立时恢复原设置。\n\n"
                : "恢复「" + profile.Label + "」自己的独立记录？共享期间的对话仍留在原有索引中。\n\n";
            if (MessageBox.Show(this, message + "请先保存工作。确定后，按面板列出的账户退出对应桌面客户端，切换器会自动打开目标账户。",
                "切换本机对话", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            await OpenAccount(profile, enable);
        }

        /// <summary>Existing shared profiles can opt into project synchronization without toggling modes.</summary>
        private async void SyncProjects(Profile profile)
        {
            if (MessageBox.Show(this, "将原账户的本机项目、路径、排序和对话归属同步到「" + profile.Label +
                "」的侧栏数据库？\n\n写入前自动备份。以后从切换器打开该共享账户时更新，改独立时恢复。请先保存工作，确认后按提示退出客户端。",
                "同步项目", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK)
                await OpenAccount(profile, true);
        }

        /// <summary>Keep running desktops intact and start missing secondary accounts independently.</summary>
        private async void OpenAll()
        {
            if (busy || MessageBox.Show(this, "保留已开的窗口，其余新增账户本次使用各自的独立对话。新消息不会自动合并到共享记录。继续吗？",
                "全部打开", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            pending = new CancellationTokenSource();
            busy = true;
            parallel.Enabled = accounts.Enabled = false;
            add.Text = "取消等待";
            var problems = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var item in Profile.List())
                {
                    pending.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (StateOwners.Instances(item).Length != 0) continue;
                        if (item.IsDefault && (Desktop.Blockers(item, true).Count > 0 ||
                            StateOwners.Writers(Profile.Original).Length > 0))
                        {
                            problems.Add("原有账户的索引正在使用。请先退出共享窗口，再点全部打开。");
                            continue;
                        }
                        await Desktop.Open(item.ForParallelUse(), Report, pending.Token, false);
                    }
                    catch (IOException ex) { problems.Add(item.Label + "：" + ex.Message); }
                    catch (Win32Exception ex) { problems.Add(item.Label + "：" + ex.Message); }
                }
                if (problems.Count > 0) Warn(String.Join("\n", problems));
                else Hide();
            }
            catch (OperationCanceledException) { }
            catch (ManagementException ex) { Warn(ex.Message); }
            catch (COMException ex) { Warn(ex.Message); }
            catch (UnauthorizedAccessException ex) { Warn(ex.Message); }
            catch (IOException ex) { Warn(ex.Message); }
            finally
            {
                busy = false;
                pending.Dispose();
                parallel.Enabled = accounts.Enabled = true;
                add.Text = "＋   添加账户";
                Report("关闭后，点系统托盘的长兽图标切换");
            }
        }

        /// <summary>Prevent overlapping launches and keep failures visible.</summary>
        private async void SwitchTo(Profile profile)
        {
            await OpenAccount(profile, null);
        }

        /// <summary>Recover a switch interrupted by an app restart.</summary>
        private async void RestoreRequest()
        {
            Reload();
            try
            {
                bool? mode;
                Profile target = Profile.Recall(out mode);
                if (target != null)
                    await OpenAccount(target, mode);
                else if (Environment.GetCommandLineArgs().Contains("--open-all")) OpenAll();
                else if (Environment.GetCommandLineArgs().Contains("--project-sync"))
                {
                    var shared = Profile.List().Where(p => p.Shared).ToArray();
                    if (shared.Length == 1) SyncProjects(shared[0]);
                }
            }
            catch (IOException ex) { Warn(ex.Message); }
            catch (UnauthorizedAccessException ex) { Warn(ex.Message); }
        }

        /// <summary>End only explicitly confirmed desktop instances, rechecking the PID and start time.</summary>
        private void FinishWaiting()
        {
            if (!busy || confirming || waiting == null) return;
            confirming = true;
            try
            {
                var apps = Desktop.Blockers(waiting, waitingShared);
                if (apps.Count == 0) { Warn("桌面已退出，正在等待本机服务释放索引。"); return; }
                var started = apps.Keys.ToDictionary(id => id, id => { using (var p = Process.GetProcessById(id)) return p.StartTime; });
                string names = String.Join("\n", apps.Select(p => p.Value + "  ·  PID " + p.Key));
                if (MessageBox.Show(this, "强制结束下列桌面进程并继续切换？\n\n" + names +
                    "\n\n正在进行的任务会中断，未保存内容可能丢失。确认已保存工作后再继续。",
                    "结束进程并继续", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                if (!busy || !finish.Visible || pending.IsCancellationRequested) return;
                var current = Desktop.Blockers(waiting, waitingShared);
                foreach (int id in started.Keys.Where(current.ContainsKey))
                using (var process = Process.GetProcessById(id))
                    if (process.StartTime == started[id]) process.Kill();
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception e) { Warn(e.Message); }
            catch (ManagementException e) { Warn(e.Message); }
            catch (IOException e) { Warn(e.Message); }
            catch (UnauthorizedAccessException e) { Warn(e.Message); }
            catch (COMException e) { Warn(e.Message); }
            finally { confirming = false; }
        }

        /// <summary>Offer explicit cleanup only while the request is waiting for other instances.</summary>
        private void Report(string message)
        {
            status.Text = message;
            finish.Visible = message.StartsWith("等待退出：", StringComparison.Ordinal);
            int left = finish.Visible ? 216 : 20;
            add.SetBounds(D(left), finish.Top, D(362 - left), D(43));
        }

        /// <summary>Commit a mode preference only when the previous desktop has fully exited.</summary>
        private async System.Threading.Tasks.Task OpenAccount(Profile profile, bool? shared)
        {
            if (busy) return;
            pending = new CancellationTokenSource();
            busy = true;
            waiting = profile;
            waitingShared = shared ?? (profile.Shared || profile.IsDefault);
            parallel.Enabled = accounts.Enabled = false;
            add.Text = "取消等待";
            status.Text = "正在打开 " + profile.Label + " …";
            try
            {
                profile.Remember(shared);
                Action<string> report = Report;
                if (shared.HasValue)
                {
                    await Desktop.WaitForExit(profile, shared.Value, report, pending.Token);
                    pending.Token.ThrowIfCancellationRequested();
                    if (shared.Value || ProjectSync.Enabled(profile))
                    {
                        Report(shared.Value ? "正在同步项目及对话归属…" : "正在恢复独立项目…");
                        await System.Threading.Tasks.Task.Run(() => ProjectSync.Run(profile, !shared.Value));
                    }
                    profile.SetShared(shared.Value);
                }
                await Desktop.Open(profile, report, pending.Token, shared.HasValue);
                recent = profile.Label;
                Hide();
            }
            catch (OperationCanceledException) { }
            catch (ManagementException e) { Warn(e.Message); }
            catch (COMException e) { Warn(e.Message); }
            catch (Win32Exception e) { Warn(e.Message); }
            catch (IOException e) { Warn(e.Message); }
            catch (InvalidOperationException e) { Warn(e.Message); }
            catch (UnauthorizedAccessException e) { Warn(e.Message); }
            finally
            {
                busy = false;
                waiting = null;
                finish.Visible = false;
                try { Profile.Forget(); }
                catch (IOException e) { Warn(e.Message); }
                catch (UnauthorizedAccessException e) { Warn(e.Message); }
                pending.Dispose();
                parallel.Enabled = accounts.Enabled = true;
                add.Text = "＋   添加账户";
                if (!IsDisposed) Reload();
            }
        }

        /// <summary>Use a session-local event to share a single tray icon.</summary>
        [STAThread]
        private static void Main()
        {
            bool first;
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexSwitch.menu.61bc93", out first))
            {
                if (!first) { signal.Set(); return; }
                Desktop.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var picker = new Picker())
                using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
                {
                    timer.Tick += (s, e) => { if (signal.WaitOne(0)) picker.Reveal(); };
                    timer.Start();
                    Application.Run(picker);
                }
            }
        }
    }
}
