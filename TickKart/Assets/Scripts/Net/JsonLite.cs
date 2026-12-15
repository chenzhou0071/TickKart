using System;
using System.Globalization;
using System.Text;

namespace TickKart.Net
{
    /// <summary>
    /// 服务器紧凑 JSON 的极简取值器（无第三方依赖；只处理扁平对象与数组元素计数）。
    /// 服务端 json.lua 输出形如 {"type":"session","player_id":1,...}，键序不保证。
    /// </summary>
    public static class JsonLite
    {
        public static bool HasType(string json, string type)
        {
            return json != null && json.IndexOf("\"type\":\"" + type + "\"", StringComparison.Ordinal) >= 0;
        }

        public static string GetString(string json, string key)
        {
            if (json == null) return null;
            int p = FindValue(json, key);
            if (p < 0 || p >= json.Length || json[p] != '"') return null;
            var sb = new StringBuilder();
            for (int i = p + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char n = json[++i];
                    if (n == 'n') sb.Append('\n');
                    else if (n == 't') sb.Append('\t');
                    else if (n == 'r') sb.Append('\r');
                    else sb.Append(n);
                }
                else if (c == '"')
                {
                    return sb.ToString();
                }
                else
                {
                    sb.Append(c);
                }
            }
            return null;
        }

        public static string GetRaw(string json, string key)
        {
            if (json == null) return null;
            int p = FindValue(json, key);
            if (p < 0 || p >= json.Length) return null;
            int e = p;
            while (e < json.Length && json[e] != ',' && json[e] != '}' && json[e] != ']') e++;
            return json.Substring(p, e - p);
        }

        public static long GetLong(string json, string key, long def)
        {
            long v;
            return TryGetLong(json, key, out v) ? v : def;
        }

        public static bool TryGetLong(string json, string key, out long v)
        {
            double d;
            if (!TryGetDouble(json, key, out d)) { v = 0; return false; }
            v = (long)d;
            return true;
        }

        public static bool TryGetDouble(string json, string key, out double v)
        {
            v = 0;
            if (json == null) return false;
            int p = FindValue(json, key);
            if (p < 0 || p >= json.Length || json[p] == '"') return false;
            int e = p;
            while (e < json.Length)
            {
                char c = json[e];
                if (c == ',' || c == '}' || c == ']' || c == ' ' || c == '\t' || c == '\r' || c == '\n') break;
                e++;
            }
            string tok = json.Substring(p, e - p);
            if (tok == "true") { v = 1; return true; }
            if (tok == "false") { v = 0; return true; }
            return double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        /// <summary>统计数组中顶层元素个数（仅用于 members 之类的对象数组）。</summary>
        public static int CountArray(string json, string key)
        {
            if (json == null) return 0;
            int p = FindValue(json, key);
            if (p < 0 || p >= json.Length || json[p] != '[') return 0;
            int depth = 0, count = 0;
            bool inStr = false;
            for (int i = p; i < json.Length; i++)
            {
                char c = json[i];
                if (inStr)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '[' || c == '{')
                {
                    if (c == '{' && depth == 1) count++;
                    depth++;
                }
                else if (c == ']' || c == '}')
                {
                    depth--;
                    if (depth <= 0) break;
                }
            }
            return count;
        }

        private static int FindValue(string json, string key)
        {
            string pat = "\"" + key + "\":";
            int p = json.IndexOf(pat, StringComparison.Ordinal);
            if (p < 0) return -1;
            p += pat.Length;
            while (p < json.Length && (json[p] == ' ' || json[p] == '\t')) p++;
            return p;
        }
    }
}
