// A small OpenCode chat window that sits at the right edge of the screen, beside any browser.
// It sees only what the user types or pastes. The "chat-window" agent has no tools.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using OpenCodeShared;

internal class ChatWindow : Form
{
    private const string WindowTitle = "OpenCode Chat";
    private const string AutoModel = "Auto (free models)", DefaultModel = "(OpenCode default)";
    private static readonly string PanelDir = Path.Combine(Application.StartupPath, "panel");

    private readonly RichTextBox log = new RichTextBox { Name = "log", AccessibleName = "Conversation" };
    private readonly TextBox input = new TextBox { Name = "input", AccessibleName = "Message" };
    private readonly ComboBox model = new ComboBox { Name = "model", AccessibleName = "Model" };
    private readonly Button send = new Button { Text = "Send" }, copy = new Button { Text = "Copy reply", Enabled = false },
                            fresh = new Button { Text = "New chat" };
    private readonly CheckBox onTop = new CheckBox { Text = "Keep on top", Checked = true, AutoSize = true };
    private readonly object runLock = new object();
    private Process running;
    private string session, sessionModel = "", lastReply = "";
    private int turn;
    private bool busy;

    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    [STAThread]
    private static void Main()
    {
        bool first;
        using (new Mutex(true, "OpenCodeChatWindow", out first))
        {
            if (!first) // already open: bring that window forward
            {
                IntPtr other = FindWindow(null, WindowTitle);
                if (other != IntPtr.Zero) { ShowWindow(other, 9); SetForegroundWindow(other); }
                return;
            }
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ChatWindow());
        }
    }

    private ChatWindow()
    {
        Text = WindowTitle;
        Font = new Font("Segoe UI", 10f);
        BackColor = Color.White;
        float scale;
        using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
        int pad = (int)(10 * scale);
        Padding = new Padding(pad);
        MinimumSize = new Size((int)(340 * scale), (int)(420 * scale));
        StartPosition = FormStartPosition.Manual;
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        int width = Math.Min((int)(420 * scale), area.Width);
        Bounds = new Rectangle(area.Right - width, area.Top, width, area.Height);
        TopMost = true;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, 0, 0, pad) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        model.Dock = DockStyle.Fill;
        model.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
        model.AutoCompleteSource = AutoCompleteSource.ListItems;
        model.Items.AddRange(new object[] { AutoModel, DefaultModel });
        top.Controls.Add(new Label { Text = "Model", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        top.Controls.Add(model, 1, 0);

        log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BorderStyle = BorderStyle.None;
        log.BackColor = Color.White; log.DetectUrls = false;

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = new Padding(0, pad, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        input.Multiline = true; input.AcceptsReturn = true; input.ScrollBars = ScrollBars.Vertical;
        input.Dock = DockStyle.Fill; input.Height = (int)(100 * scale); input.MaxLength = 100000;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        foreach (Button b in new[] { send, copy, fresh }) { b.AutoSize = true; b.UseVisualStyleBackColor = true; buttons.Controls.Add(b); }
        buttons.Controls.Add(onTop);
        var note = new Label
        {
            AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(width - 5 * pad, 0),
            Text = "This window cannot see your browser. What you type or paste is sent to the model's provider " +
                   "and kept in OpenCode's chat history. Ctrl+Enter = Send"
        };
        bottom.Controls.Add(input); bottom.Controls.Add(buttons); bottom.Controls.Add(note);
        bottom.Resize += delegate { note.MaximumSize = new Size(Math.Max(100, bottom.ClientSize.Width - pad), 0); };

        Controls.Add(log); Controls.Add(top); Controls.Add(bottom);

        send.Click += delegate { if (busy) Stop("Stopped."); else Ask(); };
        copy.Click += delegate
        {
            try { Clipboard.SetText(lastReply); }
            catch (ExternalException) { Info("The reply could not be copied. Try again."); }
        };
        fresh.Click += delegate { NewChat(); };
        onTop.CheckedChanged += delegate { TopMost = onTop.Checked; };
        input.KeyDown += delegate(object o, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (!busy) Ask(); }
        };
        FormClosing += delegate { Stop(null); };
        Shown += delegate { input.Focus(); LoadModels(); };

        string saved = null;
        try { saved = File.ReadAllText(Path.Combine(PanelDir, "model.txt")).Trim(); } catch { }
        model.Text = saved == null || saved == Runner.Auto ? AutoModel : saved == "" ? DefaultModel : saved;
        Say("OpenCode", "Hello! Type a question, or copy text from any page and paste it here.", Color.FromArgb(0, 90, 158));
    }

    private void Say(string who, string text, Color color)
    {
        log.SelectionStart = log.TextLength;
        log.SelectionColor = color;
        log.SelectionFont = new Font(log.Font, FontStyle.Bold);
        log.AppendText(who + "\n");
        log.SelectionColor = Color.Black;
        log.SelectionFont = log.Font;
        log.AppendText(text.Trim() + "\n\n");
        log.SelectionStart = log.TextLength;
        log.ScrollToCaret();
    }

    private void Info(string text) { Say("Status", text, Color.DimGray); }

    private static string FindCli()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"ai.opencode.desktop\cli");
        string best = null; Version bestVersion = null;
        if (Directory.Exists(root))
            foreach (string dir in Directory.GetDirectories(root))
            {
                string exe = Path.Combine(dir, "opencode-cli.exe"); Version v;
                if (File.Exists(exe) && Version.TryParse(Path.GetFileName(dir).Split('-')[0], out v) &&
                    (bestVersion == null || v > bestVersion)) { best = exe; bestVersion = v; }
            }
        if (best == null) throw new FileNotFoundException("The OpenCode desktop app's CLI was not found.");
        return best;
    }

    private static Process Launch(string args)
    {
        return Process.Start(new ProcessStartInfo(FindCli(), args)
        {
            WorkingDirectory = PanelDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        });
    }

    private void OnUi(Action action)
    {
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    private void LoadModels()
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            var names = new List<object>();
            try
            {
                using (Process p = Launch("models"))
                {
                    p.StandardInput.Close();
                    p.ErrorDataReceived += delegate { };
                    p.BeginErrorReadLine();
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                        if (Runner.ValidModel(line.Trim())) names.Add(line.Trim());
                }
            }
            catch (Exception e) { OnUi(delegate { Info(e.Message); }); }
            OnUi(delegate
            {
                string text = model.Text;
                model.Items.AddRange(names.ToArray());
                model.Text = text;
            });
        });
    }

    private void Ask()
    {
        string question = input.Text.Trim();
        if (question.Length == 0 || busy) return;
        string name = model.Text.Trim();
        if (name == AutoModel) name = Runner.Auto;
        else if (name == DefaultModel) name = "";
        else if (!Runner.ValidModel(name)) { Info("The model name is not valid."); return; }
        try { File.WriteAllText(Path.Combine(PanelDir, "model.txt"), name); } catch { }

        Say("You", question, Color.FromArgb(16, 124, 16));
        input.Clear();
        string oldSession = session ?? "", oldModel = sessionModel;
        int id;
        lock (runLock) { id = ++turn; busy = true; }
        send.Text = "Stop";
        ThreadPool.QueueUserWorkItem(delegate { Work(name, oldSession, oldModel, question, id); });
    }

    private void Work(string name, string oldSession, string oldModel, string prompt, int id)
    {
        RunResult r;
        try
        {
            Func<string, Process> start = delegate(string args)
            {
                lock (runLock)
                {
                    if (id != turn) throw new OperationCanceledException();
                    return running = Launch(args);
                }
            };
            r = new Runner(start, "chat-window", "Chat window", PanelDir).Run(name, oldSession, oldModel, prompt);
        }
        catch (Exception e) { r = new RunResult { Error = e.Message }; }
        OnUi(delegate
        {
            if (id != turn) return; // stopped, or a new chat was started
            lock (runLock) { running = null; busy = false; }
            send.Text = "Send";
            if (r.Session != null) { session = r.Session; sessionModel = r.Model ?? ""; }
            string reply = r.Reply.Trim();
            if (reply.Length > 0)
            {
                lastReply = reply;
                copy.Enabled = true;
                Say("OpenCode", reply, Color.FromArgb(0, 90, 158));
                if (!string.IsNullOrEmpty(r.Model))
                    Info("Model: " + r.Model + (r.NewChat ? "\nThe model changed, so earlier messages were not shared with it." : ""));
            }
            if (r.Error != null) Info(r.Error);
        });
    }

    private void Stop(string message)
    {
        lock (runLock)
        {
            turn++;
            Process p = running;
            running = null; busy = false;
            if (p != null) try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        }
        send.Text = "Send";
        if (message != null) Info(message);
    }

    private void NewChat()
    {
        Stop(null);
        session = null; sessionModel = ""; lastReply = "";
        copy.Enabled = false;
        log.Clear();
        Info("New chat started. The previous chat stays in OpenCode's history.");
    }
}
