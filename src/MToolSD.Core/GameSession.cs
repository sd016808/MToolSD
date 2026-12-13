using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MToolSD.Core.Engines;
using MToolSD.Core.Engines.RenPy;
using MToolSD.Core.Engines.Unity;
using MToolSD.Core.Inject;
using MToolSD.Core.Memory;
using MToolSD.Core.Translate;

namespace MToolSD.Core;

/// <summary>Unity IL2CPP 執行中遇到的新文字怎麼處理。</summary>
public enum LiveMode
{
    /// <summary>只收集，不呼叫 API（事後批次翻譯）</summary>
    Capture,
    /// <summary>每句即時翻譯</summary>
    Live,
}

/// <summary>
/// 一個由本工具啟動的遊戲。持有行程、CDP 連線、Unity 翻譯端點與記憶體後端。
/// 專案條目的修改都在 lock(project.Entries) 內進行。
/// </summary>
public sealed class GameSession : IAsyncDisposable
{
    public Project Project { get; }
    public Process Process { get; }
    /// <summary>MV/MZ 遊戲內代理（mtoolsd/agent.js）</summary>
    public AgentClient? JsAgent { get; private set; }
    public UnityTranslationServer? TranslationServer { get; private set; }
    public IMemoryBackend? Memory { get; private set; }

    /// <summary>新文字的處理方式；遊戲執行中也可以切換，下一句起生效</summary>
    public LiveMode Mode { get; set; }

    public bool IsRunning
    {
        get { try { return !Process.HasExited; } catch { return false; } }
    }

    /// <summary>專案條目有變更（擷取到新文字、即時翻譯完成），App 端可做延遲存檔</summary>
    public event Action? ProjectChanged;
    public event Action<string>? Message;
    public event Action? Exited;

    private GameSession(Project project, Process process)
    {
        Project = project;
        Process = process;
        process.EnableRaisingEvents = true;
        process.Exited += async (_, _) =>
        {
            Exited?.Invoke();
            await DisposeAsync();
        };
    }

    public static bool IsNwjs(Project p) => p.Engine.IsRpgMakerMvMz;

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static Process Start(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
        };
        return Process.Start(psi) ?? throw new InvalidOperationException("無法啟動遊戲");
    }

    public static async Task<(GameSession Session, LaunchResult Result)> LaunchAsync(
        Project project, AppSettings settings, Func<ITranslator> translatorFactory, LiveMode liveMode, CancellationToken ct)
    {
        var exe = !string.IsNullOrEmpty(project.Engine.ExePath) && File.Exists(project.Engine.ExePath)
            ? project.Engine.ExePath
            : Detect.FindGameExe(project.GamePath) ?? throw new InvalidOperationException("找不到遊戲主程式，請重新選擇遊戲 exe");

        if (IsNwjs(project))
        {
            NwRuntime.Install(project, settings.FontFamily);
            int dictCount;
            lock (project.Entries) dictCount = NwRuntime.WriteDictionary(project);
            var agentDir = NwRuntime.AgentDir(project);
            try { File.Delete(Path.Combine(agentDir, "agent.json")); } catch { /* ignore */ }

            var session = new GameSession(project, Start(exe, ""));
            var agent = new AgentClient(agentDir, "RPG Maker MV/MZ");
            session.JsAgent = agent;
            session.Memory = new RpgMakerMemory(agent);

            var deadline = DateTime.UtcNow.AddSeconds(45);
            string? error = null;
            while (DateTime.UtcNow < deadline && session.IsRunning)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(agentDir, "agent.json")))
                {
                    try
                    {
                        // 代理比掛鉤早起來（MZ 要等 main.js 載入類別），等到掛鉤就緒
                        var count = (await session.EvalAsync("(function(){var t=window.__MToolsd;return t?t.count():-1;})()", ct, 5))?.GetValue<int>() ?? -1;
                        if (count >= 0)
                            return (session, new LaunchResult(session.Process.Id, true, $"已注入翻譯掛鉤，字典 {count} 條（共 {dictCount} 條譯文）"));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }
                }
                await Task.Delay(500, ct);
            }
            return (session, new LaunchResult(session.Process.Id, false, session.IsRunning
                ? "遊戲已啟動，但沒有偵測到注入腳本" + (error != null ? "：" + error : "（index.html 被改過或遊戲沒有 Node？）")
                : "遊戲在注入完成前就結束了"));
        }

        if (project.Engine.IsUnityFamily && project.Engine.Unity != null)
        {
            UnityRuntime.Install(project);
            UnityRuntime.ApplyTranslations(project);
            var il2cpp = UnityRuntime.IsIl2Cpp(project);
            var logBefore = UnityRuntime.LogTime(project.GamePath);
            // 舊的 agent.json 會讓連線誤判，啟動前刪掉
            try { File.Delete(Path.Combine(UnityRuntime.AgentDir(project), "agent.json")); } catch { /* ignore */ }

            GameSession? sessionRef = null;
            UnityTranslationServer? server = null;
            if (il2cpp)
            {
                server = new UnityTranslationServer((text, token) =>
                    sessionRef == null ? Task.FromResult(text) : sessionRef.HandleLiveTextAsync(text, sessionRef.Mode, translatorFactory, token));
                Directory.CreateDirectory(UnityRuntime.TmpDir(project.GamePath));
                File.WriteAllText(Path.Combine(UnityRuntime.TmpDir(project.GamePath), "server.txt"), server.Url);
                UnityRuntime.WriteXUnityConfig(project, server.Port);
            }

            var session = new GameSession(project, Start(exe, "")) { Mode = liveMode };
            sessionRef = session;
            session.TranslationServer = server;
            session.Memory = new AgentClient(UnityRuntime.AgentDir(project), "Unity");

            // 等外掛起來：Mono 看 log 裡的 ready；IL2CPP 第一次要產生 interop，等久一點
            var needle = il2cpp ? "XUnity.AutoTranslator" : "[MToolSD] ready";
            var deadline = DateTime.UtcNow.AddSeconds(il2cpp ? 120 : 45);
            var injected = false;
            var note = "";
            while (DateTime.UtcNow < deadline && session.IsRunning)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(Path.Combine(UnityRuntime.AgentDir(project), "agent.json"))) { injected = true; break; }
                if (UnityRuntime.LogTime(project.GamePath) > logBefore)
                {
                    if (UnityRuntime.LogContains(project.GamePath, needle)) { injected = true; break; }
                    if (UnityRuntime.LogContains(project.GamePath, "Chainloader startup failed") || UnityRuntime.LogContains(project.GamePath, "Fatal error"))
                    {
                        note = "BepInEx 初始化失敗，請看 BepInEx/LogOutput.log";
                        break;
                    }
                }
                await Task.Delay(800, ct);
            }
            var msg = injected
                ? (il2cpp ? "已啟動並載入 IL2CPP 外掛（XUnity + TMP）。" : "已啟動並載入 Unity 外掛。") + "玩到新文字後按「匯入擷取」，修改頁可直接讀寫遊戲資料。"
                : note.Length > 0 ? note
                : il2cpp ? "遊戲已啟動，但還沒確認外掛載入。第一次啟動 BepInEx 6 要產生 interop，可能需要 1–2 分鐘。"
                : "遊戲已啟動，但還沒確認外掛載入。可查看 BepInEx/LogOutput.log。";
            return (session, new LaunchResult(session.Process.Id, injected, msg));
        }

        if (project.Engine.Id == "renpy")
        {
            RenpyRuntime.Install(project);
            try { File.Delete(Path.Combine(RenpyRuntime.DataDir(project), "agent.json")); } catch { /* ignore */ }
            var session = new GameSession(project, Start(exe, ""));
            session.Memory = new AgentClient(RenpyRuntime.DataDir(project), "Ren'Py");
            var deadline = DateTime.UtcNow.AddSeconds(60);
            var ready = false;
            while (DateTime.UtcNow < deadline && session.IsRunning)
            {
                if (File.Exists(Path.Combine(RenpyRuntime.DataDir(project), "agent.json"))) { ready = true; break; }
                await Task.Delay(700, ct);
            }
            return (session, new LaunchResult(session.Process.Id, ready, ready
                ? "已啟動並載入 Ren'Py 執行期腳本：譯文即時套用（2 秒內熱載入），沒翻到的文字會被收集，修改頁可讀寫 store 變數。"
                : "遊戲已啟動，但還沒確認腳本載入（第一次需要編譯 .rpy，可能要多等一下）。"));
        }

        var plain = new GameSession(project, Start(exe, ""));
        return (plain, new LaunchResult(plain.Process.Id, false,
            $"{project.Engine.Name} 已啟動。此引擎沒有執行期注入，請用「匯出」把譯文寫回遊戲檔案。"));
    }

    private async Task<JsonNode?> EvalAsync(string code, CancellationToken ct, int timeoutSec = 20)
    {
        if (JsAgent == null) throw new InvalidOperationException("遊戲沒有透過本工具啟動");
        return await JsAgent.CallAsync("eval", new JsonObject { ["code"] = code }, ct, timeoutSec);
    }

    /// <summary>把最新譯文送進遊戲（MV/MZ 重讀 dict.json；Unity / Ren'Py 寫檔讓外掛熱載入）。</summary>
    public async Task<string> ReinjectAsync(CancellationToken ct)
    {
        if (JsAgent != null)
        {
            lock (Project.Entries) NwRuntime.WriteDictionary(Project);
            var n = (await EvalAsync(RpgMakerScripts.Reload, ct))?.GetValue<int>() ?? -1;
            if (n < 0) throw new InvalidOperationException("掛鉤還沒就緒（遊戲還在載入？）請稍後再試");
            return $"已更新遊戲內字典：{n} 條";
        }
        if (Project.Engine.Id == "renpy")
        {
            int r;
            lock (Project.Entries) r = RenpyRuntime.ApplyTranslations(Project);
            return $"已寫入 {r} 條譯文，遊戲會在 2 秒內熱載入（目前畫面上的句子要到下一句才會換）。";
        }
        if (Project.Engine.Unity != null)
        {
            int n;
            lock (Project.Entries) n = UnityRuntime.ApplyTranslations(Project);
            return UnityRuntime.IsIl2Cpp(Project)
                ? $"已寫入 {n} 條譯文；TMP 外掛會熱載入，XUnity 部分按 ALT+R 或重啟遊戲。"
                : $"已套用 {n} 條譯文，外掛會在 2 秒內熱載入。";
        }
        throw new InvalidOperationException("此引擎不支援執行期更新");
    }

    /// <summary>重新掛上 MV/MZ 掛鉤（一般不需要：F5 重新整理時 agent.js 會自己重跑）。</summary>
    public async Task<string> RehookAsync(AppSettings settings, CancellationToken ct)
    {
        await EvalAsync(RpgMakerScripts.Hook(settings.FontFamily), ct);
        return await ReinjectAsync(ct);
    }

    // ───────────── 即時翻譯（IL2CPP：XUnity / TMP 外掛打進來的每一句）─────────────

    private static readonly System.Text.RegularExpressions.Regex NumberRun = new(@"\d+(?:\.\d+)?", System.Text.RegularExpressions.RegexOptions.Compiled);
    private readonly SemaphoreSlim _apiSlots = new(4, 4);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<string>> _inflight = new();
    private Dictionary<string, TranslationEntry>? _templates; // 數字換成 # 的樣板 → 已翻譯條目

    private static string Template(string text) => NumberRun.Replace(text, "#");

    /// <summary>樣板條目的譯文裡數字順序和原文一致時，把新數字依序填進去；否則回 null（重新翻譯）</summary>
    private static string? FillNumbers(TranslationEntry known, string text)
    {
        var oldNums = NumberRun.Matches(known.Key).Select(m => m.Value).ToList();
        var trNums = NumberRun.Matches(known.Value).Select(m => m.Value).ToList();
        var newNums = NumberRun.Matches(text).Select(m => m.Value).ToList();
        if (newNums.Count != oldNums.Count || !trNums.SequenceEqual(oldNums)) return null;
        var i = 0;
        return NumberRun.Replace(known.Value, _ => newNums[i++]);
    }

    /// <summary>呼叫端已 lock(Project.Entries)</summary>
    private Dictionary<string, TranslationEntry> Templates()
    {
        if (_templates != null) return _templates;
        _templates = new Dictionary<string, TranslationEntry>();
        foreach (var e in Project.Entries)
            if (e.HasTranslation && NumberRun.IsMatch(e.Key)) _templates.TryAdd(Template(e.Key), e);
        return _templates;
    }

    private Task<string> HandleLiveTextAsync(string text, LiveMode mode, Func<ITranslator> translatorFactory, CancellationToken ct)
    {
        var template = Template(text);
        var numeric = template != text;
        TranslationEntry? existing;
        lock (Project.Entries)
        {
            existing = Project.Entries.FirstOrDefault(e => e.Key == text);
            if (existing is { HasTranslation: true }) return Task.FromResult(existing.Value);
            // 只差在數字（HUD、數值說明每幀都在變）：沿用同樣板的譯文，不再打 API
            if (numeric && Templates().TryGetValue(template, out var known) && FillNumbers(known, text) is { } filled)
                return Task.FromResult(filled);
        }
        if (!Protect.IsTranslatable(text)) return Task.FromResult(text);

        if (mode == LiveMode.Capture)
        {
            lock (Project.Entries)
            {
                // 數字變體只收第一句，避免專案被灌爆
                if (existing == null && (!numeric || !Project.Entries.Any(e => Template(e.Key) == template)))
                {
                    Project.Entries.Add(new TranslationEntry { Key = text, Where = "Unity IL2CPP" });
                    Message?.Invoke("擷取新文字：" + Shorten(text));
                    ProjectChanged?.Invoke();
                }
            }
            return Task.FromResult(text);
        }

        // 同一句（或同樣板）已在翻譯中：同句共用結果；數字變體直接先回原文，等樣板翻完後下一幀就會命中
        if (_inflight.TryGetValue(text, out var running)) return running;
        if (numeric && _inflight.ContainsKey("#" + template)) return Task.FromResult(text);

        var task = TranslateLiveAsync(text, translatorFactory, ct);
        _inflight[text] = task;
        if (numeric) _inflight["#" + template] = task;
        _ = task.ContinueWith(_ =>
        {
            _inflight.TryRemove(text, out Task<string>? _);
            if (numeric) _inflight.TryRemove("#" + template, out Task<string>? _);
        }, TaskScheduler.Default);
        return task;
    }

    private async Task<string> TranslateLiveAsync(string text, Func<ITranslator> translatorFactory, CancellationToken ct)
    {
        var masked = Protect.Mask(text);
        string translated;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15)); // 外掛端 20 秒逾時，要比它早結束
            await _apiSlots.WaitAsync(cts.Token);
            try
            {
                var res = await translatorFactory().TranslateAsync([masked.Masked],
                    new TranslateContext(Project.SourceLang, Project.TargetLang, Project.Glossary), cts.Token);
                translated = Protect.Restore(res.FirstOrDefault() ?? "", masked.Tokens);
            }
            finally { _apiSlots.Release(); }
        }
        catch (Exception ex)
        {
            Message?.Invoke("即時翻譯失敗：" + (ex is OperationCanceledException ? "逾時（翻譯服務太慢或被限流）" : ex.Message));
            return text;
        }
        if (string.IsNullOrWhiteSpace(translated)) return text;

        lock (Project.Entries)
        {
            var existing = Project.Entries.FirstOrDefault(e => e.Key == text);
            if (existing == null)
            {
                existing = new TranslationEntry { Key = text, Value = translated, Status = EntryStatus.Translated, Where = "Unity IL2CPP" };
                Project.Entries.Add(existing);
            }
            else { existing.Value = translated; existing.Status = EntryStatus.Translated; existing.Note = null; }
            if (NumberRun.IsMatch(text)) Templates()[Template(text)] = existing;
        }
        Message?.Invoke("已即時翻譯：" + Shorten(text) + " → " + Shorten(translated));
        ProjectChanged?.Invoke();
        return translated;
    }

    private static string Shorten(string s) => s.Length > 28 ? s[..28] + "…" : s;

    public void Kill()
    {
        try { if (!Process.HasExited) Process.Kill(true); } catch { /* ignore */ }
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        if (TranslationServer != null) await TranslationServer.DisposeAsync();
        (Memory as IDisposable)?.Dispose();
    }
}
