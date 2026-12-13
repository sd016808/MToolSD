using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MToolSD.Core;

namespace MToolSD.App.ViewModels;

/// <summary>整個應用程式共用的狀態：資料儲存、目前專案、遊戲連線、狀態列。</summary>
public partial class MainViewModel : ObservableObject
{
    public Store Store { get; }
    public GameViewModel Game { get; }
    public TranslateViewModel Translate { get; }
    public MemoryViewModel Memory { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private Project? _current;
    [ObservableProperty] private GameSession? _session;
    [ObservableProperty] private string _status = "就緒";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _progressVisible;
    [ObservableProperty] private bool _progressIndeterminate;
    [ObservableProperty] private int _selectedTab;

    private readonly DispatcherTimer _saveTimer;

    public MainViewModel()
    {
        Store = new Store(Store.DefaultDataDir());
        Game = new GameViewModel(this);
        Translate = new TranslateViewModel(this);
        Memory = new MemoryViewModel(this);
        Settings = new SettingsViewModel(this);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };

        Game.ReloadProjects();
        var last = Store.Settings.LastProjectId;
        if (last != null && Store.Projects.FirstOrDefault(p => p.Id == last) is { } p) Current = p;
        // 開發用：MTOOLSD_TAB=1 直接開某一頁
        if (int.TryParse(Environment.GetEnvironmentVariable("MTOOLSD_TAB"), out var tab)) SelectedTab = tab;
    }

    /// <summary>版本號來自 csproj 的 &lt;Version&gt;</summary>
    public static string Version { get; } =
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    public string Title => Current == null ? $"MToolSD v{Version}" : $"MToolSD v{Version} — {Current.Name}";

    public string SessionText => Session is { IsRunning: true } ? $"● 遊戲執行中（PID {Session.Process.Id}）" : "○ 遊戲未啟動";

    partial void OnCurrentChanged(Project? value)
    {
        OnPropertyChanged(nameof(Title));
        if (value != null)
        {
            Store.Settings.LastProjectId = value.Id;
            Store.SaveSettings();
        }
        Game.OnProjectChanged();
        Translate.OnProjectChanged();
        Memory.OnProjectChanged();
    }

    partial void OnSessionChanged(GameSession? oldValue, GameSession? newValue)
    {
        if (newValue != null)
        {
            newValue.Exited += () => Dispatcher.UIThread.Post(() =>
            {
                if (Session == newValue) Session = null;
                Info("遊戲已結束");
            });
            newValue.ProjectChanged += () => Dispatcher.UIThread.Post(() =>
            {
                SaveSoon();
                Translate.RefreshSoon();
            });
            newValue.Message += m => Dispatcher.UIThread.Post(() => Info(m));
        }
        OnPropertyChanged(nameof(SessionText));
        Game.OnSessionChanged();
        Memory.OnSessionChanged();
    }

    public void Info(string message)
    {
        Status = message;
        StatusIsError = false;
    }

    public void Error(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    public void SetProgress(int done, int total, string? message)
    {
        ProgressVisible = true;
        ProgressIndeterminate = total <= 0;
        Progress = total > 0 ? 100.0 * done / total : 0;
        if (message != null) Info(message);
    }

    public void EndProgress(string? message = null, bool error = false)
    {
        ProgressVisible = false;
        if (message != null)
        {
            if (error) Error(message);
            else Info(message);
        }
    }

    /// <summary>延遲存檔（頻繁變更時合併）</summary>
    public void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveNow()
    {
        if (Current == null) return;
        try
        {
            lock (Current.Entries) Store.SaveProject(Current);
        }
        catch (Exception ex) { Error("存檔失敗：" + ex.Message); }
    }

    /// <summary>在背景執行，錯誤顯示在狀態列。</summary>
    public async Task RunAsync(string startMessage, Func<Task> work)
    {
        SetProgress(0, 0, startMessage);
        try
        {
            await work();
            if (ProgressVisible) EndProgress();
        }
        catch (OperationCanceledException) { EndProgress("已取消"); }
        catch (Exception ex) { EndProgress(ex.Message, true); }
    }

    public void Shutdown()
    {
        Translate.StopIfRunning();
        SaveNow();
        Store.FlushMemory();
    }
}
