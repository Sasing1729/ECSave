using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ECSave.Schema
{
    /// <summary>順序を保つ JSON オブジェクト。値は JsonObject / List&lt;object&gt; / string / long / bool / null。</summary>
    internal sealed class JsonObject
    {
        public readonly List<KeyValuePair<string, object>> Items = new List<KeyValuePair<string, object>>();
        public JsonObject Add(string key, object value) { Items.Add(new KeyValuePair<string, object>(key, value)); return this; }
        public bool TryGetValue(string key, out object value)
        {
            foreach (var kv in Items) if (kv.Key == key) { value = kv.Value; return true; }
            value = null; return false;
        }
    }

    /// <summary>lock ファイル用の最小かつ厳密な JSON パーサ。数値は整数のみ、重複キー・末尾の余りはエラー。</summary>
    internal static class JsonParser
    {
        private const int MaxDepth = 64;

        public static object Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            int i = 0;
            Skip(text, ref i);
            object v = Value(text, ref i, 0);
            Skip(text, ref i);
            if (i != text.Length) throw Err(text, i, "unexpected trailing content");
            return v;
        }

        private static FormatException Err(string t, int i, string msg) => new FormatException("JSON: " + msg + " at " + i);

        private static void Skip(string t, ref int i)
        {
            while (i < t.Length && (t[i] == ' ' || t[i] == '\t' || t[i] == '\n' || t[i] == '\r')) i++;
        }

        private static object Value(string t, ref int i, int depth)
        {
            if (depth > MaxDepth) throw Err(t, i, "nesting too deep");
            if (i >= t.Length) throw Err(t, i, "unexpected end");
            char c = t[i];
            if (c == '{') return Obj(t, ref i, depth);
            if (c == '[') return Arr(t, ref i, depth);
            if (c == '"') return Str(t, ref i);
            if (c == '-' || (c >= '0' && c <= '9')) return Num(t, ref i);
            if (Lit(t, ref i, "true")) return true;
            if (Lit(t, ref i, "false")) return false;
            if (Lit(t, ref i, "null")) return null;
            throw Err(t, i, "unexpected character '" + c + "'");
        }

        private static bool Lit(string t, ref int i, string word)
        {
            if (string.CompareOrdinal(t, i, word, 0, word.Length) != 0) return false;
            i += word.Length; return true;
        }

        private static object Obj(string t, ref int i, int depth)
        {
            var o = new JsonObject();
            i++; Skip(t, ref i);
            if (i < t.Length && t[i] == '}') { i++; return o; }
            while (true)
            {
                Skip(t, ref i);
                if (i >= t.Length || t[i] != '"') throw Err(t, i, "object key expected");
                string key = Str(t, ref i);
                if (o.TryGetValue(key, out _)) throw Err(t, i, "duplicate key '" + key + "'");
                Skip(t, ref i);
                if (i >= t.Length || t[i] != ':') throw Err(t, i, "':' expected");
                i++; Skip(t, ref i);
                o.Add(key, Value(t, ref i, depth + 1));
                Skip(t, ref i);
                if (i >= t.Length) throw Err(t, i, "unexpected end");
                if (t[i] == ',') { i++; continue; }
                if (t[i] == '}') { i++; return o; }
                throw Err(t, i, "',' or '}' expected");
            }
        }

        private static object Arr(string t, ref int i, int depth)
        {
            var a = new List<object>();
            i++; Skip(t, ref i);
            if (i < t.Length && t[i] == ']') { i++; return a; }
            while (true)
            {
                Skip(t, ref i);
                a.Add(Value(t, ref i, depth + 1));
                Skip(t, ref i);
                if (i >= t.Length) throw Err(t, i, "unexpected end");
                if (t[i] == ',') { i++; continue; }
                if (t[i] == ']') { i++; return a; }
                throw Err(t, i, "',' or ']' expected");
            }
        }

        private static object Num(string t, ref int i)
        {
            int s = i;
            if (t[i] == '-') i++;
            int digits = i;
            while (i < t.Length && t[i] >= '0' && t[i] <= '9') i++;
            if (i == digits) throw Err(t, s, "digit expected");
            if (t[digits] == '0' && i - digits > 1) throw Err(t, s, "leading zero");
            if (i < t.Length && (t[i] == '.' || t[i] == 'e' || t[i] == 'E')) throw Err(t, s, "only integers are supported");
            long v;
            if (!long.TryParse(t.Substring(s, i - s), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v))
                throw Err(t, s, "integer out of range");
            return v;
        }

        private static string Str(string t, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (true)
            {
                if (i >= t.Length) throw Err(t, i, "unterminated string");
                char c = t[i++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw Err(t, i - 1, "control character in string");
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= t.Length) throw Err(t, i, "unterminated escape");
                char e = t[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > t.Length) throw Err(t, i, "bad \\u escape");
                        int code;
                        if (!int.TryParse(t.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                            throw Err(t, i, "bad \\u escape");
                        sb.Append((char)code); i += 4; break;
                    default: throw Err(t, i - 1, "bad escape");
                }
            }
        }
    }

    /// <summary>決定的な整形出力（2 スペース、LF、末尾に改行）。値がすべて単純値のオブジェクトは 1 行で書く。</summary>
    internal static class JsonWriter
    {
        public static string Write(object root)
        {
            var sb = new StringBuilder();
            Value(sb, root, 0);
            sb.Append('\n');
            return sb.ToString();
        }

        private static bool IsScalar(object v) => v == null || v is string || v is long || v is int || v is bool;

        private static void Value(StringBuilder sb, object v, int ind)
        {
            if (v == null) sb.Append("null");
            else if (v is bool b) sb.Append(b ? "true" : "false");
            else if (v is long l) sb.Append(l.ToString(CultureInfo.InvariantCulture));
            else if (v is int n) sb.Append(n.ToString(CultureInfo.InvariantCulture));
            else if (v is string s) Quote(sb, s);
            else if (v is JsonObject o) Obj(sb, o, ind);
            else if (v is List<object> a) Arr(sb, a, ind);
            else throw new ArgumentException("unsupported JSON value: " + v.GetType());
        }

        private static void Obj(StringBuilder sb, JsonObject o, int ind)
        {
            if (o.Items.Count == 0) { sb.Append("{}"); return; }
            bool inline = true;
            foreach (var kv in o.Items) if (!IsScalar(kv.Value)) { inline = false; break; }
            if (inline)
            {
                sb.Append("{ ");
                for (int i = 0; i < o.Items.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    Quote(sb, o.Items[i].Key); sb.Append(": "); Value(sb, o.Items[i].Value, ind);
                }
                sb.Append(" }");
                return;
            }
            sb.Append("{\n");
            for (int i = 0; i < o.Items.Count; i++)
            {
                sb.Append(' ', (ind + 1) * 2);
                Quote(sb, o.Items[i].Key); sb.Append(": "); Value(sb, o.Items[i].Value, ind + 1);
                sb.Append(i + 1 < o.Items.Count ? ",\n" : "\n");
            }
            sb.Append(' ', ind * 2).Append('}');
        }

        private static void Arr(StringBuilder sb, List<object> a, int ind)
        {
            if (a.Count == 0) { sb.Append("[]"); return; }
            sb.Append("[\n");
            for (int i = 0; i < a.Count; i++)
            {
                sb.Append(' ', (ind + 1) * 2);
                Value(sb, a[i], ind + 1);
                sb.Append(i + 1 < a.Count ? ",\n" : "\n");
            }
            sb.Append(' ', ind * 2).Append(']');
        }

        private static void Quote(StringBuilder sb, string s)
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
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
