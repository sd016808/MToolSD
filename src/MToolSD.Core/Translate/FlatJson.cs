using System.Text;
using System.Text.Json;

namespace MToolSD.Core.Translate;

public sealed record FlatPair(string Key, string Value);

/// <summary>
/// MTool ManualTransFile.json 這種 {"原文":"譯文"} 平面 JSON。
/// MTool 匯出的檔案可能有重複 key，所以不能用一般 JSON 解析器（會吃掉重複項），
/// 這裡自己逐字讀，保留順序與重複。
/// </summary>
public static class FlatJson
{
    public const string MetaKeyPrefix = "MTool_Meta_DO_NOT_REMOVE";

    public static bool IsMetaKey(string key) => key.StartsWith(MetaKeyPrefix, StringComparison.Ordinal);

    public static List<FlatPair> Parse(string text)
    {
        var s = Json.StripBom(text);
        var i = SkipWs(s, 0);
        if (i >= s.Length || s[i] != '{') throw new FormatException("不是有效的鍵值 JSON 檔案");
        i++;
        var pairs = new List<FlatPair>();
        while (i < s.Length)
        {
            i = SkipWs(s, i);
            if (i >= s.Length || s[i] == '}') break;
            if (s[i] == ',') { i++; continue; }
            if (s[i] != '"') throw new FormatException($"第 {i} 字元不是 key 字串");
            var (key, afterKey) = ReadString(s, i);
            i = SkipWs(s, afterKey);
            if (i >= s.Length || s[i] != ':') throw new FormatException($"key「{key}」後缺少冒號");
            i = SkipWs(s, i + 1);
            if (i < s.Length && s[i] == '"')
            {
                var (value, afterVal) = ReadString(s, i);
                pairs.Add(new FlatPair(key, value));
                i = afterVal;
                continue;
            }
            // 非字串值：跳過
            var depth = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '"') { i = ReadString(s, i).Next; continue; }
                if (c is '{' or '[') depth++;
                else if (c is '}' or ']') { if (depth == 0) break; depth--; }
                else if (c == ',' && depth == 0) break;
                i++;
            }
        }
        return pairs;
    }

    public static bool LooksLikeFlatJson(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith('{') || !t.EndsWith('}')) return false;
        try { return Parse(t).Count > 0; } catch { return false; }
    }

    public static string Serialize(IEnumerable<FlatPair> pairs, string? meta = null)
    {
        var sb = new StringBuilder("{\n");
        var first = true;
        void Line(string k, string v)
        {
            if (!first) sb.Append(",\n");
            first = false;
            sb.Append("    ").Append(Json.Quote(k)).Append(": ").Append(Json.Quote(v));
        }
        if (meta != null) Line(MetaKeyPrefix, meta);
        foreach (var p in pairs) Line(p.Key, p.Value);
        sb.Append("\n}");
        return sb.ToString();
    }

    private static int SkipWs(string s, int i)
    {
        while (i < s.Length && (s[i] is ' ' or '\t' or '\r' or '\n' or '\uFEFF')) i++;
        return i;
    }

    private static (string Value, int Next) ReadString(string s, int start)
    {
        var i = start + 1;
        var escaped = false;
        while (i < s.Length)
        {
            var c = s[i];
            if (escaped) { escaped = false; i++; continue; }
            if (c == '\\') { escaped = true; i++; continue; }
            if (c == '"')
            {
                var raw = s.Substring(start, i - start + 1);
                return (JsonSerializer.Deserialize<string>(raw) ?? "", i + 1);
            }
            i++;
        }
        throw new FormatException("字串未結束");
    }
}
