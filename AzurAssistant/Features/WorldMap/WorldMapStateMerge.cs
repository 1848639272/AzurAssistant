using System.Text.Json.Nodes;

namespace AzurAssistant.Features.WorldMap;

/// <summary>将独立地图状态实例相对载入快照的改动合入最新磁盘状态，避免旧实例覆盖并发新增点。</summary>
public static class WorldMapStateMerge
{
    public static JsonObject Merge(JsonObject baseline, JsonObject local, JsonObject remote)
    {
        if (JsonNode.DeepEquals(baseline, remote)) return local.DeepClone().AsObject();
        if (JsonNode.DeepEquals(baseline, local)) return remote.DeepClone().AsObject();
        var merged = MergeObjects(baseline, local, remote);
        // 旧快照可能早于该目标首次入队，普通集合合并会把迟到的加入当作新增。
        // 仅在快照之后发生捕获时沿用磁盘状态，也保留捕获之后用户主动恢复的追踪。
        if (remote["KiboResults"] is JsonObject captures)
        {
            var previous = baseline["KiboResults"] as JsonObject;
            foreach (var (key, result) in captures)
            {
                var split = key.IndexOf(':');
                if (split <= 0 || !WorldMapMarkerPoi.IsKiboMark(key[(split + 1)..]) || result is not JsonObject capture
                    || JsonNode.DeepEquals((previous?[key] as JsonObject)?["LastAt"], capture["LastAt"])) continue;
                PreserveCapturedTracking(merged, remote, key[..split], key[(split + 1)..]);
            }
        }
        return merged;
    }

    private static void PreserveCapturedTracking(JsonObject merged, JsonObject remote, string region, string marker)
    {
        bool Matches(string id) => id[(id.LastIndexOf(':') + 1)..] == marker;
        foreach (var field in new[] { "Tracked", "IndividualTracked", "TrackArrived" })
        {
            var current = (merged[field] as JsonObject)?[region] as JsonArray;
            var latest = (remote[field] as JsonObject)?[region] as JsonArray;
            var keep = latest?.Select(node => node!.GetValue<string>()).Where(Matches).ToArray() ?? [];
            if (current is not null)
                for (var i = current.Count - 1; i >= 0; i--)
                {
                    var id = current[i]!.GetValue<string>();
                    if (Matches(id) && !keep.Contains(id)) current.RemoveAt(i);
                }
            foreach (var id in keep)
            {
                var groups = (JsonObject)(merged[field] ??= new JsonObject());
                current ??= (JsonArray)(groups[region] ??= new JsonArray());
                if (!current.Any(node => node!.GetValue<string>() == id)) current.Add(id);
            }
        }
        if ((merged["TrackCooldowns"] as JsonObject)?[region] is JsonObject cooldowns)
        {
            var latest = (remote["TrackCooldowns"] as JsonObject)?[region] as JsonObject;
            foreach (var id in cooldowns.Select(p => p.Key).Where(Matches).ToArray())
                if (latest?[id] is null) cooldowns.Remove(id);
        }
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
