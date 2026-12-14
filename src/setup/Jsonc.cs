// Changes single values in a JSON file that may hold comments, and leaves the rest of the text as it is.
using System;
using System.Collections.Generic;
using System.Text;
using System.Web.Script.Serialization;

namespace OfficeKit
{
    internal static class Jsonc
    {
        private class Member { public string Key; public int Start, ValueStart, ValueEnd; }

        public static string Quote(string text) { return new JavaScriptSerializer().Serialize(text); }

        /// <summary>The raw text of the value at a path, or null.</summary>
        public static string Get(string text, params string[] path)
        {
            int at = Skip(text, 0);
            for (int i = 0; i < path.Length; i++)
            {
                if (at >= text.Length || text[at] != '{') return null;
                int end; Member m = Find(Members(text, at, out end), path[i]);
                if (m == null) return null;
                at = m.ValueStart;
                if (i == path.Length - 1) return text.Substring(m.ValueStart, m.ValueEnd - m.ValueStart);
            }
            return null;
        }

        public static string Set(string text, string value, params string[] path)
        {
            if (text.Trim() == "") text = "{}\n";
            return Set(text, value, path, 0, Skip(text, 0));
        }

        private static string Set(string text, string value, string[] path, int depth, int at)
        {
            if (at >= text.Length || text[at] != '{') throw new FormatException("an object was expected at \"" + string.Join(".", path, 0, depth) + "\"");
            int end; List<Member> members = Members(text, at, out end);
            Member found = Find(members, path[depth]);
            bool last = depth == path.Length - 1;
            if (found != null)
            {
                if (!last) return Set(text, value, path, depth + 1, found.ValueStart);
                return text.Substring(0, found.ValueStart) + value + text.Substring(found.ValueEnd);
            }
            for (int i = path.Length - 1; i > depth; i--) value = "{ " + Quote(path[i]) + ": " + value + " }";
            string pad = new string(' ', 2 * (depth + 1));
            string entry = "\n" + pad + Quote(path[depth]) + ": " + value;
            if (members.Count > 0) return text.Insert(at + 1, entry + ",");
            // Keep a comment inside an otherwise empty object.
            return text.Insert(at + 1, entry + (text.Substring(at + 1, end - at - 1).Trim() == "" && text.IndexOf('\n', at, end - at) < 0
                ? "\n" + new string(' ', 2 * depth) : ""));
        }

        /// <summary>Removes the member at a path with its comma. Text without it is returned unchanged.</summary>
        public static string Remove(string text, params string[] path)
        {
            int at = Skip(text, 0);
            for (int i = 0; i < path.Length; i++)
            {
                if (at >= text.Length || text[at] != '{') return text;
                int end; List<Member> members = Members(text, at, out end);
                Member m = Find(members, path[i]);
                if (m == null) return text;
                if (i < path.Length - 1) { at = m.ValueStart; continue; }
                int index = members.IndexOf(m), from = m.Start, to = m.ValueEnd;
                if (index < members.Count - 1) to = members[index + 1].Start;
                else if (index > 0) from = members[index - 1].ValueEnd;
                else from = at + 1;
                return text.Remove(from, to - from);
            }
            return text;
        }

        private static Member Find(List<Member> members, string key)
        {
            return members.FindLast(delegate(Member m) { return m.Key == key; }); // the last duplicate wins when JSON is read
        }

        private static List<Member> Members(string text, int at, out int end)
        {
            var list = new List<Member>();
            int i = Skip(text, at + 1);
            while (true)
            {
                if (i >= text.Length) throw new FormatException("the file ends too early");
                if (text[i] == '}') { end = i; return list; }
                if (text[i] != '"') throw new FormatException("a name was expected at position " + i);
                var m = new Member { Start = i };
                int keyEnd = StringEnd(text, i);
                m.Key = new JavaScriptSerializer().Deserialize<string>(text.Substring(i, keyEnd - i));
                i = Skip(text, keyEnd);
                if (i >= text.Length || text[i] != ':') throw new FormatException("\":\" was expected at position " + i);
                m.ValueStart = Skip(text, i + 1);
                m.ValueEnd = ValueEnd(text, m.ValueStart);
                list.Add(m);
                i = Skip(text, m.ValueEnd);
                if (i < text.Length && text[i] == ',') i = Skip(text, i + 1);
                else if (i < text.Length && text[i] != '}') throw new FormatException("\",\" was expected at position " + i);
            }
        }

        private static int Skip(string text, int i)
        {
            while (i < text.Length)
            {
                if (char.IsWhiteSpace(text[i]) || text[i] == '﻿') i++;
                else if (string.CompareOrdinal(text, i, "//", 0, 2) == 0) { i = text.IndexOf('\n', i); if (i < 0) return text.Length; }
                else if (string.CompareOrdinal(text, i, "/*", 0, 2) == 0)
                {
                    i = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (i < 0) throw new FormatException("a comment is not closed");
                    i += 2;
                }
                else break;
            }
            return i;
        }

        private static int StringEnd(string text, int i)
        {
            for (i++; i < text.Length; i++)
            {
                if (text[i] == '\\') i++;
                else if (text[i] == '"') return i + 1;
            }
            throw new FormatException("a text value is not closed");
        }

        private static int ValueEnd(string text, int i)
        {
            if (i >= text.Length) throw new FormatException("the file ends too early");
            if (text[i] == '"') return StringEnd(text, i);
            if (text[i] != '{' && text[i] != '[')
            {
                int start = i;
                while (i < text.Length && ",}] \t\r\n/".IndexOf(text[i]) < 0) i++;
                if (i == start) throw new FormatException("a value was expected at position " + i);
                return i;
            }
            int depth = 0;
            while (i < text.Length)
            {
                i = Skip(text, i);
                if (i >= text.Length) break;
                char c = text[i];
                if (c == '"') { i = StringEnd(text, i); continue; }
                if (c == '{' || c == '[') depth++;
                else if ((c == '}' || c == ']') && --depth == 0) return i + 1;
                i++;
            }
            throw new FormatException("a bracket is not closed");
        }
    }
}
