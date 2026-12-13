using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines;

/// <summary>
/// 腳本型引擎（Ren'Py / Tyrano / ChoiceScript / Godot）與通用二進位掃描。
/// </summary>
public static partial class Scanners
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "cache", "saves", "save", "logs", "temp", "BepInEx", "MonoBleedingEdge", "dotnet", "__pycache__",
    };

    public static IEnumerable<string> Walk(string dir, Func<string, bool> filter, int maxDepth = 8)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((dir, 0));
        while (stack.Count > 0)
        {
            var (d, depth) = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); }
            catch { continue; }
            foreach (var f in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (!Path.GetFileName(f).StartsWith('.') && filter(f)) yield return f;
            if (depth >= maxDepth) continue;
            foreach (var sub in dirs.OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (!name.StartsWith('.') && !SkipDirs.Contains(name)) stack.Push((sub, depth + 1));
            }
        }
    }

    private static bool Ext(string path, params string[] exts) =>
        exts.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>腳本型引擎的字串：結構可信，但要排除程式碼片段</summary>
    private static bool ScriptText(string s)
    {
        if (!TextQuality.IsMeaningful(s)) return false;
        if (Regex.IsMatch(s, @"^[A-Za-z_][\w.]*\s*=") && !TextQuality.HasCjk(s)) return false;
        return true;
    }

    // ------------------------------------------------------------ Ren'Py

    [GeneratedRegex(@"^\s*(#|\$|init\b|define\b|default\b|image\b|transform\b|screen\b|style\b|translate\b|label\b|jump\b|call\b|scene\b|show\b|hide\b|play\b|stop\b|queue\b|voice\b|with\b|window\b|if\b|elif\b|else\b|while\b|for\b|return\b|pass\b|python\b|import\b|from\b|key\b|use\b|add\b|action\b)")]
    private static partial Regex RenpySkip();

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""|'((?:[^'\\]|\\.)*)'")]
    private static partial Regex Quoted();

    public static ExtractResult Renpy(string gameDir)
    {
        var r = new ExtractResult();
        var c = new TextCollector(ScriptText);
        var root = Directory.Exists(Path.Combine(gameDir, "game")) ? Path.Combine(gameDir, "game") : gameDir;
        var files = Walk(root, f => Ext(f, ".rpy") && !f.EndsWith("zzz_mtoolsd.rpy", StringComparison.OrdinalIgnoreCase)
                                    && !f.Replace('\\', '/').Contains("/tl/")).ToList();
        foreach (var file in files)
        {
            string[] lines;
            try { lines = File.ReadAllLines(file, Encoding.UTF8); } catch { continue; }
            var rel = Rel(gameDir, file);
            var inPython = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0) continue;
                var indent = line.Length - trimmed.Length;
                // 跳過 python: / init python: 區塊
                if (inPython > 0)
                {
                    if (indent >= inPython) continue;
                    inPython = 0;
                }
                if (Regex.IsMatch(trimmed, @"^(init\s+)?(-?\d+\s+)?python\b.*:\s*$")) { inPython = indent + 1; continue; }
                // menu 選項 "選項文字": / 角色台詞 e "台詞" / 旁白 "台詞"
                var isMenuChoice = Regex.IsMatch(trimmed, @"^""(?:[^""\\]|\\.)*""\s*(if\s+.+)?:\s*$");
                if (!isMenuChoice && RenpySkip().IsMatch(line)) continue;
                foreach (Match m in Quoted().Matches(trimmed))
                {
                    var value = UnescapePy(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                    c.Add(value, $"{rel}:{i + 1}");
                }
            }
        }
        r.Items.AddRange(c.Items);
        r.Files = files.Count;
        if (files.Count == 0) r.Warnings.Add("找不到 .rpy 原始碼（只有 .rpyc / .rpa）。請用 unrpyc / rpatool 解包，或啟動遊戲用執行期擷取。");
        return r;
    }

    private static string UnescapePy(string s) =>
        s.Replace("\\\"", "\"").Replace("\\'", "'").Replace("\\n", "\n").Replace("\\\\", "\\");

    // ------------------------------------------------------------ Tyrano / Kirikiri .ks

    public static ExtractResult Ks(string gameDir, string sourceLang)
    {
        var r = new ExtractResult();
        var c = new TextCollector(ScriptText);
        var files = Walk(gameDir, f => Ext(f, ".ks")).ToList();
        foreach (var file in files)
        {
            string text;
            try { text = TextQuality.DecodeAuto(File.ReadAllBytes(file), sourceLang); } catch { continue; }
            ScanKsText(text, Rel(gameDir, file), c);
        }
        r.Items.AddRange(c.Items);
        r.Files = files.Count;
        return r;
    }

    [GeneratedRegex(@"\b(?:text|name|caption|title)\s*=\s*""([^""]+)""")]
    private static partial Regex KsTagText();

    public static void ScanKsText(string text, string where, TextCollector c)
    {
        var lines = text.Split('\n');
        var inScript = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("[iscript]") || t.StartsWith("@iscript")) { inScript = true; continue; }
            if (t.StartsWith("[endscript]") || t.StartsWith("@endscript")) { inScript = false; continue; }
            if (inScript) continue;
            if (t[0] is '*' or ';' or '@' or '#' || t.StartsWith("//"))
            {
                // [link text="…"] / [glink text="…"] / #角色名
                foreach (Match m in KsTagText().Matches(t)) c.Add(m.Groups[1].Value, $"{where}:{i + 1}");
                if (t[0] == '#' && t.Length > 1) c.Add(t[1..].Split(':')[0].Trim(), $"{where}:{i + 1}.name");
                continue;
            }
            foreach (Match m in KsTagText().Matches(t)) c.Add(m.Groups[1].Value, $"{where}:{i + 1}");
            var cleaned = Regex.Replace(t, @"\[[^\]]*\]", "").Trim();
            if (cleaned.Length > 0) c.Add(cleaned, $"{where}:{i + 1}");
        }
    }

    // ------------------------------------------------------------ ChoiceScript

    public static ExtractResult ChoiceScript(string gameDir)
    {
        var r = new ExtractResult();
        var c = new TextCollector(ScriptText);
        var root = new[] { "mygame/scenes", "web/mygame/scenes" }.Select(p => Path.Combine(gameDir, p)).FirstOrDefault(Directory.Exists) ?? gameDir;
        var files = Walk(root, f => Ext(f, ".txt")).ToList();
        foreach (var file in files)
        {
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }
            var rel = Rel(gameDir, file);
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.Length == 0) continue;
                if (t.StartsWith('#')) { c.Add(t[1..].Trim(), $"{rel}:{i + 1}.choice"); continue; }
                if (t[0] is '*' or '=' or '!' or '@' || t.StartsWith("//")) continue;
                c.Add(t, $"{rel}:{i + 1}");
            }
        }
        r.Items.AddRange(c.Items);
        r.Files = files.Count;
        return r;
    }

    // ------------------------------------------------------------ Godot

    public static ExtractResult Godot(string gameDir, string sourceLang, string? exePath)
    {
        var r = new ExtractResult();
        var c = new TextCollector(ScriptText);
        var pcks = Walk(gameDir, f => Ext(f, ".pck"), 2).ToList();
        if (exePath != null) pcks.Add(exePath); // 內嵌在 exe 尾端的 pck
        foreach (var pck in pcks) ScanGodotPck(pck, sourceLang, c, r);

        foreach (var file in Walk(gameDir, f => Ext(f, ".tscn", ".tres", ".csv", ".json")))
        {
            string text;
            try { text = File.ReadAllText(file); } catch { continue; }
            CollectGodotText(Rel(gameDir, file), text, c);
            r.Files++;
        }
        r.Items.AddRange(c.Items);
        if (r.Items.Count == 0) r.Warnings.Add("Godot：沒有找到文字。若 PCK 有加密，只能用執行期 Hook。");
        return r;
    }

    [GeneratedRegex(@"(?:text|title|label|message|dialogue|tooltip_text|placeholder_text|description|name)\s*=\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex GodotProp();

    private static void CollectGodotText(string rel, string text, TextCollector c)
    {
        if (rel.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            // 翻譯 CSV：第一欄是 key，其餘欄是各語言
            foreach (var line in text.Split('\n').Skip(1))
                foreach (var cell in SplitCsv(line).Skip(1))
                    c.Add(cell, rel);
            return;
        }
        if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            CollectJsonStrings(text, rel, c);
            return;
        }
        foreach (Match m in GodotProp().Matches(text)) c.Add(Regex.Unescape(m.Groups[1].Value), rel);
    }

    private static IEnumerable<string> SplitCsv(string line)
    {
        var sb = new StringBuilder();
        var q = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (q)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') q = false;
                else sb.Append(ch);
            }
            else if (ch == '"') q = true;
            else if (ch == ',') { yield return sb.ToString(); sb.Clear(); }
            else if (ch != '\r') sb.Append(ch);
        }
        yield return sb.ToString();
    }

    public static void CollectJsonStrings(string text, string where, TextCollector c)
    {
        try
        {
            using var doc = JsonDocument.Parse(Json.StripBom(text), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            void Visit(JsonElement e, int depth)
            {
                if (depth > 32) return;
                switch (e.ValueKind)
                {
                    case JsonValueKind.String:
                        var s = e.GetString();
                        if (s != null && TextQuality.HasCjk(s)) c.Add(s, where);
                        break;
                    case JsonValueKind.Array:
                        foreach (var x in e.EnumerateArray()) Visit(x, depth + 1);
                        break;
                    case JsonValueKind.Object:
                        foreach (var x in e.EnumerateObject()) Visit(x.Value, depth + 1);
                        break;
                }
            }
            Visit(doc.RootElement, 0);
        }
        catch { /* 不是 JSON */ }
    }

    private static void ScanGodotPck(string path, string sourceLang, TextCollector c, ExtractResult r)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            long start = 0;
            // 內嵌在 exe：尾端 [u64 pck 大小][GDPC]
            if (!path.EndsWith(".pck", StringComparison.OrdinalIgnoreCase))
            {
                if (fs.Length < 16) return;
                fs.Seek(-12, SeekOrigin.End);
                var size = br.ReadInt64();
                if (br.ReadUInt32() != 0x43504447) return;
                start = fs.Length - 12 - size;
                if (start < 0) return;
            }
            fs.Position = start;
            if (br.ReadUInt32() != 0x43504447) { r.Warnings.Add($"{Path.GetFileName(path)}：不是標準 Godot PCK"); return; }
            var version = br.ReadUInt32();
            br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32(); // engine major/minor/patch
            long fileBase = 0;
            uint flags = 0;
            if (version >= 2)
            {
                flags = br.ReadUInt32();
                fileBase = br.ReadInt64();
            }
            if ((flags & 1) != 0) { r.Warnings.Add($"{Path.GetFileName(path)}：PCK 目錄已加密，無法靜態擷取"); return; }
            int count;
            if (version >= 3)
            {
                var dirOffset = br.ReadInt64();
                fs.Position = start + dirOffset;
                count = br.ReadInt32();
            }
            else
            {
                fs.Position = start + (version >= 2 ? 32 : 20) + 16 * 4;
                count = br.ReadInt32();
            }
            if (count is <= 0 or > 500000) return;

            var entries = new List<(string Name, long Offset, long Size, uint Flags)>();
            for (var i = 0; i < count; i++)
            {
                var len = br.ReadInt32();
                if (len is <= 0 or > 4096) break;
                var name = Encoding.UTF8.GetString(br.ReadBytes(len)).TrimEnd('\0');
                var offset = br.ReadInt64();
                var size = br.ReadInt64();
                br.ReadBytes(16); // md5
                var ef = version >= 2 ? br.ReadUInt32() : 0u;
                entries.Add((name, offset, size, ef));
            }

            long budget = 300L << 20;
            // 多語系：有「.<來源語言>.translation」時只讀那一份
            var locales = entries.Select(e => Regex.Match(e.Name, @"\.([a-z]{2}(?:_[A-Za-z]+)?)\.translation$")).Where(m => m.Success)
                .Select(m => m.Groups[1].Value).ToHashSet();
            var srcLocale = locales.FirstOrDefault(l => l.Equals(sourceLang.Replace('-', '_'), StringComparison.OrdinalIgnoreCase))
                ?? locales.FirstOrDefault(l => l.StartsWith(sourceLang[..2], StringComparison.OrdinalIgnoreCase));
            foreach (var e in entries)
            {
                if ((e.Flags & 1) != 0) continue; // 加密檔
                var name = e.Name;
                if (srcLocale != null && Regex.Match(name, @"\.([a-z]{2}(?:_[A-Za-z]+)?)\.translation$") is { Success: true } lm && lm.Groups[1].Value != srcLocale) continue;
                var isText = Regex.IsMatch(name, @"\.(tscn|tres|csv|json|txt|gd|dialogue|yarn|ink|translation|scn|res)$", RegexOptions.IgnoreCase);
                if (!isText || e.Size <= 0 || e.Size > 16 << 20 || (budget -= e.Size) < 0) continue;
                // v1：相對 pck 起點；v2+：相對 file_base（有 REL_FILEBASE 旗標時 file_base 再相對 pck 起點）
                fs.Position = (version >= 2 ? ((flags & 2) != 0 ? start + fileBase : fileBase) : start) + e.Offset;
                var data = br.ReadBytes((int)e.Size);
                r.Files++;
                var where = Path.GetFileName(path) + ":" + name.Replace("res://", "");
                if (Regex.IsMatch(name, @"\.(scn|res|translation)$", RegexOptions.IgnoreCase))
                    ScanUtf8(data, where, c); // Godot 二進位資源的字串一律是 UTF-8
                else
                    CollectGodotText(name, Encoding.UTF8.GetString(data), c);
            }
        }
        catch (Exception ex)
        {
            r.Warnings.Add($"{Path.GetFileName(path)}：{ex.Message}");
        }
    }

    // ------------------------------------------------------------ Electron（app.asar）

    [GeneratedRegex(@"""((?:[^""\\\r\n]|\\.){2,2000})""|'((?:[^'\\\r\n]|\\.){2,2000})'|`((?:[^`\\]|\\.){2,4000})`")]
    private static partial Regex JsString();

    public static void CollectJsStrings(string js, string where, TextCollector c)
    {
        foreach (Match m in JsString().Matches(js))
        {
            var raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (!TextQuality.HasCjk(raw) && !raw.Contains(' ')) continue;
            string v;
            try { v = Regex.Unescape(raw); } catch { v = raw; }
            c.Add(v.Trim(), where);
        }
    }

    public static ExtractResult Electron(string gameDir, string sourceLang)
    {
        var r = new ExtractResult();
        var c = new TextCollector(s => TextQuality.IsMeaningful(s) && TextQuality.MatchesLanguage(s, sourceLang));
        var asars = Walk(gameDir, f => Ext(f, ".asar"), 3).ToList();
        foreach (var asar in asars)
        {
            try
            {
                using var fs = File.OpenRead(asar);
                using var br = new BinaryReader(fs);
                // [u32 4][u32 headerPickleSize][u32 payload][u32 jsonLen][json]
                br.ReadUInt32();
                var headerSize = br.ReadUInt32();
                br.ReadUInt32();
                var jsonLen = br.ReadInt32();
                var json = Encoding.UTF8.GetString(br.ReadBytes(jsonLen));
                var baseOffset = 8 + headerSize;
                var root = System.Text.Json.Nodes.JsonNode.Parse(json);
                foreach (var (path, offset, size) in AsarFiles(root, ""))
                {
                    if (!Regex.IsMatch(path, @"\.(js|mjs|json|txt|csv|html?|ks|yaml|yml)$", RegexOptions.IgnoreCase)) continue;
                    if (path.Contains("node_modules/", StringComparison.OrdinalIgnoreCase) || size <= 0 || size > 32 << 20) continue;
                    fs.Position = baseOffset + offset;
                    var data = br.ReadBytes((int)size);
                    r.Files++;
                    var text = TextQuality.DecodeAuto(data, sourceLang);
                    var where = Path.GetFileName(asar) + ":" + path;
                    if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) CollectJsonStrings(text, where, c);
                    else if (path.EndsWith(".ks", StringComparison.OrdinalIgnoreCase)) ScanKsText(text, where, c);
                    else if (Regex.IsMatch(path, @"\.(txt|csv)$", RegexOptions.IgnoreCase)) foreach (var line in text.Split('\n')) c.Add(line.Trim(), where);
                    else CollectJsStrings(text, where, c);
                }
            }
            catch (Exception ex) { r.Warnings.Add($"{Path.GetFileName(asar)}：{ex.Message}"); }
        }
        // 解開的 resources/app 資料夾
        foreach (var file in Walk(gameDir, f => Regex.IsMatch(f, @"[\\/]resources[\\/]app[\\/].*\.(js|json)$", RegexOptions.IgnoreCase) && !f.Contains("node_modules"), 10))
        {
            try
            {
                var text = TextQuality.DecodeAuto(File.ReadAllBytes(file), sourceLang);
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) CollectJsonStrings(text, Rel(gameDir, file), c);
                else CollectJsStrings(text, Rel(gameDir, file), c);
                r.Files++;
            }
            catch { /* ignore */ }
        }
        r.Items.AddRange(c.Items);
        if (asars.Count == 0) r.Warnings.Add("找不到 app.asar");
        if (r.Items.Count == 0) r.Warnings.Add("app.asar 裡沒有找到文字；資料可能另外加密（例如 data/*.dat）。");
        return r;
    }

    private static IEnumerable<(string Path, long Offset, long Size)> AsarFiles(System.Text.Json.Nodes.JsonNode? node, string prefix)
    {
        if (node?["files"] is not System.Text.Json.Nodes.JsonObject files) yield break;
        foreach (var (name, child) in files)
        {
            if (child == null) continue;
            var path = prefix.Length == 0 ? name : prefix + "/" + name;
            if (child["files"] != null)
            {
                foreach (var f in AsarFiles(child, path)) yield return f;
            }
            else if (child["offset"] != null && child["unpacked"]?.GetValue<bool>() != true)
            {
                var off = long.Parse(child["offset"]!.ToString());
                var size = child["size"]?.GetValue<long>() ?? 0;
                yield return (path, off, size);
            }
        }
    }

    // ------------------------------------------------------------ 通用二進位掃描

    [GeneratedRegex(@"\.(png|jpe?g|webp|gif|bmp|dds|tga|psd|ktx|astc|ttf|otf|woff2?|mp[34]|m4a|wav|ogg|opus|flac|webm|avi|mkv|wmv|bik|usm|acb|awb|zip|7z|rar|gz|xz|dll|exe|pdb|so|dylib|class|jar|wasm|map|lock|resS|resource|bank|fsb|pak|ucas|utoc|asar|bin)$|icudtl\.dat$", RegexOptions.IgnoreCase)]
    private static partial Regex BinarySkip();

    /// <summary>
    /// 沒有專用解析器時的最後手段：掃 UTF-8 / UTF-16LE / Shift-JIS 連續文字與 zlib 區塊。
    /// 加了整檔文字可能性檢查與嚴格的句子判斷，避免假日文。
    /// </summary>
    public static ExtractResult GenericBinary(string gameDir, string sourceLang, int maxFiles = 4000, long maxBytes = 400L << 20)
    {
        var r = new ExtractResult { Approximate = true };
        var c = new TextCollector(s => TextQuality.IsPlausibleScanned(s, sourceLang));
        long total = 0;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        foreach (var file in Walk(gameDir, f => !BinarySkip().IsMatch(f), 6))
        {
            if (r.Files >= maxFiles || total >= maxBytes || DateTime.UtcNow > deadline) break;
            FileInfo fi;
            try { fi = new FileInfo(file); } catch { continue; }
            if (fi.Length < 32 || fi.Length > 32 << 20) continue;
            byte[] data;
            try { data = File.ReadAllBytes(file); } catch { continue; }
            r.Files++;
            total += data.Length;
            var rel = Rel(gameDir, file);
            var name = Path.GetFileName(file).ToLowerInvariant();

            // 純文字檔：整份解碼後逐行收
            if (Regex.IsMatch(name, @"\.(txt|csv|tsv|json|xml|ks|tjs|ast|lua|rpy|ini|yaml|yml|js|scn|dat)$")
                && TextQuality.LooksLikeText(data.AsSpan(0, Math.Min(data.Length, 65536))))
            {
                var text = TextQuality.DecodeAuto(data, sourceLang);
                if (name.EndsWith(".json")) CollectJsonStrings(text, rel, c);
                else if (name.EndsWith(".ks")) ScanKsText(text, rel, c);
                else foreach (var line in text.Split('\n')) EmitRun(line, rel, c);
                continue;
            }
            ScanBinary(data, rel, sourceLang, c, 0);
        }
        r.Items.AddRange(c.Items);
        if (r.Items.Count == 0) r.Warnings.Add("沒有掃到文字；可能是壓縮／加密格式，只能用執行期擷取。");
        r.Warnings.Add("通用掃描是近似擷取，可能混入少量非台詞字串。");
        return r;
    }

    public static void ScanBinary(byte[] buf, string where, string sourceLang, TextCollector c, int depth)
    {
        ScanUtf8(buf, where, c);
        ScanUtf16(buf, where, c);
        if (sourceLang == "ja") ScanShiftJis(buf, where, c);
        if (depth == 0) ScanZlib(buf, where, sourceLang, c);
    }

    private static bool IsTextCodepoint(int cp) =>
        cp is 9 or 10 or 13 or (>= 0x20 and <= 0x7E) or (>= 0x3000 and <= 0x30FF) or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xFF01 and <= 0xFF9F) or (>= 0xAC00 and <= 0xD7AF) or 0x2026 or 0x2025 or 0x203B or 0x2605 or 0x2606 or 0x2661 or 0x2665;

    private static void EmitRun(string run, string where, TextCollector c)
    {
        var text = run.Replace("\0", "").Trim();
        if (text.Length < 2) return;
        if (text.Length <= 400) { c.Add(text, where); return; }
        foreach (var part in text.Split('\n', '\r'))
        {
            var p = part.Trim();
            if (p.Length is >= 2 and <= 400) c.Add(p, where);
        }
    }

    private static void ScanUtf8(byte[] buf, string where, TextCollector c)
    {
        var start = -1;
        var i = 0;
        var hasMultibyte = false;
        while (i < buf.Length)
        {
            var b = buf[i];
            int cp, len;
            if (b < 0x80) { cp = b; len = 1; }
            else if ((b & 0xE0) == 0xC0) { cp = b & 0x1F; len = 2; }
            else if ((b & 0xF0) == 0xE0) { cp = b & 0x0F; len = 3; }
            else { cp = -1; len = 1; }
            var ok = cp >= 0 && i + len <= buf.Length;
            for (var k = 1; ok && k < len; k++)
            {
                var nb = buf[i + k];
                if ((nb & 0xC0) != 0x80) ok = false;
                else cp = (cp << 6) | (nb & 0x3F);
            }
            if (ok && IsTextCodepoint(cp))
            {
                if (start < 0) { start = i; hasMultibyte = false; }
                if (len > 1) hasMultibyte = true;
                i += len;
                continue;
            }
            if (start >= 0 && hasMultibyte && i - start >= 4) EmitRun(Encoding.UTF8.GetString(buf, start, i - start), where, c);
            start = -1;
            i += 1;
        }
        if (start >= 0 && hasMultibyte) EmitRun(Encoding.UTF8.GetString(buf, start, buf.Length - start), where, c);
    }

    private static void ScanUtf16(byte[] buf, string where, TextCollector c)
    {
        // 偶數與奇數位移各掃一次（字串不一定對齊）
        for (var align = 0; align < 2; align++)
        {
            var start = -1;
            var cjk = 0;
            for (var i = align; i + 1 < buf.Length; i += 2)
            {
                int cp = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i));
                if (IsTextCodepoint(cp))
                {
                    if (start < 0) { start = i; cjk = 0; }
                    if (cp >= 0x3000) cjk++;
                    continue;
                }
                // ASCII 會被兩兩讀成漢字（"is between" → 獩戠瑥敷湥），要求一定比例的假名來排除
                if (start >= 0 && i - start >= 6 && cjk > 0) EmitRun(Encoding.Unicode.GetString(buf, start, i - start), where, c);
                start = -1;
            }
        }
    }

    private static void ScanShiftJis(byte[] buf, string where, TextCollector c)
    {
        var seg = new List<byte>(256);
        var multi = 0;
        void Flush()
        {
            if (seg.Count >= 6 && multi >= 2) EmitRun(TextQuality.ShiftJis.GetString(seg.ToArray()), where, c);
            seg.Clear();
            multi = 0;
        }
        for (var i = 0; i < buf.Length; i++)
        {
            var b = buf[i];
            if (b is >= 0x20 and <= 0x7E or 9 or 10 or 13) { seg.Add(b); continue; }
            if ((b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xEF) && i + 1 < buf.Length)
            {
                var nb = buf[i + 1];
                if (nb is >= 0x40 and <= 0xFC and not 0x7F)
                {
                    seg.Add(b); seg.Add(nb); multi++; i++;
                    continue;
                }
            }
            Flush();
        }
        Flush();
    }

    private static void ScanZlib(byte[] buf, string where, string sourceLang, TextCollector c)
    {
        var attempts = 0;
        for (var off = 0; off + 2 < buf.Length && attempts < 24; off++)
        {
            if (buf[off] != 0x78 || buf[off + 1] is not (0x01 or 0x5E or 0x9C or 0xDA)) continue;
            attempts++;
            try
            {
                using var input = new MemoryStream(buf, off, buf.Length - off);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                var tmp = new byte[81920];
                int n;
                while ((n = z.Read(tmp)) > 0 && output.Length < 8 << 20) output.Write(tmp, 0, n);
                if (output.Length > 64) ScanBinary(output.ToArray(), where, sourceLang, c, 1);
            }
            catch { /* 不是有效的 zlib 區塊 */ }
        }
    }
}
