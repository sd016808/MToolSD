using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines.Artemis;

/// <summary>Artemis Engine：解開 .pfs（pf6 / pf8）封裝，讀 .ast/.asd 腳本裡的語言區塊。</summary>
public static partial class ArtemisExtractor
{
    public sealed record PfsEntry(string Name, long Offset, int Size);

    public sealed class PfsArchive
    {
        public required string File { get; init; }
        public int Version { get; init; }
        public List<PfsEntry> Entries { get; } = new();
        public byte[]? Key { get; init; }

        public byte[] ReadEntry(FileStream fs, PfsEntry e)
        {
            var data = new byte[e.Size];
            fs.Position = e.Offset;
            fs.ReadExactly(data);
            if (Key is { Length: > 0 } key)
                for (var i = 0; i < data.Length; i++) data[i] ^= key[i % key.Length];
            return data;
        }
    }

    public static PfsArchive? ParsePfs(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            var head = new byte[11];
            if (fs.Read(head) < 11 || head[0] != 'p' || head[1] != 'f') return null;
            var version = head[2] - '0';
            if (version != 6 && version != 8) return null;
            var indexSize = BitConverter.ToUInt32(head, 3);
            var count = BitConverter.ToInt32(head, 7);
            if (count <= 0 || count > 200000 || 7 + (long)indexSize > fs.Length) return null;

            var index = new byte[Math.Min(indexSize, 32u << 20)];
            fs.Position = 7;
            fs.ReadExactly(index);
            var archive = new PfsArchive { File = file, Version = version, Key = version == 8 ? SHA1.HashData(index) : null };
            var pos = 4;
            for (var i = 0; i < count; i++)
            {
                if (pos + 4 > index.Length) break;
                var nameLen = BitConverter.ToInt32(index, pos);
                if (nameLen <= 0 || nameLen > 4096 || pos + 4 + nameLen + 16 > index.Length) break;
                var name = TextQuality.ShiftJis.GetString(index, pos + 4, nameLen);
                var nul = name.IndexOf('\0');
                if (nul >= 0) name = name[..nul];
                pos += nameLen + 8;
                var offset = BitConverter.ToUInt32(index, pos);
                var size = BitConverter.ToUInt32(index, pos + 4);
                pos += 8;
                if (offset + (long)size > fs.Length + 0x100 || size > int.MaxValue) continue;
                archive.Entries.Add(new PfsEntry(name, offset, (int)size));
            }
            return archive;
        }
        catch { return null; }
    }

    /// <summary>新遊戲的腳本多半是 UTF-8，不是才用 Shift-JIS。</summary>
    private static string DecodeScript(byte[] data)
    {
        var utf8 = Encoding.UTF8.GetString(data);
        var bad = utf8.Count(ch => ch == (char)0xFFFD);
        if (bad == 0) return utf8;
        var sjis = TextQuality.ShiftJis.GetString(data);
        static int Kana(string s) => s.Count(TextQuality.IsKana);
        return bad < 8 && Kana(utf8) * 2 >= Kana(sjis) ? utf8 : sjis;
    }

    private static List<string> FindLangSections(string src, string lang)
    {
        var outList = new List<string>();
        var re = new Regex(@"\n[\t ]*" + lang + @"\s*=\s*\{");
        var at = 0;
        while (true)
        {
            var m = re.Match(src, at);
            if (!m.Success) break;
            var i = src.IndexOf('{', m.Index);
            var start = i;
            int depth = 0, end = -1;
            bool inString = false, escaped = false;
            for (; i < src.Length; i++)
            {
                var ch = src[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"') { inString = true; continue; }
                if (ch == '{') depth++;
                else if (ch == '}' && --depth == 0) { end = i; break; }
            }
            if (end < 0) break;
            outList.Add(src.Substring(start + 1, end - start - 1));
            at = end + 1;
        }
        return outList;
    }

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"(?:text|name|title|caption|ruby|message)\s*=\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex AttrLiteral();

    public static string Unescape(string v) =>
        v.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\"", "\"").Replace("\\\\", "\\");

    private static IEnumerable<string> StringsIn(string block)
    {
        foreach (Match m in StringLiteral().Matches(block))
        {
            var v = m.Groups[1].Value;
            if (v.Length == 0 || v.Length > 800 || v == "*テキスト*" || v == "*text*") continue;
            yield return Unescape(v);
        }
    }

    private static bool Accept(string text)
    {
        var v = text.Replace("\0", "").Trim();
        return v.Length is >= 2 and <= 800 && TextQuality.HasCjk(v);
    }

    public static ExtractResult Extract(string gameDir, string sourceLang)
    {
        var res = new ExtractResult();
        var c = new TextCollector(Accept, 200000);
        var langCounts = new Dictionary<string, int> { ["ja"] = 0, ["cn"] = 0, ["tw"] = 0 };
        int archives = 0, scanned = 0, miss = 0;
        var started = DateTime.UtcNow;
        var order = sourceLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? new[] { sourceLang.Contains("tw", StringComparison.OrdinalIgnoreCase) || sourceLang.Contains("hant", StringComparison.OrdinalIgnoreCase) ? "tw" : "cn", "cn", "tw", "ja" }
            : new[] { "ja", "cn", "tw" };

        var files = Directory.EnumerateFiles(gameDir)
            .Where(f => Regex.IsMatch(Path.GetFileName(f), @"\.pfs(\.\d{3})?$", RegexOptions.IgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var file in files)
        {
            if ((DateTime.UtcNow - started).TotalSeconds > 90) { res.Warnings.Add("超過時間上限，部分封裝未掃描"); break; }
            var pfs = ParsePfs(file);
            var name = Path.GetFileName(file);
            if (pfs == null) { res.Warnings.Add($"{name}：PFS 解析失敗"); continue; }
            archives++;
            using var fs = File.OpenRead(file);
            foreach (var entry in pfs.Entries)
            {
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (ext is not (".ast" or ".asd" or ".txt" or ".msd" or ".s")) continue;
                if (entry.Size <= 0 || entry.Size > 12 << 20) continue;
                byte[] data;
                try { data = pfs.ReadEntry(fs, entry); } catch { continue; }
                scanned++;
                var where = $"{name}:{entry.Name.Replace('\\', '/')}";
                if (ext is ".msd" or ".s")
                {
                    Scanners.ScanBinary(data, where, sourceLang, c, 0);
                    continue;
                }
                var src = DecodeScript(data);
                string? used = null;
                foreach (var lang in order)
                {
                    var blocks = FindLangSections(src, lang);
                    if (blocks.Count == 0) continue;
                    var count = 0;
                    foreach (var block in blocks)
                        foreach (var v in StringsIn(block))
                        {
                            if (!TextQuality.HasCjk(v)) continue;
                            c.Add(v.Replace("\0", "").Trim(), where);
                            if (v.Length >= 8) count++;
                        }
                    if (count >= 3) { used = lang; break; }
                }
                if (used != null) langCounts[used]++;
                else
                {
                    miss++;
                    foreach (Match m in AttrLiteral().Matches(src))
                        c.Add(Unescape(m.Groups[1].Value).Trim(), where);
                }
            }
        }

        res.Items.AddRange(c.Items);
        res.Files = scanned;
        if (archives == 0) { res.Warnings.Add("找不到可解析的 .pfs 封裝"); return res; }
        res.Warnings.Add($"解析封裝 {archives} 個、腳本 {scanned} 個");
        var used2 = langCounts.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ToList();
        if (used2.Count > 0)
        {
            var names = new Dictionary<string, string> { ["ja"] = "日文", ["cn"] = "簡體中文", ["tw"] = "繁體中文" };
            res.Warnings.Add("腳本語言來源：" + string.Join("、", used2.Select(kv => $"{names[kv.Key]} {kv.Value} 個")) +
                             (miss > 0 ? $"；{miss} 個腳本沒有語言區塊" : ""));
            if (!sourceLang.StartsWith("zh") && langCounts["ja"] == 0)
                res.Warnings.Add("這款遊戲沒有日文原文（ja 區塊是 *テキスト* 佔位），已改抓中文；請把專案來源語言改成中文。");
        }
        return res;
    }
}
