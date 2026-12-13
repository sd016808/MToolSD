using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MToolSD.Core.Translate;

public sealed record TranslateContext(string SourceLang, string TargetLang, IReadOnlyList<GlossaryItem> Glossary);

public sealed record ProviderTestResult(bool Ok, string Message, long? LatencyMs = null, string? Sample = null);

public interface ITranslator
{
    /// <summary>回傳與輸入等長的譯文陣列；某條失敗時該位置回空字串</summary>
    Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct);
}

public static class Translators
{
    internal static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32,
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static ITranslator Create(ProviderConfig cfg) => cfg.Kind switch
    {
        "claude" => new ClaudeTranslator(cfg),
        "openai" => new OpenAiTranslator(cfg),
        "ollama" => new OllamaTranslator(cfg),
        "google" => new GoogleTranslator(cfg),
        "deepl" => new DeepLTranslator(cfg),
        "baidu" => new BaiduTranslator(cfg),
        _ => new NoneTranslator(),
    };

    public static async Task<ProviderTestResult> TestAsync(ProviderConfig cfg, TranslateContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var r = await Create(cfg).TranslateAsync(new[] { "こんにちは、冒険者さん。\\N[1]が待っているよ。" }, ctx, ct);
            if (string.IsNullOrWhiteSpace(r[0])) return new ProviderTestResult(false, "沒有回傳譯文");
            return new ProviderTestResult(true, "連線成功", sw.ElapsedMilliseconds, r[0]);
        }
        catch (Exception ex)
        {
            return new ProviderTestResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>OpenAI 相容端點的 /models 清單</summary>
    public static async Task<List<string>> FetchModelsAsync(ProviderConfig cfg, CancellationToken ct)
    {
        if (cfg.Kind == "claude") return Languages.ModelSuggestions["claude"].ToList();
        if (cfg.Kind == "ollama")
        {
            var json = await GetJsonAsync($"{(cfg.BaseUrl ?? "http://127.0.0.1:11434").TrimEnd('/')}/api/tags", null, ct);
            return (json?["models"] as JsonArray)?.Select(m => m?["name"]?.ToString() ?? "").Where(s => s != "").ToList() ?? new();
        }
        if (cfg.Kind != "openai") return new();
        var res = await GetJsonAsync(OpenAiTranslator.BaseV1(cfg) + "/models", cfg.ApiKey, ct);
        return (res?["data"] as JsonArray)?.Select(m => m?["id"]?.ToString() ?? "").Where(s => s != "").OrderBy(s => s).ToList() ?? new();
    }

    private static async Task<JsonNode?> GetJsonAsync(string url, string? bearer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(bearer)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await Http.SendAsync(req, cts.Token);
        var body = await res.Content.ReadAsStringAsync(cts.Token);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException(ErrorText(res.StatusCode, body));
        return JsonNode.Parse(body);
    }

    internal static async Task<string> SendAsync(HttpRequestMessage req, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(1000, timeoutMs));
        try
        {
            using var res = await Http.SendAsync(req, cts.Token);
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException(ErrorText(res.StatusCode, body), null, res.StatusCode);
            return body;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"請求逾時（{timeoutMs / 1000} 秒）");
        }
    }

    internal static string ErrorText(HttpStatusCode code, string body)
    {
        var trimmed = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (trimmed.Length > 400) trimmed = trimmed[..400];
        return $"HTTP {(int)code}{(trimmed.Length > 0 ? ": " + trimmed : "")}";
    }

    /// <summary>
    /// 從模型回覆中取出字串陣列。模型常會包 markdown 圍欄、在字串裡直接放換行，
    /// 或回傳 {"0": "..."} 物件，這裡都處理。
    /// </summary>
    public static string[]? ParseStringArray(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var s = content.Trim();
        if (s.StartsWith("```"))
        {
            var nl = s.IndexOf('\n');
            s = nl > 0 ? s[(nl + 1)..] : s[3..];
            if (s.EndsWith("```")) s = s[..^3];
            s = s.Trim();
        }

        JsonNode? node = TryParse(s);
        if (node == null)
        {
            var a = s.IndexOf('['); var b = s.LastIndexOf(']');
            if (a >= 0 && b > a) node = TryParse(s[a..(b + 1)]);
        }
        if (node == null)
        {
            var a = s.IndexOf('{'); var b = s.LastIndexOf('}');
            if (a >= 0 && b > a) node = TryParse(s[a..(b + 1)]);
        }
        return node switch
        {
            JsonArray arr => arr.Select(NodeText).ToArray(),
            JsonObject obj when obj["translations"] is JsonArray t => t.Select(NodeText).ToArray(),
            JsonObject obj when obj.Count > 0 && obj.All(kv => int.TryParse(kv.Key, out _)) =>
                obj.OrderBy(kv => int.Parse(kv.Key)).Select(kv => NodeText(kv.Value)).ToArray(),
            JsonObject obj when obj.Count > 0 => obj.Select(kv => NodeText(kv.Value)).ToArray(),
            _ => null,
        };
    }

    private static string NodeText(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString(),
    };

    private static JsonNode? TryParse(string s)
    {
        try { return JsonNode.Parse(s); }
        catch
        {
            try { return JsonNode.Parse(RepairControlChars(s)); }
            catch { return null; }
        }
    }

    /// <summary>把 JSON 字串裡未跳脫的換行／定位字元補上跳脫</summary>
    private static string RepairControlChars(string src)
    {
        var sb = new StringBuilder(src.Length + 16);
        bool inString = false, escaped = false;
        foreach (var ch in src)
        {
            if (inString)
            {
                if (escaped) { sb.Append(ch); escaped = false; continue; }
                switch (ch)
                {
                    case '\\': sb.Append(ch); escaped = true; continue;
                    case '"': sb.Append(ch); inString = false; continue;
                    case '\n': sb.Append("\\n"); continue;
                    case '\r': sb.Append("\\r"); continue;
                    case '\t': sb.Append("\\t"); continue;
                }
                if (ch >= 0x20) sb.Append(ch);
            }
            else
            {
                if (ch == '"') inString = true;
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static string[] Align(string[]? result, int expected)
    {
        if (result == null) return new string[expected].Select(_ => "").ToArray();
        if (result.Length == expected) return result;
        var arr = new string[expected];
        for (var i = 0; i < expected; i++) arr[i] = i < result.Length ? result[i] : "";
        return arr;
    }
}

/// <summary>OpenAI Chat Completions 相容端點（OpenCode Go / OpenRouter / DeepSeek / LM Studio / vLLM…）</summary>
internal sealed class OpenAiTranslator(ProviderConfig cfg) : ITranslator
{
    private readonly string _session = "ses_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public static string BaseV1(ProviderConfig cfg)
    {
        var b = (cfg.BaseUrl ?? "http://127.0.0.1:1234/v1").Trim().TrimEnd('/');
        if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) b = b[..^"/chat/completions".Length];
        if (!System.Text.RegularExpressions.Regex.IsMatch(b, @"/v\d+$")) b += "/v1";
        return b;
    }

    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(cfg.Model)) throw new InvalidOperationException("尚未設定模型名稱");
        try
        {
            return await Call(texts, ctx, !(cfg.NoTemperature ?? false), ct);
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("temperature", StringComparison.OrdinalIgnoreCase)
                                             || ex.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
        {
            return await Call(texts, ctx, false, ct);
        }
    }

    private async Task<string[]> Call(IReadOnlyList<string> texts, TranslateContext ctx, bool withTemperature, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = cfg.Model,
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = Prompt.System(ctx.SourceLang, ctx.TargetLang, ctx.Glossary, cfg.SystemPrompt) },
                new JsonObject { ["role"] = "user", ["content"] = Prompt.User(texts) },
            },
        };
        if (withTemperature) body["temperature"] = 0.3;
        if (cfg.MaxTokens is > 0) body["max_tokens"] = cfg.MaxTokens;

        using var req = new HttpRequestMessage(HttpMethod.Post, BaseV1(cfg) + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(Json.Compact), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(cfg.ApiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
        if ((cfg.BaseUrl ?? "").Contains("opencode.ai/zen/go", StringComparison.OrdinalIgnoreCase))
        {
            // OpenCode Go 需要 session 標頭才會路由
            req.Headers.TryAddWithoutValidation("x-opencode-session", _session);
            req.Headers.TryAddWithoutValidation("User-Agent", "opencode/1.0.0 (MToolSD)");
        }

        var raw = await Translators.SendAsync(req, cfg.TimeoutMs ?? 120000, ct);
        var msg = JsonNode.Parse(raw)?["choices"]?[0]?["message"]?["content"];
        var content = msg is JsonArray parts
            ? string.Concat(parts.Select(p => p?["text"]?.ToString() ?? p?.ToString() ?? ""))
            : msg?.ToString() ?? "";
        var parsed = Translators.ParseStringArray(content);
        if (parsed == null || parsed.Length == 0) throw new InvalidDataException("模型沒有回傳可用的翻譯陣列");
        return Translators.Align(parsed, texts.Count);
    }
}

internal sealed class OllamaTranslator(ProviderConfig cfg) : ITranslator
{
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(cfg.Model)) throw new InvalidOperationException("Ollama 尚未設定模型");
        var body = new JsonObject
        {
            ["model"] = cfg.Model,
            ["stream"] = false,
            ["format"] = "json",
            ["options"] = new JsonObject { ["temperature"] = 0.3 },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = Prompt.System(ctx.SourceLang, ctx.TargetLang, ctx.Glossary, cfg.SystemPrompt) + "\n輸出格式：{\"translations\": [...]}" },
                new JsonObject { ["role"] = "user", ["content"] = Prompt.User(texts) },
            },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{(cfg.BaseUrl ?? "http://127.0.0.1:11434").TrimEnd('/')}/api/chat")
        {
            Content = new StringContent(body.ToJsonString(Json.Compact), Encoding.UTF8, "application/json"),
        };
        var raw = await Translators.SendAsync(req, cfg.TimeoutMs ?? 120000, ct);
        var content = JsonNode.Parse(raw)?["message"]?["content"]?.ToString() ?? "";
        return Translators.Align(Translators.ParseStringArray(content), texts.Count);
    }
}

internal sealed class GoogleTranslator(ProviderConfig cfg) : ITranslator
{
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        var sl = Languages.Get(ctx.SourceLang).Google;
        var tl = Languages.Get(ctx.TargetLang).Google;
        var result = new string[texts.Count];
        // 免費端點對併發很敏感，同一批最多 3 條同時送
        await Parallel.ForEachAsync(Enumerable.Range(0, texts.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (i, token) => result[i] = await One(texts[i], sl, tl, token));
        return result;
    }

    private async Task<string> One(string text, string sl, string tl, CancellationToken ct)
    {
        var last = "";
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var host = attempt % 2 == 0 ? "translate.googleapis.com" : "translate.google.com";
            var url = $"https://{host}/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t&q={Uri.EscapeDataString(text)}";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                var raw = await Translators.SendAsync(req, cfg.TimeoutMs ?? 20000, ct);
                if (JsonNode.Parse(raw)?[0] is not JsonArray parts) throw new InvalidDataException("Google 回應格式異常");
                return string.Concat(parts.Select(p => p?[0]?.ToString() ?? ""));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex.Message;
                await Task.Delay(500 * (attempt + 1) + Random.Shared.Next(400), ct);
            }
        }
        throw new HttpRequestException(last.Length > 0 ? last : "Google 翻譯失敗");
    }
}

internal sealed class DeepLTranslator(ProviderConfig cfg) : ITranslator
{
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        var key = (cfg.ApiKey ?? "").Trim();
        if (key.Length == 0) throw new InvalidOperationException("DeepL 尚未設定 API Key");
        var url = key.EndsWith(":fx") ? "https://api-free.deepl.com/v2/translate" : "https://api.deepl.com/v2/translate";
        var form = new List<KeyValuePair<string, string>> { new("target_lang", Languages.Get(ctx.TargetLang).DeepL ?? "ZH-HANT") };
        if (ctx.SourceLang != "auto" && Languages.Get(ctx.SourceLang).DeepL is { } src) form.Add(new("source_lang", src));
        form.AddRange(texts.Select(t => new KeyValuePair<string, string>("text", t)));
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", key);
        var raw = await Translators.SendAsync(req, cfg.TimeoutMs ?? 60000, ct);
        var arr = JsonNode.Parse(raw)?["translations"] as JsonArray ?? throw new InvalidDataException("DeepL 回應格式異常");
        return Translators.Align(arr.Select(t => t?["text"]?.ToString() ?? "").ToArray(), texts.Count);
    }
}

internal sealed class BaiduTranslator(ProviderConfig cfg) : ITranslator
{
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(cfg.AppId) || string.IsNullOrEmpty(cfg.AppSecret))
            throw new InvalidOperationException("百度翻譯尚未設定 APP ID / 密鑰");
        var to = Languages.Get(ctx.TargetLang).Baidu ?? "zh";
        var from = ctx.SourceLang == "auto" ? "auto" : Languages.Get(ctx.SourceLang).Baidu ?? "auto";

        // 百度用換行分隔多條；原文含換行的條目單獨送，避免對不上
        var output = new string[texts.Count];
        var batch = new List<int>();
        var length = 0;
        async Task Flush()
        {
            if (batch.Count == 0) return;
            var lines = await Call(batch.Select(i => texts[i]).ToList(), from, to, ct);
            for (var k = 0; k < batch.Count; k++) output[batch[k]] = k < lines.Count ? lines[k] : "";
            batch.Clear();
            length = 0;
        }
        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i].Contains('\n'))
            {
                await Flush();
                var lines = await Call(new List<string> { texts[i] }, from, to, ct);
                output[i] = string.Join('\n', lines);
                continue;
            }
            if (batch.Count > 0 && length + texts[i].Length > 1500) await Flush();
            batch.Add(i);
            length += texts[i].Length + 1;
        }
        await Flush();
        return output;
    }

    private async Task<List<string>> Call(List<string> batch, string from, string to, CancellationToken ct)
    {
        var q = string.Join('\n', batch);
        var salt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var sign = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(cfg.AppId + q + salt + cfg.AppSecret))).ToLowerInvariant();
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://fanyi-api.baidu.com/api/trans/vip/translate")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["q"] = q, ["from"] = from, ["to"] = to, ["appid"] = cfg.AppId!, ["salt"] = salt, ["sign"] = sign,
            }),
        };
        var raw = await Translators.SendAsync(req, cfg.TimeoutMs ?? 20000, ct);
        var json = JsonNode.Parse(raw);
        if (json?["error_code"] is { } code) throw new HttpRequestException($"百度錯誤 {code}: {json["error_msg"]}");
        return (json?["trans_result"] as JsonArray)?.Select(r => r?["dst"]?.ToString() ?? "").ToList() ?? new();
    }
}

internal sealed class NoneTranslator : ITranslator
{
    public Task<string[]> TranslateAsync(IReadOnlyList<string> texts, TranslateContext ctx, CancellationToken ct) =>
        Task.FromResult(texts.Select(_ => "").ToArray());
}
