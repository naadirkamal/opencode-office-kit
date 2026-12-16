// Sends one message through the OpenCode CLI. Used by the Office panel and the browser host.
// With "auto" it picks a model that OpenCode lists at no cost, and moves on only when a
// model turned the message away before answering. It respects each service's limits.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace OpenCodeShared
{
    internal class RunResult
    {
        public string Reply = "", Error, Session, Model;
        public bool NewChat;     // the model changed, so earlier messages were not shared with it
        public object RawError;
    }

    internal class Runner
    {
        public const string Auto = "auto";
        private const int MaxTries = 4, MaxPerService = 2, MinContext = 32000;
        private static readonly string[] Order = { "opencode", "openrouter", "vercel" };
        // Free models from best to worst, by public benchmarks (Artificial Analysis Intelligence Index, December 2026).
        // A name matches when the model id contains it. Models not listed come after these, and those known to keep
        // what is sent to them for training come last.
        private static readonly string[] Quality =
        {
            "muse-ember", "deepseek-v4.1-flash", "mimo-v2.6-flash", "hy4-flash", "glm-5.3", "gemma-4-31b",
            "gemma-4-26b", "flint", "subq-savant", "nemotron-3.5-super", "nemotron-3-ultra",
        };
        private static readonly string[] KeepsData = { "iceman", "big-pickle", "tidepool" };

        public static int Rank(string id)
        {
            for (int i = 0; i < Quality.Length; i++)
                if (id.IndexOf(Quality[i], StringComparison.OrdinalIgnoreCase) >= 0) return i;
            foreach (string name in KeepsData)
                if (id.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return Quality.Length + 1;
            return Quality.Length;
        }
        private readonly Func<string, Process> launch; // starts the CLI; throws if the user pressed Stop
        private readonly string agent, title, stateFile;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public Runner(Func<string, Process> launch, string agent, string title, string dir)
        {
            this.launch = launch; this.agent = agent; this.title = title;
            stateFile = Path.Combine(dir, "free-models.json");
        }

        public static bool ValidModel(string m) { return Regex.IsMatch(m, @"\A[\w.-]+/[\w./~:@#+-]+\z"); }
        public static bool ValidSession(string s) { return Regex.IsMatch(s, @"\Ases_\w+\z"); }

        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>; object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        // model: "" = OpenCode default, "auto", or provider/model. sessionModel: the model the session used.
        public RunResult Run(string model, string session, string sessionModel, string prompt)
        {
            if (model != Auto)
            {
                if (model != "" && !ValidModel(model)) return new RunResult { Error = "The model name is not valid." };
                return Once(model, session, prompt);
            }

            Dictionary<string, object> state = Load();
            List<string> names;
            try { names = Candidates(ReadModels(), state, sessionModel); }
            catch (ArgumentException) { return new RunResult { Error = "The list of free models could not be read." }; }

            var tried = new List<string>();
            var perService = new Dictionary<string, int>();
            foreach (string name in names)
            {
                if (tried.Count >= MaxTries) break;
                string service = Service(name); int n;
                perService.TryGetValue(service, out n);
                if (n >= MaxPerService || Blocked(state, service) || Blocked(state, name)) continue;
                perService[service] = n + 1;
                tried.Add(name);

                bool same = session != "" && name == sessionModel;
                RunResult r = Once(name, same ? session : "", prompt);
                r.NewChat = session != "" && !same;
                if (r.Error == null) { state["last"] = name; Save(state); return r; }
                if (r.Reply.Trim() != "" || !TurnedAway(r.RawError, name, state)) { Save(state); return r; }
                Save(state);
            }
            return new RunResult { Error = NoneLeft(tried, state) };
        }

        private static string Service(string model) { return model.Substring(0, model.IndexOf('/')); }

        private string ReadModels()
        {
            using (Process p = launch("api GET /api/model"))
            {
                p.StandardInput.Close();
                p.ErrorDataReceived += delegate { };
                p.BeginErrorReadLine();
                string text = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return text;
            }
        }

        public static List<string> Candidates(string json, Dictionary<string, object> state, string sessionModel)
        {
            object data;
            try { data = Get(Json.DeserializeObject(json), "data"); }
            catch (InvalidOperationException e) { throw new ArgumentException(e.Message); }
            var items = data as object[];
            if (items == null) throw new ArgumentException("no models");
            string last = Get(state, "last") as string;
            return (from item in items
                    let id = Get(item, "id") as string ?? ""
                    let name = (Get(item, "providerID") as string ?? "") + "/" + id
                    let size = Number(Get(Get(item, "limit"), "context"))
                    where ValidModel(name)
                          && Array.IndexOf(Order, Service(name)) >= 0
                          && Regex.IsMatch(id, "[-:]free$")
                          && !Regex.IsMatch(id, "contributor|alpha|stealth", RegexOptions.IgnoreCase)
                          && Equals(Get(item, "enabled"), true) && (Get(item, "status") as string) == "active"
                          && size >= MinContext && CostsNothing(Get(item, "cost"))
                    // The chat's own model first, so a conversation keeps its context; then the best model.
                    orderby name == sessionModel ? 0 : 1, Rank(id), name == last ? 0 : 1,
                            Array.IndexOf(Order, Service(name)), size descending, name
                    select name).ToList();
        }

        private static double Number(object o)
        {
            try { return o == null || o is bool ? double.NaN : Convert.ToDouble(o, CultureInfo.InvariantCulture); }
            catch (Exception) { return double.NaN; }
        }

        // Every listed price must be exactly zero. Missing or unreadable prices do not count as free.
        private static bool CostsNothing(object cost)
        {
            var tiers = cost as object[];
            if (tiers == null || tiers.Length == 0) return false;
            return tiers.All(t => Number(Get(t, "input")) == 0 && Number(Get(t, "output")) == 0 && AllZero(t));
        }

        private static bool AllZero(object o)
        {
            var d = o as Dictionary<string, object>;
            if (d != null) return d.All(kv => kv.Key == "tier" || AllZero(kv.Value));
            return Number(o) == 0;
        }

        // True if the message was refused before any model answered it. Other errors stop the run.
        private static bool TurnedAway(object error, string model, Dictionary<string, object> state)
        {
            string type = Get(error, "type") as string ?? "", text = Get(error, "message") as string ?? "";
            double status = Number(Get(error, "status"));
            if (status == 404 || text.StartsWith("Model unavailable")) { Block(state, model, 60); return true; }
            bool limit = type == "provider.free-limit" || status == 429;
            if (!limit && type != "provider.auth" && status != 401 && type != "provider.quota" && status != 402) return false;
            // A limit, login or credit problem applies to the whole service, so leave all of it alone.
            double wait = Number(Get(error, "retryAfterMs")) / 60000;
            if (!(wait > 0)) wait = 60;
            Block(state, Service(model), Math.Min(Math.Max(wait, 1), 24 * 60));
            return true;
        }

        private static void Block(Dictionary<string, object> state, string key, double minutes)
        {
            state["until:" + key] = DateTime.UtcNow.AddMinutes(minutes).ToString("o", CultureInfo.InvariantCulture);
        }

        private static DateTime Until(object value)
        {
            DateTime t;
            return DateTime.TryParse(value as string, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)
                ? t.ToUniversalTime() : DateTime.MinValue;
        }

        private static bool Blocked(Dictionary<string, object> state, string key)
        {
            return Until(Get(state, "until:" + key)) > DateTime.UtcNow;
        }

        private static string NoneLeft(List<string> tried, Dictionary<string, object> state)
        {
            string text = "No free model is available right now.";
            if (tried.Count > 0) text += " Tried: " + string.Join(", ", tried.ToArray()) + ".";
            var waits = state.Where(kv => kv.Key.StartsWith("until:")).Select(kv => Until(kv.Value))
                             .Where(t => t > DateTime.UtcNow).ToList();
            if (waits.Count > 0)
                text += " Auto can check again after " + waits.Min().ToLocalTime().ToString("d MMM, h:mm tt", CultureInfo.InvariantCulture) + ".";
            return text + " No paid model was used.";
        }

        private Dictionary<string, object> Load()
        {
            try
            {
                var d = Json.DeserializeObject(File.ReadAllText(stateFile)) as Dictionary<string, object>;
                if (d != null) return d;
            }
            catch (Exception) { }
            return new Dictionary<string, object>();
        }

        private void Save(Dictionary<string, object> state)
        {
            try { File.WriteAllText(stateFile, Json.Serialize(state)); } catch (Exception) { }
        }

        private RunResult Once(string model, string session, string prompt)
        {
            var r = new RunResult { Model = model, Session = session == "" ? null : session };
            string args = "run --format json --agent " + agent + " --title \"" + title + "\"";
            if (model != "") args += " --model \"" + model + "\"";
            if (session != "")
            {
                if (!ValidSession(session)) { r.Error = "The chat ID is not valid."; return r; }
                args += " --session " + session;
            }
            var reply = new StringBuilder(); var errors = new StringBuilder();
            using (Process p = launch(args))
            {
                p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs e) { if (e.Data != null) lock (errors) errors.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                byte[] bytes = new UTF8Encoding(false).GetBytes(prompt);
                p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                p.StandardInput.Close();
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    object m;
                    try { m = Json.DeserializeObject(line); }
                    catch (ArgumentException) { continue; }
                    catch (InvalidOperationException) { continue; }
                    string id = Get(m, "sessionID") as string;
                    if (id != null && ValidSession(id)) r.Session = id;
                    string type = Get(m, "type") as string;
                    if (type == "text") reply.AppendLine(Get(Get(m, "part"), "text") as string);
                    else if (type == "error") { r.RawError = Get(m, "error"); r.Error = Friendly(r.RawError); }
                }
                p.WaitForExit();
            }
            r.Reply = reply.ToString();
            if (r.Error == null && r.Reply.Trim() == "")
                lock (errors) r.Error = errors.Length > 0 ? errors.ToString() : "OpenCode did not reply.";
            return r;
        }

        private static string Friendly(object error)
        {
            string type = Get(error, "type") as string, text = Get(error, "message") as string ?? "OpenCode reported an error.";
            if (type == "provider.free-limit") return "This free model's limit has been reached. Try again later or choose another model above.\n" + text;
            if (type == "provider.quota") return "There is not enough credit for this model. Choose another model above.\n" + text;
            if (type == "provider.auth") return "OpenCode's saved login or key for this model was not accepted. Connect it again in OpenCode, or choose another model above.\n" + text;
            return text;
        }
    }
}
