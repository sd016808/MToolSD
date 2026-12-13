using System.Text.Json.Nodes;
using MToolSD.Core.Inject;

namespace MToolSD.Core.Memory;

/// <summary>RPG Maker MV/MZ：透過遊戲內代理（mtoolsd/agent.js）在頁面執行 JS 物件檢視器。</summary>
public sealed class RpgMakerMemory(AgentClient agent) : IMemoryBackend, IDisposable
{
    public string Title => "RPG Maker MV/MZ";

    private async Task<JsonNode?> CallAsync(string op, JsonObject args, CancellationToken ct, int timeoutMs = 20000)
    {
        var code = RpgMakerScripts.MemCall(op, args.ToJsonString(Json.Compact));
        return await agent.CallAsync("eval", new JsonObject { ["code"] = code }, ct, timeoutMs / 1000);
    }

    public async Task<List<MemoryRootGroup>> RootsAsync(string? filter, CancellationToken ct)
    {
        var res = await CallAsync("roots", new JsonObject { ["filter"] = filter ?? "" }, ct);
        var groups = new List<MemoryRootGroup>();
        foreach (var (key, title) in new[] { ("game", "遊戲狀態（$game…）"), ("data", "資料庫（$data…）"), ("other", "其他") })
        {
            var g = new MemoryRootGroup { Title = title };
            foreach (var e in res?[key]?.AsArray() ?? new JsonArray())
            {
                var name = e!["type"]!.ToString();
                g.Items.Add(new MemoryNode
                {
                    Name = name,
                    Type = name,
                    Path = new JsonArray(new JsonObject { ["js"] = name }),
                    Count = e["members"]?.GetValue<int>(),
                });
            }
            groups.Add(g);
        }
        return groups;
    }

    public async Task<List<MemoryNode>> ChildrenAsync(JsonArray path, CancellationToken ct)
    {
        var res = await CallAsync("children", new JsonObject { ["path"] = path.DeepClone() }, ct);
        return (res?.AsArray() ?? new JsonArray()).Select(n => new MemoryNode
        {
            Name = n!["name"]?.ToString() ?? "",
            Path = MemoryPath.Append(path, n["seg"]),
            Kind = n["kind"]?.ToString() ?? "object",
            Type = n["type"]?.ToString() ?? "",
            Value = n["value"]?.DeepClone(),
            Editable = n["editable"]?.GetValue<bool>() ?? false,
            Count = n["count"]?.GetValue<int>(),
        }).ToList();
    }

    public Task<JsonNode?> DumpAsync(JsonArray path, int depth, CancellationToken ct) =>
        CallAsync("dump", new JsonObject { ["path"] = path.DeepClone(), ["depth"] = depth }, ct, 60000);

    public async Task<ApplyResult> ApplyAsync(JsonArray path, JsonNode? data, CancellationToken ct)
    {
        var res = await CallAsync("apply", new JsonObject { ["path"] = path.DeepClone(), ["data"] = data?.DeepClone() }, ct);
        return new ApplyResult(res?["changed"]?.GetValue<int>() ?? 0,
            res?["errors"]?.AsArray().Select(e => e!.ToString()).ToList() ?? new List<string>());
    }

    public Task SetAsync(JsonArray path, JsonNode? value, CancellationToken ct) =>
        CallAsync("set", new JsonObject { ["path"] = path.DeepClone(), ["value"] = value?.DeepClone() }, ct);

    public async Task<List<FindHit>> FindAsync(string query, bool byValue, CancellationToken ct)
    {
        var res = await CallAsync("find", new JsonObject { ["query"] = query, ["mode"] = byValue ? "value" : "name", ["depth"] = 6, ["max"] = 300 }, ct, 30000);
        return (res?.AsArray() ?? new JsonArray()).Select(h => new FindHit(
            h!["path"]!.AsArray(), h["name"]?.ToString() ?? "", h["type"]?.ToString() ?? "", h["kind"]?.ToString() ?? "", h["value"]?.DeepClone())).ToList();
    }

    public void Dispose() => agent.Dispose();
}
