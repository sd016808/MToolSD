using System.Collections.Concurrent;

namespace MToolSD.Core;

/// <summary>
/// 設定、專案與全域翻譯記憶的存放處。
/// 免安裝：exe 旁邊有 MToolSD_Data/ 就用它；否則用 %APPDATA%/MToolSD。
/// </summary>
public sealed class Store
{
    private const string SettingsFile = "settings.json";
    private const string MemoryFile = "memory.json";

    private readonly string _projectsDir;
    private readonly string _memoryPath;
    private readonly ConcurrentDictionary<string, Project> _projects = new();
    private readonly object _memoryGate = new();
    private Dictionary<string, string> _memory;
    private bool _memoryDirty;
    private DateTime _lastMemorySave = DateTime.MinValue;

    public string DataDir { get; }
    public AppSettings Settings { get; private set; }

    public Store(string dataDir)
    {
        DataDir = dataDir;
        _projectsDir = Path.Combine(dataDir, "projects");
        _memoryPath = Path.Combine(dataDir, MemoryFile);
        Directory.CreateDirectory(_projectsDir);

        Settings = Merge(Json.ReadFile<AppSettings>(Path.Combine(dataDir, SettingsFile)) ?? new AppSettings());
        SaveSettings();
        _memory = Json.ReadFile<Dictionary<string, string>>(_memoryPath) ?? new();

        foreach (var dir in Directory.EnumerateDirectories(_projectsDir))
        {
            if (Path.GetFileName(dir).StartsWith('_')) continue;
            var p = Json.ReadFile<Project>(Path.Combine(dir, "project.json"));
            if (p != null && !string.IsNullOrEmpty(p.Id)) _projects[p.Id] = p;
        }
        RemoveDuplicates();
    }

    public static string NormalizePath(string path)
    {
        try { path = Path.GetFullPath(path); } catch { /* 保留原字串 */ }
        return path.TrimEnd('\\', '/').ToLowerInvariant();
    }

    public Project? FindByPath(string gameDir)
    {
        var key = NormalizePath(gameDir);
        return _projects.Values.FirstOrDefault(p => NormalizePath(p.GamePath) == key);
    }

    /// <summary>同一個遊戲資料夾只留一個專案（譯文最多者），其餘移到 projects/_duplicates/ 備份</summary>
    private void RemoveDuplicates()
    {
        foreach (var group in _projects.Values.GroupBy(p => NormalizePath(p.GamePath)).Where(g => g.Count() > 1).ToList())
        {
            var keep = group.OrderByDescending(p => p.TranslatedCount).ThenByDescending(p => p.Entries.Count).ThenByDescending(p => p.UpdatedAt).First();
            foreach (var dup in group.Where(p => p != keep))
            {
                _projects.TryRemove(dup.Id, out _);
                var src = Path.Combine(_projectsDir, dup.Id);
                var dst = Path.Combine(_projectsDir, "_duplicates", dup.Id);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    if (Directory.Exists(dst)) Directory.Delete(dst, true);
                    Directory.Move(src, dst);
                }
                catch { /* 搬不動就只是不顯示 */ }
            }
        }
    }

    public static string DefaultDataDir()
    {
        var exeDir = AppContext.BaseDirectory;
        var portable = Environment.GetEnvironmentVariable("MTOOLSD_PORTABLE_DIR");
        if (!string.IsNullOrEmpty(portable)) return Path.Combine(portable, "MToolSD_Data");
        var local = Path.Combine(exeDir, "MToolSD_Data");
        if (Directory.Exists(local)) return local;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MToolSD");
    }

    private static AppSettings Merge(AppSettings s)
    {
        var known = new HashSet<string>(s.Providers.Select(p => p.Id));
        foreach (var def in Languages.DefaultProviders())
            if (!known.Contains(def.Id)) s.Providers.Add(def);
        // 舊版把 Claude 設成 OpenAI 相容端點；改走官方 SDK
        var claude = s.Providers.FirstOrDefault(p => p.Id == "claude");
        if (claude != null && claude.Kind == "openai") claude.Kind = "claude";
        if (s.Providers.All(p => p.Id != s.ActiveProviderId)) s.ActiveProviderId = s.Providers[0].Id;
        s.Concurrency = Math.Clamp(s.Concurrency, 1, 16);
        s.BatchSize = Math.Clamp(s.BatchSize, 1, 500);
        return s;
    }

    public void SaveSettings()
    {
        Settings = Merge(Settings);
        Json.WriteFileAtomic(Path.Combine(DataDir, SettingsFile), Settings);
    }

    public ProviderConfig ActiveProvider() =>
        Settings.Providers.FirstOrDefault(p => p.Id == Settings.ActiveProviderId) ?? Settings.Providers[0];

    // ------------------------------------------------------------ projects

    public IReadOnlyList<Project> Projects => _projects.Values.OrderByDescending(p => p.UpdatedAt).ToList();

    public Project GetProject(string id) =>
        _projects.TryGetValue(id, out var p) ? p : throw new InvalidOperationException($"找不到專案：{id}");

    public Project CreateProject(EngineInfo engine, List<TranslationEntry> entries, Dictionary<string, string> meta)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var project = new Project
        {
            Id = Guid.NewGuid().ToString(),
            Name = Path.GetFileName(engine.GameDir.TrimEnd('\\', '/')),
            GamePath = engine.GameDir,
            Engine = engine,
            SourceLang = Settings.SourceLang,
            TargetLang = Settings.TargetLang,
            Entries = entries,
            CreatedAt = now,
            UpdatedAt = now,
            Meta = meta,
        };
        _projects[project.Id] = project;
        SaveProject(project);
        return project;
    }

    private readonly object _saveGate = new();

    public void SaveProject(Project project)
    {
        lock (_saveGate)
        {
            project.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _projects[project.Id] = project;
            Json.WriteFileAtomic(Path.Combine(_projectsDir, project.Id, "project.json"), project);
        }
    }

    public void DeleteProject(string id)
    {
        _projects.TryRemove(id, out _);
        var dir = Path.Combine(_projectsDir, id);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    // ------------------------------------------------------------ translation memory

    private static string MemoryKey(string src, string dst, string text) => $"{src}|{dst}|{text}";

    public string? MemoryGet(string src, string dst, string text)
    {
        if (!Settings.UseMemory) return null;
        lock (_memoryGate) return _memory.TryGetValue(MemoryKey(src, dst, text), out var v) ? v : null;
    }

    public void MemorySet(string src, string dst, string text, string value)
    {
        if (!Settings.UseMemory || string.IsNullOrEmpty(value)) return;
        lock (_memoryGate)
        {
            _memory[MemoryKey(src, dst, text)] = value;
            _memoryDirty = true;
            if ((DateTime.UtcNow - _lastMemorySave).TotalSeconds > 3) FlushMemoryLocked();
        }
    }

    public void FlushMemory()
    {
        lock (_memoryGate) FlushMemoryLocked();
    }

    private void FlushMemoryLocked()
    {
        if (!_memoryDirty) return;
        _memoryDirty = false;
        _lastMemorySave = DateTime.UtcNow;
        Json.WriteFileAtomic(_memoryPath, _memory);
    }
}
