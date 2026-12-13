using MToolSD.Core.Inject;
using MToolSD.Core.Engines;
using MToolSD.Core.Engines.RenPy;
using MToolSD.Core.Engines.Unity;
using MToolSD.Core.Translate;

namespace MToolSD.Core;

/// <summary>專案層級的操作：建立、重新擷取、匯出／匯入譯文。</summary>
public static class ProjectService
{
    public const string AesKeyMeta = "aesKey";

    public static Project Create(Store store, string pickedPath)
    {
        var engine = Detect.Run(pickedPath);
        // 同一個遊戲已經有專案：直接用它，不重複建立
        if (store.FindByPath(engine.GameDir) is { } existing) return existing;
        var res = Extraction.Run(engine, store.Settings.SourceLang);
        var meta = new Dictionary<string, string>();
        WriteMeta(meta, res);
        return store.CreateProject(engine, res.ToEntries(), meta);
    }

    private static void WriteMeta(Dictionary<string, string> meta, ExtractResult res)
    {
        meta["warnings"] = string.Join("\n", res.Warnings);
        meta["dataFiles"] = res.Files.ToString();
        if (res.Approximate) meta["approximate"] = "1";
        else meta.Remove("approximate");
    }

    /// <summary>重新擷取並合併（保留既有譯文）。回傳新增數。</summary>
    public static int Rescan(Project project)
    {
        project.Engine.GameDir = project.GamePath;
        var res = Extraction.Run(project.Engine, project.SourceLang, project.GetMeta(AesKeyMeta));
        lock (project.Entries)
        {
            var added = Extraction.Merge(project.Entries, res.Items);
            WriteMeta(project.Meta, res);
            return added;
        }
    }

    /// <summary>深度掃描：不管引擎，對整個資料夾做通用文字掃描並合併。</summary>
    public static int DeepScan(Project project)
    {
        var res = Scanners.GenericBinary(project.GamePath, project.SourceLang);
        lock (project.Entries) return Extraction.Merge(project.Entries, res.Items);
    }

    /// <summary>匯出 MTool 相容的 ManualTransFile.json（{原文: 譯文}；未翻的譯文＝原文）。</summary>
    public static int ExportJson(Project project, string path, bool translatedOnly, bool withMeta)
    {
        List<FlatPair> pairs;
        lock (project.Entries)
            pairs = project.Entries
                .Where(e => !translatedOnly || e.HasTranslation)
                .Select(e => new FlatPair(e.Key, string.IsNullOrEmpty(e.Value) ? e.Key : e.Value))
                .ToList();
        var meta = withMeta
            ? Json.Serialize(new { tool = "MToolSD", source = project.SourceLang, target = project.TargetLang, entries = pairs.Count }, false)
            : null;
        File.WriteAllText(path, FlatJson.Serialize(pairs, meta), new System.Text.UTF8Encoding(false));
        return pairs.Count;
    }

    /// <summary>載入譯文（ManualTransFile / XUnity txt / Translator++ / 配對陣列）。鎖定的條目不覆蓋。</summary>
    public static ImportResult ImportFile(Project project, string path)
    {
        if (path.EndsWith("TrsData.bin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("這是 MTool 的加密 TrsData.bin，無法直接讀取。請在 MTool 用「為外部翻譯導出文本」產生 ManualTransFile.json 再匯入。");
        var pairs = ImportFormats.Load(path);
        int added = 0, updated = 0, unchanged = 0;
        lock (project.Entries)
        {
            var byKey = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
            foreach (var e in project.Entries) byKey.TryAdd(e.Key, e);
            foreach (var p in pairs)
            {
                if (string.IsNullOrEmpty(p.Key)) continue;
                var hasValue = !string.IsNullOrEmpty(p.Value) && p.Value != p.Key;
                if (byKey.TryGetValue(p.Key, out var e))
                {
                    if (!hasValue || e.Status == EntryStatus.Locked || e.Value == p.Value) { unchanged++; continue; }
                    e.Value = p.Value;
                    e.Status = EntryStatus.Translated;
                    updated++;
                }
                else
                {
                    var n = new TranslationEntry { Key = p.Key, Value = hasValue ? p.Value : "", Status = hasValue ? EntryStatus.Translated : EntryStatus.Pending, Where = "匯入" };
                    project.Entries.Add(n);
                    byKey[p.Key] = n;
                    added++;
                }
            }
        }
        return new ImportResult(pairs.Count, updated, added, unchanged);
    }

    public static bool SupportsCapture(Project p) => p.Engine.Unity != null || p.Engine.Id == "renpy";

    /// <summary>匯入遊戲執行時擷取到的文字（Unity 外掛 / Ren'Py 腳本）。</summary>
    public static ImportResult ImportCaptured(Project project)
    {
        lock (project.Entries)
        {
            if (project.Engine.Unity != null) return UnityRuntime.ImportCaptured(project);
            if (project.Engine.Id == "renpy") return RenpyRuntime.ImportCaptured(project);
        }
        throw new InvalidOperationException("此引擎沒有執行期擷取");
    }

    public static bool HasRuntimeInstalled(Project p) =>
        p.Engine.IsRpgMakerMvMz ? NwRuntime.IsInstalled(p)
        : p.Engine.Unity != null ? UnityRuntime.IsManaged(p.GamePath)
        : p.Engine.Id == "renpy" && RenpyRuntime.IsInstalled(p);

    public static void UninstallRuntime(Project p)
    {
        if (p.Engine.IsRpgMakerMvMz) NwRuntime.Uninstall(p);
        else if (p.Engine.Unity != null) UnityRuntime.Uninstall(p.GamePath);
        else if (p.Engine.Id == "renpy") RenpyRuntime.Uninstall(p);
    }

    /// <summary>引擎支援哪種「讓譯文生效」的方式，給 UI 顯示</summary>
    public static string RuntimeDescription(Project p)
    {
        if (p.Engine.IsRpgMakerMvMz) return "執行期注入：在 index.html 加一行載入 mtoolsd/agent.js（可移除還原），譯文即時生效；修改頁可讀寫遊戲變數。";
        if (p.Engine.Unity != null)
            return UnityRuntime.IsIl2Cpp(p)
                ? "BepInEx 6 + XUnity + TMP 外掛：譯文即時生效、可收集新文字；修改頁可讀寫遊戲物件。"
                : "BepInEx 5 + MToolSD 外掛：譯文熱載入、收集新文字；修改頁可讀寫遊戲物件。";
        if (p.Engine.Id == "renpy") return "Ren'Py 執行期腳本：譯文熱載入、收集新文字；修改頁可讀寫 store 變數。";
        return "此引擎沒有執行期注入：翻好後「匯出 JSON」，再搭配對應工具寫回遊戲。";
    }
}
