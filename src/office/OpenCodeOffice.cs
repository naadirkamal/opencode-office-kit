// Adds an "OpenCode" tab to Word, Excel and PowerPoint.
// "OpenCode chat" opens the chat panel (ChatPane.cs); "Open in app" opens the desktop app.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Extensibility;
using Microsoft.Office.Core;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: ComVisible(false)]

namespace OpenCodeOffice
{
    [ComVisible(true)]
    [Guid("6E0B9C1D-5A34-4F0E-9B57-2D8C3A71E4F6")]
    [ProgId("OpenCodeOffice.Connect")]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class Connect : StandardOleMarshalObject, IDTExtensibility2, IRibbonExtensibility, ICustomTaskPaneConsumer
    {
        private object app;
        private bool ribbonLoaded;
        private ICTPFactory factory;
        private readonly Dictionary<int, _CustomTaskPane> panes = new Dictionary<int, _CustomTaskPane>();

        public void CTPFactoryAvailable(ICTPFactory ctpFactory) { factory = ctpFactory; }

        [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        // PowerPoint does not let add-ins read its window handle, so ask Windows for it.
        private static int ActiveFrame()
        {
            IntPtr h = GetActiveWindow();
            if (h != IntPtr.Zero) h = GetAncestor(h, 3); // the window that owns any popup
            if (h == IntPtr.Zero) using (Process me = Process.GetCurrentProcess()) h = me.MainWindowHandle;
            return unchecked((int)h.ToInt64());
        }

        // Each Office window has its own panel.
        private _CustomTaskPane Pane()
        {
            if (factory == null) throw new InvalidOperationException("Office did not make side panels available.");
            dynamic a = app;
            object window = null;
            try { window = a.ActiveWindow; } catch { }
            if (window == null) throw new InvalidOperationException("Open a file first.");
            dynamic w = window;
            int key = ((string)a.Name).Contains("PowerPoint") ? ActiveFrame() : Convert.ToInt32((object)w.Hwnd);
            _CustomTaskPane pane;
            if (panes.TryGetValue(key, out pane))
            {
                try { bool test = pane.Visible; return pane; }
                catch { panes.Remove(key); } // its window was closed
            }
            pane = (_CustomTaskPane)factory.CreateCTP("OpenCodeOffice.ChatPane", "OpenCode", window);
            pane.DockPosition = MsoCTPDockPosition.msoCTPDockPositionRight;
            pane.Width = 380;
            ((ChatPane)pane.ContentControl).Start(app);
            panes[key] = pane;
            return pane;
        }

        public void OnChat(IRibbonControl control)
        {
            try { _CustomTaskPane p = Pane(); p.Visible = !p.Visible; }
            catch (Exception e)
            {
                MessageBox.Show("The OpenCode panel could not be opened:\n" + e.Message, "OpenCode",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // Used to check the panel without calling a model.
        public string TestOpen()
        {
            try
            {
                _CustomTaskPane p = Pane(); p.Visible = true;
                return "visible=" + p.Visible + " width=" + p.Width;
            }
            catch (Exception e) { return "ERROR " + e; }
        }
        public int TestModels() { return ((ChatPane)Pane().ContentControl).ModelCount; }
        public string TestCapture() { try { return ((ChatPane)Pane().ContentControl).TestCapture(); } catch (Exception e) { return "ERROR " + e; } }
        public string TestReply(string reply) { try { return ((ChatPane)Pane().ContentControl).TestReply(reply); } catch (Exception e) { return "ERROR " + e; } }
        public string TestUndo() { try { return ((ChatPane)Pane().ContentControl).TestUndo(); } catch (Exception e) { return "ERROR " + e; } }

        public void OnConnection(object application, ext_ConnectMode mode, object addIn, ref Array custom)
        {
            app = application;
            try { ((dynamic)addIn).Object = this; } catch { }
        }

        public void OnDisconnection(ext_DisconnectMode mode, ref Array custom) { panes.Clear(); factory = null; app = null; }
        public void OnAddInsUpdate(ref Array custom) { }
        public void OnStartupComplete(ref Array custom) { }
        public void OnBeginShutdown(ref Array custom) { }

        public string GetCustomUI(string ribbonId)
        {
            return @"<customUI xmlns='http://schemas.microsoft.com/office/2009/07/customui' onLoad='OnRibbonLoad'>
  <ribbon><tabs>
  <tab idMso='TabHome'>
    <group id='grpOpenCodeHome' label='OpenCode'>
      <button id='btnChatHome' label='OpenCode chat' size='large' imageMso='ReviewNewComment'
        onAction='OnChat' screentip='OpenCode chat panel'
        supertip='Shows or hides the OpenCode chat beside this file. Changes are made only when you press Apply.'/>
    </group>
  </tab>
  <tab id='tabOpenCode' label='OpenCode' insertAfterMso='TabHome'>
    <group id='grpOpenCode' label='OpenCode'>
      <button id='btnChat' label='OpenCode chat' size='large' imageMso='ReviewNewComment'
        onAction='OnChat' screentip='OpenCode chat panel'
        supertip='Shows or hides the OpenCode chat beside this file. Changes are made only when you press Apply.'/>
      <button id='btnOpenCode' label='Open in app' size='large' imageMso='HyperlinkInsert'
        onAction='OnOpen' screentip='Open this file in the OpenCode app'
        supertip='Opens the folder of this file in OpenCode with the file name already typed in. The message is not sent automatically. Save and close the file before OpenCode edits it.'/>
    </group>
  </tab></tabs></ribbon>
</customUI>";
        }

        public void OnRibbonLoad(IRibbonUI ribbon) { ribbonLoaded = true; }

        // Used to check the add-in without launching OpenCode.
        public bool RibbonLoaded() { return ribbonLoaded; }
        public string PreviewLink() { return BuildLink(LocalPath(ActivePath())); }

        public void OnOpen(IRibbonControl control)
        {
            try
            {
                string office = ActivePath();
                string file = LocalPath(office);
                if (office != null && file == null)
                {
                    if (!Ask("This file could not be found on this computer. It may be online only.\n\n" +
                             "Open OpenCode without the file?")) return;
                }
                else if (file != null && HasUnsavedChanges())
                {
                    if (!Ask("This file has unsaved changes. OpenCode will only see the last saved version.\n\n" +
                             "Open OpenCode anyway?")) return;
                }
                Process.Start(new ProcessStartInfo(BuildLink(file)) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                MessageBox.Show("OpenCode could not be opened:\n" + e.Message, "OpenCode",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static bool Ask(string text)
        {
            return MessageBox.Show(text, "OpenCode", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) == DialogResult.Yes;
        }

        private dynamic ActiveDoc()
        {
            try
            {
                dynamic a = app;
                string name = (string)a.Name;
                if (name.Contains("Word")) return a.Documents.Count > 0 ? a.ActiveDocument : null;
                if (name.Contains("Excel")) return a.ActiveWorkbook;
                if (name.Contains("PowerPoint")) return a.Presentations.Count > 0 ? a.ActivePresentation : null;
            }
            catch { }
            return null;
        }

        // Null when there is no document or it has never been saved.
        private string ActivePath()
        {
            try
            {
                dynamic doc = ActiveDoc();
                if (doc == null || string.IsNullOrEmpty((string)doc.Path)) return null;
                return (string)doc.FullName;
            }
            catch { return null; }
        }

        private bool HasUnsavedChanges()
        {
            try { return Convert.ToInt32((object)ActiveDoc().Saved) == 0; }
            catch { return false; }
        }

        // OneDrive files are reported as https:// addresses; turn them into the synced local path.
        private static string LocalPath(string path)
        {
            if (path == null) return null;
            if (!path.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return File.Exists(path) ? path : null;

            using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers\OneDrive"))
            {
                if (root == null) return null;
                foreach (string name in root.GetSubKeyNames())
                using (RegistryKey key = root.OpenSubKey(name))
                {
                    string url = key.GetValue("UrlNamespace") as string;
                    string mount = key.GetValue("MountPoint") as string;
                    if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(mount)) continue;
                    url = url.TrimEnd('/') + "/";
                    if (!path.StartsWith(url, StringComparison.OrdinalIgnoreCase)) continue;

                    string rest = path.Substring(url.Length);
                    // Personal OneDrive puts an account id before the folders.
                    int slash = rest.IndexOf('/');
                    string[] options = slash > 0 ? new[] { rest, rest.Substring(slash + 1) } : new[] { rest };
                    foreach (string option in options)
                        foreach (string text in new[] { option, Uri.UnescapeDataString(option) })
                        {
                            try
                            {
                                string local = Path.Combine(mount, text.Replace('/', '\\'));
                                if (File.Exists(local)) return local;
                            }
                            catch (ArgumentException) { }
                        }
                }
            }
            return null;
        }

        private static string BuildLink(string file)
        {
            if (file != null)
                return "opencode://new-session?directory=" + Uri.EscapeDataString(Path.GetDirectoryName(file)) +
                       "&prompt=" + Uri.EscapeDataString("Work on this file: \"" + file + "\". ");

            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string work = Path.Combine(docs, "OpenCode Office");
            return "opencode://open-project?directory=" + Uri.EscapeDataString(Directory.Exists(work) ? work : docs);
        }
    }
}
