using System.Text;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines;

public sealed record TextItem(string Text, string Where);

public sealed class ExtractResult
{
    public List<TextItem> Items { get; } = new();
    public int Files { get; set; }
    public List<string> Warnings { get; } = new();
    /// <summary>這次擷取是不是「近似」（二進位掃描），UI 會提示</summary>
    public bool Approximate { get; set; }

    public List<TranslationEntry> ToEntries() =>
        Items.Select(i => new TranslationEntry { Key = i.Text, Where = i.Where }).ToList();
}

/// <summary>
/// 文字品質判斷（各引擎共用）。目標：亂碼 = 0、技術字串不進專案。
/// 詳細規則見 docs/engines.md 第 3 節。
/// </summary>
public static partial class TextQuality
{
    // 必須在下面的編碼欄位之前初始化（靜態欄位依宣告順序初始化）
    private static readonly bool CodePagesRegistered = RegisterCodePages();

    private static bool RegisterCodePages()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    }

    // 解碼失敗一律換成 U+FFFD，才能用替換字元數量判斷編碼對不對
    public static readonly Encoding ShiftJis = Encoding.GetEncoding(932, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD"));
    public static readonly Encoding Gbk = Encoding.GetEncoding(936, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("\uFFFD"));

    [GeneratedRegex(@"^(webassembly|wasm|javascript|typescript|function|return|string|number|boolean|null|undefined|true|false|texture|material|shader|canvas|sprite|node|module|import|export|class|const|let|var|async|await|console|window|document|none|default|normal)$", RegexOptions.IgnoreCase)]
    private static partial Regex TechNoise();

    [GeneratedRegex(@"^[\w./\\-]+\.(png|jpe?g|webp|ogg|m4a|mp3|wav|js|json|css|html|wasm|dll|exe|ttf|otf|rpy|rpyc|ks|tjs|asset|prefab|mat|shader|unity|txt|csv|xml)$", RegexOptions.IgnoreCase)]
    private static partial Regex FilePath();

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9'_-]{0,24}$")]
    private static partial Regex CapitalWord();

    public static bool IsKana(char c) => c is >= '぀' and <= 'ヿ';
    public static bool IsHiragana(char c) => c is >= 'ぁ' and <= 'ゖ';
    public static bool IsHan(char c) => c is >= '一' and <= '鿿';
    public static bool IsHangul(char c) => c is >= '가' and <= '힯';
    public static bool IsCjk(char c) => IsKana(c) || IsHan(c) || IsHangul(c) || c is >= '㐀' and <= '䶿';

    /// <summary>
    /// 句子是不是來源語言：多語系遊戲（同時有 ja/zh/ko/en）只收來源語言那一份。
    /// 日文需含假名（6 字以內的純漢字名詞例外）；中文不能有假名／諺文；韓文需含諺文。
    /// </summary>
    public static bool MatchesLanguage(string s, string lang)
    {
        int kana = 0, han = 0, hangul = 0, latin = 0;
        foreach (var ch in s)
        {
            if (IsKana(ch)) kana++;
            else if (IsHan(ch)) han++;
            else if (IsHangul(ch)) hangul++;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
        }
        if (lang == "ja") return hangul == 0 && (kana > 0 || (han > 0 && s.Trim().Length <= 6));
        if (lang.StartsWith("zh")) return han > 0 && kana == 0 && hangul == 0;
        if (lang == "ko") return hangul > 0;
        if (lang == "en") return latin >= 2 && kana + han + hangul == 0;
        return true;
    }

    public static bool HasCjk(string s)
    {
        foreach (var c in s) if (IsCjk(c)) return true;
        return false;
    }

    /// <summary>
    /// 從遊戲資料（結構化來源，例如 RPG Maker JSON）取出的字串是否值得翻譯。
    /// 結構化來源比較可信，所以只排除明顯的技術字串。
    /// </summary>
    public static bool IsMeaningful(string? text)
    {
        if (text == null) return false;
        var t = text.Trim();
        if (t.Length < 1 || t.Length > 2000) return false;
        if (t.Length == 1 && !IsCjk(t[0])) return false;
        if (TechNoise().IsMatch(t)) return false;
        if (t.StartsWith("http://") || t.StartsWith("https://") || t.StartsWith("www.")) return false;
        if (FilePath().IsMatch(t)) return false;
        if (t.Contains('\uFFFD')) return false;
        // 純 ASCII：只接受像名字（開頭大寫的單字）或含空白的句子，其餘多半是程式識別字
        if (!HasCjk(t) && !t.Any(char.IsWhiteSpace) && !CapitalWord().IsMatch(t)) return false;
        foreach (var c in t) if (char.IsLetter(c)) return true;
        return false;
    }

    /// <summary>
    /// 從二進位資料「猜」出來的字串是否是真的句子。比結構化來源嚴格很多，
    /// 目的是把誤讀造成的假日文擋掉。
    /// </summary>
    public static bool IsPlausibleScanned(string text, string sourceLang)
    {
        var t = text.Trim();
        if (t.Length < 2 || t.Length > 800) return false;
        int han = 0, hira = 0, kana = 0, hangul = 0, rare = 0, symbols = 0, letters = 0, ascii = 0;
        foreach (var c in t)
        {
            if (IsHan(c)) han++;
            if (IsHiragana(c)) hira++;
            if (IsKana(c)) kana++;
            if (IsHangul(c)) hangul++;
            // CJK 擴充 A、相容漢字、私用區：幾乎都是誤讀
            if (c is >= '㐀' and <= '䶿' or >= '豈' and <= '﫿' or >= '' and <= '') rare++;
            if (char.IsPunctuation(c) || char.IsSymbol(c) || char.IsWhiteSpace(c)) symbols++;
            if (char.IsLetter(c)) letters++;
            if (c < 0x80) ascii++;
            if (c == '\uFFFD' || (c < 0x20 && c is not '\n' and not '\r' and not '\t')) return false;
        }
        if (rare > 0) return false;
        if (symbols * 10 > t.Length * 4) return false;
        if (KanaFragment(t)) return false;

        switch (sourceLang)
        {
            case "ja":
                // 日文句子一定有平假名；只有片假名或漢字的碎片多為誤讀
                return (hira >= 1 && han + kana >= 2) || (hira >= 3 && kana >= 3);
            case "zh-CN" or "zh-TW":
                return han >= 2 && han * 2 >= letters - ascii;
            case "ko":
                return hangul >= 2;
            default:
                // 英文等：至少兩個單字、以字母為主
                return letters >= 4 && t.Contains(' ') && letters * 2 >= t.Length;
        }
    }

    /// <summary>假名表碎片（ァィゥェォ…、ゝゞヽヾ）通常是字型表或誤讀</summary>
    private static bool KanaFragment(string t)
    {
        var runs = 0;
        for (var i = 1; i < t.Length; i++)
            if (IsKana(t[i]) && t[i] == t[i - 1] + 1 && ++runs >= 4) return true;
        return false;
    }

    /// <summary>
    /// 整份檔案像不像文字：控制字元比例 > 2% 或 UTF-8 替換字元 > 5% 就不掃，
    /// 否則壓縮檔／msgpack 會產生「請鼡ゆ」這種假字。
    /// </summary>
    public static bool LooksLikeText(ReadOnlySpan<byte> sample)
    {
        if (sample.Length == 0) return false;
        var ctrl = 0;
        foreach (var b in sample) if (b < 0x09 || (b > 0x0D && b < 0x20)) ctrl++;
        if (ctrl * 50 > sample.Length) return false;
        var s = Encoding.UTF8.GetString(sample);
        var bad = s.Count(c => c == '\uFFFD');
        return bad * 20 <= s.Length;
    }

    /// <summary>
    /// 自動判斷編碼：先驗 UTF-8（替換字元數），不行再試 Shift-JIS / GBK。
    /// </summary>
    public static string DecodeAuto(byte[] data, string sourceLang)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);

        var utf8 = Encoding.UTF8.GetString(data);
        var bad = utf8.Count(c => c == '\uFFFD');
        if (bad == 0) return utf8;
        var alt = (sourceLang.StartsWith("zh") ? Gbk : ShiftJis).GetString(data);
        var altBad = alt.Count(c => c == '\uFFFD');
        if (bad < 8 && CountKana(utf8) >= CountKana(alt)) return utf8;
        return altBad < bad ? alt : utf8;
    }

    private static int CountKana(string s) => s.Count(IsKana);
}

/// <summary>收集器：去重、保留第一次出現的位置、上限保護</summary>
public sealed class TextCollector(Func<string, bool> accept, int max = 60000)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    public List<TextItem> Items { get; } = new();

    public bool Add(string? value, string where)
    {
        if (value == null || Items.Count >= max) return false;
        if (!accept(value)) return false;
        if (!_seen.Add(value)) return false;
        Items.Add(new TextItem(value, where));
        return true;
    }

    public bool Contains(string text) => _seen.Contains(text);
}
