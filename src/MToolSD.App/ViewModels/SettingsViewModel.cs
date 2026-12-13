using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MToolSD.Core;
using MToolSD.Core.Translate;

namespace MToolSD.App.ViewModels;

/// <summary>編輯中的翻譯服務（直接寫回 ProviderConfig）。</summary>
public partial class ProviderEditVm(ProviderConfig cfg) : ObservableObject
{
    public ProviderConfig Config { get; } = cfg;
    public static IReadOnlyList<string> Kinds { get; } = ["claude", "openai", "ollama", "google", "deepl", "baidu", "none"];
    public static IReadOnlyList<string> Efforts { get; } = ["low", "medium", "high", "xhigh", "max"];

    public string Name { get => Config.Name; set { Config.Name = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string Kind
    {
        get => Config.Kind;
        set
        {
            Config.Kind = value;
            OnPropertyChanged();
            foreach (var n in new[] { nameof(IsClaude), nameof(NeedsBaseUrl), nameof(NeedsKey), nameof(IsBaidu), nameof(HasModel), nameof(IsLlm), nameof(KindHint), nameof(ModelSuggestions) })
                OnPropertyChanged(n);
        }
    }
    public bool Enabled { get => Config.Enabled; set { Config.Enabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(Display)); } }
    public string BaseUrl { get => Config.BaseUrl ?? ""; set { Config.BaseUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); OnPropertyChanged(); } }
    public string ApiKey { get => Config.ApiKey ?? ""; set { Config.ApiKey = value.Trim(); OnPropertyChanged(); } }
    public string Model { get => Config.Model ?? ""; set { Config.Model = value?.Trim(); OnPropertyChanged(); } }
    public string AppId { get => Config.AppId ?? ""; set { Config.AppId = value.Trim(); OnPropertyChanged(); } }
    public string AppSecret { get => Config.AppSecret ?? ""; set { Config.AppSecret = value.Trim(); OnPropertyChanged(); } }
    public string Effort { get => Config.Effort ?? "medium"; set { Config.Effort = value; OnPropertyChanged(); } }
    public string SystemPrompt { get => Config.SystemPrompt ?? ""; set { Config.SystemPrompt = string.IsNullOrWhiteSpace(value) ? null : value; OnPropertyChanged(); } }
    public decimal MaxTokens { get => Config.MaxTokens ?? 8192; set { Config.MaxTokens = (int)value; OnPropertyChanged(); } }
    public decimal TimeoutSec { get => (Config.TimeoutMs ?? 120000) / 1000m; set { Config.TimeoutMs = (int)(value * 1000); OnPropertyChanged(); } }

    public string Display => (Enabled ? "" : "（停用）") + Name;
    public bool IsClaude => Kind == "claude";
    public bool IsLlm => Kind is "claude" or "openai" or "ollama";
    public bool NeedsBaseUrl => Kind is "openai" or "ollama";
    public bool NeedsKey => Kind is "claude" or "openai" or "deepl";
    public bool IsBaidu => Kind == "baidu";
    public bool HasModel => Kind is "claude" or "openai" or "ollama";
    public IReadOnlyList<string> ModelSuggestions =>
        Languages.ModelSuggestions.TryGetValue(Config.Id, out var m) ? m : Languages.ModelSuggestions.TryGetValue(Kind, out var k) ? k : [];

    public string KindHint => Kind switch
    {
        "claude" => "Anthropic 官方 API。API Key 留空時會用環境變數 ANTHROPIC_API_KEY 或 `ant auth login` 的登入。預設 Claude Opus 5.5；遇到拒答時自動改用備援模型。",
        "openai" => "OpenAI 相容 API（OpenRouter、DeepSeek、LM Studio、vLLM…）。Base URL 填到 /v1。",
        "ollama" => "本機 Ollama。Base URL 預設 http://127.0.0.1:11434。",
        "google" => "Google 翻譯網頁介面（免費、不用金鑰，品質一般，量大時可能被限流）。",
        "deepl" => "DeepL API（Free 或 Pro 金鑰都可）。",
        "baidu" => "百度翻譯開放平台（需要 AppID 與金鑰）。",
        _ => "不呼叫任何服務：只用翻譯記憶與手動翻譯。",
    };
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private AppSettings S => _main.Store.Settings;

    public ObservableCollection<ProviderEditVm> Providers { get; } = new();
    public IReadOnlyList<LanguageOption> LanguageOptions => Languages.All;

    [ObservableProperty] private ProviderEditVm? _selected;
    [ObservableProperty] private string _testResult = "";
    [ObservableProperty] private bool _testing;
    [ObservableProperty] private IReadOnlyList<string> _fetchedModels = [];

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        foreach (var p in S.Providers) Providers.Add(new ProviderEditVm(p));
        _selected = Providers.FirstOrDefault(p => p.Config.Id == S.ActiveProviderId) ?? Providers.FirstOrDefault();
    }

    public string DataDir => _main.Store.DataDir;

    public LanguageOption SourceLang { get => Languages.Get(S.SourceLang); set { if (value != null) { S.SourceLang = value.Code; OnPropertyChanged(); } } }
    public LanguageOption TargetLang { get => Languages.Get(S.TargetLang); set { if (value != null) { S.TargetLang = value.Code; OnPropertyChanged(); } } }
    public decimal Concurrency { get => S.Concurrency; set { S.Concurrency = Math.Clamp((int)value, 1, 64); OnPropertyChanged(); } }
    public decimal BatchSize { get => S.BatchSize; set { S.BatchSize = Math.Clamp((int)value, 1, 200); OnPropertyChanged(); } }
    public bool UseMemory { get => S.UseMemory; set { S.UseMemory = value; OnPropertyChanged(); } }
    public string FontFamily { get => S.FontFamily; set { S.FontFamily = value; OnPropertyChanged(); } }
    public bool MtoolMeta { get => S.MtoolMeta; set { S.MtoolMeta = value; OnPropertyChanged(); } }
    public bool ExportTranslatedOnly { get => S.ExportTranslatedOnly; set { S.ExportTranslatedOnly = value; OnPropertyChanged(); } }

    partial void OnSelectedChanged(ProviderEditVm? value)
    {
        TestResult = "";
        FetchedModels = [];
    }

    [RelayCommand]
    private void Save()
    {
        _main.Store.SaveSettings();
        _main.Translate.ReloadProviders();
        _main.Info("設定已儲存");
    }

    [RelayCommand]
    private async Task Test()
    {
        if (Selected == null) return;
        _main.Store.SaveSettings();
        Testing = true;
        TestResult = "測試中…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var r = await Translators.TestAsync(Selected.Config, new TranslateContext(S.SourceLang, S.TargetLang, []), cts.Token);
            TestResult = (r.Ok ? "✓ " : "✗ ") + r.Message + (r.LatencyMs is { } ms ? $"（{ms} ms）" : "") + (r.Sample is { } s ? $"\n範例：{s}" : "");
        }
        catch (Exception ex) { TestResult = "✗ " + ex.Message; }
        finally { Testing = false; }
    }

    [RelayCommand]
    private async Task FetchModels()
    {
        if (Selected == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            FetchedModels = await Translators.FetchModelsAsync(Selected.Config, cts.Token);
            TestResult = FetchedModels.Count == 0 ? "沒有取得模型清單" : $"取得 {FetchedModels.Count} 個模型，可從下拉選單挑選";
        }
        catch (Exception ex) { TestResult = "✗ " + ex.Message; }
    }

    [RelayCommand]
    private void AddProvider()
    {
        var cfg = new ProviderConfig
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = "自訂（OpenAI 相容）",
            Kind = "openai",
            BaseUrl = "https://",
            ApiKey = "",
            TimeoutMs = 120000,
        };
        S.Providers.Add(cfg);
        var vm = new ProviderEditVm(cfg);
        Providers.Add(vm);
        Selected = vm;
    }

    [RelayCommand]
    private async Task RemoveProvider()
    {
        if (Selected == null) return;
        if (!Selected.Config.Id.StartsWith("custom-"))
        {
            Selected.Enabled = false;
            _main.Info("內建服務不能刪除，已改為停用");
            return;
        }
        if (!await Dialogs.ConfirmAsync("刪除翻譯服務", $"刪除「{Selected.Name}」？", "刪除", true)) return;
        S.Providers.Remove(Selected.Config);
        Providers.Remove(Selected);
        Selected = Providers.FirstOrDefault();
        Save();
    }

    [RelayCommand]
    private void OpenDataDir()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{DataDir}\"") { UseShellExecute = true }); }
        catch (Exception ex) { _main.Error(ex.Message); }
    }
}
