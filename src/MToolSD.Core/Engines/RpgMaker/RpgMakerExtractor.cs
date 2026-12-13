using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Engines.RpgMaker;

/// <summary>
/// RPG Maker MV / MZ：從 data/*.json（或 package.nw）擷取全部可翻譯文字。
/// 同一段原文只保留一次，符合 MTool ManualTransFile 的平面鍵值格式。
/// </summary>
public static class RpgMakerExtractor
{
    private static readonly string[] DataFiles =
    {
        "Actors.json", "Classes.json", "Skills.json", "Items.json", "Weapons.json", "Armors.json", "Enemies.json",
        "States.json", "Troops.json", "CommonEvents.json", "MapInfos.json", "System.json", "Animations.json", "Tilesets.json",
    };

    private static readonly Regex MapFile = new(@"^Map\d+\.json$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? FindDataDir(string gameDir)
    {
        foreach (var rel in new[] { "data", "www/data", "bin/www/data", "resources/app/data", "resources/app.nw/data" })
        {
            var dir = Path.Combine(gameDir, rel);
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "System.json"))) return dir;
        }
        return null;
    }

    public static ExtractResult Extract(string gameDir)
    {
        var result = new ExtractResult();
        var files = LoadFiles(gameDir);
        if (files.Count == 0)
        {
            result.Warnings.Add("找不到 data/*.json：遊戲可能被封裝（Enigma 等）。請先解包，或啟動遊戲用執行期擷取。");
            return result;
        }

        var c = new TextCollector(TextQuality.IsMeaningful);
        JsonElement? Parse(string name)
        {
            if (!files.TryGetValue(name, out var raw)) return null;
            try { return JsonDocument.Parse(Json.StripBom(raw)).RootElement; }
            catch { result.Warnings.Add($"無法解析 {name}"); return null; }
        }

        void Rows(string file, params string[] fields)
        {
            if (Parse(file) is not { ValueKind: JsonValueKind.Array } arr) return;
            var i = 0;
            foreach (var row in arr.EnumerateArray())
            {
                var label = $"{Path.GetFileNameWithoutExtension(file)}[{i++}]";
                if (row.ValueKind != JsonValueKind.Object) continue;
                foreach (var f in fields) c.Add(Str(row, f), $"{label}.{f}");
            }
        }

        // 資料庫：名字、說明、戰鬥訊息
        Rows("Actors.json", "name", "nickname", "profile");
        Rows("Classes.json", "name");
        Rows("Skills.json", "name", "description", "message1", "message2");
        Rows("Items.json", "name", "description");
        Rows("Weapons.json", "name", "description");
        Rows("Armors.json", "name", "description");
        Rows("States.json", "name", "message1", "message2", "message3", "message4");
        Rows("Enemies.json", "name");
        Rows("Animations.json", "name");
        Rows("Tilesets.json", "name");
        Rows("MapInfos.json", "name");

        if (Parse("Troops.json") is { ValueKind: JsonValueKind.Array } troops)
        {
            var i = 0;
            foreach (var t in troops.EnumerateArray())
            {
                var label = $"Troops[{i++}]";
                if (t.ValueKind != JsonValueKind.Object) continue;
                c.Add(Str(t, "name"), label);
                if (t.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
                {
                    var pi = 0;
                    foreach (var page in pages.EnumerateArray())
                        if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty("list", out var list))
                            ScanCommands(list, $"{label}.p{pi++}", c);
                }
            }
        }

        if (Parse("CommonEvents.json") is { ValueKind: JsonValueKind.Array } common)
        {
            var i = 0;
            foreach (var ev in common.EnumerateArray())
            {
                var label = $"CommonEvents[{i++}]";
                if (ev.ValueKind != JsonValueKind.Object) continue;
                if (ev.TryGetProperty("list", out var list)) ScanCommands(list, label, c);
            }
        }

        if (Parse("System.json") is { ValueKind: JsonValueKind.Object } sys) ScanSystem(sys, c);

        foreach (var name in files.Keys.Where(n => MapFile.IsMatch(n)).OrderBy(n => int.Parse(Regex.Match(n, @"\d+").Value)))
        {
            if (Parse(name) is not { ValueKind: JsonValueKind.Object } map) continue;
            var mapLabel = Path.GetFileNameWithoutExtension(name);
            c.Add(Str(map, "displayName"), $"{mapLabel}.displayName");
            if (!map.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) continue;
            foreach (var ev in events.EnumerateArray())
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                var evLabel = $"{mapLabel}#{(ev.TryGetProperty("id", out var id) ? id.ToString() : "?")}";
                if (!ev.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array) continue;
                var pi = 0;
                foreach (var page in pages.EnumerateArray())
                    if (page.ValueKind == JsonValueKind.Object && page.TryGetProperty("list", out var list))
                        ScanCommands(list, $"{evLabel}.p{pi++}", c);
            }
        }

        result.Items.AddRange(c.Items);
        result.Files = files.Count;
        return result;
    }

    private static string? Str(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>事件指令。參考 rpg_objects.js / rmmz_objects.js 的 command 編號。</summary>
    private static void ScanCommands(JsonElement list, string where, TextCollector c)
    {
        if (list.ValueKind != JsonValueKind.Array) return;
        foreach (var cmd in list.EnumerateArray())
        {
            if (cmd.ValueKind != JsonValueKind.Object) continue;
            if (!cmd.TryGetProperty("code", out var codeEl) || !codeEl.TryGetInt32(out var code)) continue;
            if (!cmd.TryGetProperty("parameters", out var p) || p.ValueKind != JsonValueKind.Array) continue;
            string? P(int i) => i < p.GetArrayLength() && p[i].ValueKind == JsonValueKind.String ? p[i].GetString() : null;

            switch (code)
            {
                case 101: // 顯示文字（MZ 的第 5 個參數是說話者名字）
                    c.Add(P(4), where + ".speaker");
                    break;
                case 401: // 文字內容
                case 405: // 捲動文字
                    c.Add(P(0), where);
                    break;
                case 102: // 選項
                    if (p.GetArrayLength() > 0 && p[0].ValueKind == JsonValueKind.Array)
                        foreach (var choice in p[0].EnumerateArray())
                            if (choice.ValueKind == JsonValueKind.String) c.Add(choice.GetString(), where + ".choice");
                    break;
                case 320: // 更改名字
                case 324: // 更改暱稱
                case 325: // 更改簡介
                    c.Add(P(1), where);
                    break;
                case 356: // MV 外掛指令（整行字串，只收含 CJK 的）
                    if (P(0) is { } line && TextQuality.HasCjk(line)) c.Add(line, where + ".plugin");
                    break;
                case 357: // MZ 外掛指令：參數物件裡的文字
                    if (p.GetArrayLength() > 3) CollectCjkStrings(p[3], where + ".plugin", c, 0);
                    break;
                case 657: // MZ 外掛指令續行
                    if (P(0) is { } l2 && TextQuality.HasCjk(l2)) c.Add(l2, where + ".plugin");
                    break;
            }
        }
    }

    private static void CollectCjkStrings(JsonElement v, string where, TextCollector c, int depth)
    {
        if (depth > 6) return;
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                var s = v.GetString();
                if (s == null || !TextQuality.HasCjk(s)) return;
                // 外掛參數常是 JSON 字串（"{\"text\":\"…\"}"），展開再找
                if ((s.StartsWith('{') || s.StartsWith('[')) && TryParse(s) is { } nested) CollectCjkStrings(nested, where, c, depth + 1);
                else c.Add(s, where);
                break;
            case JsonValueKind.Array:
                foreach (var x in v.EnumerateArray()) CollectCjkStrings(x, where, c, depth + 1);
                break;
            case JsonValueKind.Object:
                foreach (var x in v.EnumerateObject()) CollectCjkStrings(x.Value, where, c, depth + 1);
                break;
        }
    }

    private static JsonElement? TryParse(string s)
    {
        try { return JsonDocument.Parse(s).RootElement; } catch { return null; }
    }

    private static void ScanSystem(JsonElement sys, TextCollector c)
    {
        c.Add(Str(sys, "gameTitle"), "System.gameTitle");
        c.Add(Str(sys, "currencyUnit"), "System.currencyUnit");
        if (sys.TryGetProperty("terms", out var terms) && terms.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "basic", "commands", "params" })
                if (terms.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var i = 0;
                    foreach (var v in arr.EnumerateArray())
                        c.Add(v.ValueKind == JsonValueKind.String ? v.GetString() : null, $"System.terms.{key}[{i++}]");
                }
            if (terms.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Object)
                foreach (var m in msgs.EnumerateObject())
                    c.Add(m.Value.ValueKind == JsonValueKind.String ? m.Value.GetString() : null, $"System.terms.messages.{m.Name}");
        }
        foreach (var key in new[] { "elements", "skillTypes", "weaponTypes", "armorTypes", "equipTypes" })
            if (sys.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var v in arr.EnumerateArray())
                    c.Add(v.ValueKind == JsonValueKind.String ? v.GetString() : null, $"System.{key}[{i++}]");
            }
    }

    private static Dictionary<string, string> LoadFiles(string gameDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = FindDataDir(gameDir);
        if (dir != null)
        {
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                var name = Path.GetFileName(path);
                if (!DataFiles.Contains(name, StringComparer.OrdinalIgnoreCase) && !MapFile.IsMatch(name)) continue;
                try { map[name] = File.ReadAllText(path); } catch { /* ignore */ }
            }
            return map;
        }

        foreach (var rel in new[] { "package.nw", "www/package.nw", "package.nw.zip" })
        {
            var zipPath = Path.Combine(gameDir, rel);
            if (!File.Exists(zipPath)) continue;
            try
            {
                using var zip = ZipFile.OpenRead(zipPath);
                foreach (var entry in zip.Entries)
                {
                    var m = Regex.Match(entry.FullName.Replace('\\', '/'), @"(?:^|/)(?:www/)?data/([^/]+\.json)$", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    using var reader = new StreamReader(entry.Open());
                    map[m.Groups[1].Value] = reader.ReadToEnd();
                }
            }
            catch { /* 不是 zip */ }
            if (map.Count > 0) break;
        }
        return map;
    }
}
