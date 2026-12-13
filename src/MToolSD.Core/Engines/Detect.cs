using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines;

/// <summary>
/// 依檔案特徵判斷引擎。只讀檔案，不執行遊戲、不讀登錄檔。
/// </summary>
public static class Detect
{
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["rpgmv"] = "RPG Maker MV",
        ["rpgmz"] = "RPG Maker MZ",
        ["rgss1"] = "RPG Maker XP",
        ["rgss2"] = "RPG Maker VX",
        ["rgss3"] = "RPG Maker VX Ace",
        ["rpg2k"] = "RPG Maker 2000/2003",
        ["wolf"] = "Wolf RPG Editor",
        ["renpy"] = "Ren'Py",
        ["kirikiri"] = "Kirikiri / KiriKiriZ",
        ["unity"] = "Unity",
        ["unreal"] = "Unreal Engine 4 / 5",
        ["godot"] = "Godot",
        ["artemis"] = "Artemis Engine",
        ["siglus"] = "Siglus Engine",
        ["srpg"] = "SRPG Studio",
        ["bakin"] = "RPG Developer Bakin",
        ["agtk"] = "AGTK（Cocos2d-x）",
        ["tyrano"] = "TyranoScript",
        ["webview2"] = "WebView2",
        ["electron"] = "Electron（HTML5）",
        ["choicescript"] = "ChoiceScript",
        ["unknown"] = "未知引擎",
    };

    private static readonly Regex ExeBlacklist = new(
        "^(unins|uninstall|setup|vcredist|dxsetup|launcher|crash|unitycrashhandler|notification_helper|nwjc|payload|python|pythonw|zsync|cefsharp)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string NormalizeGameDir(string input)
    {
        var path = Path.GetFullPath(input.Trim().Trim('"'));
        return File.Exists(path) ? Path.GetDirectoryName(path)! : path;
    }

    private static bool Has(string dir, string rel) => File.Exists(Path.Combine(dir, rel)) || Directory.Exists(Path.Combine(dir, rel));

    private static string[] Files(string dir)
    {
        try { return Directory.GetFiles(dir).Select(Path.GetFileName).ToArray()!; }
        catch { return Array.Empty<string>(); }
    }

    private static string[] Dirs(string dir)
    {
        try { return Directory.GetDirectories(dir).Select(Path.GetFileName).ToArray()!; }
        catch { return Array.Empty<string>(); }
    }

    public static int? ReadPeBitness(string exePath)
    {
        try
        {
            using var fs = File.OpenRead(exePath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return null;
            fs.Position = 0x3C;
            var pe = br.ReadInt32();
            fs.Position = pe;
            if (br.ReadUInt32() != 0x00004550) return null;
            return br.ReadUInt16() switch { 0x8664 => 64, 0x14c => 32, _ => null };
        }
        catch { return null; }
    }

    public static string? FindGameExe(string dir, string? preferredExe = null)
    {
        if (preferredExe != null && File.Exists(preferredExe) && preferredExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return preferredExe;
        var files = Files(dir).Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !ExeBlacklist.IsMatch(f)).ToList();
        foreach (var p in new[] { "Game.exe", "RPG_RT.exe", "nw.exe", "Player.exe" })
        {
            var hit = files.FirstOrDefault(f => f.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return Path.Combine(dir, hit);
        }
        // Unreal：本體在 Binaries/Win64
        foreach (var rel in new[] { "Binaries/Win64", "Binaries/Win32" })
        {
            var bin = Path.Combine(dir, rel);
            if (!Directory.Exists(bin)) continue;
            var exe = Files(bin).Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !ExeBlacklist.IsMatch(f)).ToList();
            var pick = exe.FirstOrDefault(f => f.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)) ?? exe.FirstOrDefault();
            if (pick != null) return Path.Combine(bin, pick);
        }
        // 最大的 exe 通常就是遊戲本體
        return files.Select(f => Path.Combine(dir, f)).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
    }

    public static EngineInfo Run(string input)
    {
        var gameDir = NormalizeGameDir(input);
        var picked = File.Exists(input.Trim().Trim('"')) ? Path.GetFullPath(input.Trim().Trim('"')) : null;
        var exePath = FindGameExe(gameDir, picked);
        var info = new EngineInfo
        {
            GameDir = gameDir,
            ExePath = exePath,
            Bitness = exePath != null ? ReadPeBitness(exePath) : null,
        };
        var files = Files(gameDir);
        var dirs = Dirs(gameDir);
        bool AnyFile(string pattern) => files.Any(f => Regex.IsMatch(f, pattern, RegexOptions.IgnoreCase));

        void Set(string id, string confidence, string? runtime = null, string? note = null)
        {
            info.Id = id;
            info.Confidence = confidence;
            if (runtime != null) info.Runtime = runtime;
            if (note != null) info.Notes.Add(note);
        }

        var mz = new[] { "js/rmmz_core.js", "www/js/rmmz_core.js", "bin/www/js/rmmz_core.js" }.Any(r => Has(gameDir, r))
                 || files.Contains("Game.rmmzproject") || PackageNameStartsWith(gameDir, "rmmz-game");
        var mv = new[] { "js/rpg_core.js", "www/js/rpg_core.js", "bin/www/js/rpg_core.js" }.Any(r => Has(gameDir, r))
                 || PackageNameStartsWith(gameDir, "rpgmv-game");

        if (mz) Set("rpgmz", "high", "NW.js", "RPG Maker MZ 專案");
        else if (mv) Set("rpgmv", "high", "NW.js", "RPG Maker MV 專案");
        else if (Has(gameDir, "game/script.rpy") || Has(gameDir, "game/script.rpyc") || dirs.Contains("renpy"))
            Set("renpy", Has(gameDir, "game") ? "high" : "medium", "Python");
        else if (AnyFile(@"\.xp3$")) Set("kirikiri", "high", "TJS", "找到 .xp3 封裝");
        else if (Has(gameDir, "Data.wolf") || AnyFile(@"\.wolf$") || Has(gameDir, "Data/BasicData")) Set("wolf", "high", "Wolf RPG");
        else if (Has(gameDir, "Game.ini") && (AnyFile(@"\.rgss\da$") || AnyFile(@"^RGSS\d.*\.dll$") || Has(gameDir, "Data/Scripts.rxdata") || Has(gameDir, "Data/Scripts.rvdata2") || Has(gameDir, "Data/Scripts.rvdata")))
        {
            var id = AnyFile(@"rgss3|\.rvdata2") || Has(gameDir, "Data/Scripts.rvdata2") ? "rgss3"
                : AnyFile(@"rgss2|\.rgss2a$") || Has(gameDir, "Data/Scripts.rvdata") ? "rgss2" : "rgss1";
            Set(id, "high", "RGSS");
        }
        else if (dirs.Any(d => d.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)) || Has(gameDir, "GameAssembly.dll") || Has(gameDir, "UnityPlayer.dll"))
        {
            DetectUnity(info, gameDir, dirs);
        }
        else if (AnyFile(@"\.pfs$")) Set("artemis", "high", "Artemis Engine (.pfs)");
        else if (AnyFile(@"^Scene\.pck$") || AnyFile(@"^SiglusEngine.*\.exe$")) Set("siglus", "high", "Siglus Engine", "Siglus：文字在 Scene.pck，先用通用掃描");
        else if (exePath != null && ExeContains(exePath, "agtk::")) Set("agtk", "medium", "AGTK (Cocos2d-x)");
        else if (exePath != null && ExeContains(exePath, "SRPG Studio")) Set("srpg", "medium", "SRPG Studio");
        else if (Has(gameDir, "Content/Paks") || AnyFile(@"\.uproject$") || (Has(gameDir, "Binaries") && Has(gameDir, "Content")) || FindUnrealInSubdirs(gameDir))
            Set("unreal", "high", "Unreal Engine");
        else if (AnyFile(@"\.pck$") || Has(gameDir, "project.godot") || (exePath != null && HasEmbeddedGodotPck(exePath)))
            Set("godot", "high", "Godot");
        else if (Has(gameDir, "mygame/scenes") || Has(gameDir, "web/mygame/scenes")) Set("choicescript", "high", "ChoiceScript");
        else if (Has(gameDir, "RPG_RT.exe") || AnyFile(@"\.ldb$")) Set("rpg2k", "high", "RPG Maker 2000/2003");
        else if (dirs.Contains("tyrano") || Has(gameDir, "data/scenario") || Has(gameDir, "resources/app/data/scenario"))
            Set("tyrano", "medium", "TyranoScript");
        else if (Has(gameDir, "WebView2Loader.dll")) Set("webview2", "low", "WebView2");
        else if (Has(gameDir, "resources/app.asar") || Has(gameDir, "LICENSE.electron.txt")) Set("electron", "medium", "Electron（resources/app.asar）");

        if (info.IsRpgMakerMvMz)
        {
            try
            {
                var pkg = JsonNode.Parse(File.ReadAllText(Path.Combine(gameDir, "package.json")));
                if (pkg?["chromium"]?["version"] is { } v) info.Runtime = $"NW.js (Chromium {v})";
            }
            catch { /* 沒有 package.json */ }
        }
        if (info.Id == "unknown") info.Notes.Add("尚未支援的引擎；會自動做通用文字掃描，也可以直接載入譯文 JSON");
        info.Name = Names.TryGetValue(info.Id, out var name) ? name : info.Id;
        return info;
    }

    private static void DetectUnity(EngineInfo info, string gameDir, string[] dirs)
    {
        info.Id = "unity";
        info.Confidence = "high";
        // 同層可能有多個 *_Data（例如 MonoBleedingEdge），挑跟 exe 同名的
        var exeBase = info.ExePath != null ? Path.GetFileNameWithoutExtension(info.ExePath) : null;
        var dataName = dirs.FirstOrDefault(d => exeBase != null && d.Equals(exeBase + "_Data", StringComparison.OrdinalIgnoreCase))
                       ?? dirs.FirstOrDefault(d => d.EndsWith("_Data", StringComparison.OrdinalIgnoreCase));
        var dataDir = dataName != null ? Path.Combine(gameDir, dataName) : "";
        var il2cpp = Has(gameDir, "GameAssembly.dll") || (dataDir != "" && Directory.Exists(Path.Combine(dataDir, "il2cpp_data")));
        var managed = dataDir != "" && Directory.Exists(Path.Combine(dataDir, "Managed")) ? Path.Combine(dataDir, "Managed") : null;
        var version = dataDir != "" ? ReadUnityVersion(dataDir) : null;
        info.Unity = new UnityInfo { Mode = il2cpp ? "il2cpp" : "mono", DataDir = dataDir, ManagedDir = managed, Version = version };
        info.Runtime = (il2cpp ? "IL2CPP" : "Mono") + (version != null ? " " + version : "");
        info.Notes.Add(il2cpp ? "Unity IL2CPP：使用 BepInEx 6 + MToolSD 外掛" : "Unity Mono：使用 BepInEx 5 + MToolSD 外掛");

        if (il2cpp && dataDir != "")
        {
            var meta = Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat");
            if (File.Exists(meta) && FileContains(meta, "Yukar.Engine"))
            {
                info.Id = "bakin";
                info.Runtime = "Unity IL2CPP (Yukar/Bakin)" + (version != null ? " · Unity " + version : "");
                info.Notes.Clear();
                info.Notes.Add("RPG Developer Bakin：文字走 Yukar.Engine.TextDrawer，使用 MToolSD Bakin Hook");
            }
        }
        else if (managed != null && File.Exists(Path.Combine(managed, "Assembly-CSharp.dll")) && FileContains(Path.Combine(managed, "Assembly-CSharp.dll"), "Yukar.Engine"))
        {
            info.Id = "bakin";
        }
    }

    private static string? ReadUnityVersion(string dataDir)
    {
        foreach (var name in new[] { "globalgamemanagers", "data.unity3d", "mainData" })
        {
            var path = Path.Combine(dataDir, name);
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = File.OpenRead(path);
                var buf = new byte[Math.Min(fs.Length, 4096)];
                fs.ReadExactly(buf);
                var m = Regex.Match(Encoding.Latin1.GetString(buf), @"\d{4}\.\d+\.\d+[a-z]\d+");
                if (m.Success) return m.Value;
            }
            catch { /* ignore */ }
        }
        return null;
    }

    private static bool PackageNameStartsWith(string dir, string prefix)
    {
        try
        {
            var name = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "package.json")))?["name"]?.ToString();
            return name != null && name.StartsWith(prefix, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool FindUnrealInSubdirs(string gameDir)
    {
        foreach (var d in Dirs(gameDir))
        {
            var sub = Path.Combine(gameDir, d);
            if (Has(sub, "Content/Paks") || Has(sub, "Binaries/Win64")) return true;
        }
        return false;
    }

    /// <summary>Godot 匯出成單一 exe 時，pck 附在 exe 尾端（魔數 GDPC）</summary>
    private static bool HasEmbeddedGodotPck(string exe)
    {
        try
        {
            using var fs = File.OpenRead(exe);
            if (fs.Length < 16) return false;
            fs.Seek(-4, SeekOrigin.End);
            var magic = new byte[4];
            fs.ReadExactly(magic);
            return magic.SequenceEqual("GDPC"u8.ToArray());
        }
        catch { return false; }
    }

    public static bool ExeContains(string path, string needle) => FileContains(path, needle, 32 * 1024 * 1024);

    /// <summary>以 Latin1 串流比對（不把整個大檔讀進記憶體）</summary>
    public static bool FileContains(string path, string needle, long maxBytes = long.MaxValue)
    {
        try
        {
            var pattern = Encoding.UTF8.GetBytes(needle);
            using var fs = File.OpenRead(path);
            var buf = new byte[1 << 20];
            var carry = 0;
            long read = 0;
            while (read < maxBytes)
            {
                var n = fs.Read(buf, carry, buf.Length - carry);
                if (n <= 0) break;
                read += n;
                var span = buf.AsSpan(0, carry + n);
                if (span.IndexOf(pattern) >= 0) return true;
                carry = Math.Min(pattern.Length - 1, span.Length);
                span[^carry..].CopyTo(buf);
            }
        }
        catch { /* ignore */ }
        return false;
    }
}
