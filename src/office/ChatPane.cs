// The chat panel shown inside Word, Excel and PowerPoint.
// Messages go to the OpenCode CLI on this computer, using the "office-panel" agent, which has no tools.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using OpenCodeShared;

namespace OpenCodeOffice
{
    [ComVisible(true)]
    [Guid("B3D7F0A2-91C4-4E6B-8A35-7C1E5D20F948")]
    [ProgId("OpenCodeOffice.ChatPane")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class ChatPane : UserControl
    {
        private const string DefaultModel = "(OpenCode default)", AutoModel = "Auto (free models)";
        private readonly RichTextBox log = new RichTextBox();
        private readonly TextBox input = new TextBox();
        private readonly ComboBox model = new ComboBox(), scope = new ComboBox();
        private readonly Button send = new Button(), apply = new Button(), undo = new Button(), fresh = new Button();
        private DocBridge bridge;
        private Snapshot snapshot;
        private List<Dictionary<string, object>> pending;
        private Process running;
        private string session, sessionModel = "";
        private int turn;
        private bool busy;
        private readonly object runLock = new object();

        public ChatPane()
        {
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.White;
            Padding = new Padding(8);

            log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BorderStyle = BorderStyle.None;
            log.BackColor = Color.White; log.DetectUrls = false;

            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            model.Dock = scope.Dock = DockStyle.Fill;
            model.DropDownStyle = ComboBoxStyle.DropDown;
            model.AutoCompleteMode = AutoCompleteMode.SuggestAppend;
            model.AutoCompleteSource = AutoCompleteSource.ListItems;
            scope.DropDownStyle = ComboBoxStyle.DropDownList;
            top.Controls.Add(new Label { Text = "Model", AutoSize = true, Margin = new Padding(0, 6, 6, 0) }, 0, 0);
            top.Controls.Add(model, 1, 0);
            top.Controls.Add(new Label { Text = "Send to AI", AutoSize = true, Margin = new Padding(0, 6, 6, 0) }, 0, 1);
            top.Controls.Add(scope, 1, 1);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1 };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            input.Multiline = true; input.Height = 80; input.Dock = DockStyle.Fill;
            input.ScrollBars = ScrollBars.Vertical; input.AcceptsReturn = true;
            var note = new Label
            {
                Dock = DockStyle.Fill, AutoSize = true, ForeColor = Color.DimGray,
                Text = "The selected content is sent to the model's provider and kept in OpenCode's chat history. Ctrl+Enter = Send"
            };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            Set(send, "Send", true); Set(apply, "Apply", false); Set(undo, "Undo", false); Set(fresh, "New chat", true);
            buttons.Controls.AddRange(new Control[] { send, apply, undo, fresh });
            bottom.Controls.Add(input); bottom.Controls.Add(buttons); bottom.Controls.Add(note);
            bottom.Resize += delegate { note.MaximumSize = new Size(Math.Max(100, bottom.ClientSize.Width - 8), 0); };

            Controls.Add(log); Controls.Add(top); Controls.Add(bottom);

            send.Click += delegate { if (!busy) Send(); else Stop("Stopped."); };
            apply.Click += delegate { ApplyPending(); };
            undo.Click += delegate { Undo(); };
            fresh.Click += delegate { NewChat(); };
            input.KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.Enter && !busy) { e.SuppressKeyPress = true; Send(); }
            };
        }

        private static void Set(Button b, string text, bool enabled)
        {
            b.Text = text; b.AutoSize = true; b.Enabled = enabled; b.UseVisualStyleBackColor = true;
        }

        private static string PanelDir
        {
            get { return Path.Combine(Path.GetDirectoryName(new Uri(typeof(ChatPane).Assembly.CodeBase).LocalPath), "panel"); }
        }

        internal void Start(object app)
        {
            if (bridge != null) return;
            bridge = new DocBridge(app);
            scope.Items.AddRange(new object[]
            {
                bridge.Kind == "Excel" ? "Whole sheet" : "Whole file",
                bridge.Kind == "PowerPoint" ? "This slide only" : "Selection only",
                "Nothing (chat only)"
            });
            scope.SelectedIndex = 0;
            undo.Visible = bridge.Kind == "Excel";
            model.Items.Add(AutoModel);
            model.Items.Add(DefaultModel);
            string saved = null;
            try { saved = File.ReadAllText(Path.Combine(PanelDir, "model.txt")).Trim(); } catch { }
            model.Text = saved == null || saved == Runner.Auto ? AutoModel : saved == "" ? DefaultModel : saved;
            Say("OpenCode", "Hello! What would you like to do with this " + bridge.Kind + " file? Changes are shown here first and made only when you press Apply.", Color.FromArgb(0, 90, 158));
            LoadModels();
        }

        // For checking the panel without calling a model.
        internal string TestCapture() { snapshot = bridge.Capture(scope.SelectedIndex); return snapshot.Text; }
        internal string TestReply(string reply) { ShowReply(reply); return ApplyPending(); }
        internal string TestUndo() { return Undo(); }
        internal int ModelCount { get { return model.Items.Count; } }

        private void Say(string who, string text, Color color)
        {
            log.SelectionStart = log.TextLength;
            log.SelectionColor = color; log.SelectionFont = new Font(log.Font, FontStyle.Bold);
            log.AppendText(who + "\n");
            log.SelectionColor = Color.Black; log.SelectionFont = log.Font;
            log.AppendText(text.Trim() + "\n\n");
            log.SelectionStart = log.TextLength; log.ScrollToCaret();
        }

        private void Info(string text) { Say("Panel", text, Color.DimGray); }

        private static string FindCli()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                       @"ai.opencode.desktop\cli");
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
                            if (Regex.IsMatch(line.Trim(), @"^[\w.-]+/\S+$")) names.Add(line.Trim());
                    }
                }
                catch { }
                OnUi(delegate
                {
                    string text = model.Text;
                    model.Items.AddRange(names.ToArray());
                    model.Text = text;
                });
            });
        }

        private void Send()
        {
            string question = input.Text.Trim();
            if (question.Length == 0 || busy) return;
            string name = model.Text.Trim();
            if (name == DefaultModel) name = "";
            else if (name == AutoModel) name = Runner.Auto;
            string prompt;
            pending = null; apply.Enabled = false;
            try
            {
                if (name != "" && name != Runner.Auto && !Runner.ValidModel(name))
                    throw new InvalidOperationException("The model name is not valid.");
                try { File.WriteAllText(Path.Combine(PanelDir, "model.txt"), name); } catch { }

                snapshot = bridge.Capture(scope.SelectedIndex);
                prompt = "Application: Microsoft " + bridge.Kind + "\n";
                if (snapshot.Doc != null)
                    prompt += DocBridge.Rules(bridge.Kind) + "\n<document>\n" +
                              Regex.Replace(snapshot.Text, "</document", "< /document", RegexOptions.IgnoreCase) + "\n</document>\n";
                else prompt += "No document content was shared, so do not propose changes.\n";
                prompt += "\nUser's request (reply in the same language and script as this request, unless it asks for another language):\n" + question;
            }
            catch (Exception e) { Info(e.Message); return; }

            Say("You", question, Color.FromArgb(16, 124, 16));
            input.Clear();
            int id; string oldSession = session ?? "", oldModel = sessionModel;
            lock (runLock) { id = ++turn; busy = true; }
            send.Text = "Stop";
            ThreadPool.QueueUserWorkItem(delegate { Work(name, oldSession, oldModel, prompt, id); });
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
                r = new Runner(start, "office-panel", "Office panel", PanelDir).Run(name, oldSession, oldModel, prompt);
            }
            catch (Exception e) { r = new RunResult { Error = e.Message }; }
            OnUi(delegate
            {
                if (id != turn) return; // stopped, or a new chat was started
                lock (runLock) { running = null; busy = false; }
                send.Text = "Send";
                if (r.Session != null) { session = r.Session; sessionModel = r.Model ?? ""; }
                if (r.Reply.Trim().Length > 0)
                {
                    ShowReply(r.Reply, r.Error == null);
                    if (!string.IsNullOrEmpty(r.Model))
                        Info("Model: " + r.Model + (r.NewChat ? "\nThe model changed, so earlier messages were not shared with it." : ""));
                }
                if (r.Error != null) Info(r.Error);
            });
        }

        private void ShowReply(string reply) { ShowReply(reply, true); }

        private void ShowReply(string reply, bool complete)
        {
            pending = null; apply.Enabled = false;
            Match m = Regex.Match(reply, @"```office-actions\s*(.*?)```", RegexOptions.Singleline);
            string text = m.Success ? reply.Remove(m.Index, m.Length).Trim() : reply.Trim();
            if (text.Length > 0) Say("OpenCode", text, Color.FromArgb(0, 90, 158));
            if (!m.Success || !complete) return;
            try
            {
                var items = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(m.Groups[1].Value) as object[];
                var list = new List<Dictionary<string, object>>();
                if (items != null)
                    foreach (object item in items)
                    {
                        var a = item as Dictionary<string, object>;
                        if (a == null) throw new ArgumentException();
                        list.Add(a);
                    }
                if (list.Count == 0) return;
                Say("Proposed changes (press Apply to make them)",
                    string.Join("\n", list.ConvertAll<string>(DocBridge.Describe).ToArray()), Color.FromArgb(164, 88, 0));
                pending = list; apply.Enabled = true;
            }
            catch (ArgumentException) { Info("The AI's changes were not in the right format, so Apply is off. Please ask again."); }
        }

        private string ApplyPending()
        {
            if (pending == null) return "nothing to apply";
            var list = pending;
            pending = null; apply.Enabled = false;
            string result;
            try
            {
                bridge.Apply(snapshot, list);
                result = "Changes applied. " + (bridge.Kind == "Excel"
                    ? "Press Undo in this panel to restore cell values. It does not undo formatting or charts."
                    : "To undo, click in the file and press Ctrl+Z.") + " The file has not been saved yet.";
            }
            catch (InvalidOperationException e) { result = e.Message; }
            catch (Exception e)
            {
                result = "Error: " + e.Message + "\nSome changes may have been made. Check the file and " +
                         (bridge.Kind == "Excel" ? "press Undo in this panel." : "press Ctrl+Z if needed.");
            }
            undo.Enabled = bridge.CanUndo;
            Info(result);
            return result;
        }

        private string Undo()
        {
            string result;
            try
            {
                int skipped = bridge.UndoExcel();
                result = skipped == 0 ? "The previous cell values have been restored."
                    : skipped + " cell(s) had changed since then and were left alone.";
            }
            catch (Exception e) { result = "Error: " + e.Message; }
            undo.Enabled = bridge.CanUndo;
            Info(result);
            return result;
        }

        private void Stop(string message)
        {
            lock (runLock)
            {
                turn++;
                Process p = running; running = null; busy = false;
                if (p != null) try { if (!p.HasExited) p.Kill(); } catch { }
            }
            send.Text = "Send";
            if (message != null) Info(message);
        }

        private void NewChat()
        {
            Stop(null);
            session = null; sessionModel = ""; snapshot = null; pending = null; apply.Enabled = false;
            log.Clear();
            Info("New chat started. The previous chat stays in OpenCode's history.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Stop(null);
            base.Dispose(disposing);
        }
    }
}
