using System.Text.Json.Nodes;

namespace MToolSD.Core.Memory;

/// <summary>樹狀檢視的一個節點。路徑是 JSON 陣列（見 plugins/Shared/Inspector.cs）。</summary>
public sealed class MemoryNode
{
    public required string Name { get; init; }
    public required JsonArray Path { get; init; }
    /// <summary>value / object / list / dict / set / null / unityref</summary>
    public string Kind { get; init; } = "object";
    public string Type { get; init; } = "";
    public JsonNode? Value { get; init; }
    public bool Editable { get; init; }
    public int? Count { get; init; }
    public string[]? EnumNames { get; init; }

    public bool CanExpand => Kind is "object" or "list" or "dict" or "set";

    public string ValueText => Kind switch
    {
        "value" => Value is JsonValue v && v.TryGetValue<string>(out var str) ? str : Value?.ToJsonString() ?? "null",
        "null" => "null",
        "list" or "dict" or "set" => Count is { } n ? $"[{n}]" : "[…]",
        "unityref" => Value?.ToString() ?? "",
        _ => "",
    };
}

public sealed class MemoryRootGroup
{
    public required string Title { get; init; }
    public List<MemoryNode> Items { get; } = new();
}

public sealed record ApplyResult(int Changed, IReadOnlyList<string> Errors);

public sealed record FindHit(JsonArray Path, string Name, string Type, string Kind, JsonNode? Value);

/// <summary>
/// 記憶體後端：RPG Maker（CDP）與 Unity（遊戲內代理）都實作同一組操作，
/// UI 只需要一套「樹狀檢視 + JSON 編輯 + 搜尋」。
/// </summary>
public interface IMemoryBackend
{
    string Title { get; }
    Task<List<MemoryRootGroup>> RootsAsync(string? filter, CancellationToken ct);
    Task<List<MemoryNode>> ChildrenAsync(JsonArray path, CancellationToken ct);
    Task<JsonNode?> DumpAsync(JsonArray path, int depth, CancellationToken ct);
    Task<ApplyResult> ApplyAsync(JsonArray path, JsonNode? data, CancellationToken ct);
    Task SetAsync(JsonArray path, JsonNode? value, CancellationToken ct);
    Task<List<FindHit>> FindAsync(string query, bool byValue, CancellationToken ct);
}

public static class MemoryPath
{
    /// <summary>給人看的路徑：PlayerData.inventory[3].count</summary>
    public static string Display(JsonArray path)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var seg in path)
        {
            switch (seg)
            {
                case JsonObject o when o["static"] is { } s:
                    sb.Append(s.ToString().Split('.', '+').Last());
                    break;
                case JsonObject o when o["obj"] is { } t:
                    sb.Append(t.ToString().Split('.', '+').Last()).Append('#').Append(o["id"]);
                    break;
                case JsonObject o when o["js"] is { } js:
                    sb.Append(js.ToString());
                    break;
                case JsonObject o when o["i"] is { } i:
                    sb.Append('[').Append(i).Append(']');
                    break;
                case JsonObject o when o["k"] is { } k:
                    sb.Append('[').Append(Json.Quote(k.ToString())).Append(']');
                    break;
                default:
                    sb.Append('.').Append(seg?.ToString());
                    break;
            }
        }
        return sb.ToString();
    }

    public static JsonArray Append(JsonArray path, JsonNode? seg)
    {
        var copy = (JsonArray)path.DeepClone();
        copy.Add(seg?.DeepClone());
        return copy;
    }
}
