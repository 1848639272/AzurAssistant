using System.Collections.ObjectModel;

namespace AzurAssistant.Runtime;

/// <summary>订单看板设置的取值约束与不可变快照，保证设置比较和旧文件缺省值稳定。</summary>
internal static class HomeOrderPreferences
{
    public const int DefaultMinAmount = 260000;
    public const string AdvancedOrderType = "高级";
    public const string DefaultForbiddenGood = "铁艺花园雕塑";
    public static readonly IReadOnlyList<int> MinAmounts = [50000, 160000, 260000];

    public static int Threshold(int value) => value is 50000 or 160000 or 260000 ? value : DefaultMinAmount;

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Goods(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? values)
    {
        if (values is GoodsSnapshot snapshot) return snapshot;
        if (values is null)
            return new GoodsSnapshot(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                [AdvancedOrderType] = [DefaultForbiddenGood],
            });
        return new GoodsSnapshot(values);
    }

    private sealed class GoodsSnapshot : ReadOnlyDictionary<string, IReadOnlyList<string>>
    {
        public GoodsSnapshot(IReadOnlyDictionary<string, IReadOnlyList<string>> values)
            : base(Normalize(values)) { }

        private static SortedDictionary<string, IReadOnlyList<string>> Normalize(
            IReadOnlyDictionary<string, IReadOnlyList<string>> values)
        {
            var normalized = new SortedDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (type, goods) in values)
            {
                if (string.IsNullOrWhiteSpace(type)) continue;
                var names = (goods ?? [])
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                normalized[type.Trim()] = names;
            }
            return normalized;
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(this, obj)) return true;
            if (obj is not IReadOnlyDictionary<string, IReadOnlyList<string>> other) return false;
            if (Count != other.Count) return false;
            foreach (var (type, goods) in this)
            {
                if (!other.TryGetValue(type, out var otherGoods) || !goods.SequenceEqual(otherGoods, StringComparer.Ordinal))
                    return false;
            }
            return true;
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var (type, goods) in this)
            {
                hash.Add(type, StringComparer.Ordinal);
                foreach (var name in goods) hash.Add(name, StringComparer.Ordinal);
            }
            return hash.ToHashCode();
        }
    }
}
