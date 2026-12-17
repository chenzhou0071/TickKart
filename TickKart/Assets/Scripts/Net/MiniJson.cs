using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TickKart.Net
{
    /// <summary>
    /// S2 迷你 JSON 解析器（无第三方依赖；只覆盖服务端/赛道文件用到的 JSON 子集：
    /// 对象、数组、字符串（含 \uXXXX 等转义）、数字、true/false/null）。
    /// Parse 返回 Dictionary&lt;string,object&gt; / List&lt;object&gt; / string / double / bool / null。
    /// 对象数组（room_state.members、race_end.results、track points）用本解析器，扁平 session/error 仍可用 JsonLite。
    /// </summary>
    public static class MiniJson
    {
        public static object Parse(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            int pos = 0;
            object v = ParseValue(json, ref pos);
            SkipWs(json, ref pos);
            if (pos != json.Length) throw new FormatException("trailing chars at " + pos);
            return v;
        }

        public static Dictionary<string, object> AsObject(object v)
        {
            return v as Dictionary<string, object>;
        }

        public static List<object> AsArray(object v)
        {
            return v as List<object>;
        }

        public static string Str(Dictionary<string, object> obj, string key, string def = null)
        {
            object v;
            if (obj != null && obj.TryGetValue(key, out v) && v is string) return (string)v;
            return def;
        }

        public static bool Bool(Dictionary<string, object> obj, string key, bool def = false)
        {
            object v;
            if (obj != null && obj.TryGetValue(key, out v))
            {
                if (v is bool) return (bool)v;
                if (v is double) return (double)v != 0.0;
            }
            return def;
        }

        public static double Num(Dictionary<string, object> obj, string key, double def = 0.0)
        {
            object v;
            if (obj != null && obj.TryGetValue(key, out v) && v is double) return (double)v;
            return def;
        }

        public static long Long(Dictionary<string, object> obj, string key, long def = 0)
        {
            object v;
            if (obj != null && obj.TryGetValue(key, out v) && v is double)
            {
                double d = (double)v;
                if (double.IsNaN(d) || double.IsInfinity(d)) return def;
                return (long)Math.Truncate(d);
            }
            return def;
        }

        private static void SkipWs(string s, ref int p)
        {
            while (p < s.Length)
            {
                char c = s[p];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') p++;
                else break;
            }
        }

        private static object ParseValue(string s, ref int p)
        {
            SkipWs(s, ref p);
            if (p >= s.Length) throw new FormatException("unexpected end of json");
            char c = s[p];
            if (c == '{') return ParseObject(s, ref p);
            if (c == '[') return ParseArray(s, ref p);
            if (c == '"') return ParseString(s, ref p);
            if (c == 't' && Match(s, p, "true")) { p += 4; return true; }
            if (c == 'f' && Match(s, p, "false")) { p += 5; return false; }
            if (c == 'n' && Match(s, p, "null")) { p += 4; return null; }
            return ParseNumber(s, ref p);
        }

        private static bool Match(string s, int p, string lit)
        {
            return p + lit.Length <= s.Length && string.CompareOrdinal(s, p, lit, 0, lit.Length) == 0;
        }

        private static Dictionary<string, object> ParseObject(string s, ref int p)
        {
            var obj = new Dictionary<string, object>();
            p++; // '{'
            SkipWs(s, ref p);
            if (p < s.Length && s[p] == '}') { p++; return obj; }
            while (true)
            {
                SkipWs(s, ref p);
                if (p >= s.Length || s[p] != '"') throw new FormatException("expected key at " + p);
                string key = ParseString(s, ref p);
                SkipWs(s, ref p);
                if (p >= s.Length || s[p] != ':') throw new FormatException("expected ':' at " + p);
                p++;
                obj[key] = ParseValue(s, ref p);
                SkipWs(s, ref p);
                if (p >= s.Length) throw new FormatException("unexpected end in object");
                char c = s[p++];
                if (c == ',') continue;
                if (c == '}') return obj;
                throw new FormatException("expected ',' or '}' at " + (p - 1));
            }
        }

        private static List<object> ParseArray(string s, ref int p)
        {
            var arr = new List<object>();
            p++; // '['
            SkipWs(s, ref p);
            if (p < s.Length && s[p] == ']') { p++; return arr; }
            while (true)
            {
                arr.Add(ParseValue(s, ref p));
                SkipWs(s, ref p);
                if (p >= s.Length) throw new FormatException("unexpected end in array");
                char c = s[p++];
                if (c == ',') continue;
                if (c == ']') return arr;
                throw new FormatException("expected ',' or ']' at " + (p - 1));
            }
        }

        private static string ParseString(string s, ref int p)
        {
            p++; // opening quote
            var sb = new StringBuilder();
            while (p < s.Length)
            {
                char c = s[p++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (p >= s.Length) break;
                char e = s[p++];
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
                        if (p + 4 > s.Length) throw new FormatException("bad \\u escape");
                        sb.Append((char)int.Parse(s.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        p += 4;
                        break;
                    default: throw new FormatException("bad escape \\" + e);
                }
            }
            throw new FormatException("unterminated string");
        }

        private static double ParseNumber(string s, ref int p)
        {
            int start = p;
            if (p < s.Length && (s[p] == '-' || s[p] == '+')) p++;
            while (p < s.Length)
            {
                char c = s[p];
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') p++;
                else break;
            }
            if (p == start) throw new FormatException("bad value at " + start);
            double v;
            if (!double.TryParse(s.Substring(start, p - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                throw new FormatException("bad number at " + start);
            }
            return v;
        }
    }
}
