namespace AzurAssistant.Features.Gacha;

/// <summary>出金分布的统一参考比例（来自 AP-Url gacha_probability.py，九个十抽档 1.3/14 … 1.5/14）。</summary>
public sealed class GachaDistribution
{
    public int Step { get; init; } = 10;
    public IReadOnlyList<int> Bins { get; init; } = new int[9];
    public IReadOnlyList<double> Expected { get; init; } = new double[9];
    public IReadOnlyList<double> Probabilities { get; init; } = new double[9];
    public int Samples { get; init; }
    public int Role { get; init; }
    public int Weapon { get; init; }
    public int Excluded { get; init; }
}

public static class GachaProbability
{
    public static readonly string[] RolePools = ["弦定观测", "角色常驻"];
    public static readonly string[] WeaponPools = ["羁点观测", "灵子常驻"];

    // 与 AP-Url 的 REFERENCE_WEIGHTS 一致：1.3/14、1.2/14、1.1/14、1.0/14、0.9/14、0.8/14、2.2/14、4/14、1.5/14。
    public static readonly double[] ReferenceWeights = [13, 12, 11, 10, 9, 8, 22, 40, 15];

    public static GachaDistribution GoldDistribution(IReadOnlyList<GachaFive> fives)
    {
        var eligible = fives.Where(f => f.Pity is not null && (RolePools.Contains(f.Pool) || WeaponPools.Contains(f.Pool))).ToList();
        var values = eligible.Select(f => f.Pity!.Value).ToList();
        var max = values.Count > 0 ? values.Max() : 0;
        var step = Math.Max(10, (int)Math.Ceiling(max / 90.0) * 10);
        var total = ReferenceWeights.Sum();
        var probabilities = new double[9];
        for (var i = 0; i < 9; i++)
            probabilities[i * 10 / step] += ReferenceWeights[i] / total;
        var bins = new int[9];
        foreach (var value in values)
            for (var i = 0; i < 9; i++)
                if (i * step < value && value <= (i + 1) * step) { bins[i]++; break; }
        var expected = probabilities.Select(p => p * eligible.Count).ToArray();
        return new GachaDistribution
        {
            Step = step,
            Bins = bins,
            Expected = expected,
            Probabilities = probabilities,
            Samples = eligible.Count,
            Role = eligible.Count(f => RolePools.Contains(f.Pool)),
            Weapon = eligible.Count(f => WeaponPools.Contains(f.Pool)),
            Excluded = fives.Count - eligible.Count,
        };
    }
}
