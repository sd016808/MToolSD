using System.Text;
using System.Text.RegularExpressions;

namespace MToolSD.Core.Inject;

/// <summary>
/// RPG Maker MV/MZ（NW.js）執行期注入。
/// 不依賴 --remote-debugging-port（不少遊戲附的 NW.js 會忽略它），而是在 index.html 加一行
/// &lt;script src="mtoolsd/agent.js"&gt;：腳本掛上翻譯掛鉤、載入 dict.json，並用 NW.js 內建的 Node
/// 開一個 127.0.0.1 TCP 代理（agent.json 帶 port/pid/token），協定與 Unity / Ren'Py 代理相同，
/// 只多一個 op "eval"。按 F5 重新整理時腳本會自己重跑，不需要手動重新注入。
/// </summary>
public static class NwRuntime
{
    public const string ScriptTag = "<script type=\"text/javascript\" src=\"mtoolsd/agent.js\"></script>";
    private const string BackupSuffix = ".mtoolsd-bak";

    /// <summary>遊戲根目錄：有 exe 就用 exe 所在資料夾（package.json 在那裡）</summary>
    private static string Root(Project p)
    {
        var exe = p.Engine.ExePath;
        return !string.IsNullOrEmpty(exe) && File.Exists(exe) ? Path.GetDirectoryName(exe)! : p.GamePath;
    }

    /// <summary>NW.js 實際載入的頁面：package.json 的 main，否則 www/index.html 或 index.html</summary>
    public static string? HtmlPath(Project p)
    {
        var root = Root(p);
        var pkg = Path.Combine(root, "package.json");
        if (File.Exists(pkg))
        {
            try
            {
                var main = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pkg))?["main"]?.ToString();
                if (!string.IsNullOrWhiteSpace(main) && main.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    var path = Path.GetFullPath(Path.Combine(root, main.TrimStart('/', '\\')));
                    if (File.Exists(path)) return path;
                }
            }
            catch { /* 壞掉的 package.json：走下面的猜測 */ }
        }
        foreach (var c in new[] { Path.Combine(root, "www", "index.html"), Path.Combine(root, "index.html"),
                                  Path.Combine(p.GamePath, "www", "index.html"), Path.Combine(p.GamePath, "index.html") })
            if (File.Exists(c)) return c;
        return null;
    }

    public static string AgentDir(Project p) =>
        Path.Combine(Path.GetDirectoryName(HtmlPath(p) ?? Path.Combine(Root(p), "index.html"))!, "mtoolsd");

    public static bool IsInstalled(Project p)
    {
        var html = HtmlPath(p);
        return html != null && File.ReadAllText(html).Contains("mtoolsd/agent.js", StringComparison.Ordinal);
    }

    /// <summary>寫入 agent.js 並在頁面加 script 標籤（原檔備份成 .mtoolsd-bak）。</summary>
    public static void Install(Project p, string fontFamily)
    {
        var html = HtmlPath(p) ?? throw new InvalidOperationException("找不到遊戲的 index.html");
        var dir = AgentDir(p);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "agent.js"), RpgMakerScripts.Agent(dir, fontFamily), new UTF8Encoding(false));

        var text = File.ReadAllText(html);
        if (text.Contains("mtoolsd/agent.js", StringComparison.Ordinal)) return;
        if (!File.Exists(html + BackupSuffix)) File.Copy(html, html + BackupSuffix);
        // 放在 </body> 前：MV 的 rpg_*.js 已載入；MZ 由 main.js 動態載入，腳本會等類別出現再掛鉤
        var m = Regex.Match(text, "</body>", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
        text = m.Success ? text.Insert(m.Index, "  " + ScriptTag + "\n") : text + "\n" + ScriptTag + "\n";
        File.WriteAllText(html, text, new UTF8Encoding(false));
    }

    /// <summary>把目前字典寫成 dict.json（遊戲啟動 / F5 時載入）。呼叫端負責 lock(project.Entries)。</summary>
    public static int WriteDictionary(Project p)
    {
        var dict = p.BuildDictionary();
        var dir = AgentDir(p);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "dict.json"), Json.Serialize(dict, false), new UTF8Encoding(false));
        return dict.Count;
    }

    public static void Uninstall(Project p)
    {
        var html = HtmlPath(p);
        if (html != null)
        {
            if (File.Exists(html + BackupSuffix))
            {
                File.Copy(html + BackupSuffix, html, true);
                File.Delete(html + BackupSuffix);
            }
            else if (File.Exists(html))
            {
                var text = File.ReadAllText(html);
                var cleaned = Regex.Replace(text, @"[ \t]*<script[^>]*mtoolsd/agent\.js[^>]*></script>\r?\n?", "");
                if (cleaned != text) File.WriteAllText(html, cleaned, new UTF8Encoding(false));
            }
        }
        var dir = AgentDir(p);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}
