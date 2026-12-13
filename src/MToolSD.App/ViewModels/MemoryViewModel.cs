using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MToolSD.Core.Memory;

namespace MToolSD.App.ViewModels;

public partial class MemNodeVm : ObservableObject
{
    private readonly MemoryViewModel? _owner;
    private bool _loaded;

    public MemoryNode? Node { get; }
    public string Label { get; }
    public string Detail { get; }
    public bool IsGroup { get; }
    public bool IsPlaceholder { get; }
    public ObservableCollection<MemNodeVm> Children { get; } = new();

    [ObservableProperty] private bool _isExpanded;

    public MemNodeVm(MemoryViewModel owner, MemoryNode node)
    {
        _owner = owner;
        Node = node;
        Label = node.Name;
        var type = string.IsNullOrEmpty(node.Type) ? "" : ShortType(node.Type);
        Detail = node.Kind switch
        {
            "value" or "null" => $"= {Trim(node.ValueText)}",
            "list" or "dict" or "set" => $"{type} [{node.Count}]",
            "unityref" => $"→ {node.ValueText}",
            _ => node.Count is { } c ? $"{type} ({c})" : type,
        };
        if (node.CanExpand) Children.Add(Placeholder());
    }

    public MemNodeVm(string groupTitle, IEnumerable<MemNodeVm> items)
    {
        Label = groupTitle;
        IsGroup = true;
        Detail = "";
        foreach (var i in items) Children.Add(i);
        Detail = $"{Children.Count}";
        _loaded = true;
    }

    private MemNodeVm(string text)
    {
        Label = text;
        Detail = "";
        IsPlaceholder = true;
    }

    private static MemNodeVm Placeholder() => new("載入中…");

    private static string ShortType(string t)
    {
        var i = t.LastIndexOfAny(['.', '+']);
        return i >= 0 ? t[(i + 1)..] : t;
    }

    private static string Trim(string s) => s.Length > 60 ? s[..60] + "…" : s.Replace("\n", " ⏎ ");

    partial void OnIsExpandedChanged(bool value)
    {
        if (!value || _loaded || _owner == null || Node == null) return;
        _loaded = true;
        _ = _owner.LoadChildrenAsync(this);
    }
}

public sealed record FindHitVm(FindHit Hit)
{
    public string PathText => MemoryPath.Display(Hit.Path);
    public string ValueText => Hit.Value?.ToJsonString() ?? Hit.Kind;
}

public partial class MemoryViewModel(MainViewModel main) : ObservableObject
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
    };

    public ObservableCollection<MemNodeVm> Roots { get; } = new();
    public ObservableCollection<FindHitVm> FindResults { get; } = new();
    public static IReadOnlyList<string> FindModes { get; } = ["名稱", "數值"];

    [ObservableProperty] private MemNodeVm? _selectedNode;
    [ObservableProperty] private string _rootFilter = "";
    [ObservableProperty] private string _jsonText = "";
    [ObservableProperty] private string _pathText = "";
    [ObservableProperty] private decimal _depth = 3;
    [ObservableProperty] private string _valueText = "";
    [ObservableProperty] private string _findQuery = "";
    [ObservableProperty] private string _findMode = "名稱";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private FindHitVm? _selectedHit;

    private JsonArray? _currentPath;
    private JsonNode? _loadedJson;

    private IMemoryBackend? Backend => main.Session is { IsRunning: true } s ? s.Memory : null;

    public bool Connected => Backend != null;
    public bool IsValueSelected => SelectedNode?.Node is { Kind: "value" or "null" };
    public bool HasPath => _currentPath != null;
    public string Hint => main.Current == null ? "沒有開啟專案。"
        : main.Session is not { IsRunning: true } ? "請先到「遊戲」頁啟動遊戲（支援 RPG Maker MV/MZ、Unity、Ren'Py）。"
        : Backend == null ? "此引擎不支援記憶體修改。"
        : $"已連線：{Backend.Title}。展開左邊的物件，或用搜尋找數值（例如目前金錢）。";

    public void OnProjectChanged() => Reset();
    public void OnSessionChanged() => Reset();

    private void Reset()
    {
        Roots.Clear();
        FindResults.Clear();
        JsonText = "";
        PathText = "";
        _currentPath = null;
        _loadedJson = null;
        OnPropertyChanged(nameof(Connected));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(HasPath));
    }

    private async Task Guard(string message, Func<IMemoryBackend, Task> work)
    {
        var backend = Backend;
        if (backend == null) { main.Error(Hint); return; }
        Busy = true;
        main.Info(message);
        try { await work(backend); }
        catch (Exception ex) { main.Error(ex.Message); }
        finally { Busy = false; }
    }

    [RelayCommand]
    private Task LoadRoots() => Guard("讀取物件清單…", async b =>
    {
        var groups = await b.RootsAsync(RootFilter, CancellationToken.None);
        Roots.Clear();
        foreach (var g in groups)
        {
            if (g.Items.Count == 0) continue;
            var group = new MemNodeVm($"{g.Title}", g.Items.Select(n => new MemNodeVm(this, n)));
            Roots.Add(group);
        }
        if (Roots.Count > 0) Roots[0].IsExpanded = true;
        main.Info($"找到 {groups.Sum(g => g.Items.Count)} 個根物件");
    });

    public async Task LoadChildrenAsync(MemNodeVm vm)
    {
        var backend = Backend;
        if (backend == null || vm.Node == null) return;
        try
        {
            var children = await backend.ChildrenAsync(vm.Node.Path, CancellationToken.None);
            vm.Children.Clear();
            foreach (var c in children) vm.Children.Add(new MemNodeVm(this, c));
        }
        catch (Exception ex)
        {
            vm.Children.Clear();
            main.Error(ex.Message);
        }
    }

    partial void OnSelectedNodeChanged(MemNodeVm? value)
    {
        OnPropertyChanged(nameof(IsValueSelected));
        if (value?.Node == null) return;
        _currentPath = value.Node.Path;
        PathText = MemoryPath.Display(value.Node.Path);
        OnPropertyChanged(nameof(HasPath));
        if (value.Node.Kind is "value" or "null")
        {
            ValueText = value.Node.ValueText;
            JsonText = value.Node.Value?.ToJsonString(Pretty) ?? "null";
            _loadedJson = value.Node.Value?.DeepClone();
        }
        else _ = Dump();
    }

    partial void OnSelectedHitChanged(FindHitVm? value)
    {
        if (value == null) return;
        _currentPath = value.Hit.Path;
        PathText = value.PathText;
        OnPropertyChanged(nameof(HasPath));
        if (value.Hit.Kind == "value")
        {
            ValueText = value.Hit.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.Hit.Value?.ToJsonString() ?? "";
            JsonText = value.Hit.Value?.ToJsonString(Pretty) ?? "null";
            _loadedJson = value.Hit.Value?.DeepClone();
        }
        else _ = Dump();
    }

    [RelayCommand]
    private Task Dump() => Guard("讀取中…", async b =>
    {
        if (_currentPath == null) return;
        var data = await b.DumpAsync(_currentPath, Math.Clamp((int)Depth, 1, 10), CancellationToken.None);
        _loadedJson = data?.DeepClone();
        JsonText = data?.ToJsonString(Pretty) ?? "null";
        main.Info($"已讀取 {PathText}（深度 {Depth}）。修改 JSON 後按「寫回遊戲」，只會寫入有變動的值。");
    });

    [RelayCommand]
    private Task Apply() => Guard("寫回遊戲…", async b =>
    {
        if (_currentPath == null) return;
        JsonNode? edited;
        try { edited = JsonNode.Parse(JsonText); }
        catch (JsonException ex) { main.Error("JSON 格式錯誤：" + ex.Message); return; }
        var res = await b.ApplyAsync(_currentPath, edited, CancellationToken.None);
        if (res.Errors.Count > 0)
            main.Error($"寫入 {res.Changed} 個值；{res.Errors.Count} 個失敗：{string.Join("；", res.Errors.Take(3))}");
        else main.Info(res.Changed == 0 ? "沒有變動的值" : $"已寫入 {res.Changed} 個值");
        if (res.Changed > 0) await RefreshAfterWrite(b);
    });

    private async Task RefreshAfterWrite(IMemoryBackend b)
    {
        if (_currentPath == null) return;
        try
        {
            var data = await b.DumpAsync(_currentPath, Math.Clamp((int)Depth, 1, 10), CancellationToken.None);
            _loadedJson = data?.DeepClone();
            JsonText = data?.ToJsonString(Pretty) ?? "null";
        }
        catch { /* 值是葉節點時 dump 也可以；失敗就保留編輯內容 */ }
    }

    [RelayCommand]
    private Task SetValue() => Guard("寫入…", async b =>
    {
        if (_currentPath == null) return;
        JsonNode? value;
        var text = ValueText.Trim();
        // 數字、true/false、null 照 JSON 解析，其他當字串
        try { value = text.Length > 0 && (char.IsDigit(text[0]) || text[0] == '-' || text is "true" or "false" or "null") ? JsonNode.Parse(text) : JsonValue.Create(ValueText); }
        catch { value = JsonValue.Create(ValueText); }
        await b.SetAsync(_currentPath, value, CancellationToken.None);
        main.Info($"已設定 {PathText} = {ValueText}");
    });

    [RelayCommand]
    private Task Find() => Guard("搜尋中…", async b =>
    {
        if (FindQuery.Trim().Length == 0) return;
        var hits = await b.FindAsync(FindQuery.Trim(), FindMode == "數值", CancellationToken.None);
        FindResults.Clear();
        foreach (var h in hits) FindResults.Add(new FindHitVm(h));
        main.Info(hits.Count == 0 ? "沒有找到" : $"找到 {hits.Count} 筆（點一下載入）。數值搜尋小技巧：數值改變後再搜一次新的值，交集就是目標。");
    });

    [RelayCommand]
    private void FormatJson()
    {
        try { JsonText = JsonNode.Parse(JsonText)?.ToJsonString(Pretty) ?? "null"; }
        catch (JsonException ex) { main.Error("JSON 格式錯誤：" + ex.Message); }
    }

    [RelayCommand]
    private void RevertJson() => JsonText = _loadedJson?.ToJsonString(Pretty) ?? "";
}
