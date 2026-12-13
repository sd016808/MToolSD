using System.IO.Compression;
using System.Text;

namespace MToolSD.Core.Engines;

/// <summary>Kirikiri XP3、Wolf RPG、RPG Maker 2000/2003。</summary>
public static class ClassicExtractors
{
    // ───────────── Kirikiri XP3 ─────────────

    private static readonly byte[] Xp3Magic = [0x58, 0x50, 0x33, 0x0D, 0x0A, 0x20, 0x0A, 0x1A, 0x8B, 0x67, 0x01];

    public sealed record Xp3Entry(string Name, List<(long Offset, long Size, bool Compressed)> Segments);

    public static List<Xp3Entry> ReadXp3Index(FileStream fs)
    {
        var br = new BinaryReader(fs);
        fs.Position = 0;
        if (!br.ReadBytes(11).SequenceEqual(Xp3Magic)) throw new InvalidDataException("不是標準 XP3 檔");
        var indexOffset = br.ReadInt64();
        fs.Position = indexOffset;
        var tag = br.ReadByte();
        // KiriKiriZ：索引前可能有一層 0x80 跳轉
        if (tag == 0x80) { br.ReadInt64(); indexOffset = br.ReadInt64(); fs.Position = indexOffset; tag = br.ReadByte(); }
        byte[] index;
        if (tag == 1)
        {
            var compSize = br.ReadInt64();
            br.ReadInt64();
            using var z = new ZLibStream(new MemoryStream(br.ReadBytes((int)compSize)), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            index = ms.ToArray();
        }
        else if (tag == 0) index = br.ReadBytes((int)br.ReadInt64());
        else throw new InvalidDataException($"XP3 索引標記 0x{tag:X2}（可能是加密變體）");

        var entries = new List<Xp3Entry>();
        var p = 0;
        while (p + 12 <= index.Length)
        {
            var chunk = Encoding.ASCII.GetString(index, p, 4);
            var size = BitConverter.ToInt64(index, p + 4);
            var body = p + 12;
            p = body + (int)size;
            if (chunk != "File" || size <= 0 || p > index.Length) continue;
            string name = "";
            var segs = new List<(long, long, bool)>();
            var q = body;
            while (q + 12 <= p)
            {
                var sub = Encoding.ASCII.GetString(index, q, 4);
                var subSize = (int)BitConverter.ToInt64(index, q + 4);
                var s = q + 12;
                if (sub == "info")
                {
                    var nameLen = BitConverter.ToUInt16(index, s + 20);
                    name = Encoding.Unicode.GetString(index, s + 22, nameLen * 2);
                }
                else if (sub == "segm")
                {
                    for (var k = s; k + 28 <= s + subSize; k += 28)
                        segs.Add((BitConverter.ToInt64(index, k + 4), BitConverter.ToInt64(index, k + 20), (BitConverter.ToUInt32(index, k) & 7) == 1));
                }
                q = s + subSize;
            }
            entries.Add(new Xp3Entry(name, segs));
        }
        return entries;
    }

    public static byte[] ReadXp3Entry(FileStream fs, Xp3Entry e)
    {
        using var ms = new MemoryStream();
        foreach (var (offset, size, compressed) in e.Segments)
        {
            if (size <= 0 || offset + size > fs.Length) continue;
            var raw = new byte[size];
            fs.Position = offset;
            fs.ReadExactly(raw);
            if (compressed)
            {
                using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
                z.CopyTo(ms);
            }
            else ms.Write(raw);
        }
        return ms.ToArray();
    }

    /// <summary>KAG 腳本常見 UTF-16LE（有 BOM）或 Shift-JIS。</summary>
    public static string DecodeScript(byte[] data, string sourceLang)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        // TVP 簡易加密（FE FE 01/02 FF FE）
        if (data.Length >= 5 && data[0] == 0xFE && data[1] == 0xFE && data[3] == 0xFF && data[4] == 0xFE)
        {
            var mode = data[2];
            var chars = new char[(data.Length - 5) / 2];
            for (var i = 0; i < chars.Length; i++)
            {
                var c = BitConverter.ToUInt16(data, 5 + i * 2);
                if (mode == 1) c = (ushort)(c ^ (((c & 0xFE) << 8) ^ 1));
                else if (mode == 2) c = (ushort)(((c & 0xAAAA) >> 1) | ((c & 0x5555) << 1));
                chars[i] = (char)c;
            }
            return new string(chars);
        }
        return TextQuality.DecodeAuto(data, sourceLang);
    }

    public static ExtractResult Kirikiri(string gameDir, string sourceLang)
    {
        var res = new ExtractResult();
        var c = new TextCollector(TextQuality.IsMeaningful);
        var xp3s = Scanners.Walk(gameDir, f => f.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase), 3).ToList();
        foreach (var file in xp3s)
        {
            var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
            try
            {
                using var fs = File.OpenRead(file);
                var entries = ReadXp3Index(fs);
                res.Files++;
                foreach (var e in entries)
                {
                    if (!e.Name.EndsWith(".ks", StringComparison.OrdinalIgnoreCase) && !e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) continue;
                    byte[] data;
                    try { data = ReadXp3Entry(fs, e); } catch { continue; }
                    Scanners.ScanKsText(DecodeScript(data, sourceLang), $"{rel}!{e.Name}", c);
                }
            }
            catch (Exception ex) { res.Warnings.Add($"{rel}：{ex.Message}"); }
        }
        foreach (var file in Scanners.Walk(gameDir, f => f.EndsWith(".ks", StringComparison.OrdinalIgnoreCase), 6))
        {
            try { Scanners.ScanKsText(DecodeScript(File.ReadAllBytes(file), sourceLang), Path.GetRelativePath(gameDir, file).Replace('\\', '/'), c); res.Files++; }
            catch { /* ignore */ }
        }
        res.Items.AddRange(c.Items);
        if (res.Items.Count == 0)
            res.Warnings.Add(xp3s.Count > 0 ? "XP3 內沒有可讀的 .ks（可能有加密）；可用 KrkrExtract 等工具解包後再建立專案。" : "找不到 .xp3 或 .ks 腳本。");
        return res;
    }

    // ───────────── Wolf RPG ─────────────

    /// <summary>Wolf 的字串是「u32 長度（含結尾 0）＋ 文字 ＋ 0」；照這個結構找，比盲掃準。</summary>
    public static ExtractResult Wolf(string gameDir, string sourceLang)
    {
        var res = new ExtractResult();
        var c = new TextCollector(s => TextQuality.IsMeaningful(s) && TextQuality.HasCjk(s));
        var files = Scanners.Walk(gameDir, f =>
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            return (ext is ".dat" or ".mps" or ".project") && !f.Contains("Save", StringComparison.OrdinalIgnoreCase);
        }, 5).ToList();
        foreach (var file in files)
        {
            byte[] buf;
            try { buf = File.ReadAllBytes(file); } catch { continue; }
            if (buf.Length > 64 << 20) continue;
            res.Files++;
            var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
            var p = 0;
            while (p + 5 <= buf.Length)
            {
                var len = BitConverter.ToInt32(buf, p);
                if (len >= 3 && len <= 8192 && p + 4 + len <= buf.Length && buf[p + 4 + len - 1] == 0)
                {
                    var span = buf.AsSpan(p + 4, len - 1);
                    if (span.IndexOf((byte)0) < 0 && Plausible(span))
                    {
                        var text = System.Text.Unicode.Utf8.IsValid(span) && HasMultibyte(span)
                            ? Encoding.UTF8.GetString(span)
                            : TextQuality.ShiftJis.GetString(span);
                        if (!text.Contains((char)0xFFFD)) c.Add(text.Replace("\r\n", "\n").Trim(), rel);
                        p += 4 + len;
                        continue;
                    }
                }
                p++;
            }
        }
        res.Items.AddRange(c.Items);
        if (files.Count == 0)
            res.Warnings.Add(File.Exists(Path.Combine(gameDir, "Data.wolf")) || Directory.EnumerateFiles(gameDir, "*.wolf").Any()
                ? "資料封裝在 .wolf 檔（可能有加密）；請用 WolfDec 等工具解包到 Data/ 資料夾後再重新掃描。"
                : "找不到 Wolf RPG 的 Data/*.dat 或 *.mps。");
        return res;
    }

    private static bool HasMultibyte(ReadOnlySpan<byte> s)
    {
        foreach (var b in s) if (b >= 0x80) return true;
        return false;
    }

    private static bool Plausible(ReadOnlySpan<byte> s)
    {
        var ctrl = 0;
        foreach (var b in s) if (b < 0x20 && b != 9 && b != 10 && b != 13) ctrl++;
        return ctrl == 0;
    }

    // ───────────── RPG Maker 2000/2003（LCF）─────────────

    private static byte[] Ber(int v)
    {
        var bytes = new List<byte> { (byte)(v & 0x7F) };
        v >>= 7;
        while (v > 0) { bytes.Insert(0, (byte)(0x80 | (v & 0x7F))); v >>= 7; }
        return bytes.ToArray();
    }

    private static int ReadBer(byte[] b, ref int p)
    {
        var v = 0;
        for (var i = 0; i < 5 && p < b.Length; i++)
        {
            var x = b[p++];
            v = (v << 7) | (x & 0x7F);
            if ((x & 0x80) == 0) return v;
        }
        return -1;
    }

    /// <summary>
    /// 事件指令編碼：BER(code) BER(indent) BER(len) 字串 BER(參數數)…
    /// 10110 顯示訊息、20110 訊息續行、20140 選項；資料庫（.ldb）退回 Shift-JIS 掃描。
    /// </summary>
    public static ExtractResult Rpg2k(string gameDir, string sourceLang)
    {
        var res = new ExtractResult();
        var c = new TextCollector(TextQuality.IsMeaningful);
        var scanned = new TextCollector(s => TextQuality.IsPlausibleScanned(s, sourceLang));
        var codes = new[] { 10110, 20110, 20140, 10610 /* 改名 */ }.Select(Ber).ToArray();
        var enc = sourceLang.StartsWith("zh") ? TextQuality.Gbk : TextQuality.ShiftJis;

        foreach (var file in Scanners.Walk(gameDir, f => f.EndsWith(".lmu", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase), 3)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            byte[] buf;
            try { buf = File.ReadAllBytes(file); } catch { continue; }
            res.Files++;
            var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
            var isDb = file.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase);
            var messageBuffer = new StringBuilder();
            string? msgWhere = null;

            void Flush()
            {
                if (messageBuffer.Length > 0) c.Add(messageBuffer.ToString().TrimEnd('\n'), msgWhere ?? rel);
                messageBuffer.Clear();
            }

            for (var p = 0; p < buf.Length - 4; p++)
            {
                var hit = -1;
                for (var k = 0; k < codes.Length; k++)
                    if (buf.AsSpan(p).StartsWith(codes[k])) { hit = k; break; }
                if (hit < 0) continue;
                var q = p + codes[hit].Length;
                var indent = ReadBer(buf, ref q);
                var len = ReadBer(buf, ref q);
                if (indent is < 0 or > 64 || len is < 1 or > 1000 || q + len > buf.Length) continue;
                var text = enc.GetString(buf, q, len);
                if (text.Contains((char)0xFFFD) || text.Any(ch => ch < 0x20 && ch != '\n')) continue;
                var after = q + len;
                if (ReadBer(buf, ref after) is < 0 or > 32) continue;
                if (hit == 0) { Flush(); msgWhere = $"{rel}@{p}"; messageBuffer.Append(text).Append('\n'); }
                else if (hit == 1 && messageBuffer.Length > 0) messageBuffer.Append(text).Append('\n');
                else { Flush(); c.Add(text, $"{rel}@{p}"); }
                p = q + len - 1;
            }
            Flush();
            if (isDb) Scanners.ScanBinary(buf, rel, sourceLang, scanned, 1);
        }
        res.Items.AddRange(c.Items);
        foreach (var it in scanned.Items) if (!c.Contains(it.Text)) res.Items.Add(it);
        if (res.Files == 0) res.Warnings.Add("找不到 .lmu/.ldb；請確認是 RPG Maker 2000/2003 遊戲。");
        else res.Warnings.Add("地圖事件依指令結構擷取（較準）；資料庫是近似掃描。");
        return res;
    }
}
