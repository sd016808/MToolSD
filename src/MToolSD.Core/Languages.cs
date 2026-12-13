namespace MToolSD.Core;

public sealed record LanguageOption(string Code, string Name, string Google, string? DeepL = null, string? Baidu = null);

public static class Languages
{
    public static readonly IReadOnlyList<LanguageOption> All = new[]
    {
        new LanguageOption("ja", "日文", "ja", "JA", "jp"),
        new LanguageOption("en", "英文", "en", "EN", "en"),
        new LanguageOption("ko", "韓文", "ko", "KO", "kor"),
        new LanguageOption("zh-CN", "簡體中文", "zh-CN", "ZH", "zh"),
        new LanguageOption("zh-TW", "繁體中文", "zh-TW", "ZH-HANT", "cht"),
        new LanguageOption("ru", "俄文", "ru", "RU", "ru"),
        new LanguageOption("es", "西班牙文", "es", "ES", "spa"),
        new LanguageOption("fr", "法文", "fr", "FR", "fra"),
        new LanguageOption("de", "德文", "de", "DE", "de"),
        new LanguageOption("pt", "葡萄牙文", "pt", "PT-PT", "pt"),
        new LanguageOption("it", "義大利文", "it", "IT", "it"),
        new LanguageOption("th", "泰文", "th", null, "th"),
        new LanguageOption("vi", "越南文", "vi", null, "vie"),
        new LanguageOption("id", "印尼文", "id", null, "id"),
        new LanguageOption("tr", "土耳其文", "tr", null, "tr"),
        new LanguageOption("auto", "自動偵測", "auto"),
    };

    public static LanguageOption Get(string code) => All.FirstOrDefault(l => l.Code == code) ?? All[0];

    public static IReadOnlyList<ProviderConfig> DefaultProviders() => new[]
    {
        new ProviderConfig
        {
            Id = "claude", Name = "Claude（Anthropic API）", Kind = "claude",
            Model = "claude-opus-5-5", ApiKey = "", MaxTokens = 16000, Effort = "medium", TimeoutMs = 300000,
        },
        new ProviderConfig
        {
            Id = "opencode-go", Name = "OpenCode Go", Kind = "openai", Enabled = true,
            BaseUrl = "https://opencode.ai/zen/go/v1", Model = "deepseek-v4.1-flash", ApiKey = "", MaxTokens = 8192, TimeoutMs = 180000,
        },
        new ProviderConfig
        {
            Id = "openrouter", Name = "OpenRouter", Kind = "openai", Enabled = false,
            BaseUrl = "https://openrouter.ai/api/v1", Model = "anthropic/claude-sonnet-4.6", ApiKey = "", MaxTokens = 8192, TimeoutMs = 180000,
        },
        new ProviderConfig
        {
            Id = "deepseek", Name = "DeepSeek 官方 API", Kind = "openai", Enabled = false,
            BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat", ApiKey = "", MaxTokens = 8192, TimeoutMs = 180000,
        },
        new ProviderConfig { Id = "google-free", Name = "Google 翻譯（免費）", Kind = "google", TimeoutMs = 20000 },
        new ProviderConfig
        {
            Id = "openai-local", Name = "OpenAI 相容（本機／自訂）", Kind = "openai",
            BaseUrl = "http://127.0.0.1:1234/v1", Model = "", ApiKey = "", TimeoutMs = 120000,
        },
        new ProviderConfig
        {
            Id = "ollama-local", Name = "Ollama（本機）", Kind = "ollama",
            BaseUrl = "http://127.0.0.1:11434", Model = "qwen2.5:7b", TimeoutMs = 120000,
        },
        new ProviderConfig { Id = "deepl", Name = "DeepL", Kind = "deepl", Enabled = false, ApiKey = "", TimeoutMs = 60000 },
        new ProviderConfig { Id = "baidu", Name = "百度翻譯", Kind = "baidu", Enabled = false, AppId = "", AppSecret = "", TimeoutMs = 20000 },
        new ProviderConfig { Id = "none", Name = "不翻譯（只用手動／記憶）", Kind = "none" },
    };

    public static readonly IReadOnlyDictionary<string, string[]> ModelSuggestions = new Dictionary<string, string[]>
    {
        ["claude"] = new[] { "claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2" },
        ["opencode-go"] = new[] { "deepseek-v4.1-flash", "glm-5.3-flash", "deepseek-v4-pro", "kimi-k3", "qwen3.8-flash" },
        ["openrouter"] = new[] { "anthropic/claude-sonnet-4.6", "openai/gpt-5.2", "google/gemini-3.8-flash", "deepseek/deepseek-chat" },
        ["deepseek"] = new[] { "deepseek-chat", "deepseek-reasoner" },
    };
}
