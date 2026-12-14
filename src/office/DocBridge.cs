// Reads the open document and applies approved changes to it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeOffice
{
    // What the assistant was shown. Changes are refused if the document no longer matches it.
    internal class Snapshot
    {
        public string Kind, Text = "";
        public object Doc, Sheet, SelRange;
        public string SelText;
        public List<string> Paras = new List<string>();
        public Dictionary<string, string> Cells = new Dictionary<string, string>();
        public Dictionary<string, string> Shapes = new Dictionary<string, string>();
    }

    internal class DocBridge
    {
        private const int MaxChars = 40000, MaxParas = 400, MaxCells = 3000;
        private readonly dynamic app;
        public readonly string Kind;
        private readonly List<object[]> excelUndo = new List<object[]>(); // cell, old formula, new formula

        public DocBridge(object application)
        {
            app = application;
            string name = (string)app.Name;
            Kind = name.Contains("Excel") ? "Excel" : name.Contains("PowerPoint") ? "PowerPoint" : "Word";
        }

        public bool CanUndo { get { return excelUndo.Count > 0; } }

        private static string Str(object o) { return Convert.ToString(o, CultureInfo.InvariantCulture) ?? ""; }

        // scope: 0 = whole file, 1 = selection (PowerPoint: current slide), 2 = nothing
        public Snapshot Capture(int scope)
        {
            var s = new Snapshot { Kind = Kind };
            if (scope == 2) return s;
            if (Kind == "Word") CaptureWord(s, scope);
            else if (Kind == "Excel") CaptureExcel(s, scope);
            else CapturePowerPoint(s, scope);
            return s;
        }

        private void CaptureWord(Snapshot s, int scope)
        {
            if (app.Documents.Count == 0) return;
            dynamic doc = app.ActiveDocument;
            s.Doc = doc;
            dynamic sel = app.Selection.Range;
            string selText = Str((object)sel.Text);
            if (selText.Length > MaxChars)
                throw new InvalidOperationException("The selection is too large. Select a smaller part.");
            s.SelRange = sel; s.SelText = selText;
            var b = new StringBuilder("Selected text (empty means only a cursor):\n" + selText + "\n");
            if (scope == 0)
            {
                b.Append("\nParagraphs, numbered:\n");
                bool cut = false;
                foreach (dynamic para in doc.Paragraphs)
                {
                    string t = Str((object)para.Range.Text);
                    if (s.Paras.Count >= MaxParas || b.Length + t.Length > MaxChars) { cut = true; break; }
                    s.Paras.Add(t);
                    b.Append("[" + s.Paras.Count + "] " + t.TrimEnd('\r', '\a') + "\n");
                }
                if (cut) b.Append("(The rest of the document was too long and is not included.)\n");
            }
            s.Text = b.ToString();
        }

        private void CaptureExcel(Snapshot s, int scope)
        {
            dynamic book = app.ActiveWorkbook;
            if (book == null) return;
            dynamic sheet = app.ActiveSheet;
            dynamic sel = app.ActiveWindow.RangeSelection.Areas[1];
            dynamic used = sheet.UsedRange;
            dynamic range = used;
            if (scope == 1)
            {
                range = app.Intersect(sel, used);
                if (range == null) range = sel.Cells[1, 1];
            }
            s.Doc = book; s.Sheet = sheet;
            int rows = (int)range.Rows.Count, cols = (int)range.Columns.Count;
            int c = Math.Min(cols, 100), r = Math.Min(rows, Math.Max(1, MaxCells / c));
            var b = new StringBuilder("Sheet: " + (string)sheet.Name + "\nSelection: " +
                                      (string)sel.Address[false, false] + "\nCells:\n");
            bool cut = r < rows || c < cols;
            int top = (int)range.Row, left = (int)range.Column;
            dynamic part = sheet.Range[sheet.Cells[top, left], sheet.Cells[top + r - 1, left + c - 1]];
            object formulas = part.Formula, values = part.Value2;
            var fa = formulas as object[,]; var va = values as object[,];
            for (int i = 1; i <= r && !(b.Length > MaxChars); i++)
                for (int j = 1; j <= c; j++)
                {
                    string f = Str(fa == null ? formulas : fa[i, j]);
                    if (f.Length == 0) continue;
                    if (b.Length + f.Length > MaxChars) { cut = true; break; }
                    string addr = Col(left + j - 1) + (top + i - 1);
                    s.Cells[addr] = f;
                    b.Append(addr + ": " + f);
                    if (f.StartsWith("=")) b.Append("  -> " + Str(va == null ? values : va[i, j]));
                    b.Append("\n");
                }
            if (cut || b.Length > MaxChars) b.Append("(Some cells were left out because the sheet is large.)\n");
            s.Text = b.ToString();
        }

        private void CapturePowerPoint(Snapshot s, int scope)
        {
            if (app.Presentations.Count == 0) return;
            dynamic pres = app.ActivePresentation;
            s.Doc = pres;
            int current = 0;
            try { current = (int)app.ActiveWindow.View.Slide.SlideIndex; } catch { }
            if (scope == 1 && current == 0) throw new InvalidOperationException("Select a slide first.");
            var b = new StringBuilder("Current slide: " + current + "\nSlides: " + (int)pres.Slides.Count + "\n");
            foreach (dynamic slide in pres.Slides)
            {
                int n = (int)slide.SlideIndex;
                if (scope == 1 && n != current) continue;
                if (b.Length > MaxChars) { b.Append("(More slides were left out.)\n"); break; }
                b.Append("Slide " + n + ":\n");
                int k = 0;
                foreach (dynamic shape in slide.Shapes)
                {
                    k++;
                    if (Convert.ToInt32((object)shape.HasTextFrame) == 0) continue;
                    string t = Str((object)shape.TextFrame.TextRange.Text);
                    if (b.Length + t.Length > MaxChars) continue;
                    s.Shapes[n + ":" + k] = (int)slide.SlideID + ":" + (int)shape.Id + ":" + t;
                    b.Append("  shape " + k + " (" + (string)shape.Name + "): " + t.Replace('\r', '\n') + "\n");
                }
            }
            s.Text = b.ToString();
        }

        public static string Rules(string kind)
        {
            string list =
                kind == "Word" ?
                    "{\"type\":\"replace_selection\",\"text\":\"...\"} (with only a cursor, inserts there)\n" +
                    "{\"type\":\"replace_paragraph\",\"p\":3,\"text\":\"...\"}\n" +
                    "{\"type\":\"insert_after\",\"p\":3,\"text\":\"...\",\"style\":\"Normal\"} (style optional)\n" +
                    "{\"type\":\"delete_paragraph\",\"p\":3}\n" +
                    "{\"type\":\"format_paragraph\",\"p\":3,\"bold\":true,\"italic\":false,\"size\":12,\"font\":\"Arial\",\"align\":\"left|center|right|justify\",\"style\":\"Heading 1\"} (include only what changes)\n" +
                    "{\"type\":\"insert_table\",\"p\":3,\"rows\":[[\"A\",\"B\"],[\"1\",\"2\"]]}\n" +
                    "p is a paragraph number from the list above. All numbers refer to the document as shown, before any change. If no paragraphs are listed, use only replace_selection.\n"
                : kind == "Excel" ?
                    "{\"type\":\"set_cells\",\"at\":\"B2\",\"rows\":[[\"Total\",10],[\"Sum\",\"=SUM(A1:A5)\"]]}\n" +
                    "{\"type\":\"format_range\",\"range\":\"A1:C1\",\"bold\":true,\"number_format\":\"0.00\",\"fill\":\"#DDEBF7\"} (include only what changes)\n" +
                    "{\"type\":\"add_chart\",\"range\":\"A1:B5\",\"chart\":\"column|line|pie\",\"title\":\"...\"}\n" +
                    "Changes apply to the sheet shown. Formulas use English function names. Do not use external links or web functions.\n"
                :
                    "{\"type\":\"set_text\",\"slide\":1,\"shape\":2,\"text\":\"...\"}\n" +
                    "{\"type\":\"format_text\",\"slide\":1,\"shape\":2,\"bold\":true,\"size\":24} (include only what changes)\n" +
                    "{\"type\":\"add_slide\",\"title\":\"...\",\"body\":\"line 1\\nline 2\"} (added at the end)\n" +
                    "Slide and shape numbers refer to the presentation as shown.\n";
            return "To propose changes, end the reply with one block exactly like this, holding a JSON array:\n" +
                   "```office-actions\n[ ... ]\n```\nAllowed actions:\n" + list +
                   "The user reviews the changes and presses Apply, so never say they are already done. " +
                   "Leave the block out when no change was asked for.\n";
        }

        private static string Text(Dictionary<string, object> a, string key)
        {
            object v; return a.TryGetValue(key, out v) && v != null ? Str(v) : null;
        }

        private static string Need(Dictionary<string, object> a, string key)
        {
            string v = Text(a, key);
            if (v == null) throw new InvalidOperationException("The change is missing '" + key + "'.");
            return v;
        }

        private static int Num(Dictionary<string, object> a, string key)
        {
            int n;
            if (!int.TryParse(Need(a, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                throw new InvalidOperationException("'" + key + "' is not a valid number.");
            return n;
        }

        private static List<object[]> Rows(Dictionary<string, object> a)
        {
            object v; var list = new List<object[]>(); int cells = 0;
            if (a.TryGetValue("rows", out v) && v is object[])
                foreach (object row in (object[])v)
                {
                    var r = row as object[];
                    if (r == null) throw new InvalidOperationException("'rows' is not in the right format.");
                    list.Add(r); cells += r.Length;
                }
            if (cells == 0 || cells > MaxCells) throw new InvalidOperationException("'rows' is empty or too large.");
            return list;
        }

        // Every value the change will use, so nothing is applied that the user did not see.
        public static string Describe(Dictionary<string, object> a)
        {
            var b = new StringBuilder("• " + (Text(a, "type") ?? "?"));
            foreach (var kv in a)
            {
                if (kv.Key == "type") continue;
                var rows = kv.Value as object[];
                if (rows == null) { b.Append("\n    " + kv.Key + ": " + Str(kv.Value)); continue; }
                b.Append("\n    " + kv.Key + ":");
                foreach (object row in rows)
                {
                    var r = row as object[];
                    b.Append("\n      " + (r == null ? Str(row) : string.Join(" | ", Array.ConvertAll(r, Str))));
                }
            }
            return b.ToString();
        }

        public void Apply(Snapshot s, List<Dictionary<string, object>> actions)
        {
            if (s == null || s.Doc == null)
                throw new InvalidOperationException("No file content was shared, so changes cannot be made.");
            if (Kind == "Word") ApplyWord(s, actions);
            else if (Kind == "Excel") ApplyExcel(s, actions);
            else ApplyPowerPoint(s, actions);
        }

        private static InvalidOperationException Stale()
        {
            return new InvalidOperationException("The file has changed since the reply, so nothing was changed. Please ask again.");
        }

        private static string Lines(string t) { return t.Replace("\r\n", "\r").Replace('\n', '\r'); }

        private void ApplyWord(Snapshot s, List<Dictionary<string, object>> actions)
        {
            dynamic doc = s.Doc;
            var targets = new List<object>();
            foreach (var a in actions) // check everything before changing anything
            {
                string type = Need(a, "type");
                if (type == "replace_selection")
                {
                    Need(a, "text");
                    if (Str((object)((dynamic)s.SelRange).Text) != s.SelText) throw Stale();
                    targets.Add(s.SelRange);
                    continue;
                }
                if (type == "replace_paragraph" || type == "insert_after") Need(a, "text");
                else if (type == "insert_table") Rows(a);
                else if (type != "delete_paragraph" && type != "format_paragraph")
                    throw new InvalidOperationException("This type of change is not allowed: " + type);
                int p = Num(a, "p");
                if (p < 1 || p > s.Paras.Count) throw new InvalidOperationException("Paragraph " + p + " was not found.");
                if (p > (int)doc.Paragraphs.Count) throw Stale();
                dynamic r = doc.Paragraphs[p].Range;
                if (Str((object)r.Text) != s.Paras[p - 1]) throw Stale();
                targets.Add(r);
            }

            dynamic undo = app.UndoRecord;
            undo.StartCustomRecord("OpenCode");
            try
            {
                for (int i = 0; i < actions.Count; i++)
                {
                    var a = actions[i]; dynamic r = targets[i];
                    switch (Need(a, "type"))
                    {
                        case "replace_selection":
                            if (s.SelText.EndsWith("\r") && (int)r.End > (int)r.Start) r.End = (int)r.End - 1;
                            r.Text = Lines(Need(a, "text"));
                            break;
                        case "replace_paragraph":
                            doc.Range((int)r.Start, (int)r.End - 1).Text = Lines(Need(a, "text"));
                            break;
                        case "delete_paragraph":
                            r.Delete();
                            break;
                        case "insert_after":
                        {
                            int pos = (int)r.End - 1; string t = Lines(Need(a, "text"));
                            doc.Range(pos, pos).InsertAfter("\r" + t);
                            string style = Text(a, "style");
                            if (style != null) doc.Range(pos + 1, pos + 1 + t.Length).Style = style;
                            break;
                        }
                        case "insert_table":
                        {
                            var rows = Rows(a); int cols = 0;
                            foreach (var row in rows) cols = Math.Max(cols, row.Length);
                            int pos = (int)r.End - 1;
                            doc.Range(pos, pos).InsertAfter("\r");
                            dynamic table = doc.Tables.Add(doc.Range(pos + 1, pos + 1), rows.Count, cols);
                            table.Borders.Enable = 1;
                            for (int y = 0; y < rows.Count; y++)
                                for (int x = 0; x < rows[y].Length; x++)
                                    table.Cell(y + 1, x + 1).Range.Text = Str(rows[y][x]);
                            break;
                        }
                        case "format_paragraph":
                        {
                            string v;
                            if ((v = Text(a, "style")) != null) r.Style = v;
                            if ((v = Text(a, "font")) != null) r.Font.Name = v;
                            if ((v = Text(a, "size")) != null) r.Font.Size = float.Parse(v, CultureInfo.InvariantCulture);
                            if ((v = Text(a, "bold")) != null) r.Font.Bold = bool.Parse(v) ? 1 : 0;
                            if ((v = Text(a, "italic")) != null) r.Font.Italic = bool.Parse(v) ? 1 : 0;
                            if ((v = Text(a, "align")) != null)
                                r.ParagraphFormat.Alignment = Math.Max(0, Array.IndexOf(new[] { "left", "center", "right", "justify" }, v));
                            break;
                        }
                    }
                }
            }
            finally { undo.EndCustomRecord(); }
        }

        private static readonly Regex Unsafe = new Regex(
            @"(WEBSERVICE|HYPERLINK|IMAGE|RTD|CALL|REGISTER(\.ID)?|EXEC|STOCKHISTORY|FILTERXML|IMPORT\w*|COPILOT|PY)\s*\(|://|\\\\|\.xl|\|[^""]*!",
            RegexOptions.IgnoreCase);

        private void ApplyExcel(Snapshot s, List<Dictionary<string, object>> actions)
        {
            dynamic sheet = s.Sheet;
            var writes = new List<object[]>(); // cell, old formula, value
            var seen = new HashSet<string>();
            foreach (var a in actions)
            {
                string type = Need(a, "type");
                if (type == "format_range" || type == "add_chart") { object test = sheet.Range[Need(a, "range")]; continue; }
                if (type != "set_cells") throw new InvalidOperationException("This type of change is not allowed: " + type);
                dynamic start = sheet.Range[Need(a, "at")];
                int top = (int)start.Row, left = (int)start.Column;
                var rows = Rows(a);
                for (int y = 0; y < rows.Count; y++)
                    for (int x = 0; x < rows[y].Length; x++)
                    {
                        object v = rows[y][x];
                        string text = v as string;
                        if (text != null && text.Length > 0 && "=+-@".IndexOf(text[0]) >= 0 && Unsafe.IsMatch(text))
                            throw new InvalidOperationException("This formula was blocked for safety: " + text);
                        string addr = Col(left + x) + (top + y);
                        if (!seen.Add(addr)) throw new InvalidOperationException("Cell " + addr + " appears more than once.");
                        dynamic cell = sheet.Cells[top + y, left + x];
                        string old = Str((object)cell.Formula), expected;
                        if (!s.Cells.TryGetValue(addr, out expected)) expected = "";
                        if (old != expected)
                            throw new InvalidOperationException("Cell " + addr + " has changed or was not shown to the AI. Nothing was changed.");
                        if (v is decimal) v = Convert.ToDouble(v);
                        writes.Add(new object[] { cell, old, v ?? "" });
                    }
            }

            excelUndo.Clear();
            foreach (var w in writes)
            {
                dynamic cell = w[0];
                dynamic value = w[2];
                cell.Formula = value;
                excelUndo.Add(new object[] { w[0], w[1], Str((object)cell.Formula) });
            }
            foreach (var a in actions)
            {
                string type = Need(a, "type"), v;
                if (type == "format_range")
                {
                    dynamic r = sheet.Range[Need(a, "range")];
                    if ((v = Text(a, "bold")) != null) r.Font.Bold = bool.Parse(v);
                    if ((v = Text(a, "number_format")) != null) r.NumberFormat = v;
                    if ((v = Text(a, "fill")) != null)
                    {
                        var c = System.Drawing.ColorTranslator.FromHtml(v);
                        r.Interior.Color = System.Drawing.ColorTranslator.ToOle(c);
                    }
                }
                else if (type == "add_chart")
                {
                    string kind = Text(a, "chart");
                    int code = kind == "line" ? 4 : kind == "pie" ? 5 : 51;
                    dynamic chart = sheet.Shapes.AddChart2(-1, code).Chart;
                    chart.SetSourceData(sheet.Range[Need(a, "range")]);
                    if ((v = Text(a, "title")) != null) { chart.HasTitle = true; chart.ChartTitle.Text = v; }
                }
            }
        }

        // Excel clears its own undo list when an add-in edits cells, so cell values are restored here.
        public int UndoExcel()
        {
            int skipped = 0;
            for (int i = excelUndo.Count - 1; i >= 0; i--)
            {
                dynamic cell = excelUndo[i][0];
                if (Str((object)cell.Formula) != (string)excelUndo[i][2]) { skipped++; continue; }
                cell.Formula = (string)excelUndo[i][1];
            }
            excelUndo.Clear();
            return skipped;
        }

        private void ApplyPowerPoint(Snapshot s, List<Dictionary<string, object>> actions)
        {
            dynamic pres = s.Doc;
            var targets = new List<object>();
            foreach (var a in actions)
            {
                string type = Need(a, "type");
                if (type == "add_slide") { Need(a, "title"); targets.Add(null); continue; }
                if (type == "set_text") Need(a, "text");
                else if (type != "format_text") throw new InvalidOperationException("This type of change is not allowed: " + type);
                int n = Num(a, "slide"), k = Num(a, "shape"); string expected;
                if (!s.Shapes.TryGetValue(n + ":" + k, out expected))
                    throw new InvalidOperationException("Slide " + n + ", shape " + k + " was not found.");
                if (n > (int)pres.Slides.Count || k > (int)pres.Slides[n].Shapes.Count) throw Stale();
                dynamic slide = pres.Slides[n]; dynamic shape = slide.Shapes[k];
                if (Convert.ToInt32((object)shape.HasTextFrame) == 0) throw Stale();
                string now = (int)slide.SlideID + ":" + (int)shape.Id + ":" + Str((object)shape.TextFrame.TextRange.Text);
                if (now != expected) throw Stale();
                targets.Add(shape);
            }

            app.StartNewUndoEntry();
            for (int i = 0; i < actions.Count; i++)
            {
                var a = actions[i]; dynamic shape = targets[i]; string v;
                switch (Need(a, "type"))
                {
                    case "set_text":
                        shape.TextFrame.TextRange.Text = Lines(Need(a, "text"));
                        break;
                    case "format_text":
                        if ((v = Text(a, "bold")) != null) shape.TextFrame.TextRange.Font.Bold = bool.Parse(v) ? -1 : 0;
                        if ((v = Text(a, "size")) != null)
                            shape.TextFrame.TextRange.Font.Size = float.Parse(v, CultureInfo.InvariantCulture);
                        break;
                    case "add_slide":
                        dynamic layouts = pres.SlideMaster.CustomLayouts;
                        dynamic slide = pres.Slides.AddSlide((int)pres.Slides.Count + 1, layouts[Math.Min(2, (int)layouts.Count)]);
                        int places = (int)slide.Shapes.Placeholders.Count;
                        if (places >= 1) slide.Shapes.Placeholders[1].TextFrame.TextRange.Text = Lines(Need(a, "title"));
                        if (places >= 2 && (v = Text(a, "body")) != null)
                            slide.Shapes.Placeholders[2].TextFrame.TextRange.Text = Lines(v);
                        break;
                }
            }
        }

        private static string Col(int n)
        {
            string s = "";
            while (n > 0) { n--; s = (char)('A' + n % 26) + s; n /= 26; }
            return s;
        }
    }
}
