using System.Net;
using System.Text.RegularExpressions;

namespace MToolSD.Core;

/// <summary>
/// 專案封面：存在 %APPDATA%\MToolSD\covers\&lt;專案ID&gt;.jpg。
/// 來源依序：路徑裡的 DLsite 作品編號（RJ/VJ/BJ）→ steam_appid.txt → 用遊戲名稱搜尋 DLsite（標題要對得上才採用）。
/// </summary>
public static class Covers
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly Regex WorkCode = new(@"(?<![A-Za-z])(RJ|VJ|BJ)(\d{8}|\d{6})(?!\d)", RegexOptions.IgnoreCase);
    private static readonly Regex SearchHit = new(@"product_id/([A-Z]{2}\d{6,8})\.html""[^>]*?title=""([^""]*)""");
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "game", "games", "build", "game data", "gamedata", "www", "data", "windows", "win", "win64", "x64", "release",
        "bin", "app", "nw", "unitycrashhandler64", "unitycrashhandler32", "notification_helper", "launcher", "start", "play",
    };

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    public static string Dir(Store store) => Path.Combine(store.DataDir, "covers");
    private static string FilePath(Store store, Project p) => Path.Combine(Dir(store), p.Id + ".jpg");
    private static string MissMarker(Store store, Project p) => Path.Combine(Dir(store), p.Id + ".none");

    /// <summary>已有封面檔就回傳路徑</summary>
    public static string? Cached(Store store, Project p)
    {
        var f = FilePath(store, p);
        return File.Exists(f) ? f : null;
    }

    /// <summary>上次找不到、且還沒過 7 天：不要每次開程式都上網查</summary>
    public static bool RecentlyMissed(Store store, Project p)
    {
        var m = MissMarker(store, p);
        return File.Exists(m) && DateTime.UtcNow - File.GetLastWriteTimeUtc(m) < TimeSpan.FromDays(7);
    }

    public static void SetCustom(Store store, Project p, string imageFile)
    {
        Directory.CreateDirectory(Dir(store));
        File.Copy(imageFile, FilePath(store, p), true);
        File.Delete(MissMarker(store, p));
    }

    public static void Remove(Store store, Project p)
    {
        File.Delete(FilePath(store, p));
        File.Delete(MissMarker(store, p));
    }

    /// <summary>上網找封面並存檔；找不到回 null（並記錄，7 天內不再自動查）</summary>
    public static async Task<string?> FetchAsync(Store store, Project p, CancellationToken ct)
    {
        Directory.CreateDirectory(Dir(store));
        foreach (var url in await CandidateUrlsAsync(p, ct))
        {
            try
            {
                var bytes = await Http.GetByteArrayAsync(url, ct);
                if (bytes.Length < 2000) continue; // 錯誤頁或佔位圖
                var file = FilePath(store, p);
                await File.WriteAllBytesAsync(file, bytes, ct);
                File.Delete(MissMarker(store, p));
                return file;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* 換下一個來源 */ }
        }
        await File.WriteAllTextAsync(MissMarker(store, p), "", ct);
        return null;
    }

    private static async Task<List<string>> CandidateUrlsAsync(Project p, CancellationToken ct)
    {
        var urls = new List<string>();
        var exe = p.Engine.ExePath ?? "";

        // 1. 路徑裡的作品編號（DLsite 下載的資料夾通常就叫 RJxxxxxxxx）
        foreach (var src in new[] { p.GamePath, exe })
            foreach (Match m in WorkCode.Matches(src))
                urls.Add(DlsiteImage(m.Groups[1].Value.ToUpperInvariant() + m.Groups[2].Value));

        // 2. Steam
        foreach (var dir in new[] { p.GamePath, Path.GetDirectoryName(exe) ?? "" })
        {
            var f = Path.Combine(dir, "steam_appid.txt");
            if (dir.Length > 0 && File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), out var appId))
                urls.Add(await SteamHeaderAsync(appId, ct));
        }
        if (urls.Count > 0) return urls.Distinct().ToList();

        // 3. 用名稱搜尋：DLsite（同人 → 一般向 → 商業）→ Steam
        var keywords = Keywords(p);
        foreach (var keyword in keywords)
            foreach (var site in new[] { "maniax", "home", "pro" })
            {
                var code = await SearchDlsiteAsync(site, keyword, ct);
                if (code != null) return [DlsiteImage(code)];
            }
        foreach (var keyword in keywords)
            if (await SearchSteamAsync(keyword, ct) is { } steamUrl) return [steamUrl];
        return urls;
    }

    /// <summary>遊戲名稱候選：exe 名、資料夾名（往上找，略過 game / build 這類通用名），去掉版本號與方括號</summary>
    public static List<string> Keywords(Project p)
    {
        var raw = new List<string>();
        var exe = p.Engine.ExePath ?? "";
        if (exe.Length > 0) raw.Add(Path.GetFileNameWithoutExtension(exe));
        // 遊戲資料夾名；只有它是 game / build 這類通用名時才往上看一層（避免拿「New」「H_Game」去搜）
        var dir = new DirectoryInfo(p.GamePath);
        raw.Add(dir.Name);
        if (dir.Parent is { Parent: not null } parent && Generic.Contains(Clean(dir.Name))) raw.Add(parent.Name);

        var list = new List<string>();
        void Add(string k)
        {
            if (k.Length < 2 || Generic.Contains(k) || WorkCode.IsMatch(k) || k.All(char.IsDigit)) return;
            if (!list.Contains(k, StringComparer.OrdinalIgnoreCase)) list.Add(k);
        }
        foreach (var r in raw)
        {
            var k = Clean(r);
            Add(k);
            // 「主標～副標」只取主標再試一次
            var cut = k.IndexOfAny(['～', '~', '：', ':', '-']);
            if (cut >= 2) Add(k[..cut].Trim());
            // 一個名稱裡混了中日文標題（空白或～隔開）：每段各搜一次
            foreach (var seg in k.Split([' ', '～', '~', '　'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (seg.Length >= 4 && seg != k && seg.Any(c => c > 0x2E80)) Add(seg);
        }
        return list;
    }

    private static string Clean(string r)
    {
        {
            var k = Regex.Replace(r, @"[\[【(（].*?[\]】)）]", " ");
            k = Regex.Replace(k, @"[\s_\-]*(ver\.?|v)?\s*\d+(\.\d+)+.*$", "", RegexOptions.IgnoreCase);
            k = Regex.Replace(k, @"[\s_\-]*(ver|v)\.?\s*\d+.*$", "", RegexOptions.IgnoreCase);
            k = Regex.Replace(k.Replace('.', ' ').Replace('_', ' '), @"\s+", " ").Trim(' ', '-', '~', '～', '!', '！');
            return k;
        }
    }

    private static async Task<string?> SearchSteamAsync(string keyword, CancellationToken ct)
    {
        var key = Norm(keyword);
        if (key.Length < 3) return null;
        var items = new List<(string Name, int Id)>();
        // 台灣商店區（美區會隱藏部分成人作品）；英文名與中文名各查一次
        foreach (var lang in new[] { "english", "tchinese", "schinese" })
        {
            try
            {
                var res = System.Text.Json.Nodes.JsonNode.Parse(await Http.GetStringAsync(
                    $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(keyword)}&l={lang}&cc=TW", ct));
                items.AddRange((res?["items"]?.AsArray() ?? [])
                    .Select(i => (Name: i?["name"]?.ToString() ?? "", Id: i?["id"]?.GetValue<int>() ?? 0))
                    .Where(i => i.Id > 0));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* 下一個語言 */ }
            if (items.Any(i => Norm(i.Name).StartsWith(key))) break;
        }
        // 完全相同優先，其次是以關鍵字開頭的最短名稱
        var hit = items.FirstOrDefault(i => Norm(i.Name) == key);
        if (hit.Id == 0) hit = items.Where(i => Norm(i.Name).StartsWith(key)).OrderBy(i => i.Name.Length).FirstOrDefault();
        return hit.Id == 0 ? null : await SteamHeaderAsync(hit.Id, ct);
    }

    /// <summary>新上架的作品圖片在帶雜湊的路徑，要從 appdetails 取；取不到才用舊路徑</summary>
    private static async Task<string> SteamHeaderAsync(int appId, CancellationToken ct)
    {
        try
        {
            var res = System.Text.Json.Nodes.JsonNode.Parse(await Http.GetStringAsync(
                $"https://store.steampowered.com/api/appdetails?appids={appId}&cc=TW&filters=basic", ct));
            if (res?[appId.ToString()]?["data"]?["header_image"]?.ToString() is { Length: > 0 } url) return url;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* 用舊路徑 */ }
        return $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg";
    }

    /// <summary>比對用：去重音（Déjà → deja）、轉小寫、只留字母數字</summary>
    private static string Norm(string s) =>
        new string(s.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(char.ToLowerInvariant).Where(char.IsLetterOrDigit).ToArray());

    private static async Task<string?> SearchDlsiteAsync(string site, string keyword, CancellationToken ct)
    {
        string html;
        try
        {
            html = await Http.GetStringAsync($"https://www.dlsite.com/{site}/fsr/=/language/jp/keyword/{Uri.EscapeDataString(keyword)}/?locale=zh_CN", ct); // 中文版作品只在中文語系的搜尋結果出現
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }

        var key = Norm(keyword);
        if (key.Length < 2) return null;
        var hits = SearchHit.Matches(html)
            .Select(m => (Code: m.Groups[1].Value, Title: WebUtility.HtmlDecode(m.Groups[2].Value)))
            .Where(h => h.Title.Length > 0)
            .DistinctBy(h => h.Code)
            .Where(h => { var t = Norm(h.Title); return t.Contains(key) || (t.Length >= 4 && key.Contains(t)); }) // 標題對得上才採用
            .ToList();
        // 優先 PC 版（スマホ版封面常加了標記）
        var best = hits.FirstOrDefault(h => !h.Title.Contains("スマホ") && !h.Title.Contains("Android", StringComparison.OrdinalIgnoreCase));
        return best.Code ?? hits.FirstOrDefault().Code;
    }

    /// <summary>DLsite 主圖：RJ01739131 → doujin/RJ01740000/RJ01739131_img_main.jpg</summary>
    private static string DlsiteImage(string code)
    {
        var prefix = code[..2];
        var digits = code[2..];
        var num = long.Parse(digits);
        var bucket = (num + 999) / 1000 * 1000;
        var folder = prefix + bucket.ToString().PadLeft(digits.Length, '0');
        var kind = prefix switch { "VJ" => "professional", "BJ" => "books", _ => "doujin" };
        return $"https://img.dlsite.jp/modpub/images2/work/{kind}/{folder}/{code}_img_main.jpg";
    }
}
