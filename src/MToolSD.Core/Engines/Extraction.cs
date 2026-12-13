using MToolSD.Core.Engines.RpgMaker;

namespace MToolSD.Core.Engines;

/// <summary>依引擎選擇擷取方式。</summary>
public static class Extraction
{
    /// <summary>此引擎是否主要靠執行期擷取（啟動遊戲收集文字）</summary>
    public static bool IsRuntimeOnly(EngineInfo e) => e.Id == "bakin";

    public static ExtractResult Run(EngineInfo engine, string sourceLang, string? aesKey = null)
    {
        var dir = engine.GameDir;
        ExtractResult res;
        switch (engine.Id)
        {
            case "rpgmv":
            case "rpgmz":
                res = RpgMakerExtractor.Extract(dir);
                break;
            case "rgss1":
            case "rgss2":
            case "rgss3":
                res = Rgss.RgssExtractor.Extract(dir);
                break;
            case "renpy":
                res = RenPy.RenpyExtractor.Extract(dir);
                break;
            case "kirikiri":
                res = ClassicExtractors.Kirikiri(dir, sourceLang);
                break;
            case "wolf":
                res = ClassicExtractors.Wolf(dir, sourceLang);
                break;
            case "rpg2k":
                res = ClassicExtractors.Rpg2k(dir, sourceLang);
                break;
            case "tyrano":
                res = Scanners.Ks(dir, sourceLang);
                if (res.Items.Count == 0) res = Fallback(dir, sourceLang, "沒有找到 .ks 腳本（可能封裝在 XP3）");
                break;
            case "choicescript":
                res = Scanners.ChoiceScript(dir);
                break;
            case "artemis":
                res = Artemis.ArtemisExtractor.Extract(dir, sourceLang);
                break;
            case "unreal":
                res = Unreal.UnrealExtractor.Extract(dir, sourceLang, aesKey);
                break;
            case "electron":
                res = Scanners.Electron(dir, sourceLang);
                break;
            case "godot":
                res = Scanners.Godot(dir, sourceLang, engine.ExePath);
                break;
            case "bakin":
                res = new ExtractResult();
                res.Warnings.Add("RPG Developer Bakin：請按「啟動遊戲」讓外掛收集文字，再批次翻譯。");
                break;
            case "unity":
                res = Unity.UnityAssets.Extract(dir, engine.Unity?.DataDir, sourceLang);
                break;
            default:
                res = Fallback(dir, sourceLang, null);
                break;
        }
        return res;
    }

    private static ExtractResult Fallback(string dir, string sourceLang, string? reason)
    {
        var res = Scanners.GenericBinary(dir, sourceLang);
        res.Approximate = true;
        res.Warnings.Add((reason != null ? reason + "；" : "") + "已用通用文字掃描（近似擷取），結果可能混有雜訊或不完整。");
        return res;
    }

    /// <summary>把新擷取到的文字合併進現有條目（保留既有譯文與順序）。回傳新增數。</summary>
    public static int Merge(List<TranslationEntry> entries, IEnumerable<TextItem> items)
    {
        var known = new HashSet<string>(entries.Select(e => e.Key), StringComparer.Ordinal);
        var added = 0;
        foreach (var item in items)
        {
            if (!known.Add(item.Text)) continue;
            entries.Add(new TranslationEntry { Key = item.Text, Where = item.Where });
            added++;
        }
        return added;
    }
}
