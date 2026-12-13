using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using MToolSD.Core.Translate;

namespace MToolSD.Core.Engines.Unity;

public sealed record UnityStatus(string Mode, bool BepInEx, bool Plugin, int Captured, string? Font, string LogTail);

/// <summary>
/// Unity 執行環境：Mono 用 BepInEx 5 + 自寫外掛；IL2CPP 用 BepInEx 6 + XUnity + TMP 外掛。
/// 兩者都帶遊戲內代理（記憶體編輯）。
/// </summary>
public static class UnityRuntime
{
    public const string BepInEx5Version = "5.4.23.6";
    public const string BepInEx6Zip = "bepinex6/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793.zip";
    public const string XUnityZip = "xunity/XUnity.AutoTranslator-BepInEx-IL2CPP-5.6.4.zip";
    private const string Marker = ".mtoolsd-managed";

    public static bool IsIl2Cpp(Project p) => p.Engine.Unity?.Mode == "il2cpp";
    public static string MonoDir(string gameDir) => Path.Combine(gameDir, "BepInEx", "plugins", "MToolSD");
    public static string TmpDir(string gameDir) => Path.Combine(gameDir, "BepInEx", "plugins", "MToolSD.Tmp");
    public static string BakinDir(string gameDir) => Path.Combine(gameDir, "BepInEx", "plugins", "MToolSD.Bakin");
    public static string LogPath(string gameDir) => Path.Combine(gameDir, "BepInEx", "LogOutput.log");
    /// <summary>遊戲內代理（agent.json）所在的外掛資料夾</summary>
    public static string AgentDir(Project p) => IsIl2Cpp(p) ? TmpDir(p.GamePath) : MonoDir(p.GamePath);

    public static string PickTmpFont(string? unityVersion) =>
        unityVersion != null && (unityVersion.StartsWith("6000") || unityVersion.StartsWith("6.")) ? "arialuni_sdf_u6000" : "arialuni_sdf_u2022";

    // ───────────── 安裝 ─────────────

    public static void Install(Project project)
    {
        if (project.Engine.Unity == null) throw new InvalidOperationException("不是 Unity 專案");
        var gameDir = project.GamePath;
        if (IsIl2Cpp(project)) InstallIl2Cpp(project);
        else
        {
            if (!File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll")))
            {
                var zip = Resources.Require(project.Engine.Bitness == 32
                    ? $"bepinex/BepInEx_win_x86_{BepInEx5Version}.zip"
                    : $"bepinex/BepInEx_win_x64_{BepInEx5Version}.zip");
                BackupWinHttp(gameDir);
                ZipFile.ExtractToDirectory(zip, gameDir, overwriteFiles: true);
            }
            var dir = MonoDir(gameDir);
            Directory.CreateDirectory(dir);
            CopyIfNewer(Resources.Require("unity/MToolSD.UnityPlugin.dll"), Path.Combine(dir, "MToolSD.UnityPlugin.dll"));
            TouchFile(Path.Combine(dir, "captured.jsonl"), "");
            TouchFile(Path.Combine(dir, "translations.json"), "{}\n");
        }
        File.WriteAllText(Path.Combine(gameDir, "BepInEx", Marker), "1");
    }

    private static void InstallIl2Cpp(Project project)
    {
        var gameDir = project.GamePath;
        if (!File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll")))
        {
            BackupWinHttp(gameDir);
            ZipFile.ExtractToDirectory(Resources.Require(BepInEx6Zip), gameDir, overwriteFiles: true);
        }
        if (!File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "XUnity.AutoTranslator", "XUnity.AutoTranslator.Plugin.Core.dll")))
            ZipFile.ExtractToDirectory(Resources.Require(XUnityZip), gameDir, overwriteFiles: true);

        var font = PickTmpFont(project.Engine.Unity?.Version);
        if (Resources.Find($"xunity/fonts/{font}") is { } fontSrc)
        {
            try
            {
                var dst = Path.Combine(gameDir, font);
                if (!File.Exists(dst) || new FileInfo(dst).Length != new FileInfo(fontSrc).Length) File.Copy(fontSrc, dst, true);
            }
            catch { /* 字型複製失敗不阻擋啟動 */ }
        }

        if (Resources.Find("unity/MToolSD.TmpHook.dll") is { } tmp)
            CopyIfNewer(tmp, Path.Combine(TmpDir(gameDir), "MToolSD.TmpHook.dll"));
        if (project.Engine.Id == "bakin" && Resources.Find("unity/MToolSD.BakinHook.dll") is { } bakin)
            CopyIfNewer(bakin, Path.Combine(BakinDir(gameDir), "MToolSD.BakinHook.dll"));

        if (!File.Exists(Path.Combine(gameDir, "BepInEx", "config", "AutoTranslatorConfig.ini")))
            WriteXUnityConfig(project, 17650);
    }

    private static void BackupWinHttp(string gameDir)
    {
        var winhttp = Path.Combine(gameDir, "winhttp.dll");
        var backup = winhttp + ".mtoolsd-backup";
        if (File.Exists(winhttp) && !File.Exists(backup)) File.Copy(winhttp, backup);
    }

    private static void CopyIfNewer(string src, string dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        try
        {
            var s = new FileInfo(src);
            var d = new FileInfo(dst);
            if (!d.Exists || d.Length != s.Length || d.LastWriteTimeUtc < s.LastWriteTimeUtc) File.Copy(src, dst, true);
        }
        catch (IOException) { /* 遊戲執行中，DLL 被鎖住 */ }
    }

    private static void TouchFile(string path, string content)
    {
        if (!File.Exists(path)) File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    public static bool IsManaged(string gameDir) => File.Exists(Path.Combine(gameDir, "BepInEx", Marker));

    public static long InstalledBytes(string gameDir)
    {
        if (!IsManaged(gameDir)) return 0;
        long bytes = 0;
        foreach (var root in new[] { "BepInEx", "dotnet" }.Select(r => Path.Combine(gameDir, r)).Where(Directory.Exists))
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                try { bytes += new FileInfo(f).Length; } catch { /* ignore */ }
        return bytes;
    }

    /// <summary>移除 MToolSD 安裝的執行環境；別的工具裝的 BepInEx 不動。</summary>
    public static void Uninstall(string gameDir)
    {
        if (!IsManaged(gameDir))
            throw new InvalidOperationException("找不到由 MToolSD 安裝的執行環境（可能是其他工具安裝的 BepInEx，為安全起見不自動刪除）。");
        foreach (var d in new[] { "BepInEx", "dotnet" })
        {
            var p = Path.Combine(gameDir, d);
            if (Directory.Exists(p)) Directory.Delete(p, true);
        }
        foreach (var f in new[] { "doorstop_config.ini", ".doorstop_version", "changelog.txt", "arialuni_sdf_u2022", "arialuni_sdf_u6000" })
            File.Delete(Path.Combine(gameDir, f));
        var winhttp = Path.Combine(gameDir, "winhttp.dll");
        File.Delete(winhttp);
        if (File.Exists(winhttp + ".mtoolsd-backup")) File.Move(winhttp + ".mtoolsd-backup", winhttp);
    }

    // ───────────── 譯文 ─────────────

    private static List<FlatPair> TranslatedPairs(Project p) =>
        p.Entries.Where(e => e.HasTranslation).Select(e => new FlatPair(e.Key, e.Value)).ToList();

    /// <summary>把已翻譯的條目寫進遊戲，外掛會熱載入。回傳寫入數。</summary>
    public static int ApplyTranslations(Project project)
    {
        var pairs = TranslatedPairs(project);
        var json = FlatJson.Serialize(pairs);
        if (IsIl2Cpp(project))
        {
            WriteText(Path.Combine(TmpDir(project.GamePath), "translations.json"), json);
            if (project.Engine.Id == "bakin") WriteText(Path.Combine(BakinDir(project.GamePath), "translations.json"), json);
            SyncXUnityTranslations(project);
        }
        else
        {
            WriteText(Path.Combine(MonoDir(project.GamePath), "translations.json"), json);
        }
        return pairs.Count;
    }

    private static void WriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    private static string XUnityLang(Project p) => p.TargetLang.StartsWith("zh") ? "zh-TW" : p.TargetLang;

    /// <summary>XUnity 一行一條 key=value（用它自己的跳脫規則）。</summary>
    public static int SyncXUnityTranslations(Project project)
    {
        var dir = Path.Combine(project.GamePath, "BepInEx", "Translation", XUnityLang(project), "Text");
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        var n = 0;
        foreach (var e in project.Entries)
        {
            if (!e.HasTranslation) continue;
            sb.Append(ImportFormats.EscapeXUnity(e.Key)).Append('=').Append(ImportFormats.EscapeXUnity(e.Value)).Append("\r\n");
            n++;
        }
        File.WriteAllText(Path.Combine(dir, "_AutoGeneratedTranslations.txt"), sb.ToString(), new UTF8Encoding(true));
        return n;
    }

    public static void WriteXUnityConfig(Project project, int port)
    {
        var cfgDir = Path.Combine(project.GamePath, "BepInEx", "config");
        Directory.CreateDirectory(cfgDir);
        var font = PickTmpFont(project.Engine.Unity?.Version);
        var hasFont = File.Exists(Path.Combine(project.GamePath, font));
        string[] ini =
        [
            "[Service]", "Endpoint=CustomTranslate", "FallbackEndpoint=", "",
            "[General]", $"Language={XUnityLang(project)}", $"FromLanguage={(string.IsNullOrEmpty(project.SourceLang) ? "ja" : project.SourceLang)}", "",
            "[Files]", @"Directory=Translation\{Lang}\Text", @"OutputFile=Translation\{Lang}\Text\_AutoGeneratedTranslations.txt", "",
            "[TextFrameworks]", "EnableUGUI=True", "EnableUIElements=True", "EnableNGUI=True", "EnableTextMeshPro=True", "EnableTextMesh=False", "EnableIMGUI=False", "",
            "[Behaviour]", "MaxCharactersPerTranslation=1000", "IgnoreWhitespaceInDialogue=True", "MinDialogueChars=10", "EnableUIResizing=True",
            "EnableBatching=False", "UseStaticTranslations=False", "HandleRichText=True", "OverrideFont=", $"FallbackFontTextMeshPro={(hasFont ? font : "")}", "",
            "[Custom]", $"Url=http://127.0.0.1:{port}/translate", "",
            "[Debug]", "EnableConsole=False", "EnableLog=False", "",
            "[Migrations]", "Enable=True", "Tag=5.6.4", "",
        ];
        File.WriteAllText(Path.Combine(cfgDir, "AutoTranslatorConfig.ini"), string.Join("\r\n", ini), new UTF8Encoding(false));
    }

    // ───────────── 擷取 ─────────────

    private static IEnumerable<JsonNode> ReadJsonl(string file)
    {
        if (!File.Exists(file)) yield break;
        string[] lines;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            lines = sr.ReadToEnd().Split('\n');
        }
        catch { yield break; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? node;
            try { node = JsonNode.Parse(line); } catch { continue; }
            if (node != null) yield return node;
        }
    }

    private static IEnumerable<string> ReadTexts(string file) =>
        ReadJsonl(file).Select(n => n["t"]?.ToString()).Where(t => !string.IsNullOrEmpty(t)).Distinct()!;

    private static bool IsIdentifier(string text) =>
        text.All(c => char.IsLetterOrDigit(c) || c == '_') && !TextQuality.HasCjk(text);

    public static List<FlatPair> ReadXUnityTranslations(string gameDir)
    {
        var outList = new List<FlatPair>();
        var seen = new HashSet<string>();
        foreach (var root in new[] { Path.Combine(gameDir, "BepInEx", "Translation"), Path.Combine(gameDir, "Translation") })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var langDir in Directory.GetDirectories(root))
            {
                var file = Path.Combine(langDir, "Text", "_AutoGeneratedTranslations.txt");
                if (!File.Exists(file)) continue;
                foreach (var pair in ImportFormats.ParseXUnity(File.ReadAllText(file)))
                    if (pair.Key != pair.Value && seen.Add(pair.Key)) outList.Add(pair);
            }
        }
        return outList;
    }

    /// <summary>把遊戲執行時擷取到的文字（及 XUnity/即時翻譯的結果）併入專案。</summary>
    public static ImportResult ImportCaptured(Project project)
    {
        var byKey = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        foreach (var e in project.Entries) byKey.TryAdd(e.Key, e);
        int total = 0, added = 0, updated = 0, unchanged = 0;

        void AddText(string text, string where)
        {
            total++;
            if (byKey.ContainsKey(text)) { unchanged++; return; }
            var e = new TranslationEntry { Key = text, Where = where };
            project.Entries.Add(e);
            byKey[text] = e;
            added++;
        }
        void AddPair(string key, string value, string where)
        {
            total++;
            if (byKey.TryGetValue(key, out var e))
            {
                if (e.Status == EntryStatus.Locked || e.Value == value) { unchanged++; return; }
                e.Value = value;
                e.Status = EntryStatus.Translated;
                updated++;
                return;
            }
            var n = new TranslationEntry { Key = key, Value = value, Status = EntryStatus.Translated, Where = where };
            project.Entries.Add(n);
            byKey[key] = n;
            added++;
        }

        var gameDir = project.GamePath;
        if (IsIl2Cpp(project))
        {
            if (project.Engine.Id == "bakin")
                foreach (var t in ReadTexts(Path.Combine(BakinDir(gameDir), "captured.jsonl"))) AddText(t, "Bakin 擷取");
            else
                foreach (var p in ReadXUnityTranslations(gameDir)) AddPair(p.Key, p.Value, "XUnity 譯文");
            foreach (var t in ReadTexts(Path.Combine(TmpDir(gameDir), "captured.jsonl"))) AddText(t, "TMP 擷取");
            foreach (var n in ReadJsonl(Path.Combine(TmpDir(gameDir), "auto_translated.jsonl")))
                if (n["s"]?.ToString() is { Length: > 0 } s && n["t"]?.ToString() is { Length: > 0 } t) AddPair(s, t, "即時翻譯");
            foreach (var t in ReadTexts(Path.Combine(TmpDir(gameDir), "dialogue_db.jsonl")))
                if (!IsIdentifier(t)) AddText(t, "對話資料庫");
        }
        else
        {
            foreach (var t in ReadTexts(Path.Combine(MonoDir(gameDir), "captured.jsonl")))
                if (TextQuality.IsMeaningful(t)) AddText(t, "Unity 擷取");
        }
        return new ImportResult(total, updated, added, unchanged);
    }

    public static void ClearCaptured(Project project)
    {
        foreach (var f in new[] { Path.Combine(MonoDir(project.GamePath), "captured.jsonl"), Path.Combine(TmpDir(project.GamePath), "captured.jsonl") })
            if (File.Exists(f)) File.WriteAllText(f, "");
    }

    public static UnityStatus Status(Project project)
    {
        var gameDir = project.GamePath;
        var il2cpp = IsIl2Cpp(project);
        var bep = il2cpp
            ? File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Unity.IL2CPP.dll"))
            : File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll"));
        var plugin = il2cpp
            ? File.Exists(Path.Combine(TmpDir(gameDir), "MToolSD.TmpHook.dll"))
            : File.Exists(Path.Combine(MonoDir(gameDir), "MToolSD.UnityPlugin.dll"));
        var captured = il2cpp
            ? ReadTexts(Path.Combine(TmpDir(gameDir), "captured.jsonl")).Count()
            : ReadTexts(Path.Combine(MonoDir(gameDir), "captured.jsonl")).Count();
        var font = il2cpp ? PickTmpFont(project.Engine.Unity?.Version) : null;
        if (font != null && !File.Exists(Path.Combine(gameDir, font))) font = null;
        return new UnityStatus(il2cpp ? "il2cpp" : "mono", bep, plugin, captured, font, LogTail(gameDir, 20));
    }

    public static string LogTail(string gameDir, int lines = 30)
    {
        try
        {
            using var fs = new FileStream(LogPath(gameDir), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var all = sr.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            return string.Join("\n", all.Skip(Math.Max(0, all.Count - lines)));
        }
        catch { return ""; }
    }

    public static DateTime LogTime(string gameDir)
    {
        try { return File.GetLastWriteTimeUtc(LogPath(gameDir)); } catch { return DateTime.MinValue; }
    }

    public static bool LogContains(string gameDir, string needle)
    {
        try
        {
            using var fs = new FileStream(LogPath(gameDir), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd().Contains(needle, StringComparison.Ordinal);
        }
        catch { return false; }
    }
}
