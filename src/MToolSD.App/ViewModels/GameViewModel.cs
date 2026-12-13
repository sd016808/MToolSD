using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MToolSD.Core;
using MToolSD.Core.Engines.Unity;
using MToolSD.Core.Translate;

namespace MToolSD.App.ViewModels;

public sealed partial class ProjectItem(Project project) : ObservableObject
{
    public Project Project { get; } = project;
    public string Name => DisplayName(Project);
    public string Engine => Project.Engine.Unity != null ? $"{Project.Engine.Name} {Project.Engine.Unity.Mode.ToUpperInvariant()}" : Project.Engine.Name;
    public string Counts => $"{Project.TranslatedCount} / {Project.Entries.Count}";
    public string Path => Project.GamePath;
    /// <summary>沒有封面時顯示的字</summary>
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    [ObservableProperty] private Avalonia.Media.Imaging.Bitmap? _cover;
    public bool HasCover => Cover != null;
    partial void OnCoverChanged(Avalonia.Media.Imaging.Bitmap? value) => OnPropertyChanged(nameof(HasCover));

    /// <summary>資料夾叫 game / build / Game Data 這類名字時，改用 exe 名或上層資料夾名顯示</summary>
    public static string DisplayName(Project p)
    {
        var generic = new[] { "game", "build", "game data", "www", "data", "windows", "release" };
        if (!generic.Contains(p.Name.Trim().ToLowerInvariant())) return p.Name;
        return Covers.Keywords(p).FirstOrDefault(k => !generic.Contains(k.ToLowerInvariant())) ?? p.Name;
    }

    public void LoadCover(string? file)
    {
        if (file == null || !File.Exists(file)) { Cover = null; return; }
        try
        {
            // 讀進記憶體，不鎖檔（之後可覆蓋）
            using var ms = new MemoryStream(File.ReadAllBytes(file));
            Cover = new Avalonia.Media.Imaging.Bitmap(ms);
        }
        catch { Cover = null; }
    }
}

public partial class GameViewModel(MainViewModel main) : ObservableObject
{
    public ObservableCollection<ProjectItem> Projects { get; } = new();
    public IReadOnlyList<LanguageOption> LanguageOptions => Languages.All;

    [ObservableProperty] private ProjectItem? _selected;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _liveTranslate;
    [ObservableProperty] private string _aesKey = "";

    public Project? Current => main.Current;
    public bool HasProject => main.Current != null;
    public bool IsRunning => main.Session is { IsRunning: true };
    public bool CanLaunch => HasProject && !IsRunning && !Busy;
    public bool IsIl2Cpp => Current?.Engine.Unity?.Mode == "il2cpp";
    public bool IsUnreal => Current?.Engine.Id == "unreal";
    public bool SupportsCapture => Current != null && ProjectService.SupportsCapture(Current);
    public bool SupportsRuntime => Current != null && (Current.Engine.IsRpgMakerMvMz || Current.Engine.Unity != null || Current.Engine.Id == "renpy");
    public bool RuntimeInstalled => Current != null && ProjectService.HasRuntimeInstalled(Current);

    public string EngineText => Current == null ? "" : Current.Engine.Unity != null
        ? $"{Current.Engine.Name}（{Current.Engine.Unity.Mode.ToUpperInvariant()}{(Current.Engine.Unity.Version is { } v ? "，" + v : "")}）"
        : Current.Engine.Name;
    public string ExeText => Current?.Engine.ExePath ?? "";
    public string PathText => Current?.GamePath ?? "";
    public string CountText => Current == null ? "" : $"{Current.Entries.Count} 條，已翻譯 {Current.TranslatedCount}";
    public string RuntimeText => Current == null ? "" : ProjectService.RuntimeDescription(Current);
    public string WarningsText => Current?.GetMeta("warnings") ?? "";
    public bool HasWarnings => !string.IsNullOrWhiteSpace(WarningsText);

    public LanguageOption? SourceLang
    {
        get => Current == null ? null : Languages.Get(Current.SourceLang);
        set
        {
            if (Current == null || value == null || Current.SourceLang == value.Code) return;
            Current.SourceLang = value.Code;
            main.SaveSoon();
            OnPropertyChanged();
        }
    }

    public LanguageOption? TargetLang
    {
        get => Current == null ? null : Languages.Get(Current.TargetLang);
        set
        {
            if (Current == null || value == null || Current.TargetLang == value.Code) return;
            Current.TargetLang = value.Code;
            main.SaveSoon();
            OnPropertyChanged();
        }
    }

    public void ReloadProjects()
    {
        Projects.Clear();
        foreach (var p in main.Store.Projects)
        {
            var item = new ProjectItem(p);
            item.LoadCover(Covers.Cached(main.Store, p));
            Projects.Add(item);
        }
        _selected = Projects.FirstOrDefault(p => p.Project == main.Current);
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(CurrentCover));
        _ = FetchMissingCoversAsync();
    }

    private bool _fetchingCovers;

    /// <summary>背景上網補封面（一次一個；找不到的 7 天內不再查）</summary>
    private async Task FetchMissingCoversAsync()
    {
        if (_fetchingCovers) return;
        _fetchingCovers = true;
        try
        {
            foreach (var item in Projects.ToList())
            {
                if (item.HasCover || Covers.RecentlyMissed(main.Store, item.Project)) continue;
                string? file = null;
                try { file = await Task.Run(() => Covers.FetchAsync(main.Store, item.Project, CancellationToken.None)); }
                catch { /* 離線等：下次再試 */ }
                if (file != null) { item.LoadCover(file); if (item.Project == Current) OnPropertyChanged(nameof(CurrentCover)); }
            }
        }
        finally { _fetchingCovers = false; }
    }

    public Avalonia.Media.Imaging.Bitmap? CurrentCover => Projects.FirstOrDefault(p => p.Project == Current)?.Cover;
    public bool HasCurrentCover => CurrentCover != null;

    private ProjectItem? CurrentItem => Projects.FirstOrDefault(p => p.Project == Current);

    [RelayCommand]
    private async Task RefetchCover()
    {
        if (CurrentItem is not { } item) return;
        await main.RunAsync("搜尋封面…", async () =>
        {
            Covers.Remove(main.Store, item.Project);
            var file = await Task.Run(() => Covers.FetchAsync(main.Store, item.Project, CancellationToken.None));
            item.LoadCover(file);
            OnPropertyChanged(nameof(CurrentCover));
            OnPropertyChanged(nameof(HasCurrentCover));
            main.EndProgress(file != null ? "已找到封面" : "網路上找不到這款遊戲的封面，可以按「自訂封面」選一張圖片");
        });
    }

    [RelayCommand]
    private async Task CustomCover()
    {
        if (CurrentItem is not { } item) return;
        var file = await Dialogs.PickFileAsync("選擇封面圖片", ("圖片", new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp" }));
        if (file == null) return;
        try
        {
            Covers.SetCustom(main.Store, item.Project, file);
            item.LoadCover(Covers.Cached(main.Store, item.Project));
            OnPropertyChanged(nameof(CurrentCover));
            OnPropertyChanged(nameof(HasCurrentCover));
        }
        catch (Exception ex) { main.Error("設定封面失敗：" + ex.Message); }
    }

    partial void OnSelectedChanged(ProjectItem? value)
    {
        if (value != null && value.Project != main.Current) main.Current = value.Project;
    }

    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanLaunch));

    partial void OnAesKeyChanged(string value)
    {
        if (Current == null) return;
        if (string.IsNullOrWhiteSpace(value)) Current.Meta.Remove(ProjectService.AesKeyMeta);
        else Current.Meta[ProjectService.AesKeyMeta] = value.Trim();
        main.SaveSoon();
    }

    public void OnProjectChanged()
    {
        _selected = Projects.FirstOrDefault(p => p.Project == main.Current);
        _aesKey = Current?.GetMeta(ProjectService.AesKeyMeta) ?? "";
        _liveTranslate = Current?.GetMeta("liveTranslate") == "1";
        RefreshInfo();
    }

    public void OnSessionChanged() => RefreshInfo();

    public void RefreshInfo()
    {
        foreach (var name in new[]
                 {
                     nameof(Selected), nameof(Current), nameof(HasProject), nameof(IsRunning), nameof(CanLaunch), nameof(IsIl2Cpp), nameof(IsUnreal),
                     nameof(SupportsCapture), nameof(SupportsRuntime), nameof(RuntimeInstalled), nameof(EngineText), nameof(ExeText), nameof(PathText),
                     nameof(CountText), nameof(RuntimeText), nameof(WarningsText), nameof(HasWarnings), nameof(SourceLang), nameof(TargetLang),
                     nameof(AesKey), nameof(LiveTranslate), nameof(CurrentCover), nameof(HasCurrentCover),
                 })
            OnPropertyChanged(name);
    }

    partial void OnLiveTranslateChanged(bool value)
    {
        if (Current == null) return;
        Current.Meta["liveTranslate"] = value ? "1" : "0";
        main.SaveSoon();
        // 遊戲執行中切換：下一句起生效（XUnity 已看過的句子要重開遊戲才會再送來）
        if (main.Session is { IsRunning: true } s && s.Project == Current)
        {
            s.Mode = value ? LiveMode.Live : LiveMode.Capture;
            main.Info(value ? "已開啟即時翻譯：新出現的句子會自動翻譯。已擷取未翻的可到翻譯頁按「翻譯未翻」。" : "已關閉即時翻譯：只收集新文字。");
        }
    }

    [RelayCommand]
    private async Task OpenGame()
    {
        var path = await Dialogs.PickFileAsync("選擇遊戲主程式（.exe）", ("遊戲", ["*.exe"]), ("所有檔案", ["*"]));
        if (path == null) return;
        await CreateFrom(path);
    }

    [RelayCommand]
    private async Task OpenFolder()
    {
        var path = await Dialogs.PickFolderAsync("選擇遊戲資料夾");
        if (path == null) return;
        await CreateFrom(path);
    }

    private async Task CreateFrom(string path)
    {
        var existing = main.Store.Projects.FirstOrDefault(p =>
            string.Equals(Path.GetFullPath(p.GamePath).TrimEnd('\\'), Path.GetFullPath(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (existing != null && !await Dialogs.ConfirmAsync("已有專案", $"「{existing.Name}」已經有專案。\n\n要開啟現有專案（選「取消」），還是重新建立一個新專案？", "建立新專案"))
        {
            main.Current = existing;
            return;
        }
        Busy = true;
        await main.RunAsync("偵測引擎並擷取文字…", async () =>
        {
            var project = await Task.Run(() => ProjectService.Create(main.Store, path));
            ReloadProjects();
            main.Current = project;
            main.EndProgress($"已建立專案：{project.Engine.Name}，共 {project.Entries.Count} 條文字");
        });
        Busy = false;
    }

    [RelayCommand]
    private async Task Launch()
    {
        if (Current == null) return;
        var project = Current;
        Busy = true;
        main.SaveNow();
        await main.RunAsync("啟動遊戲中…", async () =>
        {
            var mode = LiveTranslate ? LiveMode.Live : LiveMode.Capture;
            var (session, result) = await GameSession.LaunchAsync(project, main.Store.Settings,
                () => Translators.Create(main.Store.ActiveProvider()), mode, CancellationToken.None);
            main.Session = session;
            main.EndProgress(result.Message, !result.Injected && SupportsRuntime);
        });
        Busy = false;
        RefreshInfo();
    }

    [RelayCommand]
    private void Stop()
    {
        main.Session?.Kill();
    }

    [RelayCommand]
    private async Task Reinject()
    {
        if (main.Session is not { IsRunning: true } s) { main.Error("遊戲沒有在執行"); return; }
        await main.RunAsync("套用譯文…", async () => main.EndProgress(await s.ReinjectAsync(CancellationToken.None)));
    }

    [RelayCommand]
    private async Task Rehook()
    {
        if (main.Session is not { IsRunning: true } s) { main.Error("遊戲沒有在執行"); return; }
        await main.RunAsync("重新注入…", async () => main.EndProgress(await s.RehookAsync(main.Store.Settings, CancellationToken.None)));
    }

    [RelayCommand]
    private async Task ImportCaptured()
    {
        if (Current == null) return;
        var project = Current;
        await main.RunAsync("匯入擷取文字…", async () =>
        {
            var r = await Task.Run(() => ProjectService.ImportCaptured(project));
            main.SaveNow();
            main.Translate.Reload();
            RefreshInfo();
            main.EndProgress($"擷取 {r.Total} 條：新增 {r.Added}、更新 {r.Updated}、已存在 {r.Unchanged}");
        });
    }

    [RelayCommand]
    private async Task Rescan()
    {
        if (Current == null) return;
        var project = Current;
        Busy = true;
        await main.RunAsync("重新擷取文字…", async () =>
        {
            var added = await Task.Run(() => ProjectService.Rescan(project));
            main.SaveNow();
            main.Translate.Reload();
            RefreshInfo();
            main.EndProgress($"重新擷取完成：新增 {added} 條，共 {project.Entries.Count} 條");
        });
        Busy = false;
    }

    [RelayCommand]
    private async Task DeepScan()
    {
        if (Current == null) return;
        if (!await Dialogs.ConfirmAsync("深度掃描", "對整個遊戲資料夾做通用文字掃描（近似擷取），可能混入雜訊。\n確定要執行嗎？")) return;
        var project = Current;
        Busy = true;
        await main.RunAsync("深度掃描中…", async () =>
        {
            var added = await Task.Run(() => ProjectService.DeepScan(project));
            main.SaveNow();
            main.Translate.Reload();
            RefreshInfo();
            main.EndProgress($"深度掃描完成：新增 {added} 條");
        });
        Busy = false;
    }

    [RelayCommand]
    private async Task ExportJson()
    {
        if (Current == null) return;
        var path = await Dialogs.SaveFileAsync("匯出譯文（ManualTransFile.json）", "ManualTransFile.json", Current.GamePath, ("JSON", ["*.json"]));
        if (path == null) return;
        var s = main.Store.Settings;
        var n = ProjectService.ExportJson(Current, path, s.ExportTranslatedOnly, s.MtoolMeta);
        main.Info($"已匯出 {n} 條到 {path}");
    }

    [RelayCommand]
    private async Task ImportJson()
    {
        if (Current == null) return;
        var path = await Dialogs.PickFileAsync("載入譯文", ("譯文檔", ["*.json", "*.txt", "*.trans"]), ("所有檔案", ["*"]));
        if (path == null) return;
        var project = Current;
        await main.RunAsync("載入譯文…", async () =>
        {
            var r = await Task.Run(() => ProjectService.ImportFile(project, path));
            main.SaveNow();
            main.Translate.Reload();
            RefreshInfo();
            main.EndProgress($"載入 {r.Total} 條：更新 {r.Updated}、新增 {r.Added}、未變更 {r.Unchanged}");
        });
    }

    [RelayCommand]
    private async Task UninstallRuntime()
    {
        if (Current == null) return;
        if (IsRunning) { main.Error("請先關閉遊戲"); return; }
        if (!await Dialogs.ConfirmAsync("移除執行環境", "會刪除本工具裝進遊戲資料夾的檔案（BepInEx / 外掛 / Ren'Py 腳本），遊戲原本的檔案不受影響。\n確定移除？", "移除", true)) return;
        try
        {
            ProjectService.UninstallRuntime(Current);
            main.Info("已移除執行環境");
        }
        catch (Exception ex) { main.Error(ex.Message); }
        RefreshInfo();
    }

    [RelayCommand]
    private async Task DeleteProject()
    {
        if (Current == null) return;
        if (!await Dialogs.ConfirmAsync("刪除專案", $"刪除專案「{Current.Name}」與它的所有譯文？\n（不會刪除遊戲本身）", "刪除", true)) return;
        if (IsRunning) main.Session?.Kill();
        main.Store.DeleteProject(Current.Id);
        main.Current = null;
        ReloadProjects();
        main.Info("已刪除專案");
    }

    [RelayCommand]
    private void OpenGameFolder()
    {
        if (Current == null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Current.GamePath}\"") { UseShellExecute = true }); }
        catch (Exception ex) { main.Error(ex.Message); }
    }

    [RelayCommand]
    private void ShowLog()
    {
        if (Current?.Engine.Unity == null) return;
        var tail = UnityRuntime.LogTail(Current.GamePath, 40);
        _ = Dialogs.InfoAsync("BepInEx 日誌（最後 40 行）", string.IsNullOrEmpty(tail) ? "（沒有日誌）" : tail);
    }
}
