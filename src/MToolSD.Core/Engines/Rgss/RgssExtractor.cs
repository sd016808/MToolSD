using System.Text;

namespace MToolSD.Core.Engines.Rgss;

/// <summary>
/// RPG Maker XP / VX / VX Ace：讀 Data/*.rxdata|rvdata|rvdata2，或直接解開 .rgssad/.rgss2a/.rgss3a 封裝。
/// 不需要 Ruby 執行環境。
/// </summary>
public static class RgssExtractor
{
    private static readonly string[] DataExt = [".rxdata", ".rvdata", ".rvdata2"];

    public static ExtractResult Extract(string gameDir)
    {
        var res = new ExtractResult();
        var c = new TextCollector(TextQuality.IsMeaningful);
        var loose = Scanners.Walk(gameDir, f => DataExt.Contains(Path.GetExtension(f).ToLowerInvariant()), 4).ToList();

        foreach (var file in loose)
        {
            if (Path.GetFileName(file).StartsWith("scripts", StringComparison.OrdinalIgnoreCase)) continue;
            try { Parse(File.ReadAllBytes(file), Path.GetRelativePath(gameDir, file).Replace('\\', '/'), c, res); }
            catch (Exception ex) { res.Warnings.Add($"{Path.GetFileName(file)} 讀取失敗：{ex.Message}"); }
        }

        if (loose.Count == 0)
        {
            var archive = new[] { "Game.rgss3a", "Game.rgss2a", "Game.rgssad" }
                .Select(n => Path.Combine(gameDir, n)).FirstOrDefault(File.Exists)
                ?? Directory.EnumerateFiles(gameDir, "*.rgss*").FirstOrDefault();
            if (archive != null)
            {
                try
                {
                    foreach (var (name, data) in RgssArchive.Read(archive))
                    {
                        var ext = Path.GetExtension(name).ToLowerInvariant();
                        if (!DataExt.Contains(ext) || Path.GetFileName(name).StartsWith("scripts", StringComparison.OrdinalIgnoreCase)) continue;
                        Parse(data, Path.GetFileName(archive) + "/" + name.Replace('\\', '/'), c, res);
                    }
                }
                catch (Exception ex) { res.Warnings.Add($"{Path.GetFileName(archive)} 解包失敗：{ex.Message}"); }
            }
            else res.Warnings.Add("找不到 Data/*.rxdata|rvdata2，也找不到 .rgssad/.rgss3a 封裝檔。");
        }
        res.Items.AddRange(c.Items);
        return res;
    }

    private static void Parse(byte[] buf, string where, TextCollector c, ExtractResult res)
    {
        if (buf.Length < 3 || buf[0] != 4 || buf[1] != 8) return;
        try
        {
            new MarshalScanner(buf, s => c.Add(s, where)).Run();
            res.Files++;
        }
        catch (Exception ex) { res.Warnings.Add($"{where} 解析失敗：{ex.Message}"); }
    }
}

/// <summary>
/// Ruby Marshal 4.8 掃描器：完整走過結構（含符號表），只收集「看起來是遊戲文字」的字串。
/// 會略過檔名欄位（@character_name 等）與音效物件。
/// </summary>
internal sealed class MarshalScanner(byte[] buf, Action<string> onText)
{
    private int _pos = 2;
    private readonly List<string> _symbols = new();

    private static readonly HashSet<string> FileKeys = new(StringComparer.Ordinal)
    {
        "@character_name", "@face_name", "@battler_name", "@picture_name", "@title_name", "@filename",
        "@battleback_name", "@battleback1_name", "@battleback2_name", "@parallax_name", "@tileset_name",
        "@panorama_name", "@fog_name", "@animation_name", "@animation1_name", "@animation2_name",
        "@autotile_names", "@title1_name", "@title2_name", "@icon_name", "@windowskin_name", "@gameover_name",
        "@battle_transition", "@note", "@script",
    };

    private static readonly HashSet<string> SkipClasses = new(StringComparer.Ordinal)
    {
        "RPG::AudioFile", "RPG::BGM", "RPG::BGS", "RPG::ME", "RPG::SE", "Table", "Color", "Tone", "Rect",
    };

    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);

    public void Run() => Read(0, true);

    private byte U8() => _pos < buf.Length ? buf[_pos++] : throw new EndOfStreamException("marshal eof");

    private ReadOnlySpan<byte> Bytes(int n)
    {
        if (n < 0 || _pos + n > buf.Length) throw new EndOfStreamException("marshal eof");
        var s = buf.AsSpan(_pos, n);
        _pos += n;
        return s;
    }

    private int Long()
    {
        var c = (sbyte)U8();
        if (c == 0) return 0;
        if (c >= 5) return c - 5;
        if (c <= -5) return c + 5;
        if (c > 0)
        {
            var v = 0;
            for (var i = 0; i < c; i++) v |= U8() << (8 * i);
            return v;
        }
        var n = -c;
        var r = -1;
        for (var i = 0; i < n; i++) { r &= ~(0xFF << (8 * i)); r |= U8() << (8 * i); }
        return r;
    }

    private string Symbol()
    {
        var s = Encoding.UTF8.GetString(Bytes(Long()));
        _symbols.Add(s);
        return s;
    }

    private string SymbolOrLink()
    {
        var tag = (char)U8();
        if (tag == ':') return Symbol();
        if (tag == ';') { var i = Long(); return i >= 0 && i < _symbols.Count ? _symbols[i] : ""; }
        throw new InvalidDataException($"expected symbol, got '{tag}'");
    }

    private static string Decode(ReadOnlySpan<byte> raw)
    {
        try { return Utf8Strict.GetString(raw); }
        catch (DecoderFallbackException) { return TextQuality.ShiftJis.GetString(raw); }
    }

    /// <summary>回傳值只有字串/符號有意義（給 Hash key 判斷用）。</summary>
    private string? Read(int depth, bool collect)
    {
        if (depth > 256) throw new InvalidDataException("marshal too deep");
        var tag = (char)U8();
        switch (tag)
        {
            case '0': case 'T': case 'F': return null;
            case 'i': Long(); return null;
            case 'l': U8(); Bytes(Long() * 2); return null;
            case 'f': Bytes(Long()); return null;
            case ':': return Symbol();
            case ';': { var i = Long(); return i >= 0 && i < _symbols.Count ? _symbols[i] : null; }
            case '@': Long(); return null;
            case '"':
            {
                var s = Decode(Bytes(Long()));
                if (collect) onText(s);
                return s;
            }
            case 'I':
            {
                var s = Read(depth + 1, collect);
                var n = Long();
                for (var i = 0; i < n; i++) { SymbolOrLink(); Read(depth + 1, false); }
                return s;
            }
            case '[':
            {
                var n = Long();
                for (var i = 0; i < n; i++) Read(depth + 1, collect);
                return null;
            }
            case '{':
            case '}':
            {
                var n = Long();
                for (var i = 0; i < n; i++) { Read(depth + 1, false); Read(depth + 1, collect); }
                if (tag == '}') Read(depth + 1, false);
                return null;
            }
            case 'o':
            {
                var cls = SymbolOrLink();
                var skip = SkipClasses.Contains(cls);
                var n = Long();
                for (var i = 0; i < n; i++)
                {
                    var key = SymbolOrLink();
                    Read(depth + 1, collect && !skip && !FileKeys.Contains(key));
                }
                return null;
            }
            case 'S':
            {
                SymbolOrLink();
                var n = Long();
                for (var i = 0; i < n; i++) { SymbolOrLink(); Read(depth + 1, collect); }
                return null;
            }
            case 'u': SymbolOrLink(); Bytes(Long()); return null;
            case 'U': SymbolOrLink(); Read(depth + 1, collect); return null;
            case 'e': case 'C': SymbolOrLink(); return Read(depth + 1, collect);
            case 'd': SymbolOrLink(); Read(depth + 1, false); return null;
            case 'c': case 'm': case 'M': Bytes(Long()); return null;
            case '/': Bytes(Long()); U8(); return null;
            default: throw new InvalidDataException($"unsupported marshal tag 0x{(int)tag:X2} at {_pos - 1}");
        }
    }
}

/// <summary>RGSSAD 封裝（v1：rgssad/rgss2a；v3：rgss3a）解密。</summary>
public static class RgssArchive
{
    public static IEnumerable<(string Name, byte[] Data)> Read(string path)
    {
        var buf = File.ReadAllBytes(path);
        if (buf.Length < 8 || Encoding.ASCII.GetString(buf, 0, 6) != "RGSSAD") throw new InvalidDataException("不是 RGSSAD 封裝");
        var version = buf[7];
        return version == 3 ? ReadV3(buf) : ReadV1(buf);
    }

    private static uint U32(byte[] b, int p) => BitConverter.ToUInt32(b, p);

    private static byte[] DecryptData(byte[] buf, int offset, int size, uint key)
    {
        var data = new byte[size];
        Array.Copy(buf, offset, data, 0, size);
        for (var i = 0; i < size; i += 4)
        {
            for (var j = 0; j < 4 && i + j < size; j++) data[i + j] ^= (byte)(key >> (8 * j));
            key = key * 7 + 3;
        }
        return data;
    }

    private static IEnumerable<(string, byte[])> ReadV1(byte[] buf)
    {
        uint key = 0xDEADCAFE;
        var p = 8;
        while (p + 4 <= buf.Length)
        {
            var nameLen = (int)(U32(buf, p) ^ key); p += 4; key = key * 7 + 3;
            if (nameLen <= 0 || nameLen > 4096 || p + nameLen > buf.Length) yield break;
            var name = new byte[nameLen];
            for (var i = 0; i < nameLen; i++) { name[i] = (byte)(buf[p + i] ^ (byte)key); key = key * 7 + 3; }
            p += nameLen;
            var size = (int)(U32(buf, p) ^ key); p += 4; key = key * 7 + 3;
            if (size < 0 || p + size > buf.Length) yield break;
            yield return (Encoding.UTF8.GetString(name), DecryptData(buf, p, size, key));
            p += size;
        }
    }

    private static IEnumerable<(string, byte[])> ReadV3(byte[] buf)
    {
        var key = U32(buf, 8) * 9 + 3;
        var p = 12;
        while (p + 16 <= buf.Length)
        {
            var offset = (int)(U32(buf, p) ^ key);
            if (offset == 0) yield break;
            var size = (int)(U32(buf, p + 4) ^ key);
            var fileKey = U32(buf, p + 8) ^ key;
            var nameLen = (int)(U32(buf, p + 12) ^ key);
            p += 16;
            if (nameLen <= 0 || nameLen > 4096 || p + nameLen > buf.Length) yield break;
            var name = new byte[nameLen];
            for (var i = 0; i < nameLen; i++) name[i] = (byte)(buf[p + i] ^ (byte)(key >> (8 * (i % 4))));
            p += nameLen;
            if (offset < 0 || size < 0 || offset + (long)size > buf.Length) continue;
            yield return (Encoding.UTF8.GetString(name), DecryptData(buf, offset, size, fileKey));
        }
    }
}
