using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 观测主界面右侧信息栏自动读出的卡池：标题、类别徽标、是否限定与对应的图标截图区域。
/// IsLimited=true 表示该池信息栏带倒计时（如「15天10小时」），是限定池；常驻池（恒序/恒常）无倒计时。
/// </summary>
public sealed record GachaBannerReading(FrameSnapshot Frame, string Name, string Category, PixelRegion IconRegion,
    bool IsLimited, string Countdown = "");

/// <summary>
/// 从「观测」主界面自动读取当前卡池名称与类别，并定位当前选中卡池在左侧列表里的缩略图（卡池图标）。
/// 参考帧 1920×1080 实测：右侧标题「一刃入鞘」高约 73px，类别徽标「羁点观测」/「15天14小时」/说明行高约 21–25px，
/// 因此按「区域 OCR → 最高文本行即标题 → 类别徽标做模糊匹配」识别，不依赖静态 mappings 池表。
/// 图标：左侧列表只有当前选中的卡池条目显示池名（白色大字），用左侧栏 OCR 找到池名 → 缩略图就在池名左侧，
/// 位置随选中项是第几项自动变化（实测选中第 2 项「一刃入鞘」标题盒 x≈177..297, y≈291..334，
/// 缩略图 x≈9..184, y≈253..358，即标题中心上方 0.055H、下方 0.043H）。
/// </summary>
public static partial class GachaBannerReader
{
    public const int MinNameChars = 2;
    public const int MaxNameChars = GachaOcrVocabulary.MaxNameLength;
    /// <summary>标题识别阈值：文本行高度至少占参考帧高度的 2.4%（1920×1080 下约 26px）。</summary>
    public const double TitleHeightRatio = 0.024;
    public const double CategorySimilarity = 0.8;
    /// <summary>左侧卡池列表区域：x 0–30%，y 6%–80%。</summary>
    public const double SidebarRight = 0.30;
    public const double SidebarTop = 0.06;
    public const double SidebarBottom = 0.80;
    /// <summary>缩略图左边缘比例（列表贴左，实测 13/2560 ≈ 0.005）。</summary>
    public const double IconLeftRatio = 0.004;
    /// <summary>缩略图顶边 = 标题中心 - 0.055H（实测 253 vs 中心 312.6）。</summary>
    public const double IconTopOffsetRatio = 0.055;
    /// <summary>缩略图底边 = 标题中心 + 0.043H（实测 358.5 vs 中心 312.6）。</summary>
    public const double IconBottomOffsetRatio = 0.043;
    /// <summary>缩略图右边缘与标题文本左缘的间隙（避免截进标题文字）。</summary>
    public const double IconTitleGapRatio = 0.001;

    /// <summary>右侧卡池信息栏区域：x 79%–100%，y 8%–48%。</summary>
    public static PixelRegion PanelRegion(FrameSnapshot frame)
    {
        var x = (int)(frame.Width * 0.79);
        var y = (int)(frame.Height * 0.08);
        return new PixelRegion(x, y, frame.Width - x, (int)(frame.Height * 0.40));
    }

    /// <summary>左侧卡池列表区域（含当前选中条目的缩略图与池名）。</summary>
    public static PixelRegion SidebarRegion(FrameSnapshot frame)
    {
        var y = (int)(frame.Height * SidebarTop);
        return new PixelRegion(0, y, Math.Min(frame.Width, (int)(frame.Width * SidebarRight)),
            Math.Min(frame.Height - y, (int)(frame.Height * (SidebarBottom - SidebarTop))));
    }

    /// <summary>旧的固定区域（右侧信息栏下方的 UP 圆头像行）：仅在左侧列表定位失败时兜底。</summary>
    public static PixelRegion IconRegionOf(FrameSnapshot frame)
    {
        var x = (int)(frame.Width * 0.812);
        var y = (int)(frame.Height * 0.390);
        var width = Math.Min(frame.Width - x, (int)(frame.Width * 0.166));
        var height = Math.Min(frame.Height - y, (int)(frame.Height * 0.080));
        return new PixelRegion(Math.Max(0, x), Math.Max(0, y), Math.Max(0, width), Math.Max(0, height));
    }

    public static async Task<GachaBannerReading?> ReadAsync(FrameSnapshot frame, IGachaOcrEngine ocr, CancellationToken token)
    {
        try
        {
            var items = await ocr.ReadAsync(frame, PanelRegion(frame), 2, OcrPreprocessing.Original, token).ConfigureAwait(false);
            var reading = Interpret(frame, items, ocr.Vocabulary);
            if (reading is null) return null;
            var icon = await LocateIconAsync(frame, reading.Name, ocr, token).ConfigureAwait(false);
            return icon is { } located ? reading with { IconRegion = located } : reading;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 在左侧卡池列表里找当前选中卡池的缩略图：OCR 左侧栏 → 找到与池名最接近的白色标题文本 →
    /// 缩略图位于标题左侧。找不到标题时返回 null（调用方退回旧区域）。
    /// </summary>
    public static async Task<PixelRegion?> LocateIconAsync(FrameSnapshot frame, string poolName, IGachaOcrEngine ocr, CancellationToken token)
    {
        try
        {
            var items = await ocr.ReadAsync(frame, SidebarRegion(frame), 2, OcrPreprocessing.Original, token).ConfigureAwait(false);
            return LocateIconFromItems(frame, poolName, items);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>纯函数：从左侧栏 OCR 结果定位选中卡池缩略图区域。</summary>
    public static PixelRegion? LocateIconFromItems(FrameSnapshot frame, string poolName, IReadOnlyList<GachaOcrItem>? items)
    {
        if (items is null || items.Count == 0) return null;
        var target = CleanName(poolName);
        if (target.Length < MinNameChars) return null;
        GachaOcrItem? best = null;
        var bestScore = 0.0;
        foreach (var item in items)
        {
            var text = CleanName(item.Text);
            if (text.Length < MinNameChars || text.Length > MaxNameChars) continue;
            // 标题不在最顶部（「观测」标题栏）也不在最底部（按钮区）。
            if (item.Box.Cy < frame.Height * 0.12 || item.Box.Cy > frame.Height * 0.75) continue;
            if (item.Box.Cx > frame.Width * SidebarRight) continue;
            var score = GachaOcrText.Similarity(text, target);
            if (text.Contains(target, StringComparison.Ordinal) || target.Contains(text, StringComparison.Ordinal))
                score = Math.Max(score, 0.85);
            if (score > bestScore) { best = item; bestScore = score; }
        }
        if (best is null || bestScore < 0.55) return null;
        var title = best.Value;
        var x0 = Math.Max(0, (int)Math.Round(frame.Width * IconLeftRatio));
        var x1 = Math.Min(frame.Width, (int)Math.Round(title.Box.X0 - frame.Width * IconTitleGapRatio));
        var y0 = Math.Max(0, (int)Math.Round(title.Cy - frame.Height * IconTopOffsetRatio));
        var y1 = Math.Min(frame.Height, (int)Math.Round(title.Cy + frame.Height * IconBottomOffsetRatio));
        var width = x1 - x0;
        var height = y1 - y0;
        if (width < frame.Width * 0.03 || height < frame.Height * 0.03) return null;
        return new PixelRegion(x0, y0, width, height);
    }

    /// <summary>纯函数：把右侧信息栏的 OCR 结果解析成卡池名与类别；识别不到标题时返回 null。</summary>
    public static GachaBannerReading? Interpret(FrameSnapshot frame, IReadOnlyList<GachaOcrItem>? items,
        GachaOcrVocabulary? vocabulary = null)
    {
        vocabulary ??= GachaOcrVocabulary.Default;
        if (items is null || items.Count == 0) return null;
        var entries = new List<(GachaOcrItem Item, string Text)>(items.Count);
        foreach (var item in items)
        {
            var text = CleanName(item.Text);
            if (text.Length > 0) entries.Add((item, text));
        }
        if (entries.Count == 0) return null;

        // 标题 = 最高的、像卡池名的文本行（说明行/时间行/徽标都明显更矮）。
        var minTitleHeight = frame.Height * TitleHeightRatio;
        (GachaOcrItem Item, string Text)? tallest = null;
        foreach (var entry in entries)
        {
            if (entry.Item.Box.Height < minTitleHeight) continue;
            if (!IsPlausibleName(entry.Text) || vocabulary.IsUiLabel(entry.Text)) continue;
            if (tallest is null || entry.Item.Box.Height > tallest.Value.Item.Box.Height) tallest = entry;
        }
        if (tallest is null) return null;

        // 长标题可能被 OCR 拆成同一行/相邻两行的两块：把高度相近且紧邻标题的块按从左到右拼回去。
        var head = tallest.Value.Item;
        var parts = entries
            .Where(entry => entry.Item.Box.Height >= head.Box.Height * 0.6
                && Math.Abs(entry.Item.Cy - head.Cy) <= head.Box.Height * 1.25
                && entry.Item.Box.X0 >= head.Box.X0 - head.Box.Height * 3
                && entry.Item.Box.X1 <= head.Box.X1 + head.Box.Height * 6)
            .OrderBy(entry => Math.Round(entry.Item.Cy / Math.Max(1, head.Box.Height * 0.5)))
            .ThenBy(entry => entry.Item.Box.X0)
            .Select(entry => entry.Text)
            .ToList();
        var title = parts.Aggregate("", GachaOcrText.JoinFragments);
        if (!IsPlausibleName(title)) title = tallest.Value.Text;

        // 类别徽标：与五个分类名之一高度相似的小字行（如「羁点观测」），标题行本身不参与。
        var category = "";
        var categoryScore = 0.0;
        foreach (var entry in entries)
        {
            if (entry.Item.Box.Height >= minTitleHeight) continue;
            var (matched, score) = MatchCategory(entry.Text, vocabulary);
            if (matched.Length == 0 || score <= categoryScore) continue;
            // 徽标只占一行，不能把下方较长的说明行（如「4次观测必定获得四星及以上内容」）当成类别。
            if (score < CategorySimilarity && entry.Text.Length > 6) continue;
            category = matched;
            categoryScore = score;
        }

        // 倒计时行在类别徽标下方（「15天10小时」），命中即为限定池；常驻池（恒序/恒常）没有这一行。
        var isLimited = false;
        var countdown = "";
        foreach (var entry in entries)
        {
            if (entry.Item.Box.Height >= minTitleHeight) continue;
            if (!IsCountdownText(entry.Text)) continue;
            isLimited = true;
            if (countdown.Length == 0) countdown = entry.Text;
        }
        // 类别本身是常驻时，即便 OCR 把某行误读成倒计时也按常驻处理。
        if (IsStandardCategory(category)) { isLimited = false; countdown = ""; }

        var icon = IconRegionOf(frame);
        if (icon.Width <= 0 || icon.Height <= 0) return null;
        return new GachaBannerReading(frame, title, category, icon, isLimited, countdown);
    }

    /// <summary>去掉空白与首尾装饰符号（「」·— 等），保留池名本体。</summary>
    public static string CleanName(string? raw)
    {
        var text = GachaOcrText.NormalizeName(raw);
        if (text.Length == 0) return "";
        const string trim = "「」『』【】[]()（）<>《》·•・—–-~～!！?？:：,，.。、\"'“”‘’";
        return text.Trim(trim.ToCharArray());
    }

    /// <summary>允许汉字、假名、英文及常见标题标点，排除纯数字和倒计时。</summary>
    public static bool IsPlausibleName(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length is < MinNameChars or > MaxNameChars || IsCountdownText(value)) return false;
        var letters = 0;
        foreach (var ch in value)
        {
            if (ch is >= '\u3400' and <= '\u9FFF' or >= '\u3040' and <= '\u30ff' || char.IsAsciiLetter(ch))
            { letters++; continue; }
            if (char.IsAsciiDigit(ch) || ch is '·' or '・' or '—' or '-' or '～' or '~' or ' ' or '　' or '\'' or '’') continue;
            return false;
        }
        return letters >= MinNameChars;
    }

    /// <summary>倒计时正则：15天10小时 / 15天10小时23分 / 3天 / 23小时 等。</summary>
    [GeneratedRegex(@"\d+\s*(?:天|小时|日|時間|days?\b|hours?\b|d(?=\d|\s|$)|h(?=\d|\s|$))", RegexOptions.IgnoreCase)]
    private static partial Regex CountdownPattern();

    /// <summary>文本行是否像"限时倒计时"：含天数/小时数且不是时间点（时间点带冒号，如 12:30）。</summary>
    public static bool IsCountdownText(string? text)
    {
        var value = GachaOcrText.Normalize(text);
        if (value.Length == 0 || value.Contains(':')) return false;
        return CountdownPattern().IsMatch(value);
    }

    /// <summary>是否常驻类别：恒序/恒常对应的灵子常驻与角色常驻，没有倒计时、UP 不随卡池更新。</summary>
    public static bool IsStandardCategory(string? category) =>
        category is "灵子常驻" or "角色常驻";

    /// <summary>把 OCR 文本匹配到五个分类名之一；返回分类名与相似度（0 表示不匹配）。</summary>
    public static (string Category, double Score) MatchCategory(string? text, GachaOcrVocabulary? vocabulary = null)
    {
        vocabulary ??= GachaOcrVocabulary.Default;
        var value = GachaOcrText.Normalize(text);
        if (value.Length == 0) return ("", 0);
        if (vocabulary.Category(text) is { } exact) return (exact, 1.0);
        if (vocabulary.PreserveNames([value])) return ("", 0);
        var best = "";
        var score = 0.0;
        foreach (var category in GachaCategories.All)
        {
            var ratio = GachaOcrText.Similarity(value, category);
            if (ratio > score) { best = category; score = ratio; }
        }
        return (best, score);
    }
}
