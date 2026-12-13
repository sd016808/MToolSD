using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MToolSD.Core.Memory;

/// <summary>
/// 連到遊戲內的 MToolSD 代理（Unity 外掛 / Ren'Py 腳本開的 127.0.0.1 TCP）。
/// 協定：一行一個 JSON；請求帶 id/token/op，回應 {id, ok, result|error}。
/// </summary>
public sealed class AgentClient : IMemoryBackend, IDisposable
{
    private readonly string _agentFile;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TcpClient? _tcp;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private string _token = "";
    private long _seq;

    public string Title { get; }

    public AgentClient(string agentDir, string title)
    {
        _agentFile = Path.Combine(agentDir, "agent.json");
        Title = title;
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_tcp is { Connected: true }) return;
        Close();
        if (!File.Exists(_agentFile))
            throw new InvalidOperationException("遊戲內代理沒有啟動：請先從本工具啟動遊戲並等它載入完成");
        var info = JsonNode.Parse(File.ReadAllText(_agentFile));
        var port = info?["port"]?.GetValue<int>() ?? 0;
        var pid = info?["pid"]?.GetValue<int>() ?? 0;
        _token = info?["token"]?.ToString() ?? "";
        if (pid > 0 && !ProcessAlive(pid))
            throw new InvalidOperationException($"遊戲沒有在執行（agent.json 是上次留下的，pid {pid}）。請先啟動遊戲。");

        var tcp = new TcpClient { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try { await tcp.ConnectAsync("127.0.0.1", port, cts.Token); }
        catch (Exception ex) { tcp.Dispose(); throw new InvalidOperationException("連不上遊戲內代理：" + ex.Message); }
        var stream = tcp.GetStream();
        _tcp = tcp;
        _reader = new StreamReader(stream, new UTF8Encoding(false));
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    }

    private static bool ProcessAlive(int pid)
    {
        System.Diagnostics.Process proc;
        try { proc = System.Diagnostics.Process.GetProcessById(pid); }
        catch (ArgumentException) { return false; } // 沒有這個行程
        try { return !proc.HasExited; }
        catch { return true; } // 沙箱化的行程（新版 NW.js 渲染行程）打不開 handle，但它確實存在

    }

    public async Task<JsonNode?> CallAsync(string op, JsonObject? args, CancellationToken ct, int timeoutSec = 30)
    {
        await _lock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await EnsureConnectedAsync(ct);
                var id = Interlocked.Increment(ref _seq);
                var req = args?.DeepClone().AsObject() ?? new JsonObject();
                req["id"] = id;
                req["token"] = _token;
                req["op"] = op;
                try
                {
                    await _writer!.WriteLineAsync(req.ToJsonString(Json.Compact).AsMemory(), ct);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                    var line = await _reader!.ReadLineAsync(cts.Token) ?? throw new IOException("連線已關閉");
                    var res = JsonNode.Parse(line);
                    if (res?["ok"]?.GetValue<bool>() == true) return res["result"];
                    throw new InvalidOperationException(res?["error"]?.ToString() ?? "遊戲內代理回傳錯誤");
                }
                catch (IOException) when (attempt == 0)
                {
                    Close(); // 遊戲重開過：重新讀 agent.json 再試一次
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Close();
            throw new TimeoutException("遊戲沒有回應（可能在讀取畫面或被暫停）");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<MemoryRootGroup>> RootsAsync(string? filter, CancellationToken ct)
    {
        var res = await CallAsync("roots", new JsonObject { ["filter"] = filter ?? "" }, ct, 60);
        var groups = new List<MemoryRootGroup>();
        if (res?["groups"] is JsonArray generic)
        {
            foreach (var g in generic)
            {
                var group = new MemoryRootGroup { Title = g!["title"]?.ToString() ?? "" };
                foreach (var it in g["items"]?.AsArray() ?? new JsonArray())
                    group.Items.Add(new MemoryNode
                    {
                        Name = it!["name"]?.ToString() ?? "",
                        Path = it["path"]!.AsArray().DeepClone().AsArray(),
                        Kind = it["kind"]?.ToString() ?? "object",
                        Value = it["value"]?.DeepClone(),
                        Editable = it["editable"]?.GetValue<bool>() ?? false,
                        Count = it["count"]?.GetValue<int>(),
                    });
                groups.Add(group);
            }
            return groups;
        }

        var singletons = new MemoryRootGroup { Title = "單例／管理器" };
        foreach (var t in res?["singletons"]?.AsArray() ?? new JsonArray())
            singletons.Items.Add(StaticNode(t!));
        var scene = new MemoryRootGroup { Title = "場景物件（MonoBehaviour / ScriptableObject）" };
        foreach (var g in res?["scene"]?.AsArray() ?? new JsonArray())
        {
            var type = g!["type"]!.ToString();
            foreach (var inst in g["instances"]?.AsArray() ?? new JsonArray())
            {
                var name = inst!["name"]?.ToString() ?? "";
                scene.Items.Add(new MemoryNode
                {
                    Name = $"{ShortType(type)}  「{name}」",
                    Type = type,
                    Path = new JsonArray(new JsonObject { ["obj"] = type, ["id"] = inst["id"]!.DeepClone() }),
                });
            }
        }
        var statics = new MemoryRootGroup { Title = "靜態欄位" };
        foreach (var t in res?["statics"]?.AsArray() ?? new JsonArray())
            statics.Items.Add(StaticNode(t!));

        groups.Add(singletons);
        groups.Add(scene);
        groups.Add(statics);
        return groups;
    }

    private static MemoryNode StaticNode(JsonNode t)
    {
        var type = t["type"]!.ToString();
        return new MemoryNode
        {
            Name = ShortType(type),
            Type = type,
            Path = new JsonArray(new JsonObject { ["static"] = type }),
            Count = t["members"]?.GetValue<int>(),
        };
    }

    private static string ShortType(string full)
    {
        var name = full.Split('.').Last();
        return name.Replace('+', '.');
    }

    public async Task<List<MemoryNode>> ChildrenAsync(JsonArray path, CancellationToken ct)
    {
        var res = await CallAsync("children", new JsonObject { ["path"] = path.DeepClone() }, ct);
        var list = new List<MemoryNode>();
        foreach (var n in res?.AsArray() ?? new JsonArray())
        {
            var seg = n!["seg"];
            list.Add(new MemoryNode
            {
                Name = n["name"]?.ToString() ?? "",
                Path = seg != null ? MemoryPath.Append(path, seg) : path,
                Kind = n["kind"]?.ToString() ?? "object",
                Type = n["type"]?.ToString() ?? "",
                Value = n["value"]?.DeepClone(),
                Editable = n["editable"]?.GetValue<bool>() ?? false,
                Count = n["count"]?.GetValue<int>(),
                EnumNames = n["enum"]?.AsArray().Select(x => x!.ToString()).ToArray(),
            });
        }
        return list;
    }

    public Task<JsonNode?> DumpAsync(JsonArray path, int depth, CancellationToken ct) =>
        CallAsync("dump", new JsonObject { ["path"] = path.DeepClone(), ["depth"] = depth }, ct, 60);

    public async Task<ApplyResult> ApplyAsync(JsonArray path, JsonNode? data, CancellationToken ct)
    {
        var res = await CallAsync("apply", new JsonObject { ["path"] = path.DeepClone(), ["data"] = data?.DeepClone() }, ct, 60);
        return new ApplyResult(res?["changed"]?.GetValue<int>() ?? 0,
            res?["errors"]?.AsArray().Select(e => e!.ToString()).ToList() ?? new List<string>());
    }

    public Task SetAsync(JsonArray path, JsonNode? value, CancellationToken ct) =>
        CallAsync("set", new JsonObject { ["path"] = path.DeepClone(), ["value"] = value?.DeepClone() }, ct);

    public async Task<List<FindHit>> FindAsync(string query, bool byValue, CancellationToken ct)
    {
        var res = await CallAsync("find", new JsonObject { ["query"] = query, ["mode"] = byValue ? "value" : "name", ["depth"] = 5, ["max"] = 300 }, ct, 60);
        return (res?.AsArray() ?? new JsonArray()).Select(h => new FindHit(
            h!["path"]!.AsArray(), h["name"]?.ToString() ?? "", h["type"]?.ToString() ?? "", h["kind"]?.ToString() ?? "", h["value"]?.DeepClone())).ToList();
    }

    private void Close()
    {
        try { _tcp?.Dispose(); } catch { /* ignore */ }
        _tcp = null;
        _reader = null;
        _writer = null;
    }

    public void Dispose() => Close();
}
