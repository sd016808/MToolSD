using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace MToolSD.Core.Translate;

/// <summary>
/// Claude（官方 Anthropic SDK）。
/// - 用結構化輸出（JSON Schema）保證回傳 {"translations": [...]}，不會再出現解析失敗
/// - 開啟伺服器端 fallback：若遇到安全分類器拒答，API 會自動改用建議的模型重跑
/// - API Key 留空時，SDK 會改用 ANTHROPIC_API_KEY 環境變數或 `ant auth login` 的登入
/// </summary>
internal sealed class ClaudeTranslator(ProviderConfig cfg) : ITranslator
{
    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            translations = new { type = "array", items = new { type = "string" } },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "translations" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    private AnthropicClient CreateClient()
    {
        var timeout = TimeSpan.FromMilliseconds(cfg.TimeoutMs ?? 300000);
        var key = cfg.ApiKey?.Trim();
        var baseUrl = cfg.BaseUrl?.Trim();
        bool hasKey = !string.IsNullOrEmpty(key), hasUrl = !string.IsNullOrEmpty(baseUrl);
        // ApiKey / BaseUrl 是 init-only；沒填就不要指定，讓 SDK 走預設的憑證來源
        return (hasKey, hasUrl) switch
        {
            (true, true) => new AnthropicClient { ApiKey = key!, BaseUrl = baseUrl!, Timeout = timeout },
            (true, false) => new AnthropicClient { ApiKey = key!, Timeout = timeout },
            (false, true) => new AnthropicClient { BaseUrl = baseUrl!, Timeout = timeout },
            _ => new AnthropicClient { Timeout = timeout },
        };
    }

    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        var client = CreateClient();

        var parameters = new MessageCreateParams
        {
            Model = string.IsNullOrWhiteSpace(cfg.Model) ? "claude-opus-5-5" : cfg.Model.Trim(),
            MaxTokens = cfg.MaxTokens is > 0 ? cfg.MaxTokens.Value : 16000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = Prompt.System(ctx.SourceLang, ctx.TargetLang, ctx.Glossary, cfg.SystemPrompt),
            OutputConfig = new BetaOutputConfig
            {
                Effort = ParseEffort(cfg.Effort),
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            Messages = [new BetaUserMessageParam { Content = Prompt.User(texts) }],
        };

        var response = await client.Beta.Messages.Create(parameters, ct);

        if (response.StopReason == "refusal")
            throw new InvalidOperationException("Claude 拒絕翻譯這一批內容（安全分類器）");
        if (response.StopReason == "max_tokens")
            throw new InvalidOperationException("輸出超過 max_tokens，請在設定調高上限或調小每批數量");

        var text = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        var parsed = Translators.ParseStringArray(text);
        if (parsed == null) throw new InvalidDataException("Claude 沒有回傳可用的翻譯陣列");
        if (parsed.Length != texts.Count)
            throw new InvalidDataException($"Claude 回傳 {parsed.Length} 條，與輸入 {texts.Count} 條不符");
        return parsed;
    }

    private static Effort ParseEffort(string? s) => (s ?? "medium").ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.Medium,
    };
}
