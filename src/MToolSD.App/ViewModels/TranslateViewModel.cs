using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MToolSD.Core;
using MToolSD.Core.Translate;

namespace MToolSD.App.ViewModels;

/// <summary>表格的一列（包住 TranslationEntry，讓編輯與翻譯結果能即時反映）。</summary>
public partial class EntryRow(TranslationEntry entry, int index) : ObservableObject
{
    public TranslationEntry Entry { get; } = entry;
    public int Index { get; } = index;
    public string Key => Entry.Key;
    public string Where => Entry.Where ?? "";
    public string KeyPreview => Entry.Key.Replace("\r", "").Replace("\n", " ⏎ ");

    public string Value
    {
        get => Entry.Value;
        set
        {
            if (value == Entry.Value) return;
            Entry.Value = value ?? "";
            if (Entry.Value.Trim().Length > 0 && Entry.Status is EntryStatus.Pending or EntryStatus.Failed) Entry.Status = EntryStatus.Translated;
            else if (Entry.Value.Trim().Length == 0 && Entry.Status == EntryStatus.Translated) Entry.Status = EntryStatus.Pending;
            Entry.Note = null;
            Changed?.Invoke();
            Refresh();
        }
    }

    public string ValuePreview => Entry.Value.Replace("\r", "").Replace("\n", " ⏎ ");

    public string StatusText => Entry.Status switch
    {
        EntryStatus.Translated => "已翻",
        EntryStatus.Locked => "鎖定",
        EntryStatus.Skipped => "略過",
        EntryStatus.Failed => "失敗",
        _ => "未翻",
    };

    public bool IsDone => EntryStatus.IsDone(Entry.Status);
    public bool IsFailed => Entry.Status == EntryStatus.Failed;
    public bool IsLocked => Entry.Status == EntryStatus.Locked;
    public string Note => Entry.Note ?? "";

    public static event Action? Changed;

    public void Refresh()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ValuePreview));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsDone));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(Note));
    }
}

public partial class TranslateViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly TranslationPipeline _pipeline = new();
    private List<EntryRow> _all = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _filterTimer;

    public static IReadOnlyList<string> Filters { get; } = ["全部", "未翻譯", "已翻譯", "失敗", "鎖定", "略過"];

    [ObservableProperty] private IReadOnlyList<EntryRow> _rows = [];
    [ObservableProperty] private EntryRow? _selected;
    [ObservableProperty] private string _filter = "全部";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _searchInTranslation = true;
    [ObservableProperty] private bool _running;
    [ObservableProperty] private ProviderConfig? _provider;
    [ObservableProperty] private string _editValue = "";

    public List<EntryRow> SelectedRows { get; } = new();
    public IReadOnlyList<ProviderConfig> Providers => _main.Store.Settings.Providers.Where(p => p.Enabled).ToList();

    public bool HasProject => _main.Current != null;
    public string Summary
    {
        get
        {
            if (_main.Current == null) return "沒有開啟專案";
            int done = 0, failed = 0, pending = 0;
            foreach (var r in _all)
            {
                if (r.IsDone) done++;
                else if (r.IsFailed) failed++;
                else if (r.Entry.Status == EntryStatus.Pending) pending++;
            }
            return $"共 {_all.Count} 條 · 已翻 {done} · 未翻 {pending}" + (failed > 0 ? $" · 失敗 {failed}" : "") + $" · 顯示 {Rows.Count}";
        }
    }

    public TranslateViewModel(MainViewModel main)
    {
        _main = main;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshVisible(); };
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _filterTimer.Tick += (_, _) => { _filterTimer.Stop(); ApplyFilter(); };
        _provider = Providers.FirstOrDefault(p => p.Id == main.Store.Settings.ActiveProviderId) ?? Providers.FirstOrDefault();
        EntryRow.Changed += () => _main.SaveSoon();
    }

    public void OnProjectChanged()
    {
        StopIfRunning();
        Reload();
        OnPropertyChanged(nameof(HasProject));
    }

    public void ReloadProviders()
    {
        var id = Provider?.Id ?? _main.Store.Settings.ActiveProviderId;
        OnPropertyChanged(nameof(Providers));
        Provider = Providers.FirstOrDefault(p => p.Id == id) ?? Providers.FirstOrDefault();
    }

    partial void OnProviderChanged(ProviderConfig? value)
    {
        if (value == null || _main.Store.Settings.ActiveProviderId == value.Id) return;
        _main.Store.Settings.ActiveProviderId = value.Id;
        _main.Store.SaveSettings();
    }

    public void Reload()
    {
        var p = _main.Current;
        if (p == null) { _all = new(); ApplyFilter(); return; }
        lock (p.Entries) _all = p.Entries.Select((e, i) => new EntryRow(e, i + 1)).ToList();
        ApplyFilter();
    }

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnSearchChanged(string value) { _filterTimer.Stop(); _filterTimer.Start(); }
    partial void OnSearchInTranslationChanged(bool value) => ApplyFilter();

    partial void OnSelectedChanged(EntryRow? value)
    {
        _editValue = value?.Value ?? "";
        OnPropertyChanged(nameof(EditValue));
    }

    private void ApplyFilter()
    {
        IEnumerable<EntryRow> q = _all;
        q = Filter switch
        {
            "未翻譯" => q.Where(r => r.Entry.Status == EntryStatus.Pending),
            "已翻譯" => q.Where(r => r.Entry.Status == EntryStatus.Translated),
            "失敗" => q.Where(r => r.IsFailed),
            "鎖定" => q.Where(r => r.IsLocked),
            "略過" => q.Where(r => r.Entry.Status == EntryStatus.Skipped),
            _ => q,
        };
        var s = Search.Trim();
        if (s.Length > 0)
            q = q.Where(r => r.Key.Contains(s, StringComparison.OrdinalIgnoreCase)
                             || (SearchInTranslation && r.Entry.Value.Contains(s, StringComparison.OrdinalIgnoreCase))
                             || r.Where.Contains(s, StringComparison.OrdinalIgnoreCase));
        Rows = q.ToList();
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>背景翻譯或執行期擷取改了條目時：合併刷新（新條目重新載入）。</summary>
    public void RefreshSoon()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private void RefreshVisible()
    {
        var p = _main.Current;
        if (p == null) return;
        int count;
        lock (p.Entries) count = p.Entries.Count;
        if (count != _all.Count) { Reload(); return; }
        foreach (var r in _all) r.Refresh();
        OnPropertyChanged(nameof(Summary));
    }

    // ───────────── 翻譯 ─────────────

    private async Task RunPipeline(TranslateOptions options)
    {
        var project = _main.Current;
        if (project == null || Provider == null) { _main.Error("請先選擇翻譯服務（設定頁）"); return; }
        ITranslator translator;
        try { translator = Translators.Create(Provider); }
        catch (Exception ex) { _main.Error(ex.Message); return; }

        Running = true;
        _main.SetProgress(0, 0, $"使用「{Provider.Name}」翻譯中…");
        var lastError = "";
        await Task.Run(() => _pipeline.RunAsync(project, _main.Store, translator, options,
            e => Dispatcher.UIThread.Post(() =>
            {
                switch (e.Phase)
                {
                    case ProgressPhase.Translating:
                        _main.SetProgress(e.Done, e.Total, e.Message ?? $"翻譯中 {e.Done}/{e.Total}");
                        RefreshSoon();
                        break;
                    case ProgressPhase.Done:
                        _main.EndProgress(e.Message ?? "翻譯完成");
                        break;
                    case ProgressPhase.Stopped:
                        _main.EndProgress(e.Message ?? "已停止");
                        break;
                    case ProgressPhase.Error:
                        lastError = e.Message ?? "翻譯失敗";
                        _main.EndProgress(lastError, true);
                        break;
                }
            }),
            () => Dispatcher.UIThread.Post(_main.SaveNow)));
        Running = false;
        _main.SaveNow();
        _main.Store.FlushMemory();
        RefreshVisible();
        _main.Game.RefreshInfo();
        if (lastError.Length == 0 && _main.Session is { IsRunning: true } s)
        {
            try { _main.Info(await s.ReinjectAsync(CancellationToken.None)); } catch { /* 遊戲可能剛關 */ }
        }
    }

    [RelayCommand]
    private Task TranslatePending() => RunPipeline(new TranslateOptions(OnlyPending: true));

    [RelayCommand]
    private Task TranslateSelected()
    {
        if (SelectedRows.Count == 0) { _main.Error("請先在表格選取要翻譯的條目"); return Task.CompletedTask; }
        return RunPipeline(new TranslateOptions(OnlyPending: false, Only: SelectedRows.Select(r => r.Entry).ToList()));
    }

    [RelayCommand]
    private async Task RetranslateAll()
    {
        if (!await Dialogs.ConfirmAsync("全部重翻", "會重新翻譯所有條目（鎖定的除外），覆蓋現有譯文。確定？", "全部重翻", true)) return;
        await RunPipeline(new TranslateOptions(OnlyPending: false));
    }

    [RelayCommand]
    private void Stop() => _pipeline.Stop();

    public void StopIfRunning()
    {
        if (_pipeline.IsRunning) _pipeline.Stop();
    }

    // ───────────── 編輯 ─────────────

    [RelayCommand]
    private void SaveEdit()
    {
        if (Selected == null) return;
        Selected.Value = EditValue;
        _main.SaveSoon();
        OnPropertyChanged(nameof(Summary));
    }

    [RelayCommand]
    private void CopyOriginal()
    {
        if (Selected == null) return;
        EditValue = Selected.Key;
    }

    private void SetStatus(string status, bool clearValue = false)
    {
        var rows = SelectedRows.Count > 0 ? SelectedRows.ToList() : Selected != null ? [Selected] : [];
        if (rows.Count == 0) return;
        lock (_main.Current!.Entries)
            foreach (var r in rows)
            {
                if (clearValue) r.Entry.Value = "";
                r.Entry.Status = status == EntryStatus.Translated && r.Entry.Value.Trim().Length == 0 ? EntryStatus.Pending : status;
                r.Refresh();
            }
        _main.SaveSoon();
        OnPropertyChanged(nameof(Summary));
        _main.Info($"已更新 {rows.Count} 條");
    }

    [RelayCommand] private void Lock() => SetStatus(EntryStatus.Locked);
    [RelayCommand] private void Unlock() => SetStatus(EntryStatus.Translated);
    [RelayCommand] private void Skip() => SetStatus(EntryStatus.Skipped);
    [RelayCommand] private void ClearTranslation() => SetStatus(EntryStatus.Pending, clearValue: true);

    [RelayCommand]
    private async Task EditGlossary()
    {
        var p = _main.Current;
        if (p == null) return;
        var text = string.Join("\n", p.Glossary.Select(g => (g.Enabled ? "" : "# ") + $"{g.Source}={g.Target}"));
        var result = await Dialogs.EditTextAsync("詞彙表",
            "一行一條「原文=譯文」；行首加 # 可暫時停用。翻譯時會要求翻譯服務照這些詞翻（人名、專有名詞特別有用）。", text);
        if (result == null) return;
        var list = new List<GlossaryItem>();
        foreach (var raw in result.Split('\n'))
        {
            var line = raw.Trim();
            var enabled = !line.StartsWith('#');
            line = line.TrimStart('#', ' ');
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            list.Add(new GlossaryItem { Source = line[..eq].Trim(), Target = line[(eq + 1)..].Trim(), Enabled = enabled });
        }
        p.Glossary = list;
        _main.SaveNow();
        _main.Info($"詞彙表已儲存（{list.Count} 條）");
    }

    [RelayCommand]
    private async Task ApplyToGame()
    {
        if (_main.Session is not { IsRunning: true } s) { _main.Error("遊戲沒有在執行；請到「遊戲」頁啟動"); return; }
        _main.SaveNow();
        try { _main.Info(await s.ReinjectAsync(CancellationToken.None)); }
        catch (Exception ex) { _main.Error(ex.Message); }
    }
}
