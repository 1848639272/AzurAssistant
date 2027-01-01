namespace AzurAssistant.Features.WorldMap;

/// <summary>搜索/追踪队列的归并条目：同图同名同分类的点位算一处「条目」。</summary>
public sealed record WorldMapSearchGroup(string Name, string CategoryLabel, IReadOnlyList<WorldMapPoi> Points)
{
    public int Count => Points.Count;
    public (string Name, string CategoryLabel) Key => (Name, CategoryLabel);
}

public static partial class WorldMapSearch
{
    /// <summary>搜索里是否显示：剧情/任务专用刷新点（isstory=1）不是常驻点位，不进入搜索结果。</summary>
    public static bool IsSearchable(WorldMapPoi point) => !point.Story;

    /// <summary>按「名字 + 分类」归并成条目，顺序沿用首次出现顺序；并列名字的怪会进入多个条目。</summary>
    public static List<WorldMapSearchGroup> Group(IEnumerable<WorldMapPoi> points)
    {
        var buckets = new Dictionary<(string, string), List<WorldMapPoi>>();
        var order = new List<(string, string)>();
        foreach (var point in MergeSameSpot(points))
            foreach (var name in SpeciesNames(point))
            {
                var key = (name, point.CategoryLabel);
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    buckets[key] = bucket = [];
                    order.Add(key);
                }
                bucket.Add(point);
            }
        return order.Select(key => new WorldMapSearchGroup(key.Item1, key.Item2, buckets[key])).ToList();
    }
}
