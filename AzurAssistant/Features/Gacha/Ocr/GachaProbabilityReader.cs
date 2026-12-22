using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>概率说明页「概率提升对象」里的一张 UP 卡：名称、星级、出率文本、卡片截图区域与截图所在帧。</summary>
public sealed record GachaUpEntry(string Name, int Stars, string Rate, PixelRegion Card, FrameSnapshot? Frame = null);

/// <summary>观测详情「查看详情（概率说明）」页读取结果：卡池名、UP 列表与是否已经翻到页面底部的「详情说明」。</summary>
public sealed record GachaProbabilityReading(string PoolName, IReadOnlyList<GachaUpEntry> Entries, bool DetailFooterVisible = false);

/// <summary>
/// 从观测详情弹窗的「概率说明」页（查看详情页签）读取「概率提升对象」：五星 / 四星 UP 名称、出率与卡片图区域。
/// 实拍 2560×1440 整帧实测（面板 = 亮色大白块 (279,307)-(2269,1068)，局部 OCR 整帧坐标）：
///   概率说明 (395,341) · 查看详情 (971,365) · 历史记录 (1457,362)
///   池名「+一刃入鞘」(457,441) · 概率提升对象 (499,502)
///   占五星出率的100% (505,575) → 斩尽妖影 (513,649,138×46) → 卡片 (494,622)-(1244,759)（750×137）
///   占四星出率的50%  (505,811) → 庭有时雨 (514,885) / 汁石就是力量 (1313,886) → 卡片 (495,858)-(1245,995)（750×137）
/// 卡片矩形由名字 OCR 框推算：左 = 文字左 − 0.0074W，顶 = 文字中心 − 0.0351H，宽 0.2930W，高 0.0951H（均按帧比例，随分辨率缩放）。
/// 列表底部有渐隐遮罩：被截断的下一行卡片没有可读名字，自然不会被收录。
/// </summary>
public static class GachaProbabilityReader
{
    /// <summary>卡片左边缘相对名字文字左缘的偏移（19 / 2560）。</summary>
    public const double CardLeftOffset = 0.0074;
    /// <summary>卡片顶边相对名字文字中心线的偏移（50.5 / 1440）。</summary>
    public const double CardTopOffset = 0.0351;
    /// <summary>卡片宽度（750 / 2560）。</summary>
    public const double CardWidthRatio = 0.2930;
    /// <summary>卡片高度（137 / 1440）。</summary>
    public const double CardHeightRatio = 0.0951;
    /// <summary>UP 名字行最小高度（36 / 1440）。</summary>
    public const double NameHeightRatio = 0.025;
    /// <summary>
    /// 概率说明弹窗的回退区域（按帧比例）：实拍 2560×1440 面板 (279,307)-(2269,1068)。
    /// 实机上弹窗右侧与「观测」主界面白底卡池信息栏连成一片，亮色大块填充率只有 0.69，FindPanel 检测不到，
    /// 因此读取前先试 FindPanel，为 null 时用这个比例区域（Interpret 仍会校验「概率说明 + 概率提升对象」，区域不准只会返回 null）。
    /// </summary>
    public const double FallbackLeft = 0.109;
    public const double FallbackTop = 0.213;
    public const double FallbackRight = 0.886;
    public const double FallbackBottom = 0.742;

    private const string Decoration = "+＋·•・★☆✦✧＊*「」『』【】[]()（）<>《》—–-~～!！?？:：,，.。、\"'“”‘’ ";
    private static readonly Regex RateRegex = new(@"占\s*([一二三四五])\s*星\s*出率[^\d]*(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled);
    private static readonly Regex StarsDigitRegex = new(@"占\s*([345])\s*星", RegexOptions.Compiled);

    /// <summary>概率说明弹窗区域：优先用亮色大面板检测（FindPanel），检测不到时用实拍比例区域。</summary>
    public static PixelRegion PanelRegion(FrameSnapshot frame)
    {
        if (GachaPanelLayout.FindPanel(frame) is { } panel) return panel;
        var x = (int)Math.Round(frame.Width * FallbackLeft);
        var y = (int)Math.Round(frame.Height * FallbackTop);
        var width = Math.Max(1, (int)Math.Round(frame.Width * (FallbackRight - FallbackLeft)));
        var height = Math.Max(1, (int)Math.Round(frame.Height * (FallbackBottom - FallbackTop)));
        width = Math.Min(width, frame.Width - x);
        height = Math.Min(height, frame.Height - y);
        return new PixelRegion(Math.Max(0, x), Math.Max(0, y), Math.Max(1, width), Math.Max(1, height));
    }

    /// <summary>读取「概率说明」页；画面不是该页面或读不到「概率提升对象」时返回 null（最多按 scale 1 / 2 各试一次）。
    /// requireTitle=false 用于已经确认在本页、但滚动后顶部标题被卷走时继续读下半页。</summary>
    public static async Task<GachaProbabilityReading?> ReadAsync(FrameSnapshot frame, IGachaOcrEngine ocr, CancellationToken token,
        bool requireTitle = true) =>
        (await ProbeAsync(frame, ocr, token, requireTitle).ConfigureAwait(false)).Reading;

    /// <summary>
    /// 一次面板 OCR 同时给出两件事：① 与 ReadAsync 同口径的解析结果（读全时为非 null）；
    /// ② 画面是否带有概率说明页特征文字（页签/标题/出率行/「详情说明」）——用于区分
    /// 「停在概率说明页但滚动位置不在顶部（往下拖回顶再读）」与「这个详情页根本不是概率说明页（直接放弃，不空转）」。
    /// </summary>
    public static async Task<(GachaProbabilityReading? Reading, bool LooksLikeProbabilityPage)> ProbeAsync(
        FrameSnapshot frame, IGachaOcrEngine ocr, CancellationToken token, bool requireTitle = true)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(ocr);
        var panel = PanelRegion(frame);
        var looks = false;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var scale = attempt == 0 ? 1 : 2;
                IReadOnlyList<GachaOcrItem> items;
                try
                {
                    items = await ocr.ReadAsync(frame, panel, scale, OcrPreprocessing.Original, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue;
                }
                looks |= HasProbabilitySigns(items);
                var reading = Interpret(frame, panel, items, requireTitle);
                if (reading is not null) return (reading, true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return (null, looks);
    }

    /// <summary>OCR 文本里是否带有概率说明页的特征：「概率说明 / 概率提升对象 / 查看详情 / 详情说明 / 出率行」。</summary>
    public static bool HasProbabilitySigns(IReadOnlyList<GachaOcrItem>? items)
    {
        if (items is null) return false;
        foreach (var item in items)
        {
            var text = GachaOcrText.Normalize(item.Text);
            if (text.Length == 0) continue;
            if (text.Contains("概率说明", StringComparison.Ordinal)
                || text.Contains("概率提升对象", StringComparison.Ordinal)
                || text.Contains("查看详情", StringComparison.Ordinal)
                || text.Contains("详情说明", StringComparison.Ordinal)
                || text.Contains("出率", StringComparison.Ordinal)
                || RateRegex.IsMatch(text))
                return true;
        }
        return false;
    }

    /// <summary>当前 OCR 结果里是否已经露出底部的「详情说明」（查看详情页读全的标志）。</summary>
    public static bool HasDetailFooter(IReadOnlyList<GachaOcrItem>? items)
    {
        if (items is null) return false;
        foreach (var item in items)
        {
            var text = GachaOcrText.Normalize(item.Text);
            if (text.Length == 0) continue;
            if (text.Contains("详情说明", StringComparison.Ordinal)) return true;
            if (text.Contains("详情", StringComparison.Ordinal) && text.Contains("说明", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>在面板底部区域单独检测「详情说明」，供翻页循环判断是否已经读完整页。</summary>
    public static async Task<bool> DetailFooterVisibleAsync(FrameSnapshot frame, IGachaOcrEngine ocr, CancellationToken token)
    {
        var panel = PanelRegion(frame);
        var top = panel.Y + (int)(panel.Height * 0.72);
        var region = new PixelRegion(panel.X, top, panel.Width, Math.Max(1, panel.Y + panel.Height - top));
        try
        {
            var items = await ocr.ReadAsync(frame, region, 2, OcrPreprocessing.Original, token).ConfigureAwait(false);
            return HasDetailFooter(items);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    /// <summary>跨帧 / 跨卡池合并 UP 名单：按角色名去重（保留首次出现的顺序、星级与出率），直到读完所有帧。</summary>
    public static GachaProbabilityReading Merge(IEnumerable<GachaProbabilityReading> readings)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<GachaUpEntry>();
        var pool = "";
        var footer = false;
        foreach (var reading in readings)
        {
            if (reading is null) continue;
            if (pool.Length == 0 && reading.PoolName.Length > 0) pool = reading.PoolName;
            footer |= reading.DetailFooterVisible;
            foreach (var entry in reading.Entries)
            {
                var name = CleanUpName(entry.Name);
                if (name.Length == 0 || !seen.Add(name)) continue;
                entries.Add(entry with { Name = name });
            }
        }
        return new GachaProbabilityReading(pool, entries, footer);
    }

    /// <summary>
    /// 纯函数：把概率说明面板的 OCR 结果解析成卡池名 + UP 列表。
    /// 必须看到「概率说明」与「概率提升对象」，再解析「占X星出率的N%」分类行与其下的名字行，写不到名字时返回 null。
    /// </summary>
    public static GachaProbabilityReading? Interpret(FrameSnapshot frame, PixelRegion panel, IReadOnlyList<GachaOcrItem>? items,
        bool requireTitle = true)
    {
        if (frame is null || items is null || items.Count == 0) return null;
        var hasTitle = false;
        GachaOcrItem? anchor = null;
        foreach (var item in items)
        {
            var text = GachaOcrText.Normalize(item.Text);
            if (text.Length == 0) continue;
            if (text.Contains("概率说明", StringComparison.Ordinal)) hasTitle = true;
            if (text.Contains("概率提升对象", StringComparison.Ordinal) && (anchor is null || item.Box.Y0 < anchor.Value.Box.Y0))
                anchor = item;
        }
        if (requireTitle && (!hasTitle || anchor is null)) return null;
        // 滚动后顶部标题/「概率提升对象」可能已卷出可视区域：此时把面板顶部当作名单起点，只按星级分类行取名字。
        var listTop = anchor?.Cy ?? panel.Y;

        // 池名：位于「概率提升对象」上方、像卡池名的文本行（「+一刃入鞘」去掉装饰符号 → 一刃入鞘），排除标题与页签。
        var pool = "";
        if (anchor is not null)
        {
            foreach (var item in items.OrderBy(i => i.Box.Y0))
            {
                if (item.Cy >= listTop) continue;
                var text = CleanUpName(item.Text);
                if (text.Contains("概率") || text.Contains("详情") || text.Contains("记录")) continue;
                if (!GachaBannerReader.IsPlausibleName(text)) continue;
                pool = text;
                break;
            }
        }

        // 分类行：「占五星出率的100%」/「占四星出率的50%」（OCR 可能在行首带多余符号）。
        var sections = new List<(int Stars, string Rate, double Top)>();
        foreach (var item in items)
        {
            var text = GachaOcrText.Normalize(item.Text);
            var match = RateRegex.Match(text);
            var stars = 0;
            if (match.Success)
            {
                stars = ParseStars(match.Groups[1].Value);
                sections.Add((stars, match.Groups[2].Value + "%", item.Box.Y0));
                continue;
            }
            match = StarsDigitRegex.Match(text);
            if (match.Success) sections.Add((int.Parse(match.Groups[1].Value), "", item.Box.Y0));
        }
        sections.Sort((a, b) => a.Top.CompareTo(b.Top));
        if (sections.Count == 0) return null;

        var entries = new List<GachaUpEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var s = 0; s < sections.Count; s++)
        {
            var (stars, rate, top) = sections[s];
            var bottom = s + 1 < sections.Count ? sections[s + 1].Top : double.MaxValue;
            foreach (var item in items.OrderBy(i => i.Box.Y0))
            {
                if (item.Box.Y0 <= top || item.Box.Y0 >= bottom) continue;
                if (item.Box.Height < frame.Height * NameHeightRatio) continue;
                var text = CleanUpName(item.Text);
                if (text.Contains("出率") || text.Contains("概率") || text.Contains("详情说明")
                    || text.Contains("查看详情") || text.Contains("历史记录")) continue;
                if (!GachaBannerReader.IsPlausibleName(text)) continue;
                if (!seen.Add(text)) continue;
                entries.Add(new GachaUpEntry(text, stars, rate, CardRegion(frame, panel, item), frame));
            }
        }
        if (entries.Count == 0) return null;
        return new GachaProbabilityReading(pool, entries, HasDetailFooter(items));
    }

    /// <summary>清除名字前后的装饰符号（+、星形符号、括号、空白等）。</summary>
    public static string CleanUpName(string? raw)
    {
        var text = GachaOcrText.Normalize(raw);
        return text.Length == 0 ? "" : text.Trim(Decoration.ToCharArray());
    }

    /// <summary>由名字 OCR 框推算卡片区域（按帧比例偏移），并裁剪到面板内。</summary>
    public static PixelRegion CardRegion(FrameSnapshot frame, PixelRegion panel, GachaOcrItem name)
    {
        var width = (int)Math.Round(frame.Width * CardWidthRatio);
        var height = (int)Math.Round(frame.Height * CardHeightRatio);
        var x = (int)Math.Round(name.Box.X0 - frame.Width * CardLeftOffset);
        var y = (int)Math.Round(name.Cy - frame.Height * CardTopOffset);
        var panelRight = panel.X + panel.Width;
        var panelBottom = panel.Y + panel.Height;
        x = Math.Clamp(x, panel.X, Math.Max(panel.X, panelRight - 1));
        y = Math.Clamp(y, panel.Y, Math.Max(panel.Y, panelBottom - 1));
        width = Math.Clamp(width, 1, Math.Max(1, panelRight - x));
        height = Math.Clamp(height, 1, Math.Max(1, panelBottom - y));
        return new PixelRegion(x, y, width, height);
    }

    private static int ParseStars(string value) => value switch
    {
        "五" or "5" => 5,
        "四" or "4" => 4,
        "三" or "3" => 3,
        _ => 0,
    };
}
