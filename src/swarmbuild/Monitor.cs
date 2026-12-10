using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Swarmbuild
{
    /// <summary>Tray app: hosts the coordinator (and the helper with --agent) and draws the build monitor.</summary>
    public static class MonitorApp
    {
        public static int Run(string[] args)
        {
            bool tray = args.Contains("--tray"), hostAgent = args.Contains("--agent");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var coordinator = new Coordinator();
            try { coordinator.Start(); }
            catch (SocketException)
            {
                // Already running: bring that window up instead of starting a second scheduler.
                try { Coordinator.Command("SHOW", autoStart: false); } catch (IOException) { }
                return 0;
            }

            AgentServer agent = null;
            string agentNote = null;
            if (hostAgent)
            {
                try { agent = new AgentServer(Sb.LoadKey(), Sb.AgentPort, 0); agent.Start(); agentNote = $"Helper: port {agent.Port}, {agent.Slots} slots"; }
                catch (Exception e) when (e is InvalidOperationException || e is SocketException) { agentNote = "Helper not started: " + e.Message; }
            }

            using (var form = new MonitorForm(coordinator, agentNote, tray))
            {
                if (!tray) form.Show();
                Application.Run();
            }
            agent?.Stop();
            coordinator.Stop();
            return 0;
        }

        public static Icon AppIcon()
        {
            using (var s = typeof(MonitorApp).Assembly.GetManifestResourceStream("swarmbuild.ico"))
                return s == null ? SystemIcons.Application : new Icon(s);
        }

        /// <summary>Help > Check for updates: reads latest.json on the project's GitHub Pages site.</summary>
        public static void CheckForUpdates(IWin32Window owner)
        {
            string version, url;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var request = (HttpWebRequest)WebRequest.Create(Sb.UpdateFeed + "?t=" + DateTime.UtcNow.Ticks); // bypass caches
                request.Timeout = 10000;
                request.UserAgent = "Swarmbuild/" + Sb.Version;
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    var feed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                    version = feed["version"] as string;
                    url = feed.ContainsKey("url") ? feed["url"] as string : Sb.Website;
                }
                if (version == null) throw new InvalidDataException("The update feed has no version.");
            }
            catch (Exception e) when (e is WebException || e is IOException || e is ArgumentException || e is InvalidOperationException || e is KeyNotFoundException)
            {
                MessageBox.Show(owner, "Could not check for updates:\n" + e.Message, "Swarmbuild", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!IsNewer(version, Sb.Version))
            {
                MessageBox.Show(owner, $"Swarmbuild {Sb.Version} is up to date.", "Swarmbuild", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // Only our own site or GitHub releases may be opened from the feed.
            if (url == null || !(url.StartsWith("https://sunlayggx.github.io/swarmbuild/") || url.StartsWith("https://github.com/SunlayGGX/swarmbuild/")))
                url = Sb.Website;
            if (MessageBox.Show(owner, $"Swarmbuild {version} is available (you have {Sb.Version}).\n\nOpen the download page?", "Swarmbuild",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }

        public static bool IsNewer(string candidate, string current)
        {
            Version Parse(string v) => Version.TryParse(v.TrimStart('v').Split('-', '+')[0], out var p) ? p : new Version(0, 0);
            return Parse(candidate) > Parse(current);
        }
    }

    sealed class MonitorForm : Form
    {
        readonly Coordinator coordinator;
        readonly string agentNote;
        readonly ListView agents = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
        readonly TimelineView timeline;
        readonly ToolStripStatusLabel status = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        readonly NumericUpDown localSlots = new NumericUpDown { Minimum = 0, Maximum = 256, Width = 60 };
        readonly NotifyIcon trayIcon;
        readonly Timer timer = new Timer { Interval = 250 };
        volatile bool dirty = true;
        bool exiting;

        public MonitorForm(Coordinator coordinator, string agentNote, bool startHidden)
        {
            this.coordinator = coordinator;
            this.agentNote = agentNote;
            Text = "Swarmbuild Monitor " + Sb.Version;
            Icon = MonitorApp.AppIcon();
            Size = new Size(1100, 720);
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;

            var tools = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 2, 6, 2) };
            tools.Items.Add(new ToolStripButton("Add helper...", null, (s, e) => AddHelper()));
            tools.Items.Add(new ToolStripButton("Remove helper", null, (s, e) => RemoveHelper()));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(new ToolStripLabel("Local slots:"));
            localSlots.Value = Math.Min(coordinator.LocalSlots, 256);
            localSlots.ValueChanged += (s, e) => coordinator.SetLocalSlots((int)localSlots.Value);
            tools.Items.Add(new ToolStripControlHost(localSlots));
            tools.Items.Add(new ToolStripSeparator());
            tools.Items.Add(new ToolStripButton("Clear history", null, (s, e) => coordinator.ClearHistory()));
            tools.Items.Add(new ToolStripButton("Copy farm key", null, (s, e) => CopyKey()));
            tools.Items.Add(new ToolStripButton("About", null, (s, e) => About()) { Alignment = ToolStripItemAlignment.Right });
            tools.Items.Add(new ToolStripButton("Check for updates", null, (s, e) => MonitorApp.CheckForUpdates(this)) { Alignment = ToolStripItemAlignment.Right });

            foreach (var (name, width) in new[] { ("Helper", 170), ("Machine", 120), ("State", 70), ("Cores", 50), ("Slots", 50), ("Running", 60), ("Done", 55), ("Failed", 55), ("Version", 65), ("Note", 330) })
                agents.Columns.Add(name, width);

            timeline = new TimelineView(coordinator) { Dock = DockStyle.Fill };
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 150, FixedPanel = FixedPanel.Panel1 };
            split.Panel1.Controls.Add(agents);
            split.Panel2.Controls.Add(timeline);

            var bar = new StatusStrip();
            bar.Items.Add(status);
            Controls.Add(split);
            Controls.Add(tools);
            Controls.Add(bar);

            trayIcon = new NotifyIcon { Icon = Icon, Text = "Swarmbuild", Visible = true };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open monitor", null, (s, e) => ShowMonitor());
            menu.Items.Add("Check for updates", null, (s, e) => MonitorApp.CheckForUpdates(this));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitApp());
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += (s, e) => ShowMonitor();

            coordinator.Changed += () => dirty = true;
            coordinator.ShowRequested += () => BeginInvoke((Action)ShowMonitor);
            timer.Tick += (s, e) => Tick();
            timer.Start();
            if (startHidden) CreateHandle(); // BeginInvoke needs a handle even while hidden
        }

        void ShowMonitor()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            exiting = true;
            trayIcon.Visible = false;
            Close();
            Application.ExitThread();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // The window closes to the tray: the coordinator keeps serving builds until Exit.
            if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            trayIcon.Visible = false;
            base.OnFormClosing(e);
        }

        // Closed for real (Exit, sign-out, an installer's Restart Manager): end the tray app too.
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            Application.ExitThread();
        }

        void Tick()
        {
            if (!Visible) return;
            bool running;
            lock (coordinator.Lock) running = coordinator.Jobs.Any(j => j.End == null);
            if (running || dirty) timeline.Invalidate();
            if (!dirty) return;
            dirty = false;
            RefreshList();
        }

        void RefreshList()
        {
            var selected = agents.SelectedItems.Count > 0 ? agents.SelectedItems[0].Text : null;
            int online, slots, running, done, failed, queued;
            agents.BeginUpdate();
            agents.Items.Clear();
            lock (coordinator.Lock)
            {
                foreach (var a in coordinator.Agents)
                {
                    var item = new ListViewItem(new[]
                    {
                        a.Endpoint, a.Online ? a.Name : "", a.Online ? "online" : "offline", a.Cores.ToString(), a.Slots.ToString(),
                        a.Assigned.ToString(), a.Done.ToString(), a.Failed.ToString(), a.Version, a.Error,
                    }) { ForeColor = a.Online ? SystemColors.WindowText : Color.Gray };
                    item.Selected = a.Endpoint == selected;
                    agents.Items.Add(item);
                }
                online = coordinator.Agents.Count(a => a.Online);
                slots = coordinator.Agents.Where(a => a.Online).Sum(a => a.Slots);
                running = coordinator.Jobs.Count(j => j.End == null);
                done = coordinator.Agents.Sum(a => a.Done) + coordinator.LocalDone;
                failed = coordinator.Agents.Sum(a => a.Failed) + coordinator.LocalFailed;
                queued = coordinator.Queued;
            }
            agents.EndUpdate();
            var text = $"Helpers online {online}/{coordinator.Agents.Count}   Remote slots {slots} + local {coordinator.LocalSlots}   Running {running}   Queued {queued}   Done {done}   Failed {failed}";
            if (agentNote != null) text += "   |   " + agentNote;
            if (coordinator.KeyError != null) text = coordinator.KeyError;
            status.Text = text;
            trayIcon.Text = running > 0 ? $"Swarmbuild: {running} compiling" : "Swarmbuild";
        }

        void AddHelper()
        {
            var endpoint = Prompt("Add helper", "Helper machine name or IP address (optionally :port):");
            if (string.IsNullOrWhiteSpace(endpoint)) return;
            try { coordinator.AddAgent(endpoint); }
            catch (FormatException e) { MessageBox.Show(this, e.Message, "Swarmbuild", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void RemoveHelper()
        {
            if (agents.SelectedItems.Count == 0) return;
            coordinator.RemoveAgent(agents.SelectedItems[0].Text);
        }

        void CopyKey()
        {
            try
            {
                Clipboard.SetText(File.ReadAllText(Sb.KeyPath).Trim());
                MessageBox.Show(this, "Farm key copied. Paste it in the installer of every helper of this farm.", "Swarmbuild", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                MessageBox.Show(this, "Cannot read the farm key: " + e.Message, "Swarmbuild", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void About() =>
            MessageBox.Show(this, $"Swarmbuild {Sb.Version}\nDistributed C/C++ compilation for MSVC.\n\n{Sb.Website}\nMIT License", "About Swarmbuild",
                MessageBoxButtons.OK, MessageBoxIcon.Information);

        string Prompt(string title, string label)
        {
            using (var dialog = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(420, 110), Font = Font })
            {
                var text = new TextBox { Left = 12, Top = 36, Width = 396 };
                var ok = new Button { Text = "Add", DialogResult = DialogResult.OK, Left = 252, Top = 72, Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 333, Top = 72, Width = 75 };
                dialog.Controls.AddRange(new Control[] { new Label { Text = label, Left = 12, Top = 12, AutoSize = true }, text, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog(this) == DialogResult.OK ? text.Text.Trim() : null;
            }
        }
    }

    /// <summary>One lane per compile slot, one bar per job: blue running, green done, yellow warnings, red errors.</summary>
    sealed class TimelineView : Panel
    {
        readonly Coordinator coordinator;
        const int RowHeight = 24, LabelWidth = 170, AxisHeight = 22;
        static readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>
        {
            ["running"] = Color.FromArgb(59, 130, 246), ["ok"] = Color.FromArgb(34, 163, 90), ["warn"] = Color.FromArgb(224, 168, 0),
            ["fail"] = Color.FromArgb(217, 54, 62), ["neterr"] = Color.FromArgb(150, 150, 150), ["lost"] = Color.FromArgb(150, 150, 150),
        };

        public TimelineView(Coordinator coordinator)
        {
            this.coordinator = coordinator;
            DoubleBuffered = true;
            AutoScroll = true;
            BackColor = Color.White;
            ResizeRedraw = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TranslateTransform(0, AutoScrollPosition.Y);
            List<(string label, string where, int lane)> lanes;
            List<JobRecord> jobs;
            lock (coordinator.Lock)
            {
                lanes = new List<(string, string, int)>();
                foreach (var a in coordinator.Agents)
                    for (int i = 0; i < Math.Max(a.Slots, a.Lanes.Count); i++) lanes.Add(($"{a.Name}  #{i + 1}", a.Name, i));
                for (int i = 0; i < Math.Max(coordinator.LocalSlots, coordinator.LocalLanes.Count); i++) lanes.Add(($"local  #{i + 1}", "local", i));
                jobs = coordinator.Jobs.Select(j => new JobRecord { File = j.File, Where = j.Where, Lane = j.Lane, Start = j.Start, End = j.End, Status = j.Status }).ToList();
            }
            AutoScrollMinSize = new Size(0, AxisHeight + lanes.Count * RowHeight + 4);

            var now = DateTime.Now;
            var t0 = jobs.Count > 0 ? jobs.Min(j => j.Start) : now;
            var t1 = jobs.Any(j => j.End == null) || jobs.Count == 0 ? now : jobs.Max(j => j.End.Value);
            double span = Math.Max(1, (t1 - t0).TotalSeconds) * 1.02;
            int width = Math.Max(50, ClientSize.Width - LabelWidth - 12);
            float X(DateTime t) => LabelWidth + (float)((t - t0).TotalSeconds / span * width);

            using (var grid = new Pen(Color.FromArgb(230, 230, 230)))
            using (var small = new Font(Font.FontFamily, 8f))
            {
                // Time axis with about eight ticks at a round step.
                double step = new[] { 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 }.FirstOrDefault(s => span / s <= 8);
                if (step == 0) step = 3600;
                for (double t = 0; t <= span; t += step)
                {
                    float x = LabelWidth + (float)(t / span * width);
                    g.DrawLine(grid, x, AxisHeight, x, AxisHeight + lanes.Count * RowHeight);
                    g.DrawString(t < 60 ? $"{t:0.#}s" : $"{t / 60:0.#}m", small, Brushes.Gray, x + 2, 4);
                }
                for (int i = 0; i < lanes.Count; i++)
                {
                    int y = AxisHeight + i * RowHeight;
                    if (i % 2 == 1) using (var stripe = new SolidBrush(Color.FromArgb(248, 248, 250))) g.FillRectangle(stripe, 0, y, ClientSize.Width, RowHeight);
                    g.DrawString(lanes[i].label, Font, Brushes.DimGray, new RectangleF(6, y + 4, LabelWidth - 10, RowHeight - 4));
                }
                var format = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
                foreach (var j in jobs)
                {
                    int row = lanes.FindIndex(l => l.where == j.Where && l.lane == j.Lane);
                    if (row < 0) continue;
                    float x0 = X(j.Start), x1 = Math.Max(x0 + 2, X(j.End ?? now));
                    var rect = new RectangleF(x0, AxisHeight + row * RowHeight + 3, Math.Max(1, x1 - x0 - 2), RowHeight - 6);
                    var color = Colors.TryGetValue(j.Status, out var c) ? c : Color.Gray;
                    using (var fill = new SolidBrush(color)) g.FillRectangle(fill, rect);
                    using (var edge = new Pen(ControlPaint.Dark(color, 0.1f))) g.DrawRectangle(edge, rect.X, rect.Y, rect.Width, rect.Height);
                    if (rect.Width > 24) g.DrawString(j.File, small, Brushes.White, rect, format);
                }
                if (jobs.Count == 0)
                    g.DrawString("No compile yet. Build with 'swarmbuild build <solution>' or use swarmbuild as the CMake compiler launcher.", Font, Brushes.Gray, LabelWidth, AxisHeight + 6);
            }
        }
    }
}
