using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BackgroundMill;

public static partial class MillLayout
{
    public const string MillBuildingName = "磨坊";
    public const int DefaultPollIntervalSeconds = 30;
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

    private static readonly HashSet<string> SupportedSet = new(SupportedRecipes, StringComparer.Ordinal);

    // 1920x1080 参考坐标系，依据 logs/lv/{time,star,done,over}.png 实测标定。
    public static ClientPoint MaterialIconPoint { get; } = new(1305, 350);
    public static PixelRegion MaterialCountRegion { get; } = new(1235, 382, 145, 34);
    public static PixelRegion StarPopupTitleRegion { get; } = new(360, 275, 240, 48);
    public static PixelRegion StarPopupCardsCountStrip { get; } = new(570, 470, 770, 38);
    public const int StarPopupCardCenterY = 430;
    public static PixelRegion StarPopupUseButtonRegion { get; } = new(1330, 725, 160, 46);
    public static ClientPoint StarPopupUsePoint { get; } = new(1408, 748);
    public static ClientPoint StarPopupClosePoint { get; } = new(1572, 287);

    public readonly record struct StarCardStock(int CenterX, int Stock);

    public static IReadOnlyList<string> NormalizeRecipes(IReadOnlyList<string>? recipes)
    {
        if (recipes is null || recipes.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var item in recipes)
        {
            if (item is null) continue;
            var trimmed = item.Trim();
            if (SupportedSet.Contains(trimmed) && seen.Add(trimmed))
                list.Add(trimmed);
        }
        return list;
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
        return compact.Contains("选择使用", StringComparison.Ordinal)
            || compact.Contains("使用的原料", StringComparison.Ordinal);
    }

    public static bool IsStarPopupUseButton(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return string.Concat(text.Where(c => !char.IsWhiteSpace(c))).Contains("使用", StringComparison.Ordinal);
    }

    public static bool TryParseMaterialRatio(IReadOnlyList<TextRegion>? blocks, out int owned, out int required)
    {
        owned = 0;
        required = 0;
        if (blocks is null || blocks.Count == 0) return false;
        var joined = string.Concat(blocks
            .Where(b => !string.IsNullOrWhiteSpace(b.Text))
            .OrderBy(b => b.X)
            .Select(b => b.Text.Replace(",", "", StringComparison.Ordinal).Replace("，", "", StringComparison.Ordinal)))
            .Trim();
        var compact = string.Concat(joined.Where(c => !char.IsWhiteSpace(c)));
        var match = RatioRegex().Match(compact);
        if (!match.Success) return false;
        return int.TryParse(match.Groups[1].Value, out owned)
            && int.TryParse(match.Groups[2].Value, out required)
            && required > 0;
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
        var candidates = blocks
            .Where(b => !string.IsNullOrWhiteSpace(b.Text)
                && b.Text.Any(char.IsDigit)
                && b.X + b.Width >= StarPopupCardsCountStrip.X
                && b.X <= StarPopupCardsCountStrip.X + StarPopupCardsCountStrip.Width)
            .OrderBy(b => b.X)
            .ToList();
        if (candidates.Count == 0) return [];

        var results = new List<StarCardStock>();
        var currentText = FilterDigits(candidates[0].Text);
        var minX = candidates[0].X;
        var maxX = candidates[0].X + candidates[0].Width;

        for (var i = 1; i < candidates.Count; i++)
        {
            var next = candidates[i];
            if (next.X - maxX <= 24)
            {
                currentText += FilterDigits(next.Text);
                maxX = Math.Max(maxX, next.X + next.Width);
            }
            else
            {
                AddCard(results, currentText, minX, maxX);
                currentText = FilterDigits(next.Text);
                minX = next.X;
                maxX = next.X + next.Width;
            }
        }
        AddCard(results, currentText, minX, maxX);
        return results;
    }

    private static void AddCard(List<StarCardStock> results, string text, double minX, double maxX)
    {
        if (text.Length == 0) return;
        if (!int.TryParse(text, out var stock)) return;
        results.Add(new StarCardStock((int)Math.Round((minX + maxX) / 2.0), stock));
    }

    private static string FilterDigits(string text) => string.Concat(text.Where(char.IsDigit));

    [GeneratedRegex(@"(\d{1,7})/(\d{1,7})")]
    private static partial Regex RatioRegex();
}
