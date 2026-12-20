using System.Collections.ObjectModel;
using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.Runtime;

/// <summary>
/// W993：一条龙磨坊配方顺序（全局一套，不按建筑分开；7 个配方 = 盐 + 6 个可自动加工配方）。
/// 顺序只决定「先造哪个」，不改禁用/上限/耗尽逻辑。
/// </summary>
internal static class MillProductionOrder
{
    /// <summary>默认顺序：与 HomeCraftCatalog 磨坊配方表一致（盐、金麦面粉、新月薯泥、玉米粉、狼椒粉、红茄酱、派派粉）。</summary>
    public static IReadOnlyList<string> DefaultRecipes { get; } =
    [
        "盐", "金麦面粉", "新月薯泥", "玉米粉", "狼椒粉", "红茄酱", "派派粉"
    ];

    public static IReadOnlyList<string> Default { get; } = Normalize(DefaultRecipes);

    /// <summary>
    /// 归一为固定 7 个配方的完整顺序：先按传入顺序保留认识的且去重，缺的按默认顺序补在后面；
    /// 未知名称忽略。返回值按顺序做值相等比较（设置快照幂等）。
    /// </summary>
    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? order)
    {
        var result = new List<string>(DefaultRecipes.Count);
        if (order is not null)
        {
            foreach (var raw in order)
            {
                if (raw is null) continue;
                var name = raw.Trim();
                if (!DefaultRecipes.Contains(name, StringComparer.Ordinal) || result.Contains(name, StringComparer.Ordinal)) continue;
                result.Add(name);
            }
        }
        foreach (var name in DefaultRecipes)
            if (!result.Contains(name, StringComparer.Ordinal)) result.Add(name);
        return new OrderSnapshot(result);
    }

    /// <summary>把 source 拖到 target 的前或后（before：插到 target 位置；after：插到 target 之后）。</summary>
    public static IReadOnlyList<string> Move(IReadOnlyList<string>? order, string source, string target, bool after)
    {
        var list = Normalize(order).ToList();
        if (source == target || !list.Contains(source) || !list.Contains(target)) return new OrderSnapshot(list);
        list.Remove(source);
        var targetIndex = list.IndexOf(target);
        list.Insert(targetIndex + (after ? 1 : 0), source);
        return new OrderSnapshot(list);
    }

    private sealed class OrderSnapshot : ReadOnlyCollection<string>, IEquatable<OrderSnapshot>
    {
        public OrderSnapshot(IEnumerable<string> values) : base(values.ToArray())
        {
        }

        public bool Equals(OrderSnapshot? other) => other is not null && this.SequenceEqual(other);
        public override bool Equals(object? obj) => obj is OrderSnapshot other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var name in this) hash.Add(name, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }
}
