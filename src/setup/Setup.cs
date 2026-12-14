// The setup window. The work is done in Installer.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("OpenCode Office Kit Setup")]
[assembly: AssemblyProduct("OpenCode Office Kit (unofficial)")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace OfficeKit
{
    internal class SetupWindow : Form
    {
        private readonly Installer installer = new Installer(null);
        private readonly FlowLayoutPanel choices = new FlowLayoutPanel(), done = new FlowLayoutPanel();
        private readonly TextBox log = new TextBox();
        private readonly ProgressBar bar = new ProgressBar();
        private readonly Button start = new Button(), close = new Button();
        private readonly Label title = new Label(), status = new Label();
        private readonly Dictionary<Part, CheckBox> boxes = new Dictionary<Part, CheckBox>();
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private readonly bool uninstall;
        private bool running;
        private readonly float scale;

        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int process);

        [STAThread]
        private static int Main(string[] args)
        {
            string test = args.FirstOrDefault(a => a.StartsWith("/test:"));
            if (test != null) return Test(test.Substring(6), args);
            bool first;
            using (new Mutex(true, "OpenCodeOfficeKitSetup", out first))
            {
                if (!first) return 1;
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SetupWindow(args.Contains("/uninstall")));
            }
            return 0;
        }

        // Installs the local parts into a folder of their own and touches nothing else. Used to check a build.
        private static int Test(string dir, string[] args)
        {
            AttachConsole(-1);
            var i = new Installer(Path.GetFullPath(dir));
            Directory.CreateDirectory(dir);
            using (var file = new StreamWriter(Path.Combine(dir, "test.log"), true) { AutoFlush = true })
            {
                i.Log = delegate(string s) { lock (file) file.WriteLine(s); };
                Part parts = Part.All & ~Part.OpenCode & ~Part.Chrome;
                if (args.Contains("/offline")) parts &= ~Part.OfficeTools;
                if (args.Contains("/uninstall")) i.Uninstall(); else i.Install(parts);
                file.WriteLine("problems: " + i.Problems.Count);
            }
            return i.Problems.Count;
        }

        private SetupWindow(bool uninstall)
        {
            this.uninstall = uninstall;
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = Installer.Product;
            Font = new Font("Segoe UI", 10f);
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Px(660), Math.Min(Px(640), Screen.PrimaryScreen.WorkingArea.Height - Px(50)));
            Padding = new Padding(Px(20));

            title.Dock = DockStyle.Top; title.Font = new Font("Segoe UI Semibold", 16f); title.Height = Px(42);
            title.Text = uninstall ? "Remove " + Installer.Product : Installer.Product;
            status.Dock = DockStyle.Top; status.Height = Px(48); status.ForeColor = Color.DimGray;
            status.Text = uninstall
                ? "This removes the kit. OpenCode itself, the browse tool and your documents stay. Close Word, Excel and PowerPoint first."
                : "Adds OpenCode to Word, Excel, PowerPoint and Chrome. Needs internet. Close Word, Excel and PowerPoint first.";

            foreach (FlowLayoutPanel p in new[] { choices, done })
            {
                p.Dock = DockStyle.Fill; p.FlowDirection = FlowDirection.TopDown; p.WrapContents = false; p.AutoScroll = true;
            }
            done.Visible = false;
            if (!uninstall) AddChoices();

            log.Dock = DockStyle.Fill; log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical;
            log.BackColor = Color.WhiteSmoke; log.BorderStyle = BorderStyle.None; log.Visible = false; log.AccessibleName = "Progress";
            bar.Dock = DockStyle.Bottom; bar.Height = Px(8); bar.Visible = false;

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = Px(54), Padding = new Padding(0, Px(12), 0, 0) };
            Style(start, uninstall ? "Remove" : "Install", true); Style(close, "Cancel", false);
            buttons.Controls.Add(close); buttons.Controls.Add(start);
            start.Click += delegate { Begin(); };
            close.Click += delegate { Close(); };
            AcceptButton = start;

            Controls.Add(choices); Controls.Add(done); Controls.Add(log); Controls.Add(bar); Controls.Add(buttons); Controls.Add(status); Controls.Add(title);
            FormClosing += OnClosingWindow;
        }

        private int Px(int value) { return (int)(value * scale); }

        private void Style(Button b, string text, bool main)
        {
            b.Text = text; b.AutoSize = true; b.MinimumSize = new Size(Px(110), Px(36)); b.FlatStyle = FlatStyle.Flat;
            b.BackColor = main ? Color.FromArgb(0, 90, 158) : Color.White;
            b.ForeColor = main ? Color.White : Color.Black;
            b.FlatAppearance.BorderColor = main ? b.BackColor : Color.Silver;
        }

        private void AddChoices()
        {
            bool office = new[] { "Word", "Excel", "PowerPoint" }.Any(Installer.HasOffice);
            bool chrome = Installer.FindBrowser("chrome.exe") != null, edge = Installer.FindBrowser("msedge.exe") != null;
            bool app = Installer.FindOpenCode() != null;
            Choice(Part.OpenCode, "OpenCode app", app ? "Already installed." : "Downloads the newest version from its maker (about 270 MB).", true, !app);
            Choice(Part.OfficePanel, "OpenCode panel in Word, Excel and PowerPoint",
                office ? "A chat beside your file. Changes are made only when you press Apply." : "Microsoft Office was not found on this computer.", office, office);
            Choice(Part.OfficeTools, "Office tools for OpenCode",
                "Lets OpenCode create and edit files in Documents\\OpenCode Office.", true, true);
            Choice(Part.Chrome, "Chrome control", chrome ? "Lets OpenCode use your Chrome. You press \"Add to Chrome\" once." : "Google Chrome was not found on this computer.", chrome, chrome);
            Choice(Part.SidePanel, "Side panel in Chrome and Edge", "A chat beside web pages. Needs three clicks at the end.", chrome || edge, chrome || edge);
            Choice(Part.UploadPages, "Upload Skill and Upload Plugin", "Two new pages in OpenCode's Settings.", true, true);
            Choice(Part.ChatWindow, "OpenCode Chat window", "A small chat window, in the Start menu.", true, true);
        }

        private void Choice(Part part, string name, string about, bool on, bool enabled)
        {
            var box = new CheckBox { Text = name, Checked = on, Enabled = enabled, AutoSize = true, Margin = new Padding(0, Px(6), 0, 0) };
            boxes[part] = box;
            choices.Controls.Add(box);
            choices.Controls.Add(new Label { Text = about, ForeColor = Color.DimGray, AutoSize = true, Margin = new Padding(Px(20), 0, 0, 0), MaximumSize = new Size(Px(580), 0) });
        }

        private void Begin()
        {
            Part parts = Part.None;
            foreach (var pair in boxes) if (pair.Value.Checked && pair.Value.Enabled) parts |= pair.Key;
            if (!uninstall && parts == Part.None) return;
            while ((uninstall || (parts & Part.OfficePanel) != 0) && Installer.OpenOfficeApps().Length > 0)
                if (MessageBox.Show(this, "Save your work and close " + string.Join(", ", Installer.OpenOfficeApps()) + ", then press Retry.", Text,
                        MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) == DialogResult.Cancel) return;

            running = true;
            choices.Visible = false; log.Visible = bar.Visible = true; start.Visible = false;
            title.Text = uninstall ? "Removing..." : "Installing...";
            status.Text = "This can take several minutes. Please keep this window open.";
            installer.Log = delegate(string s) { Ui(delegate { log.AppendText(s + Environment.NewLine); }); };
            installer.Progress = delegate(int n)
            {
                Ui(delegate
                {
                    bar.Style = n < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                    if (n >= 0) bar.Value = Math.Min(n, 100);
                });
            };
            installer.Cancel = cancel.Token;
            new Thread(delegate()
            {
                bool stopped = false;
                try { if (uninstall) installer.Uninstall(); else installer.Install(parts); }
                catch (OperationCanceledException) { stopped = true; }
                catch (Exception e) { installer.Problems.Add(e.Message); installer.Log(e.ToString()); }
                Ui(delegate { Finish(parts, stopped); });
            }) { IsBackground = true }.Start();
        }

        private void Ui(Action action) { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); } catch (InvalidOperationException) { } }

        private void Finish(Part parts, bool stopped)
        {
            running = false;
            bar.Visible = false;
            close.Text = "Close"; close.Enabled = true;
            try { File.WriteAllText(Path.Combine(installer.Root, "setup.log"), log.Text); } catch { }
            if (stopped) { Close(); return; }
            bool ok = installer.Problems.Count == 0;
            if (uninstall)
            {
                title.Text = ok ? "Removed" : "Some things could not be removed";
                status.Text = ok ? "To remove the side panel too, delete \"OpenCode Side Panel\" on the browser's Extensions page."
                                 : "Close OpenCode, Word, Excel and PowerPoint, then try again.";
                return;
            }
            title.Text = ok ? "Ready" : "Some parts were not installed";
            status.Text = ok ? "One last step for the side panel, then you can start." : "Run this setup again to retry. Parts that are ready stay as they are.";
            if (ok && (parts & Part.SidePanel) == 0) status.Text = "You can start now.";
            log.Visible = false; done.Visible = true;

            foreach (string problem in installer.Problems) Line("Not installed - " + problem, Color.Firebrick, false);
            if ((parts & Part.SidePanel) != 0 && Directory.Exists(installer.ExtensionDir))
            {
                Line("Add the side panel to Chrome (Chrome does not let a setup do this):", Color.Black, true);
                Line("1.  Press the two buttons below. The first copies the folder address.", Color.Black, false);
                var row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(Px(20), Px(4), 0, Px(4)) };
                Button copy = new Button(), open = new Button();
                Style(copy, "Copy folder address", false); Style(open, "Open Extensions page", false);
                copy.Click += delegate { try { Clipboard.SetText(installer.ExtensionDir); copy.Text = "Copied"; } catch (ExternalException) { } };
                open.Click += delegate { OpenExtensions(); };
                row.Controls.Add(copy); row.Controls.Add(open);
                done.Controls.Add(row);
                Line("2.  Turn on \"Developer mode\" at the top right of that page.", Color.Black, false);
                Line("3.  Press \"Load unpacked\", paste the address (Ctrl+V), press Enter, then \"Select Folder\".", Color.Black, false);
                Line("If the page did not open, type chrome://extensions in Chrome's address bar.", Color.DimGray, false);
            }
            Line("How to start", Color.Black, true);
            Line("Open OpenCode once and wait until it has loaded. Then open Word, Excel or PowerPoint and press \"OpenCode chat\" on the Home tab.", Color.Black, false);
            string exe = Installer.FindOpenCode();
            if (exe != null)
            {
                var run = new Button(); Style(run, "Open OpenCode", true); run.Margin = new Padding(Px(20), Px(6), 0, 0);
                run.Click += delegate { try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch (Exception e) { MessageBox.Show(this, e.Message, Text); } };
                done.Controls.Add(run);
            }
        }

        private void Line(string text, Color color, bool bold)
        {
            done.Controls.Add(new Label
            {
                Text = text, ForeColor = color, AutoSize = true, MaximumSize = new Size(Px(590), 0),
                Font = bold ? new Font(Font, FontStyle.Bold) : Font, Margin = new Padding(0, Px(bold ? 10 : 4), 0, 0)
            });
        }

        private void OpenExtensions()
        {
            string chrome = Installer.FindBrowser("chrome.exe"), edge = Installer.FindBrowser("msedge.exe");
            try { Process.Start(chrome ?? edge, chrome != null ? "chrome://extensions/" : "edge://extensions/"); }
            catch (Exception e) { MessageBox.Show(this, e.Message, Text); }
        }

        private void OnClosingWindow(object sender, FormClosingEventArgs e)
        {
            if (running)
            {
                e.Cancel = true;
                if (uninstall || MessageBox.Show(this, "Stop the installation?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                cancel.Cancel(); close.Enabled = false; status.Text = "Stopping...";
                return;
            }
            // Windows cannot delete a running program, so the last file goes a moment after this window closes.
            if (uninstall && title.Text == "Removed")
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rd /s /q \"" + installer.Root + "\"")
                    { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        }
    }
}
