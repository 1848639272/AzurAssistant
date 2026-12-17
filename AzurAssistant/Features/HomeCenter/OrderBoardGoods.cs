namespace AzurAssistant.Features.HomeCenter;

/// <summary>订单看板可判定的禁用货物目录：界面选项与图标模板共用同一份清单。</summary>
public sealed record OrderBoardGood(string OrderType, string Name, string TemplateId);

internal static class OrderBoardGoods
{
    public const string Advanced = "高级";
    public const string Intermediate = "中级";
    public const string Normal = "普通";
    public const int ListVersion = 1;

    public static IReadOnlyList<OrderBoardGood> Choices { get; } =
    [
        new(Advanced, "铁艺花园雕塑", "order-forbidden-sculpture"),
    ];

    public static IReadOnlyList<OrderBoardGood> ForOrderType(string orderType) =>
        Choices.Where(good => string.Equals(good.OrderType, orderType, StringComparison.Ordinal)).ToArray();

    public static IReadOnlyList<OrderBoardGood> Configured(
        IReadOnlyDictionary<string, IReadOnlyList<string>> settings, string orderType)
    {
        if (!settings.TryGetValue(orderType, out var names) || names is null || names.Count == 0) return [];
        var result = new List<OrderBoardGood>();
        foreach (var good in ForOrderType(orderType))
        {
            if (names.Contains(good.Name, StringComparer.Ordinal)) result.Add(good);
        }
        return result;
    }

    public static string Describe(
        IReadOnlyDictionary<string, IReadOnlyList<string>> settings)
    {
        var parts = new List<string>();
        foreach (var (type, goods) in settings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (goods is null || goods.Count == 0) continue;
            parts.Add($"{type}：[{string.Join("、", goods)}]");
        }
        return parts.Count == 0 ? "无" : string.Join("；", parts);
    }
}
