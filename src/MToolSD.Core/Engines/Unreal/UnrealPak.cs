using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace MToolSD.Core.Engines.Unreal;

public sealed class PakEntry
{
    public required string Name { get; init; }
    public long Offset { get; init; }
    public long Size { get; init; }
    public long UncompressedSize { get; init; }
    public int CompressionIndex { get; init; }
    public bool Encrypted { get; init; }
    public int BlockSize { get; init; }
    /// <summary>區塊的絕對位置（已加上 entry offset）</summary>
    public List<(long Start, long End)> Blocks { get; init; } = new();
    /// <summary>未壓縮時資料的絕對起點</summary>
    public long DataOffset { get; init; }
}

/// <summary>
/// UE4/UE5 .pak 讀取：支援 v3–v12 的舊索引與 v10+ 的編碼索引；
/// 壓縮支援 Zlib / Gzip / Oodle（需 oo2core DLL）。加密索引需要 AES 金鑰，目前略過。
/// </summary>
public sealed class UnrealPak : IDisposable
{
    private const uint Magic = 0x5A6F12E1;
    private readonly FileStream _fs;
    public string File { get; }
    public int Version { get; private set; }
    public string MountPoint { get; private set; } = "";
    public List<string> CompressionMethods { get; } = new();
    public List<PakEntry> Entries { get; } = new();
    public string? Error { get; private set; }

    private readonly byte[]? _aesKey;

    private UnrealPak(string file, byte[]? aesKey)
    {
        File = file;
        _aesKey = aesKey;
        _fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
    }

    /// <summary>aesKey：32 位元組 AES-256 金鑰（加密的 pak 才需要）</summary>
    public static UnrealPak Open(string file, byte[]? aesKey = null)
    {
        var pak = new UnrealPak(file, aesKey);
        try { pak.Load(); }
        catch (Exception ex) { pak.Error ??= ex.Message; }
        return pak;
    }

    private byte[] ReadAt(long offset, int length)
    {
        var buf = new byte[length];
        _fs.Position = offset;
        _fs.ReadExactly(buf);
        return buf;
    }

    /// <summary>讀取並（必要時）以 AES-256-ECB 解密；長度會補齊到 16 的倍數再截回。</summary>
    private byte[] ReadDecrypted(long offset, int length, bool encrypted)
    {
        if (!encrypted) return ReadAt(offset, length);
        if (_aesKey == null) throw new InvalidOperationException("需要 AES 金鑰");
        var aligned = (length + 15) & ~15;
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = _aesKey;
        var plain = aes.DecryptEcb(ReadAt(offset, aligned), System.Security.Cryptography.PaddingMode.None);
        return plain.Length == length ? plain : plain[..length];
    }

    public static byte[]? ParseAesKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        try
        {
            var bytes = t.Length == 64 ? Convert.FromHexString(t) : Convert.FromBase64String(t);
            return bytes.Length == 32 ? bytes : null;
        }
        catch { return null; }
    }

    private bool _encryptedIndex;
    public bool HasAesKey => _aesKey != null;

    private void Load()
    {
        var size = _fs.Length;
        var tailLen = (int)Math.Min(512, size);
        var tail = ReadAt(size - tailLen, tailLen);
        var magicPos = -1;
        for (var i = tail.Length - 4; i >= 0; i--)
            if (BitConverter.ToUInt32(tail, i) == Magic) { magicPos = i; break; }
        if (magicPos < 0) { Error = "不是 pak 檔"; return; }
        Version = (int)BitConverter.ToUInt32(tail, magicPos + 4);
        var indexOffset = BitConverter.ToInt64(tail, magicPos + 8);
        var indexSize = BitConverter.ToInt64(tail, magicPos + 16);
        var encryptedIndex = Version >= 7 && magicPos >= 1 && tail[magicPos - 1] == 1;

        CompressionMethods.Add("None");
        if (Version >= 8)
        {
            var p = magicPos + 44 + (Version == 9 ? 1 : 0);
            for (; p + 32 <= tail.Length; p += 32)
            {
                var name = Encoding.ASCII.GetString(tail, p, 32).TrimEnd('\0');
                CompressionMethods.Add(name);
            }
        }
        else
        {
            CompressionMethods.AddRange(["Zlib", "Gzip", "Custom", "Oodle"]);
        }

        _encryptedIndex = encryptedIndex;
        if (encryptedIndex && _aesKey == null) { Error = "索引已加密（需要 AES 金鑰）"; return; }
        if (indexSize <= 0 || indexSize > 512L << 20 || indexOffset + indexSize > size) { Error = "索引位置不合理"; return; }

        var index = new BinReader(ReadDecrypted(indexOffset, (int)indexSize, encryptedIndex));
        MountPoint = index.FString();
        var count = index.I32();
        if (count < 0 || count > 2_000_000) { Error = encryptedIndex ? "AES 金鑰錯誤" : "條目數不合理（可能加密）"; return; }

        if (Version >= 10) LoadV10(index, count);
        else
            for (var i = 0; i < count; i++)
            {
                var name = index.FString();
                Entries.Add(ReadLegacyEntry(index, name));
            }
    }

    private int HeaderSize(bool compressed, int blocks) =>
        8 + 8 + 8 + 4 + (Version <= 1 ? 8 : 0) + 20 + (Version >= 3 ? (compressed ? 4 + 16 * blocks : 0) + 1 + 4 : 0);

    private PakEntry ReadLegacyEntry(BinReader r, string name)
    {
        var offset = r.I64();
        var size = r.I64();
        var uncompressed = r.I64();
        var method = (int)r.U32();
        if (Version <= 1) r.I64();
        r.Skip(20);
        var raw = new List<(long, long)>();
        if (Version >= 3 && method != 0)
        {
            var n = r.I32();
            for (var b = 0; b < n; b++) raw.Add((r.I64(), r.I64()));
        }
        var encrypted = false;
        var blockSize = 0;
        if (Version >= 3)
        {
            encrypted = (r.U8() & 1) != 0;
            blockSize = (int)r.U32();
        }
        // v5 以後區塊位置是相對 entry offset
        var baseOffset = Version >= 5 ? offset : 0;
        return new PakEntry
        {
            Name = name, Offset = offset, Size = size, UncompressedSize = uncompressed, CompressionIndex = method,
            Encrypted = encrypted, BlockSize = blockSize,
            Blocks = raw.Select(b => (b.Item1 + baseOffset, b.Item2 + baseOffset)).ToList(),
            DataOffset = offset + HeaderSize(method != 0, raw.Count),
        };
    }

    private void LoadV10(BinReader index, int count)
    {
        index.U64(); // path hash seed
        if (index.I32() != 0) { index.I64(); index.I64(); index.Skip(20); }
        long fdiOffset = -1, fdiSize = 0;
        if (index.I32() != 0) { fdiOffset = index.I64(); fdiSize = index.I64(); index.Skip(20); }
        var encodedSize = index.I32();
        var encoded = index.Bytes(encodedSize);
        var legacyCount = index.I32();
        var legacy = new List<PakEntry>();
        for (var i = 0; i < legacyCount; i++) legacy.Add(ReadLegacyEntry(index, ""));

        if (fdiOffset < 0) { Error = "沒有完整目錄索引"; return; }
        var fdi = new BinReader(ReadDecrypted(fdiOffset, (int)fdiSize, _encryptedIndex));
        var dirCount = fdi.I32();
        for (var d = 0; d < dirCount; d++)
        {
            var dir = fdi.FString();
            var files = fdi.I32();
            for (var f = 0; f < files; f++)
            {
                var file = fdi.FString();
                var loc = fdi.I32();
                var name = (dir == "/" ? "" : dir.TrimStart('/')) + file;
                if (loc >= 0) Entries.Add(DecodeEntry(encoded, loc, name));
                else if (-loc - 1 < legacy.Count)
                {
                    var l = legacy[-loc - 1];
                    Entries.Add(new PakEntry
                    {
                        Name = name, Offset = l.Offset, Size = l.Size, UncompressedSize = l.UncompressedSize,
                        CompressionIndex = l.CompressionIndex, Encrypted = l.Encrypted, BlockSize = l.BlockSize,
                        Blocks = l.Blocks, DataOffset = l.DataOffset,
                    });
                }
            }
        }
    }

    private PakEntry DecodeEntry(byte[] buf, int pos, string name)
    {
        var r = new BinReader(buf) { Pos = pos };
        var flags = r.U32();
        var blockSize = (int)(flags & 0x3F);
        blockSize = blockSize == 0x3F ? (int)r.U32() : blockSize << 11;
        var blockCount = (int)((flags >> 6) & 0xFFFF);
        var encrypted = (flags & (1u << 22)) != 0;
        var method = (int)((flags >> 23) & 0x3F);
        var offset = (flags & (1u << 31)) != 0 ? r.U32() : r.I64();
        var uncompressed = (flags & (1u << 30)) != 0 ? r.U32() : r.I64();
        var size = uncompressed;
        if (method != 0) size = (flags & (1u << 29)) != 0 ? r.U32() : r.I64();

        var header = HeaderSize(method != 0, blockCount);
        var blocks = new List<(long, long)>();
        if (blockCount > 0)
        {
            if (blockCount == 1 && !encrypted)
                blocks.Add((offset + header, offset + header + size));
            else
            {
                var cursor = offset + header;
                for (var b = 0; b < blockCount; b++)
                {
                    var len = r.U32();
                    blocks.Add((cursor, cursor + len));
                    cursor += encrypted ? (len + 15) & ~15L : len;
                }
            }
        }
        return new PakEntry
        {
            Name = name, Offset = offset, Size = size, UncompressedSize = uncompressed, CompressionIndex = method,
            Encrypted = encrypted, BlockSize = blockSize, Blocks = blocks, DataOffset = offset + header,
        };
    }

    public string MethodName(PakEntry e) =>
        e.CompressionIndex >= 0 && e.CompressionIndex < CompressionMethods.Count ? CompressionMethods[e.CompressionIndex] : "?";

    /// <summary>讀出解壓後的內容；不支援的壓縮或加密回傳 null。</summary>
    public byte[]? Read(PakEntry e, long maxSize = 64L << 20)
    {
        if ((e.Encrypted && _aesKey == null) || e.UncompressedSize > maxSize || e.UncompressedSize < 0) return null;
        if (e.CompressionIndex == 0) return ReadDecrypted(e.DataOffset, (int)e.UncompressedSize, e.Encrypted);

        var method = MethodName(e);
        var output = new byte[e.UncompressedSize];
        var written = 0;
        foreach (var (start, end) in e.Blocks)
        {
            var comp = ReadDecrypted(start, (int)(end - start), e.Encrypted);
            var expect = (int)Math.Min(e.BlockSize > 0 ? e.BlockSize : e.UncompressedSize, e.UncompressedSize - written);
            int n;
            if (method.Equals("Zlib", StringComparison.OrdinalIgnoreCase)) n = Inflate(new ZLibStream(new MemoryStream(comp), CompressionMode.Decompress), output, written);
            else if (method.Equals("Gzip", StringComparison.OrdinalIgnoreCase)) n = Inflate(new GZipStream(new MemoryStream(comp), CompressionMode.Decompress), output, written);
            else if (method.Equals("Oodle", StringComparison.OrdinalIgnoreCase)) n = Oodle.Decompress(comp, output, written, expect);
            else return null;
            if (n <= 0) return null;
            written += n;
        }
        return written == output.Length ? output : output[..written];
    }

    private static int Inflate(Stream s, byte[] output, int offset)
    {
        using (s)
        {
            var total = 0;
            int n;
            while (offset + total < output.Length && (n = s.Read(output, offset + total, output.Length - offset - total)) > 0) total += n;
            return total;
        }
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>Oodle 解壓：使用遊戲或使用者提供的 oo2core_*_win64.dll（不隨本工具散布）。</summary>
public static class Oodle
{
    private delegate long DecompressFn(byte[] comp, long compLen, IntPtr raw, long rawLen, int fuzz, int crc, int verbose,
        IntPtr decBufBase, long decBufSize, IntPtr cb, IntPtr cbData, IntPtr decoderMem, long decoderMemSize, int threadPhase);

    private static DecompressFn? _fn;
    private static bool _tried;
    public static string? LoadedFrom { get; private set; }

    public static bool TryLoad(IEnumerable<string> searchDirs)
    {
        if (_fn != null) return true;
        if (_tried) return false;
        var dirs = searchDirs.Append(Path.Combine(AppContext.BaseDirectory, "resources", "oodle")).Append(AppContext.BaseDirectory);
        foreach (var dir in dirs.Where(Directory.Exists))
        {
            string? dll;
            try { dll = Directory.EnumerateFiles(dir, "oo2core_*_win64.dll", SearchOption.AllDirectories).FirstOrDefault(); }
            catch { continue; }
            if (dll == null || !NativeLibrary.TryLoad(dll, out var h)) continue;
            if (!NativeLibrary.TryGetExport(h, "OodleLZ_Decompress", out var fp)) continue;
            _fn = Marshal.GetDelegateForFunctionPointer<DecompressFn>(fp);
            LoadedFrom = dll;
            return true;
        }
        _tried = true;
        return false;
    }

    public static bool Available => _fn != null;

    public static int Decompress(byte[] comp, byte[] output, int offset, int rawLen)
    {
        if (_fn == null || rawLen <= 0 || offset + rawLen > output.Length) return 0;
        var handle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            var ptr = handle.AddrOfPinnedObject() + offset;
            var n = _fn(comp, comp.Length, ptr, rawLen, 1, 0, 0, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, 3);
            return (int)n;
        }
        finally { handle.Free(); }
    }
}

internal sealed class BinReader(byte[] buf)
{
    public int Pos { get; set; }
    public byte[] Buffer => buf;

    private void Need(int n)
    {
        if (n < 0 || Pos + n > buf.Length) throw new EndOfStreamException("pak 索引讀取超出範圍");
    }

    public byte U8() { Need(1); return buf[Pos++]; }
    public uint U32() { Need(4); var v = BitConverter.ToUInt32(buf, Pos); Pos += 4; return v; }
    public int I32() { Need(4); var v = BitConverter.ToInt32(buf, Pos); Pos += 4; return v; }
    public long I64() { Need(8); var v = BitConverter.ToInt64(buf, Pos); Pos += 8; return v; }
    public ulong U64() { Need(8); var v = BitConverter.ToUInt64(buf, Pos); Pos += 8; return v; }
    public void Skip(int n) { Need(n); Pos += n; }
    public byte[] Bytes(int n) { Need(n); var b = buf.AsSpan(Pos, n).ToArray(); Pos += n; return b; }

    /// <summary>UE FString：正長度 = ANSI/UTF-8，負長度 = UTF-16 字元數（含結尾 0）</summary>
    public string FString()
    {
        var len = I32();
        if (len == 0) return "";
        if (len > 0)
        {
            Need(len);
            var s = Encoding.UTF8.GetString(buf, Pos, len).TrimEnd('\0');
            Pos += len;
            return s;
        }
        if (len < -(1 << 20)) throw new InvalidDataException("FString 長度不合理");
        var bytes = -len * 2;
        Need(bytes);
        var u = Encoding.Unicode.GetString(buf, Pos, bytes).TrimEnd('\0');
        Pos += bytes;
        return u;
    }
}
