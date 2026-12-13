using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace MToolSD.Core.Engines.Unity;

/// <summary>
/// Unity 靜態擷取（不用啟動遊戲）：
///  - 解析序列化檔（*.assets、level*、AssetBundle 內），只讀 TextAsset 與 MonoBehaviour 的字串欄位
///  - IL2CPP：global-metadata.dat 的字串常值
///  - Mono：Assembly-CSharp 等遊戲組件的 #US 字串
/// 仍可能漏掉執行期才組出來的文字，完整內容要靠外掛擷取。
/// </summary>
public static class UnityAssets
{
    private const int ClassTextAsset = 49;
    private const int ClassMonoBehaviour = 114;

    public sealed class Stats
    {
        public int Files, Objects, TextAssets, Behaviours, Bundles, BundleFail, Literals;
    }

    public static ExtractResult Extract(string gameDir, string? dataDirName, string sourceLang)
    {
        var res = new ExtractResult();
        var c = new TextCollector(s => Accept(s, sourceLang), 150000);
        var stats = new Stats();
        var dataDir = !string.IsNullOrEmpty(dataDirName) ? Path.Combine(gameDir, dataDirName)
            : Directory.EnumerateDirectories(gameDir, "*_Data").FirstOrDefault() ?? gameDir;
        var deadline = DateTime.UtcNow.AddSeconds(120);

        foreach (var file in Scanners.Walk(dataDir, _ => true, 8))
        {
            if (DateTime.UtcNow > deadline) { res.Warnings.Add("超過時間上限，部分檔案未掃描"); break; }
            var name = Path.GetFileName(file);
            var lower = name.ToLowerInvariant();
            var rel = Path.GetRelativePath(gameDir, file).Replace('\\', '/');
            try
            {
                if (lower == "global-metadata.dat") { stats.Literals += Il2CppLiterals(File.ReadAllBytes(file), rel, c, res); continue; }
                if (lower.EndsWith(".dll") && file.Contains("Managed", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsGameAssembly(lower)) stats.Literals += ManagedUserStrings(file, rel, c);
                    continue;
                }
                if (lower.EndsWith(".ress") || lower.EndsWith(".resource") || lower.EndsWith(".dll") || lower.EndsWith(".exe")) continue;
                var fi = new FileInfo(file);
                if (fi.Length < 32 || fi.Length > 1L << 30) continue;

                if (lower.EndsWith(".json") || lower.EndsWith(".csv") || lower.EndsWith(".txt") || lower.EndsWith(".tsv") || lower.EndsWith(".xml"))
                {
                    if (fi.Length > 64 << 20) continue;
                    EmitText(TextQuality.DecodeAuto(File.ReadAllBytes(file), sourceLang), rel, c, lower.EndsWith(".json"));
                    stats.Files++;
                    continue;
                }

                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var head = new byte[48];
                var n = fs.Read(head);
                if (n >= 8 && Encoding.ASCII.GetString(head, 0, 7) == "UnityFS")
                {
                    stats.Bundles++;
                    var data = File.ReadAllBytes(file);
                    var nodes = UnityFs.Read(data, out var err);
                    if (nodes == null) { stats.BundleFail++; if (stats.BundleFail <= 5) res.Warnings.Add($"{name}：{err}"); continue; }
                    foreach (var (path, bytes) in nodes)
                        if (LooksSerialized(bytes)) ParseSerialized(bytes, $"{rel}/{path}", c, stats);
                    stats.Files++;
                }
                else if (n >= 20 && LooksSerialized(head))
                {
                    ParseSerialized(File.ReadAllBytes(file), rel, c, stats);
                    stats.Files++;
                }
            }
            catch (Exception ex) { res.Warnings.Add($"{name}：{ex.Message}"); }
        }

        res.Items.AddRange(c.Items);
        res.Files = stats.Files;
        res.Approximate = true;
        res.Warnings.Add($"Unity 靜態擷取：序列化檔 {stats.Files} 個、TextAsset {stats.TextAssets}、MonoBehaviour {stats.Behaviours}、程式字串 {stats.Literals}；AssetBundle {stats.Bundles}（失敗 {stats.BundleFail}）");
        res.Warnings.Add("靜態擷取抓不到執行期才組出的文字；請再「啟動遊戲」讓外掛補收。");
        return res;
    }

    private static bool IsGameAssembly(string lower) =>
        lower.StartsWith("assembly-csharp") || (!lower.StartsWith("unity") && !lower.StartsWith("system") && !lower.StartsWith("mscorlib")
            && !lower.StartsWith("mono.") && !lower.StartsWith("netstandard") && !lower.StartsWith("microsoft.") && !lower.StartsWith("newtonsoft")
            && !lower.StartsWith("dotween") && !lower.StartsWith("demigiant") && !lower.StartsWith("bepinex") && !lower.StartsWith("0harmony")
            && !lower.StartsWith("mtoolsd") && !lower.StartsWith("xunity") && !lower.StartsWith("il2cpp"));

    /// <summary>日文要有平假名或「漢字＋片假名」；中文要有兩個以上漢字。過濾識別字與路徑。</summary>
    private static bool Accept(string s, string sourceLang)
    {
        var v = s.Trim();
        if (v.Length < 2 || v.Length > 2000 || !TextQuality.IsMeaningful(v)) return false;
        if (v.Contains((char)0xFFFD)) return false;
        int han = 0, hira = 0, kata = 0, odd = 0;
        foreach (var ch in v)
        {
            if (ch is >= (char)0x80 and < (char)0x2000) odd++;
            if (TextQuality.IsHiragana(ch)) hira++;
            else if (TextQuality.IsKana(ch)) kata++;
            else if (TextQuality.IsHan(ch)) han++;
        }
        if (odd * 4 > v.Length) return false; // 字元表、亂碼
        if (sourceLang == "ja") return hira > 0 || (kata >= 2 && han >= 1) || kata >= 3;
        if (sourceLang.StartsWith("zh")) return han >= 2;
        if (sourceLang == "ko") return v.Any(TextQuality.IsHangul);
        return TextQuality.HasCjk(v) || v.Count(char.IsLetter) >= 3;
    }

    private static void EmitText(string text, string where, TextCollector c, bool json)
    {
        if (json) { Scanners.CollectJsonStrings(text, where, c); return; }
        if (!text.Contains('\n')) { c.Add(text.Trim(), where); return; }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            // CSV / TSV：逐欄
            if (line.Contains('\t') || line.Count(ch => ch == ',') >= 2)
                foreach (var cell in line.Split(line.Contains('\t') ? '\t' : ','))
                    c.Add(cell.Trim().Trim('"').Replace("\\n", "\n"), where);
            else c.Add(line.Trim(), where);
        }
    }

    // ───────────── 序列化檔 ─────────────

    private static bool LooksSerialized(ReadOnlySpan<byte> b)
    {
        if (b.Length < 20) return false;
        var version = BinaryPrimitives.ReadUInt32BigEndian(b[8..]);
        if (version is < 9 or > 30) return false;
        var endian = b[16];
        if (endian > 1) return false;
        if (version >= 22) return b.Length >= 48;
        var meta = BinaryPrimitives.ReadUInt32BigEndian(b);
        var dataOffset = BinaryPrimitives.ReadUInt32BigEndian(b[12..]);
        return meta > 0 && dataOffset >= 20 && meta < 1 << 28;
    }

    private sealed class Reader(byte[] buf, bool bigEndian)
    {
        public int Pos;
        public bool Big = bigEndian;
        public byte U8() => buf[Pos++];
        public short I16() { var v = Big ? BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(Pos)) : BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(Pos)); Pos += 2; return v; }
        public ushort U16() => (ushort)I16();
        public int I32() { var v = Big ? BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(Pos)) : BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(Pos)); Pos += 4; return v; }
        public uint U32() => (uint)I32();
        public long I64() { var v = Big ? BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(Pos)) : BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(Pos)); Pos += 8; return v; }
        public void Skip(int n) => Pos += n;
        public void Align() => Pos = (Pos + 3) & ~3;
        public string CStr()
        {
            var end = Array.IndexOf(buf, (byte)0, Pos);
            if (end < 0) end = buf.Length;
            var s = Encoding.UTF8.GetString(buf, Pos, end - Pos);
            Pos = end + 1;
            return s;
        }
    }

    private static void ParseSerialized(byte[] buf, string where, TextCollector c, Stats stats)
    {
        var h = new Reader(buf, true);
        h.U32();
        h.U32();
        var version = (int)h.U32();
        long dataOffset = h.U32();
        var big = buf[16] == 1;
        h.Pos = 20;
        if (version >= 22)
        {
            h.U32();
            h.I64();
            dataOffset = h.I64();
            h.I64();
        }
        var r = new Reader(buf, big) { Pos = h.Pos };
        if (version >= 7) r.CStr();
        if (version >= 8) r.I32();
        var typeTree = version >= 13 && r.U8() != 0;
        var typeCount = r.I32();
        if (typeCount is < 0 or > 100000) return;
        var classIds = new int[typeCount];
        for (var i = 0; i < typeCount; i++)
        {
            var cls = r.I32();
            classIds[i] = cls;
            if (version >= 16) r.U8();
            if (version >= 17) r.I16();
            if (version >= 13)
            {
                if ((version < 16 && cls < 0) || (version >= 16 && cls == ClassMonoBehaviour)) r.Skip(16);
                r.Skip(16);
            }
            if (typeTree)
            {
                if (version >= 12 || version == 10)
                {
                    var nodes = r.I32();
                    var strSize = r.I32();
                    r.Skip(nodes * (version >= 19 ? 32 : 24) + strSize);
                    if (version >= 21) r.Skip(r.I32() * 4);
                }
                else return; // 太舊的格式
            }
        }
        if (version is >= 7 and < 14) r.I32();
        var objCount = r.I32();
        if (objCount is < 0 or > 5_000_000) return;
        for (var i = 0; i < objCount; i++)
        {
            if (version >= 14) r.Align();
            if (version < 14) r.I32(); else r.I64();
            var start = version >= 22 ? r.I64() : r.U32();
            var size = r.U32();
            var typeId = r.I32();
            var cls = typeId;
            if (version < 16) cls = r.U16();
            else if (typeId >= 0 && typeId < classIds.Length) cls = classIds[typeId];
            if (version < 11) r.U16();
            if (version is >= 11 and < 17) r.I16();
            if (version is 15 or 16) r.U8();

            var off = dataOffset + start;
            if (off < 0 || off + size > buf.Length || size == 0) continue;
            stats.Objects++;
            if (cls == ClassTextAsset) { stats.TextAssets++; ReadTextAsset(buf, (int)off, (int)size, big, where, c); }
            else if (cls == ClassMonoBehaviour) { stats.Behaviours++; ScanAlignedStrings(buf, (int)off, (int)size, big, where, c); }
        }
    }

    private static void ReadTextAsset(byte[] buf, int off, int size, bool big, string where, TextCollector c)
    {
        var r = new Reader(buf, big) { Pos = off };
        var end = off + size;
        var nameLen = r.I32();
        if (nameLen < 0 || r.Pos + nameLen > end) return;
        var name = Encoding.UTF8.GetString(buf, r.Pos, nameLen);
        r.Pos += nameLen;
        r.Align();
        if (r.Pos + 4 > end) return;
        var len = r.I32();
        if (len <= 0 || r.Pos + len > end) return;
        var bytes = buf.AsSpan(r.Pos, len);
        if (!TextQuality.LooksLikeText(bytes[..Math.Min(len, 65536)])) return;
        var text = TextQuality.DecodeAuto(bytes.ToArray(), "ja");
        var trimmed = text.TrimStart();
        EmitText(text, $"{where}:{name}", c, trimmed.StartsWith('{') || trimmed.StartsWith('['));
    }

    /// <summary>MonoBehaviour 沒有型別樹時，字串欄位是「int32 長度 + UTF-8 + 補齊 4」，照這個結構找。</summary>
    private static void ScanAlignedStrings(byte[] buf, int off, int size, bool big, string where, TextCollector c)
    {
        var end = off + size;
        var p = off;
        while (p + 4 <= end)
        {
            var len = big ? BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(p)) : BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(p));
            if (len >= 2 && len <= 20000 && p + 4 + len <= end)
            {
                var span = buf.AsSpan(p + 4, len);
                if (IsValidUtf8Text(span))
                {
                    var s = Encoding.UTF8.GetString(span);
                    if (TextQuality.HasCjk(s)) c.Add(s.Trim(), where);
                    p = (p + 4 + len + 3) & ~3;
                    continue;
                }
            }
            p += 4;
        }
    }

    private static bool IsValidUtf8Text(ReadOnlySpan<byte> s)
    {
        foreach (var b in s)
            if (b == 0 || (b < 0x20 && b != 9 && b != 10 && b != 13)) return false;
        return System.Text.Unicode.Utf8.IsValid(s);
    }

    // ───────────── 程式字串 ─────────────

    /// <summary>除錯訊息：「[Manager] …」「ClassName: …」「- 欄位: …」這類不是給玩家看的</summary>
    private static bool IsLogLiteral(string s) =>
        System.Text.RegularExpressions.Regex.IsMatch(s, @"^\s*([:：]|\[\{|\[[A-Za-z_][\w.]*\]|[A-Za-z_][\w.]*\s*[:：]|-\s|\(\w+\)|=+|\*+)") ||
        s.Contains("Exception") || s.Contains("null") && s.Contains('=');

    private static int Il2CppLiterals(byte[] buf, string where, TextCollector c, ExtractResult res)
    {
        if (buf.Length < 64 || BitConverter.ToUInt32(buf, 0) != 0xFAB11BAF)
        {
            res.Warnings.Add("global-metadata.dat 已加密或格式不明，略過程式字串");
            return 0;
        }
        var litOffset = BitConverter.ToInt32(buf, 8);
        var litSize = BitConverter.ToInt32(buf, 12);
        var dataOffset = BitConverter.ToInt32(buf, 16);
        var dataSize = BitConverter.ToInt32(buf, 20);
        if (litOffset <= 0 || litSize <= 0 || litOffset + (long)litSize > buf.Length || dataOffset + (long)dataSize > buf.Length) return 0;
        var n = 0;
        for (var p = litOffset; p + 8 <= litOffset + litSize; p += 8)
        {
            var len = BitConverter.ToInt32(buf, p);
            var idx = BitConverter.ToInt32(buf, p + 4);
            if (len <= 0 || idx < 0 || idx + (long)len > dataSize) continue;
            var span = buf.AsSpan(dataOffset + idx, len);
            if (!System.Text.Unicode.Utf8.IsValid(span)) continue;
            var lit = Encoding.UTF8.GetString(span).Trim();
            if (!IsLogLiteral(lit) && c.Add(lit, where)) n++;
        }
        return n;
    }

    private static int ManagedUserStrings(string file, string where, TextCollector c)
    {
        using var fs = File.OpenRead(file);
        using var pe = new PEReader(fs);
        if (!pe.HasMetadata) return 0;
        var md = pe.GetMetadataReader();
        var n = 0;
        var handle = MetadataTokens.UserStringHandle(1);
        var heap = md.GetHeapSize(HeapIndex.UserString);
        while (!handle.IsNil && MetadataTokens.GetHeapOffset(handle) < heap)
        {
            string s;
            try { s = md.GetUserString(handle); } catch { break; }
            if (s.Length > 0 && !IsLogLiteral(s.Trim()) && c.Add(s.Trim(), where)) n++;
            handle = md.GetNextHandle(handle);
        }
        return n;
    }
}

/// <summary>UnityFS AssetBundle：解壓區塊（無壓縮 / LZ4 / LZ4HC），取出內部檔案。LZMA 不支援。</summary>
public static class UnityFs
{
    public static List<(string Path, byte[] Data)>? Read(byte[] buf, out string error)
    {
        error = "";
        try
        {
            var p = 8;
            var version = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p)); p += 4;
            CStr(buf, ref p);
            CStr(buf, ref p);
            BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(p)); p += 8;
            var compInfo = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p)); p += 4;
            var rawInfo = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p)); p += 4;
            var flags = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p)); p += 4;
            if (version >= 7) p = (p + 15) & ~15;
            var infoAtEnd = (flags & 0x80) != 0;
            var infoStart = infoAtEnd ? buf.Length - compInfo : p;
            var info = Decompress(buf.AsSpan(infoStart, compInfo), rawInfo, (int)(flags & 0x3F));
            if (info == null) { error = "區塊資訊使用不支援的壓縮（LZMA？）"; return null; }

            var ip = 16;
            var blockCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(ip)); ip += 4;
            var blocks = new List<(int U, int C, int F)>();
            for (var i = 0; i < blockCount; i++)
            {
                blocks.Add(((int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(ip)), (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(ip + 4)),
                    BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(ip + 8))));
                ip += 10;
            }
            var nodeCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(ip)); ip += 4;
            var nodes = new List<(long Off, long Size, string Path)>();
            for (var i = 0; i < nodeCount; i++)
            {
                var off = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(ip));
                var size = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(ip + 8));
                ip += 20;
                nodes.Add((off, size, CStr(info, ref ip)));
            }

            var total = blocks.Sum(b => (long)b.U);
            if (total > 1L << 31) { error = "內容太大"; return null; }
            var data = new byte[total];
            var dp = infoAtEnd ? p : p + compInfo;
            if ((flags & 0x200) != 0) dp = (dp + 15) & ~15;
            var wp = 0;
            foreach (var (u, cSize, f) in blocks)
            {
                var chunk = Decompress(buf.AsSpan(dp, cSize), u, f & 0x3F);
                if (chunk == null) { error = "資料區塊使用不支援的壓縮（LZMA？）"; return null; }
                chunk.CopyTo(data, wp);
                wp += u;
                dp += cSize;
            }
            return nodes.Where(n => n.Off + n.Size <= data.Length && !n.Path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !n.Path.EndsWith(".resource"))
                .Select(n => (n.Path, data.AsSpan((int)n.Off, (int)n.Size).ToArray())).ToList();
        }
        catch (Exception ex)
        {
            error = "AssetBundle 解析失敗：" + ex.Message;
            return null;
        }
    }

    private static string CStr(byte[] b, ref int p)
    {
        var end = Array.IndexOf(b, (byte)0, p);
        var s = Encoding.UTF8.GetString(b, p, end - p);
        p = end + 1;
        return s;
    }

    private static byte[]? Decompress(ReadOnlySpan<byte> src, int size, int method) => method switch
    {
        0 => src.ToArray(),
        2 or 3 => Lz4.Decode(src, size),
        _ => null,
    };
}

public static class Lz4
{
    public static byte[]? Decode(ReadOnlySpan<byte> src, int expected)
    {
        var dst = new byte[expected];
        int sp = 0, dp = 0;
        while (sp < src.Length)
        {
            var token = src[sp++];
            var lit = token >> 4;
            if (lit == 15) { byte b; do { b = src[sp++]; lit += b; } while (b == 255); }
            if (dp + lit > expected || sp + lit > src.Length) return null;
            src.Slice(sp, lit).CopyTo(dst.AsSpan(dp));
            sp += lit;
            dp += lit;
            if (sp >= src.Length) break;
            var offset = src[sp] | (src[sp + 1] << 8);
            sp += 2;
            var match = token & 15;
            if (match == 15) { byte b; do { b = src[sp++]; match += b; } while (b == 255); }
            match += 4;
            var mp = dp - offset;
            if (offset == 0 || mp < 0 || dp + match > expected) return null;
            for (var i = 0; i < match; i++) dst[dp++] = dst[mp++];
        }
        return dp == expected ? dst : null;
    }
}
