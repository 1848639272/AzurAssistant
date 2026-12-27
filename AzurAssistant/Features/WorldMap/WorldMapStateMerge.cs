using System.Text.Json.Nodes;

namespace AzurAssistant.Features.WorldMap;

/// <summary>将独立地图状态实例相对载入快照的改动合入最新磁盘状态，避免旧实例覆盖并发新增点。</summary>
public static class WorldMapStateMerge
{
    public static JsonObject Merge(JsonObject baseline, JsonObject local, JsonObject remote)
    {
        if (JsonNode.DeepEquals(baseline, remote)) return local.DeepClone().AsObject();
        if (JsonNode.DeepEquals(baseline, local)) return remote.DeepClone().AsObject();
        return MergeObjects(baseline, local, remote);
    }

    private static JsonObject MergeObjects(JsonObject baseline, JsonObject local, JsonObject remote)
    {
        var result = new JsonObject();
        foreach (var key in remote.Select(p => p.Key).Concat(local.Select(p => p.Key)).Distinct(StringComparer.Ordinal))
        {
            var hasBaseline = baseline.TryGetPropertyValue(key, out var before);
            var hasLocal = local.TryGetPropertyValue(key, out var mine);
            var hasRemote = remote.TryGetPropertyValue(key, out var theirs);
            var (present, value) = MergeValue(hasBaseline, before, hasLocal, mine, hasRemote, theirs);
            if (present) result[key] = value;
        }
        return result;
    }

    private static (bool Present, JsonNode? Value) MergeValue(
        bool hasBaseline, JsonNode? baseline, bool hasLocal, JsonNode? local, bool hasRemote, JsonNode? remote)
    {
        if (Same(hasBaseline, baseline, hasLocal, local)) return (hasRemote, remote?.DeepClone());
        if (Same(hasBaseline, baseline, hasRemote, remote)
            || Same(hasLocal, local, hasRemote, remote)) return (hasLocal, local?.DeepClone());

        if ((!hasBaseline || baseline is JsonObject) && (!hasLocal || local is JsonObject)
            && (!hasRemote || remote is JsonObject))
        {
            var merged = MergeObjects(baseline as JsonObject ?? new(), local as JsonObject ?? new(), remote as JsonObject ?? new());
            return (hasLocal || merged.Count > 0, merged);
        }

        if ((!hasBaseline || baseline is JsonArray) && (!hasLocal || local is JsonArray)
            && (!hasRemote || remote is JsonArray))
        {
            var before = baseline as JsonArray ?? new();
            var mine = local as JsonArray ?? new();
            var theirs = remote as JsonArray ?? new();
            var arrays = new[] { before, mine, theirs };
            JsonArray? merged = null;
            if (arrays.All(a => a.All(n => n is JsonValue v && v.TryGetValue<string>(out _))))
                merged = MergeStrings(before, mine, theirs);
            else if (arrays.All(HasUniqueIds))
                merged = MergeItems(before, mine, theirs);
            if (merged is not null) return (hasLocal || merged.Count > 0, merged);
        }

        // 标量、显式 null、类型改变及未知数组结构发生冲突时，本地改动优先。
        return (hasLocal, local?.DeepClone());
    }

    private static bool Same(bool hasLeft, JsonNode? left, bool hasRight, JsonNode? right) =>
        hasLeft == hasRight && JsonNode.DeepEquals(left, right);

    private static JsonArray MergeStrings(JsonArray baseline, JsonArray local, JsonArray remote)
    {
        var before = baseline.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var mine = local.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var removed = before.Except(mine).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new JsonArray();
        foreach (var node in remote.Concat(local.Where(n => !before.Contains(n!.GetValue<string>()))))
        {
            var id = node!.GetValue<string>();
            if (!removed.Contains(id) && seen.Add(id)) result.Add(id);
        }
        return result;
    }

    private static bool HasUniqueIds(JsonArray items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is not JsonObject obj || obj["id"] is not JsonValue idValue
                || !idValue.TryGetValue<string>(out var id) || string.IsNullOrEmpty(id) || !seen.Add(id)) return false;
        }
        return true;
    }

    private static JsonArray MergeItems(JsonArray baseline, JsonArray local, JsonArray remote)
    {
        static Dictionary<string, JsonObject> ById(JsonArray items) =>
            items.Cast<JsonObject>().ToDictionary(n => n["id"]!.GetValue<string>(), StringComparer.Ordinal);
        var before = ById(baseline);
        var mine = ById(local);
        var theirs = ById(remote);
        var result = new JsonArray();
        foreach (var id in theirs.Keys.Concat(mine.Keys).Distinct(StringComparer.Ordinal))
        {
            before.TryGetValue(id, out var original);
            mine.TryGetValue(id, out var own);
            theirs.TryGetValue(id, out var latest);
            if (JsonNode.DeepEquals(original, own))
            {
                if (latest is not null) result.Add(latest.DeepClone());
            }
            else if (own is not null)
            {
                // 本地删除整项时删除优先；本地修改与远端删除冲突时保留完整本地项，避免缺失 id 等必要字段。
                result.Add(original is not null && latest is not null
                    ? MergeObjects(original, own, latest)
                    : own.DeepClone());
            }
        }
        return result;
    }
}
