namespace AzurAssistant.Features.HomeCenter;

/// <summary>蛋上的三类词条。图标只表示"有词条"，类型只能从词条行的标签文字判定。</summary>
internal enum HatchTraitType
{
    Quality,
    Sunburst,
    Shine
}

internal enum HatchTraitLevel
{
    None,
    Probability,
    Certain
}

/// <summary>用户对某一类词条的要求。</summary>
internal enum HatchTraitRequirement
{
    Unlimited,
    Probability,
    Certain,
    None
}

internal enum HatchEggKind
{
    Normal,
    Smooth,
    Everglow,
    Dawn
}

internal readonly record struct HatchTraitRequirements(HatchTraitRequirement Quality, HatchTraitRequirement Sunburst,
    HatchTraitRequirement Shine)
{
    public static HatchTraitRequirements Default { get; } = new(HatchTraitRequirement.Probability,
        HatchTraitRequirement.Probability, HatchTraitRequirement.Probability);

    public HatchTraitRequirement Of(HatchTraitType type) => type switch
    {
        HatchTraitType.Quality => Quality,
        HatchTraitType.Sunburst => Sunburst,
        _ => Shine
    };

    /// <summary>持久化层与 UI 共用：只接受 0/1/2/3，其它值回落「概率增高」。</summary>
    public static HatchTraitRequirement FromStored(int value) => value switch
    {
        0 => HatchTraitRequirement.Unlimited,
        2 => HatchTraitRequirement.Certain,
        3 => HatchTraitRequirement.None,
        _ => HatchTraitRequirement.Probability
    };

    public static int ToStored(HatchTraitRequirement value) => value switch
    {
        HatchTraitRequirement.Unlimited => 0,
        HatchTraitRequirement.Certain => 2,
        HatchTraitRequirement.None => 3,
        _ => 1
    };
}

internal sealed record HatchEggFilterOptions(HatchTraitRequirements Traits, bool ExcludeNoTrait,
    bool IncludeSmooth, bool IncludeEverglow, bool IncludeDawn)
{
    public static HatchEggFilterOptions Default { get; } = new(HatchTraitRequirements.Default, false, false, false, false);

    public static HatchEggFilterOptions From(int quality, int sunburst, int shine, bool excludeNoTrait,
        bool includeSmooth, bool includeEverglow, bool includeDawn) => new(
        new HatchTraitRequirements(HatchTraitRequirements.FromStored(quality), HatchTraitRequirements.FromStored(sunburst),
            HatchTraitRequirements.FromStored(shine)),
        excludeNoTrait, includeSmooth, includeEverglow, includeDawn);

    public bool Includes(HatchEggKind kind) => kind switch
    {
        HatchEggKind.Smooth => IncludeSmooth,
        HatchEggKind.Everglow => IncludeEverglow,
        HatchEggKind.Dawn => IncludeDawn,
        _ => true
    };

    public string Describe()
    {
        static string Level(HatchTraitRequirement value) => value switch
        {
            HatchTraitRequirement.Unlimited => "不限",
            HatchTraitRequirement.Certain => "必定",
            HatchTraitRequirement.None => "无该词条",
            _ => "概率增高"
        };

        return $"资质={Level(Traits.Quality)}，星彩={Level(Traits.Sunburst)}，闪光={Level(Traits.Shine)}，"
            + $"排除无词条={(ExcludeNoTrait ? "开" : "关")}，特殊蛋=光滑的{(IncludeSmooth ? "勾" : "否")}/"
            + $"恒光的{(IncludeEverglow ? "勾" : "否")}/曦光之蛋{(IncludeDawn ? "勾" : "否")}";
    }
}

/// <summary>右侧详情读到的词条结果。AnyLabel=false 表示详情里没有任何词条行（0 词条蛋）。</summary>
internal readonly record struct HatchTraitReading(HatchTraitLevel Quality, HatchTraitLevel Sunburst,
    HatchTraitLevel Shine, bool AnyLabel, string LabelText, string DescriptionText, double MinConfidence)
{
    public HatchTraitLevel Of(HatchTraitType type) => type switch
    {
        HatchTraitType.Quality => Quality,
        HatchTraitType.Sunburst => Sunburst,
        _ => Shine
    };

    public int Count => (Quality == HatchTraitLevel.None ? 0 : 1) + (Sunburst == HatchTraitLevel.None ? 0 : 1)
        + (Shine == HatchTraitLevel.None ? 0 : 1);
}

internal sealed record HatchEggDetail(string Name, HatchEggKind Kind, HatchTraitReading Traits, bool TraitsReadFailed,
    string Diagnostic);

internal readonly record struct HatchEggDecision(bool Pass, string Reason, string SkipKey);

internal static class HatchEggClassifier
{
    public static string Compact(string text) => new(text.Where(c => !char.IsWhiteSpace(c) && !IsPunctuation(c)).ToArray());

    public static bool IsPunctuation(char c) => c is '·' or '・' or '.' or '-' or '—' or '_' or '。' or '，' or '、'
        or '（' or '）' or '(' or ')' or '“' or '”' or '"' or '\'' or '!';

    /// <summary>特殊蛋按详情全名判定：前缀命中即算，曦光之蛋按全名。列表名可能截断，只用于日志。</summary>
    public static HatchEggKind Classify(string name)
    {
        var compact = Compact(name);
        if (compact.StartsWith("光滑的", StringComparison.Ordinal)) return HatchEggKind.Smooth;
        if (compact.StartsWith("恒光的", StringComparison.Ordinal)) return HatchEggKind.Everglow;
        if (compact.StartsWith("曦光之蛋", StringComparison.Ordinal)) return HatchEggKind.Dawn;
        return HatchEggKind.Normal;
    }

    public static string KindName(HatchEggKind kind) => kind switch
    {
        HatchEggKind.Smooth => "光滑的",
        HatchEggKind.Everglow => "恒光的",
        HatchEggKind.Dawn => "曦光之蛋",
        _ => "普通"
    };

    public static string LevelName(HatchTraitLevel level) => level switch
    {
        HatchTraitLevel.Probability => "概率增高",
        HatchTraitLevel.Certain => "必定",
        _ => "无"
    };

    public static string TypeName(HatchTraitType type) => type switch
    {
        HatchTraitType.Quality => "资质",
        HatchTraitType.Sunburst => "星彩",
        _ => "闪光"
    };

    public static bool Accepts(HatchTraitRequirement requirement, HatchTraitLevel have) => requirement switch
    {
        HatchTraitRequirement.Unlimited => true,
        HatchTraitRequirement.Probability => have is HatchTraitLevel.None or HatchTraitLevel.Probability,
        HatchTraitRequirement.Certain => have is HatchTraitLevel.None or HatchTraitLevel.Certain,
        HatchTraitRequirement.None => have == HatchTraitLevel.None,
        _ => false
    };

    /// <summary>逐条判定，全部通过才孵；不通过给出可写进日志的原因。</summary>
    public static HatchEggDecision Judge(HatchEggDetail detail, HatchEggFilterOptions options)
    {
        if (detail.TraitsReadFailed) return new(false, "详情词条未识别（fail-closed）", "详情词条未识别");
        if (!options.Includes(detail.Kind))
            return new(false, $"特殊蛋「{KindName(detail.Kind)}」未勾选", "特殊蛋未勾选");
        if (options.ExcludeNoTrait && detail.Traits.Count == 0)
            return new(false, "0 词条蛋，排除无词条已开启", "无词条排除");

        var reasons = new List<string>(3);
        foreach (var type in new[] { HatchTraitType.Quality, HatchTraitType.Sunburst, HatchTraitType.Shine })
        {
            var need = options.Traits.Of(type);
            var have = detail.Traits.Of(type);
            if (!Accepts(need, have))
                return new(false, $"{TypeName(type)}={LevelName(have)}，不满足要求「{NeedName(need)}」", "档位不符");
            reasons.Add($"{TypeName(type)}={LevelName(have)}✓");
        }
        return new(true, string.Join("，", reasons), "");
    }

    private static string NeedName(HatchTraitRequirement requirement) => requirement switch
    {
        HatchTraitRequirement.Unlimited => "不限",
        HatchTraitRequirement.Certain => "必定",
        HatchTraitRequirement.None => "无该词条",
        _ => "概率增高"
    };
}
