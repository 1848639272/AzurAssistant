using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal static partial class MillLayout
{
    public const string MillBuildingName = "磨坊";
    public const int MinPollIntervalSeconds = 5;
    public const int MaxPollIntervalSeconds = 600;

    /// <summary>磨坊可自动加工的配方（不含无品级区分的「盐」）。</summary>
    public static IReadOnlyList<string> SupportedRecipes { get; } =
    [
        "金麦面粉",
        "新月薯泥",
        "玉米粉",
        "狼椒粉",
        "红茄酱",
        "派派粉"
    ];

    // 1920×1080 参考坐标。完成标签比空闲标签高，四个槽位相距 99 像素。
    public static PixelRegion QueueSlot(int index) => new(280, 560 + index * 99, 130, 75);
    public static ClientPoint MaterialIconPoint { get; } = new(1305, 350);
    public static PixelRegion CenterQuantityRegion { get; } = new(1415, 812, 106, 40);
    // 同一数量框的单字可能贴近边缘。只在宽框无有效读数时，先按原倍率，再留出上下边距复读。
    internal static readonly IReadOnlyList<(PixelRegion Region, int Scale)> QuantityFallbacks =
        [(CenterQuantityRegion, 3), (new PixelRegion(1415, 810, 106, 44), 2)];
    public static PixelRegion MaterialCountRegion { get; } = new(1235, 382, 145, 34);
    public static PixelRegion StarPopupTitleRegion { get; } = new(360, 275, 240, 48);
    public static PixelRegion StarPopupCardsCountStrip { get; } = new(570, 470, 770, 38);
    public const int StarPopupCardCenterY = 430;
    public static PixelRegion StarPopupUseButtonRegion { get; } = new(1330, 725, 160, 46);
    public static ClientPoint StarPopupUsePoint { get; } = new(1408, 748);
    public static ClientPoint StarPopupClosePoint { get; } = new(1572, 287);
    /// <summary>W993：一条龙磨坊当前档不足时点击「优先低品质食材/优先高品质食材」切档的固定点。</summary>
    public static ClientPoint TierSwitchPoint { get; } = new(1249, 532);
    /// <summary>W993：切档点击后等待约 0.6s 再重读配方名+比例+数量。</summary>
    public static TimeSpan TierSwitchSettleDelay { get; } = TimeSpan.FromMilliseconds(600);

    public readonly record struct StarCardStock(int CenterX, int Stock, bool Approximate = false);

    public static IReadOnlyList<string> NormalizeRecipes(IReadOnlyList<string>? recipes)
    {
        return SupportedRecipes.Where(recipe => recipes?.Contains(recipe, StringComparer.Ordinal) == true).ToArray();
    }

    public static string? Validate(IReadOnlyList<string>? recipes, int pollIntervalSeconds)
    {
        if (NormalizeRecipes(recipes).Count == 0)
            return "请至少勾选一种磨坊配方。";
        if (pollIntervalSeconds is < MinPollIntervalSeconds or > MaxPollIntervalSeconds)
            return $"检查间隔应在 {MinPollIntervalSeconds}–{MaxPollIntervalSeconds} 秒之间。";
        return null;
    }

    public static bool IsStarPopupTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        return compact.Contains("选择使用的原料", StringComparison.Ordinal);
    }

    public static bool IsStarPopupUseButton(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return string.Concat(text.Where(c => !char.IsWhiteSpace(c))).Equals("使用", StringComparison.Ordinal);
    }

    // “万”是近似值，只用于核对显示及数量是否足够，不能拿它判定耗尽。
    internal static int? ParseStock(string text)
    {
        text = text.Replace('，', ',');
        if (!StockRegex().IsMatch(text)) return null;
        if (text.EndsWith('万'))
        {
            var units = decimal.Parse(text[..^1], System.Globalization.CultureInfo.InvariantCulture);
            return units < 1 ? null : (int)(units * 10000);
        }
        return int.TryParse(text.Replace(",", ""), out var count) ? count : null;
    }

    public static (int Owned, int Required)? ParseRatio(string text)
    {
        var parts = text.Replace('／', '/').Split('/');
        if (parts.Length != 2 || ParseStock(parts[0]) is not int owned
            || parts[1].EndsWith('万') || ParseStock(parts[1]) is not int required || required < 1)
            return null;
        return (owned, required);
    }

    internal static string? DetailRecipe(string text)
    {
        var compact = HomeCraftCatalog.CanonicalName(text);
        if (compact.StartsWith("优质", StringComparison.Ordinal))
        {
            var recipe = compact["优质".Length..];
            return SupportedRecipes.Contains(recipe) ? recipe : null;
        }
        var title = MillCraftRules.BaseRecipeOf(compact);
        return title == "盐" || SupportedRecipes.Contains(title) ? title : null;
    }

    // 串流画面中的细斜杠可能读成 1 或 7。只有字形与数字一一对应，且有唯一的斜线时才还原。
    internal static (int Owned, int Required)? ReadRatio(FrameSnapshot frame, string text)
    {
        if (ParseRatio(text) is { } ratio) return ratio;
        if (text.Length is < 3 or > 15 || text.AsSpan().IndexOfAny('1', '7') < 0 || !text.All(char.IsAsciiDigit)
            || frame.Width != FrameNormalizer.ReferenceWidth || frame.Height != FrameNormalizer.ReferenceHeight
            || frame.Pixels.Length < frame.Stride * frame.Height) return null;

        var box = MaterialCountRegion;
        int top = box.Y + 8, bottom = box.Y + box.Height;
        bool Ink(int x, int y)
        {
            var i = y * frame.Stride + x * 4;
            var pixels = frame.Pixels.Span;
            return pixels[i] + 2 * pixels[i + 1] + pixels[i + 2] < 4 * 160;
        }

        bool Slash(int left, int right)
        {
            if (right - left is < 5 or > 9) return false;
            int first = 0, last = 0, rows = 0;
            for (int y = top; y < bottom; y++)
            {
                int x = left;
                while (x < right && !Ink(x, y)) x++;
                if (x == right)
                {
                    if (rows > 0) break;
                    continue;
                }
                var end = right - 1;
                while (end > x && !Ink(end, y)) end--;
                if (end - x >= 3 || (rows > 0 && x + end > last + 1)) return false;
                last = x + end;
                if (rows++ == 0) first = last;
            }
            return rows is >= 13 and <= 19 && first - last >= 7;
        }

        int count = 0, separator = -1, start = -1;
        for (int x = box.X; x <= box.X + box.Width; x++)
        {
            int y = top;
            if (x < box.X + box.Width)
                while (y < bottom && !Ink(x, y)) y++;
            else y = bottom;
            if (y < bottom)
            {
                if (start < 0) start = x;
                continue;
            }
            if (start < 0) continue;
            if (Slash(start, x))
            {
                if (separator >= 0) return null;
                separator = count;
            }
            count++;
            start = -1;
        }
        if (count != text.Length || separator <= 0 || separator >= count - 1 || text[separator] is not ('1' or '7')) return null;
        return ParseRatio(text[..separator] + "/" + text[(separator + 1)..]);
    }

    public static bool HasRedOwnedCount(FrameSnapshot frame)
    {
        if (frame.Width != FrameNormalizer.ReferenceWidth || frame.Height != FrameNormalizer.ReferenceHeight
            || frame.Pixels.Length < frame.Stride * frame.Height)
            return false;

        var pixels = frame.Pixels.Span;
        var left = Math.Max(0, MaterialCountRegion.X);
        var top = Math.Max(0, MaterialCountRegion.Y);
        var right = Math.Min(frame.Width, MaterialCountRegion.X + MaterialCountRegion.Width);
        var bottom = Math.Min(frame.Height, MaterialCountRegion.Y + MaterialCountRegion.Height);
        var redPixels = 0;
        for (var y = top; y < bottom; y++)
        {
            var row = y * frame.Stride;
            for (var x = left; x < right; x++)
            {
                var i = row + x * 4;
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                if (r > 165 && g < 95 && b < 95 && ++redPixels >= 12)
                    return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<StarCardStock> ParseStarCards(IReadOnlyList<TextRegion>? blocks)
    {
        if (blocks is null || blocks.Count == 0) return [];
        var candidates = blocks.Where(b => !string.IsNullOrWhiteSpace(b.Text)
            && b.X >= StarPopupCardsCountStrip.X && b.X + b.Width <= StarPopupCardsCountStrip.X + StarPopupCardsCountStrip.Width
            && b.Y + b.Height > StarPopupCardsCountStrip.Y && b.Y < StarPopupCardsCountStrip.Y + StarPopupCardsCountStrip.Height)
            .OrderBy(b => b.X).ToList();
        if (candidates.Count == 0 || candidates.Any(b => b.Confidence < 0.80)) return [];

        var results = new List<StarCardStock>();
        var currentText = candidates[0].Text.Trim();
        var minX = candidates[0].X;
        var maxX = minX + candidates[0].Width;
        for (var i = 1; i < candidates.Count; i++)
        {
            var next = candidates[i];
            if (next.X < maxX - 2) return [];
            if (next.X - maxX <= 12)
            {
                currentText += next.Text.Trim();
                maxX = next.X + next.Width;
                continue;
            }
            if (!AddCard()) return [];
            currentText = next.Text.Trim();
            minX = next.X;
            maxX = minX + next.Width;
        }
        if (!AddCard()) return [];
        return results;

        bool AddCard()
        {
            if (maxX - minX > 110 || ParseStock(currentText) is not int stock) return false;
            results.Add(new StarCardStock((int)Math.Round((minX + maxX) / 2.0), stock, currentText.EndsWith('万')));
            return true;
        }
    }

    // 低星栏漏读时，不能把后面的数字向左补位或直接选择高星原料。
    internal static bool CompleteRow(IReadOnlyList<StarCardStock> cards)
    {
        if (cards.Count != 5) return false;
        var spacing = (cards[^1].CenterX - cards[0].CenterX) / 4.0;
        return spacing is >= 85 and <= 185
            && cards.Select((card, i) => Math.Abs(card.CenterX - cards[0].CenterX - spacing * i)).All(d => d <= 18);
    }

    [GeneratedRegex(@"^(?:[0-9]{1,7}|[0-9]{1,3}(?:,[0-9]{3}){1,2}|[0-9]{1,4}(?:\.[0-9]{1,2})?万)$")]
    private static partial Regex StockRegex();
}
