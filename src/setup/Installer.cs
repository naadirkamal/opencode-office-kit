// The steps of the setup, without any window. Everything is for the current user, so no administrator rights are needed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace OfficeKit
{
    [Flags]
    internal enum Part { None = 0, OpenCode = 1, UploadPages = 2, OfficePanel = 4, OfficeTools = 8, Chrome = 16, SidePanel = 32, ChatWindow = 64, All = 127 }

    internal class Installer
    {
        public const string Version = "1.0.0", Product = "OpenCode Office Kit";
        private const string OpenCodeUrl = "https://github.com/anomalyco/opencode/releases/latest/download/opencode-desktop-win-{0}.exe";
        private const string OpenCodeSigner = "Anomaly Innovations";
        private const string UvUrl = "https://github.com/astral-sh/uv/releases/download/0.13.7/uv-x86_64-pc-windows-msvc.zip";
        private const string UvSha256 = "0cdc5b38fe5a8168ed6a25814f5ba43c21d313dd3187314fccb37b7cec46e021";
        private const string BrowseUrl = "https://opencode.ai/browse/install.ps1";
        private const string PluginId = "opencode-skill-upload", HostName = "com.opencode.browser_panel";
        // Package versions newer than this date are ignored, so every computer gets the set that was tested.
        private const string PackagesUntil = "2026-12-14";

        private static readonly string[][] AddInClasses =
        {
            new[] { "OpenCodeOffice.Connect", "{6E0B9C1D-5A34-4F0E-9B57-2D8C3A71E4F6}" },
            new[] { "OpenCodeOffice.ChatPane", "{B3D7F0A2-91C4-4E6B-8A35-7C1E5D20F948}" },
        };
        private static readonly string[] OfficeApps = { "Word", "Excel", "PowerPoint" };
        private static readonly string[] BrowserKeys = { @"Software\Google\Chrome", @"Software\Microsoft\Edge" };

        public readonly string Root, ConfigDir, WorkDir;
        private readonly string registry; // a prefix under HKEY_CURRENT_USER, used only by the test mode
        private readonly bool test;
        public Action<string> Log = delegate { };
        public Action<int> Progress = delegate { }; // percent, or -1 when unknown
        public CancellationToken Cancel = CancellationToken.None;
        public readonly List<string> Problems = new List<string>();

        public Installer(string testDir)
        {
            test = testDir != null;
            string home = testDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Root = Path.Combine(home, "OpenCodeKit");
            string xdg = test ? null : Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            ConfigDir = Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "opencode");
            WorkDir = Path.Combine(test ? Path.Combine(home, "Documents") : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenCode Office");
            registry = test ? @"Software\OpenCodeKitTest\" : "";
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        public string ExtensionDir { get { return Path.Combine(Root, @"browser\extension"); } }

        // ---- What is on this computer ----

        public static string FindOpenCode()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string exe = Path.Combine(local, @"Programs\ai.opencode.desktop\OpenCode.exe");
            if (File.Exists(exe)) return exe;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\opencode\shell\open\command"))
            {
                string command = key == null ? null : key.GetValue(null) as string;
                if (command == null || !command.StartsWith("\"")) return null;
                exe = command.Split('"')[1];
                return File.Exists(exe) ? exe : null;
            }
        }

        public static bool HasOffice(string app) { using (RegistryKey k = Registry.ClassesRoot.OpenSubKey(app + @".Application\CLSID")) return k != null; }

        public static string FindBrowser(string exe)
        {
            foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                using (RegistryKey key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                {
                    string path = key == null ? null : key.GetValue(null) as string;
                    if (path != null && File.Exists(path.Trim('"'))) return path.Trim('"');
                }
            return null;
        }

        public static string[] OpenOfficeApps()
        {
            return new[] { "WINWORD", "EXCEL", "POWERPNT" }.Where(n => Process.GetProcessesByName(n).Length > 0)
                .Select(n => n == "WINWORD" ? "Word" : n == "EXCEL" ? "Excel" : "PowerPoint").ToArray();
        }

        // ---- Install ----

        public void Install(Part parts)
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(WorkDir);
            // Uninstall is registered first, so an interrupted setup can still be removed.
            if (!test) RegisterUninstall();
            Step(parts, Part.OpenCode, "OpenCode", InstallOpenCode);
            Step(parts, Part.UploadPages, "Upload Skill and Upload Plugin pages", InstallUploadPages);
            Step(parts, Part.OfficePanel, "OpenCode panel in Word, Excel and PowerPoint", InstallOfficePanel);
            Step(parts, Part.SidePanel, "Chrome and Edge side panel", InstallSidePanel);
            Step(parts, Part.ChatWindow, "OpenCode Chat window", InstallChatWindow);
            Step(parts, Part.OfficeTools, "Word, Excel and PowerPoint tools for OpenCode", InstallOfficeTools);
            Step(parts, Part.Chrome, "Chrome control", InstallBrowse);
        }

        private void Step(Part parts, Part part, string name, Action action)
        {
            if ((parts & part) == 0) return;
            Cancel.ThrowIfCancellationRequested();
            Log("");
            Log(name + "...");
            Progress(-1);
            try { action(); Log("   Done."); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                // One failed part must not stop the others.
                Log("   FAILED: " + e.Message);
                Problems.Add(name + ": " + e.Message);
            }
            Progress(0);
        }

        private void InstallOpenCode()
        {
            if (FindOpenCode() != null) { Log("   OpenCode is already installed."); return; }
            bool arm = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE")) == "ARM64";
            string exe = Path.Combine(Path.GetTempPath(), "opencode-setup-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                Download(string.Format(OpenCodeUrl, arm ? "arm64" : "x64"), exe);
                string signer = Signature.Signer(exe);
                if (signer == null || signer.IndexOf(OpenCodeSigner, StringComparison.Ordinal) < 0)
                    throw new InvalidOperationException("the downloaded OpenCode setup is not signed by its maker, so it was not run");
                Log("   Installing OpenCode...");
                int code = Run(exe, "/S", null, null, 15);
                if (FindOpenCode() == null) throw new InvalidOperationException("OpenCode's own setup did not finish (code " + code + ")");
            }
            finally { TryDelete(exe); }
        }

        private void InstallUploadPages()
        {
            string target = Path.Combine(ConfigDir, "plugins", PluginId);
            Extract("upload-pages/", target);
        }

        private void InstallOfficePanel()
        {
            string[] apps = test ? OfficeApps : OfficeApps.Where(HasOffice).ToArray();
            if (apps.Length == 0) throw new InvalidOperationException("Microsoft Office was not found. Install Office, then run this setup again");
            string[] open = test ? new string[0] : OpenOfficeApps();
            string dll = Path.Combine(Root, @"office\OpenCodeOffice.dll");
            if (open.Length > 0 && File.Exists(dll)) throw new InvalidOperationException("close " + string.Join(", ", open) + ", then run this setup again");
            Extract("office/", Path.Combine(Root, "office"));

            string assembly = AssemblyName.GetAssemblyName(dll).FullName, codeBase = "file:///" + dll.Replace('\\', '/');
            foreach (string[] c in AddInClasses)
            {
                Set(@"Software\Classes\" + c[0], null, c[0]);
                Set(@"Software\Classes\" + c[0] + @"\CLSID", null, c[1]);
                // Once for 64-bit Office and once for 32-bit Office.
                foreach (string view in new[] { "", @"WOW6432Node\" })
                {
                    string key = @"Software\Classes\" + view + @"CLSID\" + c[1];
                    Set(key, null, c[0]);
                    Set(key + @"\ProgId", null, c[0]);
                    Set(key + @"\Implemented Categories\{62C8FE65-4EBB-45E7-B440-6E39B2CDBF29}", null, "");
                    if (c[0].EndsWith("ChatPane")) Set(key + @"\Control", null, "");
                    Set(key + @"\InprocServer32", null, "mscoree.dll");
                    Set(key + @"\InprocServer32", "ThreadingModel", "Both");
                    foreach (string sub in new[] { "", @"\1.0.0.0" })
                    {
                        Set(key + @"\InprocServer32" + sub, "Class", c[0]);
                        Set(key + @"\InprocServer32" + sub, "Assembly", assembly);
                        Set(key + @"\InprocServer32" + sub, "RuntimeVersion", "v4.0.30319");
                        Set(key + @"\InprocServer32" + sub, "CodeBase", codeBase);
                    }
                }
            }
            foreach (string app in apps)
            {
                string key = @"Software\Microsoft\Office\" + app + @"\Addins\OpenCodeOffice.Connect";
                Set(key, "FriendlyName", "OpenCode");
                Set(key, "Description", "Chat with OpenCode beside this file");
                Set(key, "LoadBehavior", 3);
                Log("   Added to " + app + ".");
            }
            if (open.Length > 0) Log("   Close and reopen " + string.Join(", ", open) + " to see the OpenCode button.");
        }

        private void InstallSidePanel()
        {
            Extract("browser/", Path.Combine(Root, "browser"));
            string host = Path.Combine(Root, @"browser\host"), manifest = Path.Combine(host, HostName + ".json");
            string origin = File.ReadAllText(Path.Combine(host, "origin.txt")).Trim();
            WriteText(manifest, "{\n  \"name\": " + Jsonc.Quote(HostName) +
                ",\n  \"description\": \"Connects the OpenCode side panel to the OpenCode CLI\",\n  \"path\": " +
                Jsonc.Quote(Path.Combine(host, "OpenCodeHost.exe")) + ",\n  \"type\": \"stdio\",\n  \"allowed_origins\": [" + Jsonc.Quote(origin) + "]\n}\n");
            foreach (string browser in BrowserKeys) Set(browser + @"\NativeMessagingHosts\" + HostName, null, manifest);
        }

        private void InstallChatWindow()
        {
            string exe = Path.Combine(Root, @"chat\OpenCodeChat.exe");
            foreach (Process p in test ? new Process[0] : Process.GetProcessesByName("OpenCodeChat")) try { p.CloseMainWindow(); p.WaitForExit(5000); } catch { }
            Extract("chat/", Path.Combine(Root, "chat"));
            if (!test) Shortcut(ChatShortcut, exe);
        }

        private void InstallOfficeTools()
        {
            string tools = Path.Combine(Root, "tools"), uv = Path.Combine(tools, "uv.exe"), bin = Path.Combine(tools, "bin");
            Directory.CreateDirectory(bin);
            if (!File.Exists(uv))
            {
                string zip = Path.Combine(tools, "uv.zip");
                try
                {
                    Download(UvUrl, zip);
                    if (Sha256(zip) != UvSha256) throw new InvalidOperationException("the downloaded tool installer is damaged. Try again");
                    using (ZipArchive archive = ZipFile.OpenRead(zip)) archive.GetEntry("uv.exe").ExtractToFile(uv, true);
                }
                finally { TryDelete(zip); }
            }
            Progress(-1);
            // All of it stays in our own folder: the person's own Python is neither needed nor changed.
            var env = new Dictionary<string, string>
            {
                { "UV_TOOL_DIR", Path.Combine(tools, "packages") }, { "UV_TOOL_BIN_DIR", bin },
                { "UV_PYTHON_INSTALL_DIR", Path.Combine(tools, "python") }, { "UV_CACHE_DIR", Path.Combine(tools, "cache") },
                { "UV_PYTHON_PREFERENCE", "only-managed" }, { "UV_LINK_MODE", "copy" }, { "UV_NO_CONFIG", "1" }, { "UV_NO_PROGRESS", "1" },
                { "UV_PYTHON_INSTALL_BIN", "0" }, { "UV_PYTHON_INSTALL_REGISTRY", "0" }, { "PYTHONHOME", null }, { "PYTHONPATH", null },
            };
            var packages = new[]
            {
                new[] { "Word", "office-word-mcp-server==1.1.11" },
                new[] { "Excel", "excel-mcp-server==2.3.8" },
                new[] { "PowerPoint", "office-powerpoint-mcp-server==2.0.7 --with \"mcp[cli]<2\"" },
            };
            foreach (string[] p in packages)
            {
                Cancel.ThrowIfCancellationRequested();
                Log("   Downloading the " + p[0] + " tools...");
                int code = Run(uv, "tool install --quiet --force --python 3.12 --exclude-newer " + PackagesUntil + " " + p[1], env, tools, 20);
                if (code != 0) throw new InvalidOperationException("the " + p[0] + " tools could not be installed. Check the internet connection and try again");
            }
            try { Directory.Delete(Path.Combine(tools, "cache"), true); } catch { }

            AddServer("office-word", Path.Combine(bin, "word_mcp_server.exe"));
            AddServer("office-excel", Path.Combine(bin, "excel-mcp-server.exe"), "stdio", "--allow-dir", WorkDir);
            AddServer("office-powerpoint", Path.Combine(bin, "ppt_mcp_server.exe"));
        }

        private void InstallBrowse()
        {
            if (test) { Log("   Skipped in test mode."); return; }
            string script = Path.Combine(Path.GetTempPath(), "browse-install-" + Guid.NewGuid().ToString("N") + ".ps1");
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".local\bin\browse.exe");
            try
            {
                Download(BrowseUrl, script);
                Progress(-1);
                Log("   A Chrome page opens now. Press \"Add to Chrome\" there. This setup waits up to 3 minutes.");
                string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                Run(shell, "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" --agent opencode --wait-seconds 180", null, null, 10);
                if (!File.Exists(exe)) throw new InvalidOperationException("the browse tool could not be installed");
                if (Jsonc.Get(ReadConfig(), "mcp", "servers", "browse") == null) throw new InvalidOperationException("the browse tool was not added to OpenCode");
            }
            finally { TryDelete(script); }
        }

        // ---- OpenCode's config ----

        private string ConfigFile
        {
            get
            {
                string json = Path.Combine(ConfigDir, "opencode.json"), jsonc = json + "c";
                return !File.Exists(json) && File.Exists(jsonc) ? jsonc : json;
            }
        }

        private string ReadConfig() { return File.Exists(ConfigFile) ? File.ReadAllText(ConfigFile) : ""; }

        private void SaveConfig(string before, string after)
        {
            if (before == after) return;
            Directory.CreateDirectory(ConfigDir);
            string file = ConfigFile;
            // The first copy is the person's own file; later runs must not replace it.
            if (File.Exists(file) && !File.Exists(file + ".before-office-kit")) File.Copy(file, file + ".before-office-kit");
            string temp = file + ".new";
            WriteText(temp, after);
            if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
        }

        private void AddServer(string name, string exe, params string[] args)
        {
            string before = ReadConfig(), text = before.Trim() == "" ? "{\n  \"$schema\": \"https://opencode.ai/config.json\"\n}\n" : before;
            string old = Jsonc.Get(text, "mcp", "servers", name);
            string command = old == null ? null : Jsonc.Get(old, "command");
            if (command != null && !Mine(command))
            {
                var parts = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<string[]>(command);
                if (parts.Length > 0 && File.Exists(parts[0])) { Log("   " + name + " was already set up in OpenCode and was left as it is."); return; }
            }
            string list = string.Join(", ", new[] { exe }.Concat(args).Select(Jsonc.Quote).ToArray());
            SaveConfig(before, Jsonc.Set(text, "{\n        \"type\": \"local\",\n        \"command\": [" + list + "],\n        \"cwd\": " +
                Jsonc.Quote(WorkDir) + ",\n        \"protocol\": \"legacy\"\n      }", "mcp", "servers", name));
        }

        // True for a command that runs something from this kit's folder.
        private bool Mine(string command)
        {
            return command.IndexOf(Jsonc.Quote(Root + "\\").Trim('"'), StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---- Uninstall ----

        public void Uninstall()
        {
            Log("Removing " + Product + "...");
            Attempt("OpenCode settings", delegate
            {
                string before = ReadConfig(), text = before;
                foreach (string name in new[] { "office-word", "office-excel", "office-powerpoint" })
                {
                    string command = Jsonc.Get(text, "mcp", "servers", name, "command");
                    if (command != null && Mine(command)) text = Jsonc.Remove(text, "mcp", "servers", name);
                }
                SaveConfig(before, text);
            });
            Attempt("Upload pages", delegate { DeleteTree(Path.Combine(ConfigDir, "plugins", PluginId)); });
            Attempt("Office panel", delegate
            {
                // Leave the registration alone when it belongs to another copy of the add-in.
                string code = Read(@"Software\Classes\CLSID\" + AddInClasses[0][1] + @"\InprocServer32", "CodeBase");
                if (code == null || code.IndexOf(Root.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) < 0) return;
                foreach (string app in OfficeApps) DeleteKey(@"Software\Microsoft\Office\" + app + @"\Addins\OpenCodeOffice.Connect");
                foreach (string[] c in AddInClasses)
                {
                    DeleteKey(@"Software\Classes\" + c[0]);
                    DeleteKey(@"Software\Classes\CLSID\" + c[1]);
                    DeleteKey(@"Software\Classes\WOW6432Node\CLSID\" + c[1]);
                }
            });
            Attempt("Side panel", delegate
            {
                foreach (string browser in BrowserKeys)
                {
                    string key = browser + @"\NativeMessagingHosts\" + HostName, value = Read(key, null);
                    if (value != null && value.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) DeleteKey(key);
                }
            });
            if (!test)
            {
                TryDelete(ChatShortcut);
                foreach (Process p in Process.GetProcessesByName("OpenCodeChat")) try { p.Kill(); p.WaitForExit(5000); } catch { }
            }
            Attempt("Files", delegate
            {
                StopTools();
                foreach (string dir in new[] { "office", "browser", "chat", "tools" }) DeleteTree(Path.Combine(Root, dir));
            });
            // Kept until everything else is gone, so a failed removal can be repeated from Windows Settings.
            if (Problems.Count == 0 && !test) DeleteKey(UninstallKey);
        }

        private void Attempt(string name, Action action)
        {
            try { action(); } catch (Exception e) { Log("   " + name + ": " + e.Message); Problems.Add(name + ": " + e.Message); }
        }

        // OpenCode keeps the Office tools running; only those started from our folder are stopped.
        private void StopTools()
        {
            string tools = Path.Combine(Root, "tools") + "\\";
            foreach (Process p in Process.GetProcesses())
                try { if (p.MainModule.FileName.StartsWith(tools, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); } } catch { }
        }

        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenCodeOfficeKit";

        private void RegisterUninstall()
        {
            string me = Assembly.GetExecutingAssembly().Location, copy = Path.Combine(Root, "Setup.exe");
            if (!string.Equals(me, copy, StringComparison.OrdinalIgnoreCase)) File.Copy(me, copy, true);
            Set(UninstallKey, "DisplayName", Product);
            Set(UninstallKey, "DisplayVersion", Version);
            Set(UninstallKey, "Publisher", Product + " (unofficial)");
            Set(UninstallKey, "InstallLocation", Root);
            Set(UninstallKey, "UninstallString", "\"" + copy + "\" /uninstall");
            Set(UninstallKey, "NoModify", 1);
            Set(UninstallKey, "NoRepair", 1);
        }

        // ---- Helpers ----

        private static string ChatShortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "OpenCode Chat.lnk"); } }

        private static void Shortcut(string file, string target)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(file);
            link.TargetPath = target;
            link.WorkingDirectory = Path.GetDirectoryName(target);
            link.Save();
        }

        private void Set(string key, string name, object value)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(registry + key))
                k.SetValue(name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String);
        }

        private string Read(string key, string name) { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(registry + key)) return k == null ? null : k.GetValue(name) as string; }

        private void DeleteKey(string key) { Registry.CurrentUser.DeleteSubKeyTree(registry + key, false); }

        private static void WriteText(string file, string text) { File.WriteAllText(file, text, new UTF8Encoding(false)); }

        private static void TryDelete(string file) { try { File.Delete(file); } catch { } }

        // Directory.Delete fails on the folder links that uv makes for Python, and on read-only files.
        private static void DeleteTree(string dir)
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists) return;
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                foreach (FileInfo file in info.GetFiles()) { file.Attributes = FileAttributes.Normal; file.Delete(); }
                foreach (DirectoryInfo sub in info.GetDirectories()) DeleteTree(sub.FullName);
            }
            info.Delete(false); // a link is removed without touching what it points to
        }

        // Writes the files that travel inside this program.
        private static void Extract(string prefix, string target)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    string name = e.FullName.Replace('\\', '/');
                    if (!name.StartsWith(prefix) || name.EndsWith("/")) continue;
                    string file = Path.Combine(target, name.Substring(prefix.Length).Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    e.ExtractToFile(file, true);
                }
        }

        private static string Sha256(string file)
        {
            using (SHA256 sha = SHA256.Create()) using (Stream s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        private void Download(string url, string file)
        {
            for (int attempt = 1; ; attempt++)
                try { DownloadOnce(url, file); return; }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    TryDelete(file);
                    if (attempt == 3) throw new InvalidOperationException("download failed. Check the internet connection. " + e.Message);
                    Log("   The download stopped. Trying again...");
                    Thread.Sleep(3000);
                }
        }

        private void DownloadOnce(string url, string file)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "opencode-office-kit/" + Version;
            request.Timeout = 60000; request.ReadWriteTimeout = 60000;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (Stream from = response.GetResponseStream()) using (Stream to = File.Create(file))
            {
                long total = response.ContentLength, done = 0;
                if (total > 10 * 1024 * 1024) Log("   Downloading " + total / (1024 * 1024) + " MB...");
                var buffer = new byte[81920]; int n;
                while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Cancel.ThrowIfCancellationRequested();
                    to.Write(buffer, 0, n);
                    done += n;
                    if (total > 0) Progress((int)(done * 100 / total));
                }
                if (total > 0 && done != total) throw new IOException("The file is incomplete.");
            }
        }

        private int Run(string exe, string args, Dictionary<string, string> env, string cwd, int minutes)
        {
            var info = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = cwd ?? Path.GetTempPath()
            };
            if (env != null) foreach (var pair in env)
            {
                if (pair.Value == null) info.EnvironmentVariables.Remove(pair.Key);
                else info.EnvironmentVariables[pair.Key] = pair.Value;
            }
            using (var p = new Process { StartInfo = info })
            {
                DataReceivedEventHandler show = delegate(object o, DataReceivedEventArgs e) { if (!string.IsNullOrWhiteSpace(e.Data)) Log("      " + e.Data.Trim()); };
                p.OutputDataReceived += show; p.ErrorDataReceived += show;
                p.Start();
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                DateTime limit = DateTime.UtcNow.AddMinutes(minutes);
                // Only the program itself is waited for: one it leaves running would hold the output open.
                while (!p.WaitForExit(250))
                {
                    if (!Cancel.IsCancellationRequested && DateTime.UtcNow < limit) continue;
                    try { p.Kill(); } catch { }
                    Cancel.ThrowIfCancellationRequested();
                    throw new TimeoutException("it took too long");
                }
                Thread.Sleep(200);
                return p.ExitCode;
            }
        }
    }

    /// <summary>Reads who signed a program, after Windows has checked that the signature is valid.</summary>
    internal static class Signature
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfo { public int Size; public string Path; public IntPtr File, Subject; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Union; public IntPtr File;
            public int StateAction; public IntPtr State, Url; public int Flags, UiContext; public IntPtr Settings;
        }

        [DllImport("wintrust.dll")] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

        public static string Signer(string path)
        {
            var info = new FileInfo { Size = Marshal.SizeOf(typeof(FileInfo)), Path = path };
            IntPtr p = Marshal.AllocHGlobal(info.Size);
            try
            {
                Marshal.StructureToPtr(info, p, false);
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                // No windows, no revocation lookup, one file, no kept state.
                var data = new TrustData { Size = Marshal.SizeOf(typeof(TrustData)), Ui = 2, Union = 1, File = p };
                if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return null;
                return new X509Certificate2(X509Certificate.CreateFromSignedFile(path)).Subject;
            }
            finally { Marshal.DestroyStructure(p, typeof(FileInfo)); Marshal.FreeHGlobal(p); }
        }
    }
}
