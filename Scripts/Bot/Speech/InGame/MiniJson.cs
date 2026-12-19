using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 작은 JSON 읽기·쓰기. LLM 대답은 칸이 빠지거나 모양이 바뀔 수 있어서 JsonUtility(고정 모양) 대신 이걸 쓴다.
    /// 읽은 결과: Dictionary&lt;string, object&gt; / List&lt;object&gt; / string / double / bool / null
    /// </summary>
    public static class MiniJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int i = 0;
            try { object v = Value(json, ref i); return v; }
            catch (Exception) { return null; }
        }

        public static Dictionary<string, object> ParseObject(string json) { return Parse(json) as Dictionary<string, object>; }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i)
        {
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException();
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (s[i] != ':') throw new FormatException();
                    i++;
                    d[k] = Value(s, ref i);
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException();
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++; Ws(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Ws(s, ref i);
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return l; }
                    throw new FormatException();
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            return double.Parse(s.Substring(st, i - st), CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException();
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                c = s[i++];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: sb.Append(c); break;   // \" \\ \/
                }
            }
        }

        public static string Serialize(object o, bool pretty = false)
        {
            var sb = new StringBuilder();
            Write(sb, o, pretty, 0);
            return sb.ToString();
        }

        static void Indent(StringBuilder sb, bool pretty, int depth) { if (pretty) { sb.Append('\n'); sb.Append(' ', depth); } }

        static void Write(StringBuilder sb, object o, bool pretty, int depth)
        {
            if (o == null) { sb.Append("null"); return; }
            if (o is string) { Quote(sb, (string)o); return; }
            if (o is bool) { sb.Append((bool)o ? "true" : "false"); return; }
            if (o is IDictionary<string, object>)
            {
                var d = (IDictionary<string, object>)o;
                sb.Append('{'); bool first = true;
                foreach (var kv in d)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Indent(sb, pretty, depth + 1);
                    Quote(sb, kv.Key); sb.Append(':'); Write(sb, kv.Value, pretty, depth + 1);
                }
                if (!first) Indent(sb, pretty, depth);
                sb.Append('}'); return;
            }
            if (o is System.Collections.IEnumerable)
            {
                sb.Append('['); bool first = true;
                foreach (var v in (System.Collections.IEnumerable)o)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Indent(sb, pretty, depth + 1);
                    Write(sb, v, pretty, depth + 1);
                }
                if (!first) Indent(sb, pretty, depth);
                sb.Append(']'); return;
            }
            if (o is float) { sb.Append(((float)o).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (o is double) { sb.Append(((double)o).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (o is IFormattable) { sb.Append(((IFormattable)o).ToString(null, CultureInfo.InvariantCulture)); return; }
            Quote(sb, o.ToString());
        }

        static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // ── 꺼내기 도우미 (칸이 없거나 모양이 달라도 기본값) ──
        public static string S(Dictionary<string, object> d, string key, string def = "")
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is string) return (string)v;
            if (v is double) return ((double)v).ToString(CultureInfo.InvariantCulture);
            return v.ToString();
        }

        public static double N(Dictionary<string, object> d, string key, double def = 0)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is double) return (double)v;
            double x;
            return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) ? x : def;
        }

        public static Dictionary<string, object> O(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        public static List<object> L(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as List<object> : null;
        }

        public static List<string> Strings(Dictionary<string, object> d, string key)
        {
            var o = new List<string>();
            var l = L(d, key);
            if (l != null) foreach (var x in l) if (x != null) o.Add(x.ToString());
            return o;
        }
    }
}
