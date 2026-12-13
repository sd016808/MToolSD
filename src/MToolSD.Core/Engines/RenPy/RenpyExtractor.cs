using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines.RenPy;

/// <summary>
/// Ren'Py：讀已編譯的 .rpyc（含 .rpa 封裝內）AST，取出台詞（Say）、選項（Menu）與角色名稱。
/// 只有 .rpy 原始碼時退回逐行掃描。
/// </summary>
public static partial class RenpyExtractor
{
    public static string GameDir(string root) => Directory.Exists(Path.Combine(root, "game")) ? Path.Combine(root, "game") : root;

    public static ExtractResult Extract(string root)
    {
        var res = new ExtractResult();
        var game = GameDir(root);
        var c = new TextCollector(s => TextQuality.IsMeaningful(s));
        var rpycCount = 0;

        bool Skip(string rel) => rel.Replace('\\', '/').Contains("tl/") || rel.Contains("zzz_mtoolsd") || rel.StartsWith("renpy/");

        foreach (var file in Scanners.Walk(game, f => f.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase), 10))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Skip(Path.GetRelativePath(game, file))) continue;
            if (ParseRpyc(File.ReadAllBytes(file), rel, c, res)) rpycCount++;
        }
        foreach (var rpa in Scanners.Walk(game, f => f.EndsWith(".rpa", StringComparison.OrdinalIgnoreCase), 4))
        {
            try
            {
                foreach (var (name, data) in RpaArchive.Read(rpa))
                {
                    if (!name.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase) || Skip(name)) continue;
                    if (ParseRpyc(data, $"{Path.GetFileName(rpa)}:{name}", c, res)) rpycCount++;
                }
            }
            catch (Exception ex) { res.Warnings.Add($"{Path.GetFileName(rpa)}：{ex.Message}"); }
        }

        if (rpycCount == 0)
        {
            var fromSource = Scanners.Renpy(root);
            fromSource.Warnings.Remove(fromSource.Warnings.FirstOrDefault(w => w.Contains("unrpyc")) ?? "");
            if (fromSource.Items.Count == 0) fromSource.Warnings.Add("找不到可讀的 .rpy/.rpyc；請用「啟動遊戲」讓執行期外掛收集文字。");
            return fromSource;
        }
        res.Items.AddRange(c.Items);
        res.Files = rpycCount;
        res.Warnings.Add($"讀取 {rpycCount} 個 .rpyc 腳本。畫面（screen）上的固定文字請用「啟動遊戲」補收。");
        return res;
    }

    private static bool ParseRpyc(byte[] data, string where, TextCollector c, ExtractResult res)
    {
        try
        {
            byte[] payload;
            if (data.Length > 10 && Encoding.ASCII.GetString(data, 0, 10) == "RENPY RPC2")
            {
                var p = 10;
                payload = [];
                while (p + 12 <= data.Length)
                {
                    var slot = BitConverter.ToInt32(data, p);
                    var start = BitConverter.ToInt32(data, p + 4);
                    var length = BitConverter.ToInt32(data, p + 8);
                    p += 12;
                    if (slot == 0) break;
                    if (slot == 1) { payload = data.AsSpan(start, length).ToArray(); break; }
                }
            }
            else payload = data;
            if (payload.Length == 0) return false;
            var raw = Inflate(payload);
            var root = PickleReader.Load(raw);
            Walk(root, where, c, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
            return true;
        }
        catch (Exception ex)
        {
            if (res.Warnings.Count < 8) res.Warnings.Add($"{where}：{ex.Message}");
            return false;
        }
    }

    public static byte[] Inflate(byte[] data)
    {
        using var z = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        z.CopyTo(ms);
        return ms.ToArray();
    }

    [GeneratedRegex(@"Character\s*\(\s*(?:_\()?\s*[uU]?(?:""((?:[^""\\]|\\.)*)""|'((?:[^'\\]|\\.)*)')")]
    private static partial Regex CharacterName();

    private static void Walk(object? node, string where, TextCollector c, HashSet<object> seen, int depth)
    {
        if (node == null || depth > 400) return;
        switch (node)
        {
            case string: return;
            case PyObject o:
                if (!seen.Add(o)) return;
                var cls = o.Class;
                var line = o["linenumber"] is long ln ? $":{ln}" : "";
                if (cls.EndsWith(".Say") || cls.EndsWith(".TranslateSay"))
                {
                    if (o["what"] is string what) c.Add(what, where + line);
                }
                else if (cls.EndsWith(".Menu") && o["items"] is List<object?> items)
                {
                    foreach (var it in items)
                        if (it is PyTuple t && t.Items.Length > 0 && t.Items[0] is string label) c.Add(label, where + line);
                }
                else if (cls.EndsWith(".Define") || cls.EndsWith(".Default"))
                {
                    var src = FindSource(o["code"]);
                    if (src != null)
                        foreach (Match m in CharacterName().Matches(src))
                            c.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, where + line);
                }
                foreach (var v in o.Attrs.Values) Walk(v, where, c, seen, depth + 1);
                foreach (var v in o.Args) Walk(v, where, c, seen, depth + 1);
                return;
            case PyTuple t:
                foreach (var v in t.Items) Walk(v, where, c, seen, depth + 1);
                return;
            case List<object?> l:
                foreach (var v in l) Walk(v, where, c, seen, depth + 1);
                return;
            case Dictionary<object, object?> d:
                foreach (var v in d.Values) Walk(v, where, c, seen, depth + 1);
                return;
        }
    }

    private static string? FindSource(object? code)
    {
        if (code is not PyObject pc) return null;
        if (pc["source"] is string s) return s;
        if (pc.State is PyTuple t) return t.Items.OfType<string>().OrderByDescending(x => x.Length).FirstOrDefault();
        return null;
    }
}

/// <summary>Ren'Py .rpa 封裝（RPA-2.0 / 3.0 / 3.2）。</summary>
public static class RpaArchive
{
    public static IEnumerable<(string Name, byte[] Data)> Read(string path)
    {
        using var fs = File.OpenRead(path);
        var headerBytes = new byte[64];
        var n = fs.Read(headerBytes);
        var header = Encoding.ASCII.GetString(headerBytes, 0, n);
        var nl = header.IndexOf('\n');
        if (nl < 0 || !header.StartsWith("RPA-")) throw new InvalidDataException("不是 RPA 封裝");
        var parts = header[..nl].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var offset = Convert.ToInt64(parts[1], 16);
        long key = 0;
        if (parts[0] is "RPA-3.0") key = Convert.ToInt64(parts[2], 16);
        else if (parts[0] is "RPA-3.2") key = Convert.ToInt64(parts[3], 16);
        else if (parts[0] != "RPA-2.0") throw new InvalidDataException("不支援的 RPA 版本：" + parts[0]);

        fs.Position = offset;
        var compressed = new byte[fs.Length - offset];
        fs.ReadExactly(compressed);
        var index = PickleReader.Load(RenpyExtractor.Inflate(compressed)) as Dictionary<object, object?>
                    ?? throw new InvalidDataException("RPA 索引格式不對");

        var list = new List<(string, long, long, byte[])>();
        foreach (var (k, v) in index)
        {
            if (v is not List<object?> chunks || chunks.Count == 0 || chunks[0] is not PyTuple t || t.Items.Length < 2) continue;
            var off = Convert.ToInt64(t.Items[0]) ^ key;
            var len = Convert.ToInt64(t.Items[1]) ^ key;
            var prefix = t.Items.Length > 2 ? t.Items[2] switch
            {
                byte[] b => b,
                string s => Encoding.Latin1.GetBytes(s),
                _ => [],
            } : [];
            list.Add((k.ToString()!, off, len, prefix));
        }
        foreach (var (name, off, len, prefix) in list)
        {
            var size = len - prefix.Length;
            if (size < 0 || off + size > fs.Length || len > 256 << 20) continue;
            var data = new byte[len];
            prefix.CopyTo(data, 0);
            fs.Position = off;
            fs.ReadExactly(data, prefix.Length, (int)size);
            yield return (name, data);
        }
    }
}
