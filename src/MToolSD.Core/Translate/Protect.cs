using System.Text.RegularExpressions;

namespace MToolSD.Core.Translate;

public sealed record ProtectedText(string Masked, IReadOnlyList<string> Tokens);

/// <summary>
/// 送翻譯前把控制碼、佔位符、換行換成 ⟦P0⟧ 這種記號，翻完再還原，
/// 避免模型改壞遊戲腳本。
/// </summary>
public static partial class Protect
{
    private const char Open = '\u27E6';  // ⟦
    private const char Close = '\u27E7'; // ⟧

    private static readonly Regex[] Patterns =
    {
        // RPG Maker 控制碼：\N[1] \C[1] \V[1] \I[1] \FS[20] \G \. \\
        new(@"\\[A-Za-z]+(?:\[[^\]]*\])?|\\[.|!><^{}$\\]", RegexOptions.Compiled),
        // 格式化佔位：%1 %s %{name} {0} {{name}}
        new(@"%[0-9]+|%[sd]", RegexOptions.Compiled),
        new(@"%\{[^{}]*\}", RegexOptions.Compiled),
        new(@"\{\{[^{}]*\}\}", RegexOptions.Compiled),
        new(@"\{[^{}\n]{1,40}\}", RegexOptions.Compiled),
        // Ren'Py / Unity rich text / HTML 標籤
        new(@"<[^<>\n]{1,80}>", RegexOptions.Compiled),
        // 以中括號包住的變數
        new(@"\[[A-Za-z_][^\]\[\n]{0,40}\]", RegexOptions.Compiled),
        // 換行與定位字元
        new(@"\r\n|\n|\r|\t", RegexOptions.Compiled),
    };

    private static readonly Regex TokenRe = new(@"\u27E6\s*P?\s*(\d+)\s*\u27E7", RegexOptions.Compiled);

    public static ProtectedText Mask(string text)
    {
        var tokens = new List<string>();
        var masked = text;
        foreach (var re in Patterns)
        {
            masked = re.Replace(masked, m =>
            {
                tokens.Add(m.Value);
                return $"{Open}P{tokens.Count - 1}{Close}";
            });
        }
        return new ProtectedText(masked, tokens);
    }

    public static string Restore(string masked, IReadOnlyList<string> tokens)
    {
        // 記號可能是巢狀（先遮的控制碼被後面的規則包進去），反覆還原直到沒有記號
        var output = masked;
        for (var pass = 0; pass < 4 && output.Contains(Open); pass++)
        {
            output = TokenRe.Replace(output, m =>
            {
                var idx = int.Parse(m.Groups[1].Value);
                return idx < tokens.Count ? tokens[idx] : m.Value;
            });
        }

        // 模型若漏掉控制碼，補回去，避免遊戲腳本壞掉
        var missing = tokens.Where(t => !t.Contains(Open) && !output.Contains(t)).ToList();
        if (missing.Count == 0) return output;
        var newlines = string.Concat(missing.Where(IsWhitespaceToken));
        var rest = string.Concat(missing.Where(t => !IsWhitespaceToken(t)));
        return newlines + output + rest;
    }

    private static bool IsWhitespaceToken(string t) => t is "\n" or "\r\n" or "\r" or "\t";

    /// <summary>需要送翻譯嗎？（純符號／純數字略過）</summary>
    public static bool IsTranslatable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var c in text) if (char.IsLetter(c)) return true;
        return false;
    }
}
