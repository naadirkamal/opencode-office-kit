// Connects the Chrome/Edge extension to the OpenCode CLI (native messaging).
// The browser starts this program. It opens no network port and can only list models
// or send a message to the "browser-panel" agent, which has no tools.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using OpenCodeShared;

internal static class OpenCodeHost
{
    private const int MaxInput = 4 * 1024 * 1024, MaxText = 100000;
    private static readonly Stream Out = Console.OpenStandardOutput();
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    private static readonly object OutLock = new object(), ChildLock = new object();
    private static Process child;
    private static bool closing;

    private static int Main(string[] args)
    {
        string root = Path.GetDirectoryName(Path.GetDirectoryName(typeof(OpenCodeHost).Assembly.Location));
        string allowed = File.ReadAllText(Path.Combine(root, "host", "origin.txt")).Trim();
        if (args.Length == 0 || args[0] != allowed) return 2;

        Stream input = Console.OpenStandardInput();
        Dictionary<string, object> request;
        try { request = Read(input); }
        catch (Exception) { return 3; }
        if (request == null) return 0;

        var worker = new Thread(delegate()
        {
            try { Handle(request, Path.Combine(root, "panel")); }
            catch (Exception e) { Error(e.Message); }
            Send(new Dictionary<string, object> { { "type", "done" } });
        }) { IsBackground = true };
        worker.Start();

        // The browser closes our input when the user presses Stop or closes the panel.
        var buffer = new byte[4096];
        try { while (input.Read(buffer, 0, buffer.Length) > 0) { } } catch (IOException) { }
        lock (ChildLock)
        {
            closing = true;
            if (child != null) try { if (!child.HasExited) child.Kill(); } catch (Exception) { }
        }
        return 0;
    }

    private static byte[] Exactly(Stream s, int count)
    {
        var data = new byte[count]; int got = 0;
        while (got < count)
        {
            int n = s.Read(data, got, count - got);
            if (n == 0) return null;
            got += n;
        }
        return data;
    }

    private static Dictionary<string, object> Read(Stream s)
    {
        byte[] head = Exactly(s, 4);
        if (head == null) return null;
        int length = BitConverter.ToInt32(head, 0);
        if (length <= 0 || length > MaxInput) throw new InvalidDataException();
        byte[] body = Exactly(s, length);
        return body == null ? null : Json.DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>;
    }

    private static void Send(Dictionary<string, object> message)
    {
        byte[] body = Encoding.UTF8.GetBytes(Json.Serialize(message));
        lock (OutLock)
        {
            try
            {
                Out.Write(BitConverter.GetBytes(body.Length), 0, 4);
                Out.Write(body, 0, body.Length);
                Out.Flush();
            }
            catch (IOException) { }
        }
    }

    private static void Error(string text)
    {
        Send(new Dictionary<string, object> { { "type", "error" }, { "message", text.Length > 2000 ? text.Substring(0, 2000) : text } });
    }

    private static object Get(object o, string key)
    {
        var d = o as Dictionary<string, object>; object v;
        return d != null && d.TryGetValue(key, out v) ? v : null;
    }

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

    private static Process Launch(string args, string dir)
    {
        lock (ChildLock)
        {
            if (closing) throw new OperationCanceledException();
            child = Process.Start(new ProcessStartInfo(FindCli(), args)
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            });
            return child;
        }
    }

    private static void Handle(Dictionary<string, object> request, string dir)
    {
        string cmd = Get(request, "cmd") as string;
        if (cmd == "models") Models(dir);
        else if (cmd == "run") Run(request, dir);
        else Error("Unknown request.");
    }

    private static void Models(string dir)
    {
        var names = new List<string>();
        Process p = Launch("models", dir);
        p.StandardInput.Close();
        p.ErrorDataReceived += delegate { };
        p.BeginErrorReadLine();
        string line;
        while ((line = p.StandardOutput.ReadLine()) != null)
            if (Regex.IsMatch(line.Trim(), @"^[\w.-]+/\S+$") && names.Count < 5000) names.Add(line.Trim());
        Send(new Dictionary<string, object> { { "type", "models" }, { "names", names } });
    }

    private static void Run(Dictionary<string, object> request, string dir)
    {
        string prompt = Get(request, "prompt") as string;
        if (string.IsNullOrEmpty(prompt)) { Error("The message is empty."); return; }
        string session = Get(request, "session") as string ?? "";
        if (session != "" && !Runner.ValidSession(session)) { Error("The chat ID is not valid."); return; }

        Func<string, Process> start = delegate(string args) { return Launch(args, dir); };
        RunResult r = new Runner(start, "browser-panel", "Browser panel", dir).Run(
            Get(request, "model") as string ?? "", session, Get(request, "sessionModel") as string ?? "", prompt);
        if (r.Session != null)
            Send(new Dictionary<string, object> {
                { "type", "session" }, { "id", r.Session }, { "model", r.Model ?? "" }, { "newChat", r.NewChat } });
        if (r.Reply.Length > MaxText) Error("The reply was too long to show.");
        else if (r.Reply.Trim() != "") Send(new Dictionary<string, object> { { "type", "text" }, { "text", r.Reply } });
        if (r.Error != null) Error(r.Error);
    }
}
