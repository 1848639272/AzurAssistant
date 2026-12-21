using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

public sealed record HomeProductionOptions(bool AddSeeds, bool CraftMaterials, bool CraftFood, bool CraftGoods,
    IReadOnlySet<string> DisabledRecipes, IReadOnlySet<string>? DisabledBuildings = null,
    IReadOnlyDictionary<string, int>? RecipeLimits = null)
{
    public const int DefaultRecipeLimit = 1000;
    /// <summary>W993：只对一条龙磨坊生效的每配方默认上限（用户 2026-12-20 把 1000 改为 10000；其它建筑仍 1000）。</summary>
    public const int DefaultMillRecipeLimit = 10_000;
    public bool AnyCraft => HomeCraftCatalog.Buildings.Any(BuildingEnabled);
    public bool Any => AddSeeds || AnyCraft;
    internal bool BuildingEnabled(HomeBuilding building)
        => HomeCraftCatalog.KindEnabled(building.Kind, this)
            && (DisabledBuildings is null || !DisabledBuildings.Contains(building.Name));
    internal bool RecipeEnabled(HomeBuilding building, string recipe) => !DisabledRecipes.Contains(building.RecipeKey(recipe));
    internal static int DefaultLimit(HomeBuilding building)
        => building.Name == MillLayout.MillBuildingName ? DefaultMillRecipeLimit : DefaultRecipeLimit;
    internal int RecipeLimit(HomeBuilding building, string recipe)
        => RecipeLimits is not null && RecipeLimits.TryGetValue(building.RecipeKey(recipe), out var limit)
            ? limit : DefaultLimit(building);
}


internal enum HomeCraftKind { Materials, Food, Goods }

internal sealed record HomeBuilding(string Name, HomeCraftKind Kind, string? CategoryTab, bool Scrolls,
    IReadOnlyList<string> Recipes)
{
    public string RecipeKey(string recipe) => Name + "/" + recipe;
}

internal static class HomeCraftCatalog
{
    public static IReadOnlyList<HomeBuilding> Buildings { get; } =
    [
        new("烹饪锅", HomeCraftKind.Food, "全部", true, ["小份波波饼"]),
        new("磨坊", HomeCraftKind.Materials, null, false, ["盐", "金麦面粉", "新月薯泥", "玉米粉", "狼椒粉", "红茄酱", "派派粉"]),
        new("工作室", HomeCraftKind.Goods, "商品", true,
            ["拼色皮革风景画", "古力炉", "公正之仪摆件", "木关节岩蹄玩具", "旋转小马音乐盒", "铁艺花园雕塑", "彩窗装饰"]),
        new("制革铺", HomeCraftKind.Materials, null, false, ["粗糙皮革", "精鞣皮革"]),
        new("熔炉", HomeCraftKind.Materials, null, false, ["木炭", "风铜锭", "尘石砖", "青铜锭"]),
        new("熔炼铺", HomeCraftKind.Materials, null, false, ["木炭", "风铜锭", "尘石砖", "青铜锭", "镜铁锭", "坚岩砖", "空铁锭"]),
        new("纺织铺", HomeCraftKind.Materials, null, false, ["月麻布", "云棉布"]),
        new("料理铺", HomeCraftKind.Food, "全部", true, ["暖洋洋炖菜", "金麦腿扒千层"])
    ];

    public static PixelRegion TitleRegion { get; } = new(55, 155, 240, 90);
    // 锻造铺等装备制作界面标题位于左侧偏下位置 (X: 51..172, Y: 266..302)。
    // 仅在 TitleRegion 未读出有效标题时回退读取，避免扫入林果园/星辉矿场在 Y=248 的「已建造增效设施」。
    public static PixelRegion SecondaryTitleRegion { get; } = new(40, 250, 220, 65);
    // Recipe name only, measured on the user-marked 1920×1080-space detail and 部分流程 shots.
    // Names sit at y=212-236, x=1223-(up to 1424 for 6-character names). 「添加心愿清单」 starts
    // at x≈1497. The previous box (1285,155,360,100) cut the first character and included that
    // label; (1210,192,250,62) covered the name and missed the wish list but clipped into
    // 「拥有数量」 and was tight for 7-character names.
    public static PixelRegion DetailTitleRegion { get; } = new(1210, 204, 270, 44);
    // 「拥有数量：」 plus the digits, under the name (y=252-268) and above 售价 (y=280).
    // The previous box (1280,238,230,40) started mid-label and cut off 「拥」.
    public static PixelRegion OwnedCountRegion { get; } = new(1218, 246, 270, 30);
    // Quantity field between MIN and MAX (user-marked input box, not the annotation stroke).
    // Material buildings: inner field (1352,814,238,36); food buildings sit 18 px higher.
    // Prefer CraftQtyRegionAtMax when the MAX button has been located.
    public static PixelRegion CraftQtyRegion { get; } = new(1352, 792, 238, 58);
    // User-marked tab bar was about x477–1220, y149–247. Slightly wider than the old
    // (500,145,700,120) so a left-side 「近期」 is included. Not a settings-file change.
    public static PixelRegion TabRegion { get; } = new(470, 145, 760, 120);
    // Center of tab-all-selected SourceCrop (662,206,58,26) when 「近期」 is absent.
    public static ClientPoint AllTabDefaultPoint { get; } = new(691, 219);
    // Center of home-craft tab-goods-selected SourceCrop (886,208,48,24) on the 1920×1080 layout.
    public static ClientPoint GoodsTabPoint { get; } = new(910, 220);
    public static PixelRegion FoodListRegion { get; } = new(430, 275, 800, 700);
    // Workshop goods are a single page. The previous 800-wide box ended at x=1230;
    // the rightmost first-page names sit near there on some layouts, and the bottom
    // row can wrap onto a second line. This box is only for goods; food keeps FoodListRegion.
    public static PixelRegion GoodsListRegion { get; } = new(420, 265, 850, 725);
    public static PixelRegion MaterialListRegion { get; } = new(430, 230, 800, 740);
    public const int QueueSlots = 4;
    // Tightened to the queue label band (制作完成 / 空闲中). Do not use this alone to classify the page:
    // the hatchery left rail sits in a similar place.
    public static PixelRegion QueueSlot(int index) => new(280, 560 + index * 100, 130, 55);
    // Column-wide queue region: the in-production pair may be in slot 0 (no completion banner)
    // or in slot 1 (when slot 0 shows 「制作完成」); reading only slot 0 misses the in-production value.
    public static PixelRegion QueueDisplayRegion => new(240, 540, 200, 320);

    public readonly record struct QueueDisplay(int Current, int Capacity);

    // Real column OCR glues the in-production pair to the timer, e.g.
    // 「616制作完成！1/10052分26秒0/100等待中」. The in-production value is the single positive
    // N/CAP pair (the one followed by a timer, or alone in a single-slot read); waiting slots
    // are 0/CAP. Fail closed on ambiguity, malformed values, or leftover slash fragments.
    public static QueueDisplay? ParseQueueDisplay(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var compact = Compact(text);
        var positives = new List<QueueDisplay>();
        var invalid = false;
        var rest = Regex.Replace(compact,
            @"(?<!\d)(\d{1,4})/(\d{1,4}?)(?=(?:\d{1,2}时)?\d{1,2}分\d{1,2}秒)(?:\d{1,2}时)?\d{1,2}分\d{1,2}秒",
            match =>
            {
                if (!TryQueuePair(match.Groups[1].Value, match.Groups[2].Value, out var pair) || pair.Current <= 0)
                {
                    invalid = true;
                    return "|";
                }
                positives.Add(pair);
                return "|";
            });
        if (invalid) return null;
        var pairPattern = @"(?<!\d)(\d{1,4})/(\d{1,4})(?!\d)";
        var pairs = Regex.Matches(rest, pairPattern);
        var leftover = Regex.Replace(rest, pairPattern, "|");
        if (leftover.Contains('/')) return null;
        foreach (Match match in pairs)
        {
            if (!TryQueuePair(match.Groups[1].Value, match.Groups[2].Value, out var pair)) return null;
            if (pair.Current == 0) continue;
            positives.Add(pair);
        }
        if (positives.Count != 1) return null;
        var only = positives[0];
        return only.Current > 0 && only.Capacity > 0 ? only : null;
    }

    private static bool TryQueuePair(string currentText, string capacityText, out QueueDisplay pair)
    {
        pair = default;
        if (!int.TryParse(currentText, out var current) || !int.TryParse(capacityText, out var capacity)) return false;
        if (capacity <= 0 || current < 0 || current > capacity) return false;
        pair = new QueueDisplay(current, capacity);
        return true;
    }

    public static bool QueueDisplayIncreasedByOne(QueueDisplay? before, QueueDisplay? after)
        => before is { } b && after is { } a && a.Capacity == b.Capacity && a.Current == b.Current + 1;
    public static PixelRegion ListRegion(HomeBuilding building)
        => building.Kind switch
        {
            HomeCraftKind.Materials => MaterialListRegion,
            HomeCraftKind.Goods => GoodsListRegion,
            _ => FoodListRegion
        };

    public static IReadOnlyList<string> AllRecipeKeys { get; } =
        Buildings.SelectMany(b => b.Recipes.Select(b.RecipeKey)).ToArray();

    public static bool KindEnabled(HomeCraftKind kind, HomeProductionOptions options) => kind switch
    {
        HomeCraftKind.Materials => options.CraftMaterials,
        HomeCraftKind.Food => options.CraftFood,
        HomeCraftKind.Goods => options.CraftGoods,
        _ => false
    };

    public static string Compact(string text)
        => string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not '·' and not '・' and not '！' and not '!'));

    // PpOCR commonly reads 革 as 茶 in this typeface. The facility has no 制茶铺; catalog name stays 制革铺.
    private static readonly Dictionary<string, string> NameAliases = new(StringComparer.Ordinal)
    {
        ["制茶铺"] = "制革铺",
        ["制荼铺"] = "制革铺",
        ["制茶辅"] = "制革铺",
        ["制革辅"] = "制革铺"
    };

    public static string CanonicalName(string text)
    {
        var compact = Compact(text);
        foreach (var (wrong, right) in NameAliases)
            compact = compact.Replace(wrong, right, StringComparison.Ordinal);
        return compact;
    }

    public static HomeBuilding? FindBuilding(string? title)
        => Buildings.FirstOrDefault(b => b.Name == CanonicalName(title ?? ""));

    public static bool NamesMatch(string observed, string expected)
    {
        var a = CanonicalName(observed);
        var b = CanonicalName(expected);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b || a.Contains(b, StringComparison.Ordinal) || a.EndsWith(b, StringComparison.Ordinal))
            return true;
        // Observed is only a fragment of the expected name. Require a distinctive fragment
        // so a shared suffix such as 「革」 or 「皮革」 cannot match both tannery recipes.
        if (b.Contains(a, StringComparison.Ordinal) && a.Length >= Math.Min(b.Length, 3))
            return true;
        // OCR may drop one character in the middle (「精皮革」 for 「精鞣皮革」). That is not a
        // contiguous substring, so the rule above misses it. Allow exactly one missing
        // character and no typo aliases; 「精皮革」 still does not match 「粗糙皮革」.
        return IsExpectedWithOneCharMissing(a, b);
    }

    // Observed is expected with exactly one character removed. Require at least two
    // remaining characters so a single leftover stroke cannot match either tannery name.
    internal static bool IsExpectedWithOneCharMissing(string observed, string expected)
    {
        if (expected.Length != observed.Length + 1 || observed.Length < 2) return false;
        var i = 0;
        var skipped = 0;
        foreach (var ch in expected)
        {
            if (i < observed.Length && observed[i] == ch) i++;
            else if (++skipped > 1) return false;
        }
        return i == observed.Length && skipped == 1;
    }

    // Locked cases: 「精皮革」 matches 「精鞣皮革」 by one missing middle character, and does
    // not match 「粗糙皮革」. Official names stay unchanged; do not add typo aliases.
    internal static IReadOnlyList<(string Observed, string Expected, bool Match)> NameMatchCases { get; } =
    [
        ("精皮革", "精鞣皮革", true),
        ("精皮革", "粗糙皮革", false),
        ("精鞣皮革", "精鞣皮革", true),
        ("精鞣皮革", "粗糙皮革", false),
        ("粗糙皮革", "精鞣皮革", false),
        ("粗糙皮革", "粗糙皮革", true),
        ("粗糙皮", "粗糙皮革", true),
        ("粗糙皮", "精鞣皮革", false),
        ("皮革", "精鞣皮革", false),
        ("皮革", "粗糙皮革", false),
        ("精鞣", "精鞣皮革", false),
        ("鞣皮革", "精鞣皮革", true),
        ("旋转小马音乐", "旋转小马音乐盒", true),
        ("旋转小马音乐盒", "旋转小马音乐盒", true)
    ];

    internal static string? VerifyNameMatchCases()
    {
        foreach (var (observed, expected, match) in NameMatchCases)
        {
            var actual = NamesMatch(observed, expected);
            if (actual != match)
                return $"NamesMatch(「{observed}」, 「{expected}」) 得到 {actual}，期望 {match}";
        }
        return null;
    }

    // Character fragments of one name sit almost flush. Two cards on the same row are
    // much farther apart (the live smelter names were about 170 px apart).
    internal const int SameLabelHorizontalGap = 32;
    // Wrapped second lines (「盒」「具」) sit about 5–6 px below the first line on the
    // 1920×1080 workshop shot; 28 px still stays far below the next card row (~150 px).
    internal const int SameLabelVerticalGap = 28;

    public static RecipeLabel? LocateRecipeLabel(IReadOnlyList<TextRegion> blocks, string expected)
    {
        var items = blocks.Where(b => b.Text.Length > 0).OrderBy(b => b.Y).ThenBy(b => b.X).ToArray();
        RecipeLabel? best = null;
        var bestDistance = int.MaxValue;
        var bestWidth = int.MaxValue;
        var expectedLength = CanonicalName(expected).Length;
        void Consider(string text, double left, double top, double right, double bottom)
        {
            if (!NamesMatch(text, expected)) return;
            var label = RecipeLabel.FromBox(left, top, right, bottom);
            var distance = Math.Abs(CanonicalName(text).Length - expectedLength);
            if (distance > bestDistance) return;
            if (distance == bestDistance && label.Width >= bestWidth) return;
            best = label;
            bestDistance = distance;
            bestWidth = label.Width;
        }
        foreach (var block in items)
            Consider(block.Text, block.X, block.Y, block.X + block.Width, block.Y + block.Height);
        for (var i = 0; i < items.Length; i++)
        {
            var merged = Compact(items[i].Text);
            var minX = items[i].X;
            var minY = items[i].Y;
            var maxX = items[i].X + items[i].Width;
            var maxY = items[i].Y + items[i].Height;
            for (var j = i + 1; j < items.Length; j++)
            {
                // Items are sorted by Y then X, so the next card on the same row appears
                // before a wrapped second line. Skip non-fragments; do not stop the scan.
                if (!SameLabelFragment(minX, minY, maxX, maxY, items[j])) continue;
                merged += Compact(items[j].Text);
                minX = Math.Min(minX, items[j].X);
                minY = Math.Min(minY, items[j].Y);
                maxX = Math.Max(maxX, items[j].X + items[j].Width);
                maxY = Math.Max(maxY, items[j].Y + items[j].Height);
                Consider(merged, minX, minY, maxX, maxY);
            }
        }
        return best;
    }

    internal static bool SameLabelFragment(double minX, double minY, double maxX, double maxY, TextRegion next)
    {
        var nextRight = next.X + next.Width;
        var nextBottom = next.Y + next.Height;
        var horizontalGap = next.X - maxX;
        var verticalGap = next.Y - maxY;
        var sameLine = next.Y < maxY + 8 && nextBottom > minY - 8;
        var sameColumn = next.X < maxX + 8 && nextRight > minX - 8;
        if (sameLine && horizontalGap <= SameLabelHorizontalGap && horizontalGap >= -8) return true;
        if (sameColumn && verticalGap <= SameLabelVerticalGap && verticalGap >= -8
            && Math.Abs(next.X - minX) <= 40) return true;
        return false;
    }

    public static string DescribeOcrBlocks(IReadOnlyList<TextRegion> blocks)
    {
        if (blocks is null || blocks.Count == 0) return "无文字块";
        return string.Join("、", blocks.Select(b =>
            $"「{b.Text}」({(int)Math.Round(b.X)},{(int)Math.Round(b.Y)},{(int)Math.Round(b.Width)}x{(int)Math.Round(b.Height)})"));
    }

    // Parse the single number after 「拥有数量：」. Do not concatenate every OCR block
    // in the box: overlapping fragments such as 「拥有数量：1」 plus 「1858」 used to
    // become 11858. Prefer the longest token when fragments overlap or duplicate
    // the same digits. Ignore 售价 and numbers on the price row.
    public static int? ParseOwnedCount(IReadOnlyList<TextRegion> blocks)
    {
        if (blocks is null || blocks.Count == 0) return null;
        var items = blocks.Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToArray();
        if (items.Length == 0) return null;
        if (FindOwnedCountLabel(items) is not { } label)
        {
            var bare = new List<OwnedDigitToken>();
            foreach (var block in items)
            {
                var compact = Compact(block.Text);
                if (compact.Contains("售价", StringComparison.Ordinal)) return null;
                AddDigitTokens(bare, compact, block);
            }
            return ChooseOwnedCount(bare, requireSingleCluster: true);
        }

        var candidates = new List<OwnedDigitToken>();
        var labelCompact = Compact(label.Text);
        var after = Regex.Match(labelCompact, @"拥有数量[:：]?(.*)$");
        if (after.Success) AddDigitTokens(candidates, after.Groups[1].Value, label);
        foreach (var block in items)
        {
            if (ReferenceEquals(block, label)) continue;
            var compact = Compact(block.Text);
            if (compact.Contains("售价", StringComparison.Ordinal)) continue;
            if (!SameOwnedCountLine(label, block)) continue;
            if (block.X + block.Width < label.X + 8) continue;
            AddDigitTokens(candidates, compact, block);
        }
        return ChooseOwnedCount(candidates, requireSingleCluster: false);
    }

    // Kept for a single already-joined string. Do not pass concatenated multi-block OCR.
    public static int? ParseOwnedCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var compact = Compact(text);
        if (compact.Contains("售价", StringComparison.Ordinal)) return null;
        var match = Regex.Match(compact, @"拥有数量[:：]?(\d{1,8})");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var labeled)) return labeled;
        match = Regex.Match(compact, @"^(\d{1,8})$");
        return match.Success && int.TryParse(match.Groups[1].Value, out var bare) ? bare : null;
    }

    private static TextRegion? FindOwnedCountLabel(IReadOnlyList<TextRegion> items)
    {
        foreach (var block in items)
            if (Compact(block.Text).Contains("拥有数量", StringComparison.Ordinal)) return block;

        var ordered = items.OrderBy(b => b.Y).ThenBy(b => b.X).ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var merged = Compact(ordered[i].Text);
            if (merged.Contains("售价", StringComparison.Ordinal)) continue;
            var minX = ordered[i].X;
            var minY = ordered[i].Y;
            var maxX = ordered[i].X + ordered[i].Width;
            var maxY = ordered[i].Y + ordered[i].Height;
            for (var j = i + 1; j < ordered.Length; j++)
            {
                if (Compact(ordered[j].Text).Contains("售价", StringComparison.Ordinal)) continue;
                if (!SameLabelFragment(minX, minY, maxX, maxY, ordered[j])) continue;
                // Stop once the label phrase is complete; do not append a following number block.
                if (LooksLikeOwnedCountDigitsOnly(ordered[j].Text) && merged.Contains("拥有数量", StringComparison.Ordinal))
                    break;
                merged += Compact(ordered[j].Text);
                minX = Math.Min(minX, ordered[j].X);
                minY = Math.Min(minY, ordered[j].Y);
                maxX = Math.Max(maxX, ordered[j].X + ordered[j].Width);
                maxY = Math.Max(maxY, ordered[j].Y + ordered[j].Height);
                if (merged.Contains("拥有数量", StringComparison.Ordinal))
                    return new TextRegion(merged, minX, minY, maxX - minX, maxY - minY);
            }
        }
        return null;
    }

    private static bool LooksLikeOwnedCountDigitsOnly(string text)
    {
        var compact = Compact(text);
        return compact.Length > 0 && compact.All(char.IsDigit);
    }

    private static bool SameOwnedCountLine(TextRegion label, TextRegion other)
    {
        var labelBottom = label.Y + label.Height;
        var otherBottom = other.Y + other.Height;
        return other.Y < labelBottom + 8 && otherBottom > label.Y - 8;
    }

    private static void AddDigitTokens(List<OwnedDigitToken> tokens, string text, TextRegion box)
    {
        foreach (Match match in Regex.Matches(text, @"\d{1,8}"))
            tokens.Add(new(match.Value, box.X, box.X + box.Width, box.Y, box.Y + box.Height));
    }

    private static int? ChooseOwnedCount(List<OwnedDigitToken> tokens, bool requireSingleCluster)
    {
        if (tokens.Count == 0) return null;
        var kept = tokens.Where(token => !tokens.Any(other => other.Digits.Length > token.Digits.Length && token.Overlaps(other))).ToList();
        if (kept.Count == 0) return null;
        if (requireSingleCluster)
        {
            var clusters = 0;
            for (var i = 0; i < kept.Count; i++)
                if (!kept.Take(i).Any(other => other.Overlaps(kept[i]))) clusters++;
            if (clusters != 1) return null;
        }
        var best = kept.OrderByDescending(t => t.Digits.Length).ThenBy(t => t.Left).First();
        return int.TryParse(best.Digits, out var value) ? value : null;
    }

    private readonly record struct OwnedDigitToken(string Digits, double Left, double Right, double Top, double Bottom)
    {
        public bool Overlaps(OwnedDigitToken other)
            => Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    // Locked cases for the 1858→11858 concatenation bug and nearby rows. Not a settings change.
    internal static IReadOnlyList<(string Name, TextRegion[] Blocks, int? Expected)> OwnedCountCases { get; } =
    [
        ("整块1858", [new("拥有数量：1858", 1218, 252, 200, 16)], 1858),
        ("标签与数字分开", [new("拥有数量：", 1218, 252, 140, 16), new("1858", 1370, 252, 50, 16)], 1858),
        ("重叠1与1858", [new("拥有数量：1", 1218, 252, 160, 16), new("1858", 1368, 250, 55, 18)], 1858),
        ("下方售价不计入", [new("拥有数量：34", 1218, 252, 180, 16), new("售价：3024", 1218, 280, 160, 16)], 34),
        ("标签拆开后再跟数字", [new("拥有", 1218, 252, 48, 16), new("数量：", 1268, 252, 70, 16), new("1858", 1370, 251, 50, 18)], 1858),
        ("无标签的单个数字", [new("1858", 1370, 252, 50, 16)], 1858),
        ("无标签的两块数字不拼接", [new("1", 1368, 252, 12, 16), new("29", 1218, 280, 30, 16)], null)
    ];

    internal static string? VerifyOwnedCountCases()
    {
        foreach (var (name, blocks, expected) in OwnedCountCases)
        {
            var actual = ParseOwnedCount(blocks);
            if (actual != expected)
                return $"ParseOwnedCount({name}) 得到 {actual?.ToString() ?? "null"}，期望 {expected?.ToString() ?? "null"}";
        }
        return null;
    }


    public static int? ParseCraftQuantity(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var compact = Compact(text).Replace(",", "", StringComparison.Ordinal).Replace("，", "", StringComparison.Ordinal);
        var exact = Regex.Match(compact, @"^(\d{1,8})$");
        if (exact.Success && int.TryParse(exact.Groups[1].Value, out var bare)) return bare;
        var matches = Regex.Matches(compact, @"\d{1,8}");
        return matches.Count == 1 && int.TryParse(matches[0].Value, out var only) ? only : null;
    }

    public static PixelRegion CraftQtyRegionAtMax(ClientPoint maxCenter)
    {
        var x = maxCenter.X - 318;
        var y = maxCenter.Y - 20;
        const int width = 238;
        const int height = 46;
        if (x < 0) x = 0;
        if (y < 0) y = 0;
        if (x + width > 1920) x = 1920 - width;
        if (y + height > 1080) y = 1080 - height;
        return new(x, y, width, height);
    }

    internal const int DimmedMedianLumaLimit = 200;
    internal const double DimmedLightFractionLimit = 0.35;

    // Wide material cards veil uncraftable recipes in grey (fill luma about 194)
    // while available cards stay cream (about 206-235). Sample low-saturation
    // fill around the recipe name, staying on that card's own background and
    // not reaching the artwork to the right of the title. Thresholds unchanged.
    public static bool RecipeLooksDimmed(FrameSnapshot frame, ClientPoint label)
        => InspectRecipeDimmed(frame, label).Dimmed;

    internal static RecipeDimmedInspection InspectRecipeDimmed(FrameSnapshot frame, ClientPoint label)
        => InspectRecipeDimmed(frame, RecipeLabel.FromPoint(label));

    internal static RecipeDimmedInspection InspectRecipeDimmed(FrameSnapshot frame, RecipeLabel label)
    {
        var sample = NameFillSample(label);
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Pixels.Length < frame.Stride * frame.Height)
            return RecipeDimmedInspection.Unmeasured(label.Point, sample.X, sample.Y, sample.Width, sample.Height, "画面不是1920x1080或像素不足，按不变暗处理");
        return FillLooksDimmed(frame, label.Point, sample.X, sample.Y, sample.Width, sample.Height);
    }

    // Probe the cream margin around the name. Do not extend far to the right,
    // where the item icon sits on material cards.
    internal static PixelRegion NameFillSample(RecipeLabel label)
    {
        var left = label.Left - 32;
        var top = label.Top - 12;
        var right = label.Left + label.Width;
        var bottom = label.Top + label.Height + 12;
        if (right - left < 24) right = left + 24;
        if (bottom - top < 24) bottom = top + 24;
        if (left < 0) left = 0;
        if (top < 0) top = 0;
        return new(left, top, right - left, bottom - top);
    }

    private static RecipeDimmedInspection FillLooksDimmed(FrameSnapshot frame, ClientPoint label, int x, int y, int width, int height)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var left = Math.Max(0, x);
        var top = Math.Max(0, y);
        var right = Math.Min(frame.Width, x + width);
        var bottom = Math.Min(frame.Height, y + height);
        if (right - left < 8 || bottom - top < 8)
            return RecipeDimmedInspection.Unmeasured(label, left, top, right - left, bottom - top, "采样区域过小，按不变暗处理");
        var lumas = new List<int>();
        var light = 0;
        for (var py = top; py < bottom; py++)
        for (var px = left; px < right; px++)
        {
            var i = py * stride + px * 4;
            var b = pixels[i];
            var g = pixels[i + 1];
            var r = pixels[i + 2];
            var luma = (r * 299 + g * 587 + b * 114) / 1000;
            if (luma < 80) continue;
            var sat = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            if (sat >= 20) continue;
            lumas.Add(luma);
            if (luma > 200 && sat < 45) light++;
        }
        if (lumas.Count < 30)
            return RecipeDimmedInspection.Unmeasured(label, left, top, right - left, bottom - top, $"有效样本 {lumas.Count} 个（不足 30），按不变暗处理");
        lumas.Sort();
        var median = lumas[lumas.Count / 2];
        var lightFraction = (double)light / lumas.Count;
        var dimmed = median <= DimmedMedianLumaLimit && lightFraction < DimmedLightFractionLimit;
        return new(dimmed, true, left, top, right - left, bottom - top, label.X, label.Y, lumas.Count, median, lightFraction, null);
    }

    // Selected category tabs use a saturated orange for both the icon and the label
    // (about H=31, S=67-73, V=88). Unselected labels are the same warm hue but dull
    // (S about 8-22, V about 58). Do not use tab-*-selected template hits here:
    // those can land on an unselected 「全部」/「商品」 glyph.
    internal const int TabOrangeMinValue = 178;
    internal const double TabOrangeMinSaturation = 0.40;
    internal const int TabOrangeHueMin = 20;
    internal const int TabOrangeHueMax = 45;
    internal const int TabOrangePixelMinimum = 80;

    internal static RecipeLabel TabFallbackLabel(ClientPoint point)
        => new(point, point.X - 28, point.Y - 16, 56, 28);

    internal static PixelRegion TabColorSample(RecipeLabel label)
    {
        var left = label.Left - 12;
        var top = label.Top - 40;
        var right = label.Left + label.Width + 12;
        var bottom = label.Top + label.Height + 8;
        if (left < 0) left = 0;
        if (top < 0) top = 0;
        if (right <= left) right = left + 1;
        if (bottom <= top) bottom = top + 1;
        return new(left, top, right - left, bottom - top);
    }

    internal static bool IsTabOrange(byte r, byte g, byte b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        if (max < TabOrangeMinValue || max == 0) return false;
        if (max - min < max * TabOrangeMinSaturation) return false;
        if (r != max) return false;
        var hue = 60.0 * (g - b) / (max - min);
        if (hue < 0) hue += 360;
        return hue >= TabOrangeHueMin && hue <= TabOrangeHueMax;
    }

    public static bool TabLooksSelected(FrameSnapshot frame, RecipeLabel label)
        => InspectTabSelected(frame, label).Selected;

    internal static TabColorInspection InspectTabSelected(FrameSnapshot frame, RecipeLabel label)
    {
        var sample = TabColorSample(label);
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Pixels.Length < frame.Stride * frame.Height)
            return TabColorInspection.Unmeasured(sample, "画面不是1920x1080或像素不足，按未选中处理");
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var left = Math.Max(0, sample.X);
        var top = Math.Max(0, sample.Y);
        var right = Math.Min(frame.Width, sample.X + sample.Width);
        var bottom = Math.Min(frame.Height, sample.Y + sample.Height);
        if (right - left < 8 || bottom - top < 8)
            return TabColorInspection.Unmeasured(new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)), "采样区域过小，按未选中处理");
        var orange = 0;
        var sampled = 0;
        for (var py = top; py < bottom; py++)
        for (var px = left; px < right; px++)
        {
            var i = py * stride + px * 4;
            sampled++;
            if (IsTabOrange(pixels[i + 2], pixels[i + 1], pixels[i])) orange++;
        }
        return new(orange >= TabOrangePixelMinimum, true, left, top, right - left, bottom - top, orange, sampled, null);
    }
}

internal readonly record struct TabColorInspection(
    bool Selected, bool Measured, int SampleLeft, int SampleTop, int SampleWidth, int SampleHeight,
    int OrangePixels, int SampledPixels, string? UnmeasuredReason)
{
    public static TabColorInspection Unmeasured(PixelRegion sample, string reason)
        => new(false, false, sample.X, sample.Y, sample.Width, sample.Height, 0, 0, reason);

    public string Describe()
    {
        var region = $"采样 {SampleWidth}x{SampleHeight} 于 ({SampleLeft},{SampleTop})";
        if (!Measured)
            return $"{region}；{UnmeasuredReason}；判定为未选中";
        return $"{region}，橙色像素 {OrangePixels}/{SampledPixels}（阈值 {HomeCraftCatalog.TabOrangePixelMinimum}）；判定为{(Selected ? "选中橙色" : "不是选中橙色")}";
    }
}

internal readonly record struct RecipeLabel(ClientPoint Point, int Left, int Top, int Width, int Height)
{
    public static RecipeLabel FromPoint(ClientPoint point)
        => new(point, point.X, point.Y, 1, 1);

    public static RecipeLabel FromBox(double left, double top, double right, double bottom)
    {
        var l = (int)Math.Round(Math.Min(left, right));
        var t = (int)Math.Round(Math.Min(top, bottom));
        var r = (int)Math.Round(Math.Max(left, right));
        var b = (int)Math.Round(Math.Max(top, bottom));
        var width = Math.Max(1, r - l);
        var height = Math.Max(1, b - t);
        var point = new ClientPoint((int)Math.Round((left + right) / 2), (int)Math.Round((top + bottom) / 2));
        return new(point, l, t, width, height);
    }

    public RecipeLabel Shift(int dx, int dy) => new(new(Point.X + dx, Point.Y + dy), Left + dx, Top + dy, Width, Height);
}

internal readonly record struct RecipeDimmedInspection(
    bool Dimmed, bool Measured, int SampleLeft, int SampleTop, int SampleWidth, int SampleHeight,
    int LabelX, int LabelY, int SampleCount, int? MedianLuma, double? LightFraction, string? UnmeasuredReason)
{
    public static RecipeDimmedInspection Unmeasured(ClientPoint label, int left, int top, int width, int height, string reason)
        => new(false, false, left, top, width, height, label.X, label.Y, 0, null, null, reason);

    public string Describe()
    {
        var region = $"标签 ({LabelX},{LabelY})，采样 {SampleWidth}x{SampleHeight} 于 ({SampleLeft},{SampleTop})，样本 {SampleCount}";
        if (!Measured)
            return $"{region}；{UnmeasuredReason}；判定为不变暗";
        var medianOver = MedianLuma <= HomeCraftCatalog.DimmedMedianLumaLimit;
        var lightOver = LightFraction < HomeCraftCatalog.DimmedLightFractionLimit;
        return $"{region}；中位数亮度 {MedianLuma}（阈值 ≤{HomeCraftCatalog.DimmedMedianLumaLimit}，{(medianOver ? "过线" : "未过线")}），"
            + $"高亮底比例 {LightFraction:0.###}（阈值 <{HomeCraftCatalog.DimmedLightFractionLimit}，{(lightOver ? "过线" : "未过线")}）；"
            + $"判定为{(Dimmed ? "变暗" : "不变暗")}";
    }
}
