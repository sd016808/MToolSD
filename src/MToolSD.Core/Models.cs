using System.Text.Json.Serialization;

namespace MToolSD.Core;

// 資料模型。欄位名稱與舊版（TypeScript）project.json / settings.json 一致，
// 舊專案可以直接讀取。

public static class EntryStatus
{
    public const string Pending = "pending";
    public const string Translated = "translated";
    public const string Locked = "locked";
    public const string Skipped = "skipped";
    public const string Failed = "failed";

    public static bool IsDone(string s) => s == Translated || s == Locked;
}

public sealed class TranslationEntry
{
    /// <summary>原文（同時是 ManualTransFile 的 key）</summary>
    public string Key { get; set; } = "";
    /// <summary>譯文</summary>
    public string Value { get; set; } = "";
    public string Status { get; set; } = EntryStatus.Pending;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
    /// <summary>出現位置，例如 Map003#12.p0</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Where { get; set; }

    [JsonIgnore]
    public bool HasTranslation => !string.IsNullOrEmpty(Value) && Value != Key && EntryStatus.IsDone(Status);
}

public sealed class UnityInfo
{
    /// <summary>mono / il2cpp</summary>
    public string Mode { get; set; } = "mono";
    public string DataDir { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ManagedDir { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; set; }

    [JsonIgnore] public bool IsIl2Cpp => Mode == "il2cpp";
}

public sealed class EngineInfo
{
    public string Id { get; set; } = "unknown";
    public string Name { get; set; } = "未知引擎";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Bitness { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Runtime { get; set; }
    /// <summary>high / medium / low</summary>
    public string Confidence { get; set; } = "low";
    public string GameDir { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExePath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnityInfo? Unity { get; set; }
    public List<string> Notes { get; set; } = new();

    [JsonIgnore] public bool IsRpgMakerMvMz => Id is "rpgmv" or "rpgmz";
    [JsonIgnore] public bool IsUnityFamily => Id is "unity" or "bakin";
}

public sealed class GlossaryItem
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class Project
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string GamePath { get; set; } = "";
    public EngineInfo Engine { get; set; } = new();
    public string SourceLang { get; set; } = "ja";
    public string TargetLang { get; set; } = "zh-TW";
    public List<TranslationEntry> Entries { get; set; } = new();
    public List<GlossaryItem> Glossary { get; set; } = new();
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public Dictionary<string, string> Meta { get; set; } = new();

    public string? GetMeta(string key) => Meta.TryGetValue(key, out var v) ? v : null;

    public int TranslatedCount => Entries.Count(e => EntryStatus.IsDone(e.Status));

    /// <summary>已翻譯（且譯文 ≠ 原文）的字典，給執行期注入使用</summary>
    public Dictionary<string, string> BuildDictionary()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in Entries)
            if (e.HasTranslation) dict[e.Key] = e.Value;
        return dict;
    }
}

public sealed class ProviderConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>claude / openai / ollama / google / deepl / baidu / none</summary>
    public string Kind { get; set; } = "none";
    public bool Enabled { get; set; } = true;
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? Model { get; set; }
    public string? AppId { get; set; }
    public string? AppSecret { get; set; }
    public string? SystemPrompt { get; set; }
    public int? TimeoutMs { get; set; }
    public int? MaxTokens { get; set; }
    public bool? NoTemperature { get; set; }
    /// <summary>Claude：low / medium / high / xhigh / max</summary>
    public string? Effort { get; set; }

    public ProviderConfig Clone() => (ProviderConfig)MemberwiseClone();
}

public sealed class AppSettings
{
    public string SourceLang { get; set; } = "ja";
    public string TargetLang { get; set; } = "zh-TW";
    public string ActiveProviderId { get; set; } = "google-free";
    public List<ProviderConfig> Providers { get; set; } = new();
    public int Concurrency { get; set; } = 8;
    public int BatchSize { get; set; } = 40;
    public bool UseMemory { get; set; } = true;
    public string FontFamily { get; set; } = "Microsoft JhengHei";
    public string? LastProjectId { get; set; }
    public bool MtoolMeta { get; set; } = true;
    public bool ExportTranslatedOnly { get; set; }
}

public enum ProgressPhase { Idle, Extracting, Translating, Importing, Exporting, Injecting, Done, Error, Stopped }

public sealed record ProgressEvent(ProgressPhase Phase, int Done, int Total, string? Message = null, string? ProjectId = null);

public sealed record ImportResult(int Total, int Updated, int Added, int Unchanged);

public sealed record LaunchResult(int Pid, bool Injected, string Message);
