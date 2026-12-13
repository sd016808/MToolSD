using System.Text.Json;

namespace MToolSD.Core.Translate;

public static class Prompt
{
    public static string System(string sourceLang, string targetLang, IEnumerable<GlossaryItem> glossary, string? extra)
    {
        var src = Languages.Get(sourceLang).Name;
        var dst = Languages.Get(targetLang).Name;
        var terms = string.Join('\n', glossary
            .Where(g => g.Enabled && !string.IsNullOrWhiteSpace(g.Source) && !string.IsNullOrWhiteSpace(g.Target))
            .Take(300)
            .Select(g => $"{g.Source} => {g.Target}"));

        var lines = new List<string>
        {
            $"你是專業的遊戲在地化譯者，負責把{src}遊戲文本翻成自然、口語、符合角色語氣的{dst}。",
            "輸入是一個 JSON 字串陣列，每個元素是遊戲中的一段文字（台詞、選項、道具說明、系統訊息等）。",
            "規則：",
            "1. 輸出與輸入數量完全相同、順序一致的譯文陣列；不要合併、拆分或略過任何元素。",
            "2. ⟦P0⟧、⟦P1⟧ 這類記號代表控制碼、換行或變數，必須原樣保留在譯文中對應的位置，不要翻譯、刪除或重新編號。",
            "3. 保留原文的標點風格（例如「」『』…）與語氣；人名、地名前後一致。",
            "4. 元素若只有符號、數字或本身就是目標語言，原樣輸出。",
            "5. 不要加任何解釋或註解。",
        };
        if (terms.Length > 0) lines.Add("術語表（必須遵守）：\n" + terms);
        if (!string.IsNullOrWhiteSpace(extra)) lines.Add("額外要求：\n" + extra);
        return string.Join('\n', lines);
    }

    public static string User(IReadOnlyList<string> texts) => JsonSerializer.Serialize(texts, Json.Compact);
}
