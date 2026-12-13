namespace MToolSD.Core.Engines.Unreal;

/// <summary>
/// Unreal Engine：讀 .pak 內的 .locres（精確）與 .uasset/.uexp 文字（近似）。
/// </summary>
public static class UnrealExtractor
{
    private static readonly uint[] LocresMagic = [0x7574140E, 0xFC034A67, 0x9D90154A, 0x1B7F37C3];

    public static ExtractResult Extract(string gameDir, string sourceLang, string? aesKey = null)
    {
        var res = new ExtractResult();
        var locres = new TextCollector(s => s.Trim().Length > 0 && TextQuality.IsMeaningful(s));
        var scanned = new TextCollector(s => TextQuality.IsPlausibleScanned(s, sourceLang));
        var paks = Scanners.Walk(gameDir, f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase), 6).ToList();
        var utoc = Scanners.Walk(gameDir, f => f.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase), 6).Count();
        if (paks.Count == 0) { res.Warnings.Add("找不到 .pak 封裝"); return res; }

        Oodle.TryLoad([gameDir]);
        var key = UnrealPak.ParseAesKey(aesKey);
        if (aesKey != null && key == null) res.Warnings.Add("AES 金鑰格式不對（需要 64 個十六進位字元或 Base64）");
        var deadline = DateTime.UtcNow.AddSeconds(120);
        int parsed = 0, oodleSkipped = 0, encSkipped = 0, files = 0;

        foreach (var file in paks.OrderBy(p => new FileInfo(p).Length))
        {
            using var pak = UnrealPak.Open(file, key);
            var name = Path.GetFileName(file);
            if (pak.Error != null) { res.Warnings.Add($"{name}：{pak.Error}"); continue; }
            parsed++;

            // 先 locres（語言檔）：挑來源語言的文化資料夾，沒有就全部
            var loc = pak.Entries.Where(e => e.Name.EndsWith(".locres", StringComparison.OrdinalIgnoreCase)).ToList();
            var preferred = loc.Where(e => CultureOf(e.Name).StartsWith(sourceLang, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var e in preferred.Count > 0 ? preferred : loc)
            {
                var data = TryRead(pak, e, ref oodleSkipped, ref encSkipped);
                if (data == null) continue;
                files++;
                foreach (var s in ParseLocres(data)) locres.Add(s, $"{name}:{e.Name}");
            }

            foreach (var e in pak.Entries)
            {
                if (DateTime.UtcNow > deadline) { res.Warnings.Add("超過時間上限，部分資產未掃描"); break; }
                var ext = Path.GetExtension(e.Name).ToLowerInvariant();
                if (ext is not (".uasset" or ".uexp" or ".umap" or ".json" or ".csv" or ".txt" or ".po")) continue;
                if (e.UncompressedSize > 16 << 20) continue;
                var data = TryRead(pak, e, ref oodleSkipped, ref encSkipped);
                if (data == null) continue;
                files++;
                Scanners.ScanBinary(data, $"{name}:{e.Name}", sourceLang, scanned, 1);
            }
        }

        res.Items.AddRange(locres.Items);
        foreach (var item in scanned.Items)
            if (!locres.Contains(item.Text)) res.Items.Add(item);
        res.Files = files;
        res.Approximate = scanned.Items.Count > locres.Items.Count;
        res.Warnings.Add($"解析 {parsed}/{paks.Count} 個 pak，讀取 {files} 個資產（語言檔 {locres.Items.Count} 條）");
        if (oodleSkipped > 0)
            res.Warnings.Add($"{oodleSkipped} 個資產使用 Oodle 壓縮，找不到 oo2core_*_win64.dll 而略過。" +
                             "可把 oo2core_9_win64.dll 放到遊戲資料夾或 MToolSD 的 resources/oodle/ 後重新掃描。");
        if (encSkipped > 0) res.Warnings.Add($"{encSkipped} 個資產已加密（需要 AES 金鑰）而略過。");
        if (utoc > 0) res.Warnings.Add($"UE5 IoStore：有 {utoc} 個 .utoc/.ucas，主要資產在 .ucas，目前只讀 .pak。");
        if (res.Items.Count == 0) res.Warnings.Add("沒有擷取到文字；Unreal 遊戲目前建議搭配外部工具（如 UE4SS）做執行期翻譯。");
        return res;
    }

    private static byte[]? TryRead(UnrealPak pak, PakEntry e, ref int oodle, ref int enc)
    {
        if (e.Encrypted && !pak.HasAesKey) { enc++; return null; }
        if (pak.MethodName(e).Equals("Oodle", StringComparison.OrdinalIgnoreCase) && !Oodle.Available) { oodle++; return null; }
        try { return pak.Read(e); } catch { return null; }
    }

    private static string CultureOf(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length >= 2 ? parts[^2] : "";
    }

    public static List<string> ParseLocres(byte[] data)
    {
        var outList = new List<string>();
        var r = new BinReader(data);
        try
        {
            var hasMagic = data.Length >= 17 && Enumerable.Range(0, 4).All(i => BitConverter.ToUInt32(data, i * 4) == LocresMagic[i]);
            if (!hasMagic)
            {
                var ns = r.U32();
                for (var n = 0; n < ns; n++)
                {
                    r.FString();
                    var keys = r.U32();
                    for (var k = 0; k < keys; k++) { r.FString(); r.U32(); outList.Add(r.FString()); }
                }
                return outList;
            }
            r.Pos = 16;
            var version = r.U8();
            var offset = r.I64();
            if (offset <= 0 || offset >= data.Length) return outList;
            r.Pos = (int)offset;
            var count = r.I32();
            for (var i = 0; i < count; i++)
            {
                outList.Add(r.FString());
                if (version >= 2) r.I32();
            }
        }
        catch { /* 截斷的檔案：回傳已讀到的部分 */ }
        return outList;
    }
}
