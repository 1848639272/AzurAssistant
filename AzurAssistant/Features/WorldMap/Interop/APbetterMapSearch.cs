namespace AzurAssistant.Features.WorldMap;

// APbetterMap 兼容行为与来源见 THIRD_PARTY.md。坐标原点位于左上角。
public static partial class WorldMapSearch
{
    public const string NormalWildLabel = "普通生物";
    public const string CatchableLabel = "可捕捉奇波";

    public static IReadOnlyList<string> SpeciesNames(WorldMapPoi point)
    {
        if (point.CategoryLabel is NormalWildLabel or CatchableLabel)
        {
            var parts = point.Name.Split("、，,／/".ToCharArray(),
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0) return parts.Distinct(StringComparer.Ordinal).ToArray();
        }
        return [point.Name];
    }

    public static List<WorldMapPoi> MergeSameSpot(IEnumerable<WorldMapPoi> points)
    {
        // 坐标按十分之一画布单位分组，筛选后保留输入顺序。
        static (string, double, double) Spot(WorldMapPoi p) =>
            (p.Name, Math.Round(10 * p.X), Math.Round(10 * p.Y));

        var result = points.ToList();
        var preferred = result.Where(p => p.CategoryLabel == CatchableLabel).Select(Spot).ToHashSet();
        result.RemoveAll(p => p.CategoryLabel == NormalWildLabel && preferred.Contains(Spot(p)));
        return result;
    }

    public static string Direction(double dx, double dy)
    {
        if (dx == 0 && dy == 0) return "当前位置";
        return (int)Math.Round(Math.Atan2(dy, dx) * 4 / Math.PI) switch
        {
            0 => "东", 1 => "东南", 2 => "南", 3 => "西南",
            -1 => "东北", -2 => "北", -3 => "西北", _ => "西"
        };
    }
}
