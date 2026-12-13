namespace MToolSD.Core.Translate;

public sealed record TranslateOptions(bool OnlyPending = true, IReadOnlyCollection<TranslationEntry>? Only = null);

/// <summary>
/// 批次翻譯管線：
///  1. 先套全域翻譯記憶
///  2. 依「條數上限 + 字數上限」切批（長句不會塞爆單批）
///  3. 併發送出；整批失敗重試 2 次，再對半切，最後才逐條
///  4. 每 10 批存檔一次，可隨時停止
/// </summary>
public sealed class TranslationPipeline
{
    private CancellationTokenSource? _cts;
    private const int MaxCharsPerBatch = 6000;

    public bool IsRunning => _cts != null;

    public void Stop() => _cts?.Cancel();

    public async Task RunAsync(Project project, Store store, ITranslator translator, TranslateOptions options,
        Action<ProgressEvent> emit, Action checkpoint)
    {
        if (_cts != null) throw new InvalidOperationException("已有翻譯工作在進行中");
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        var settings = store.Settings;
        string src = project.SourceLang, dst = project.TargetLang;

        try
        {
            var only = options.Only != null ? new HashSet<TranslationEntry>(options.Only) : null;
            var candidates = new List<TranslationEntry>();
            foreach (var e in project.Entries)
            {
                if (only != null && !only.Contains(e)) continue;
                if (e.Status is EntryStatus.Locked or EntryStatus.Skipped) continue;
                if (!Protect.IsTranslatable(e.Key)) { e.Status = EntryStatus.Skipped; continue; }
                if (options.OnlyPending && EntryStatus.IsDone(e.Status) && e.Value.Trim().Length > 0) continue;
                candidates.Add(e);
            }

            var total = candidates.Count;
            var done = 0;
            emit(new(ProgressPhase.Translating, 0, total, "準備翻譯…", project.Id));

            // 「全部重翻」要覆蓋舊譯文，所以只有「翻未翻的」才用記憶
            var todo = new List<TranslationEntry>();
            foreach (var e in candidates)
            {
                var hit = options.OnlyPending ? store.MemoryGet(src, dst, e.Key) : null;
                if (!string.IsNullOrWhiteSpace(hit))
                {
                    e.Value = hit;
                    e.Status = EntryStatus.Translated;
                    e.Note = null;
                    done++;
                }
                else todo.Add(e);
            }
            emit(new(ProgressPhase.Translating, done, total, $"翻譯記憶命中 {done} 條", project.Id));

            var batches = MakeBatches(todo, Math.Max(1, settings.BatchSize));
            var ctx = new TranslateContext(src, dst, project.Glossary.ToList());
            var sinceSave = 0;
            var gate = new object();

            await Parallel.ForEachAsync(batches,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, settings.Concurrency), CancellationToken = ct },
                async (batch, token) =>
                {
                    var masked = batch.Select(e => Protect.Mask(e.Key)).ToList();
                    var (outputs, error) = await TranslateWithRetry(translator, masked.Select(m => m.Masked).ToList(), ctx, token);
                    lock (gate)
                    {
                        for (var i = 0; i < batch.Count; i++)
                        {
                            var e = batch[i];
                            var raw = outputs[i];
                            var value = string.IsNullOrWhiteSpace(raw) ? "" : Protect.Restore(raw, masked[i].Tokens);
                            if (value.Trim().Length == 0)
                            {
                                e.Status = EntryStatus.Failed;
                                e.Note = error ?? "沒有取得譯文";
                            }
                            else
                            {
                                e.Value = value;
                                e.Status = EntryStatus.Translated;
                                e.Note = null;
                                store.MemorySet(src, dst, e.Key, value);
                            }
                            done++;
                        }
                        emit(new(ProgressPhase.Translating, done, total, null, project.Id));
                        if (++sinceSave >= 10) { sinceSave = 0; checkpoint(); }
                    }
                });

            checkpoint();
            store.FlushMemory();
            var failed = candidates.Count(e => e.Status == EntryStatus.Failed);
            emit(new(ProgressPhase.Done, done, total, failed > 0 ? $"完成，{failed} 條失敗（可再按一次只重翻失敗的）" : "翻譯完成", project.Id));
        }
        catch (OperationCanceledException)
        {
            checkpoint();
            store.FlushMemory();
            emit(new(ProgressPhase.Stopped, 0, 0, "已停止", project.Id));
        }
        catch (Exception ex)
        {
            checkpoint();
            store.FlushMemory();
            emit(new(ProgressPhase.Error, 0, 0, ex.Message, project.Id));
        }
        finally
        {
            _cts = null;
            cts.Dispose();
        }
    }

    private static List<List<TranslationEntry>> MakeBatches(List<TranslationEntry> entries, int maxCount)
    {
        var batches = new List<List<TranslationEntry>>();
        var current = new List<TranslationEntry>();
        var chars = 0;
        foreach (var e in entries)
        {
            if (current.Count > 0 && (current.Count >= maxCount || chars + e.Key.Length > MaxCharsPerBatch))
            {
                batches.Add(current);
                current = new List<TranslationEntry>();
                chars = 0;
            }
            current.Add(e);
            chars += e.Key.Length;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    /// <summary>金鑰錯誤、沒有權限、沒設定模型：重試也沒用，直接停</summary>
    private static bool IsFatal(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }) return true;
        if (ex is InvalidOperationException && ex.Message.Contains("尚未設定")) return true;
        var name = ex.GetType().Name;
        return name.Contains("Unauthorized") || name.Contains("Authentication") || name.Contains("PermissionDenied");
    }

    private static async Task<(string[] Outputs, string? Error)> TranslateWithRetry(
        ITranslator translator, List<string> texts, TranslateContext ctx, CancellationToken ct)
    {
        string? error = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var r = await translator.TranslateAsync(texts, ctx, ct);
                // 整批有一半以上空白，視為失敗重試
                if (r.Count(string.IsNullOrWhiteSpace) * 2 <= r.Length) return (r, null);
                error = "多數條目沒有回傳譯文";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsFatal(ex))
            {
                throw new InvalidOperationException("翻譯來源拒絕連線（金鑰或權限錯誤）：" + ex.Message, ex);
            }
            catch (Exception ex) { error = ex.Message; }
            await Task.Delay(800 * (attempt + 1), ct);
        }
        if (texts.Count == 1) return (new[] { "" }, error);

        // 整批失敗就對半切
        var mid = texts.Count / 2;
        var left = await TranslateWithRetry(translator, texts.GetRange(0, mid), ctx, ct);
        var right = await TranslateWithRetry(translator, texts.GetRange(mid, texts.Count - mid), ctx, ct);
        return (left.Outputs.Concat(right.Outputs).ToArray(), left.Error ?? right.Error ?? error);
    }
}
