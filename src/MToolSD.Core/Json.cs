using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace MToolSD.Core;

public static class Json
{
    /// <summary>專案／設定檔用：camelCase、縮排、中日文不跳脫</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>單行輸出（協定、注入腳本）</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    /// <summary>不跳脫 CJK 的 JSON 字串常值</summary>
    public static string Quote(string s) => JsonSerializer.Serialize(s, Compact);

    public static string Serialize<T>(T value, bool indented = true) =>
        JsonSerializer.Serialize(value, indented ? Options : Compact);

    public static T? Deserialize<T>(string text) =>
        JsonSerializer.Deserialize<T>(StripBom(text), Options);

    public static string StripBom(string s) => s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;

    public static T? ReadFile<T>(string path, T? fallback = default)
    {
        try
        {
            if (!File.Exists(path)) return fallback;
            return Deserialize<T>(File.ReadAllText(path)) ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>先寫暫存檔再取代，避免寫到一半當機把專案弄壞</summary>
    public static void WriteFileAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(value), new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
