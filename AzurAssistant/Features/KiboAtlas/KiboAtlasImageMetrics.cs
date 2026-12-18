using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.KiboAtlas;

/// <summary>底部栏上识别出的一张完整卡片几何与解锁初判。</summary>
public readonly record struct DetectedStripCard(int Left, int Right, double CyanRatio, bool? Unlocked)
{
    public int CenterX => (Left + Right) / 2;
}

/// <summary>右侧生态记录区检测出的单张任务卡片区域与浅金色完成态信号。</summary>
public readonly record struct EcoRecordBadge(
    int TopY,
    int BottomY,
    double GreenAxpRatio,
    double GoldRightDelta,
    bool LooksCompleted,
    PixelRegion TextRegion);

/// <summary>纯像素度量工具（只读 BGRA32 <see cref="FrameSnapshot"/>，不依赖 OpenCV/WPF，便于离线单测）。</summary>
public static class KiboAtlasImageMetrics
{
    public const double BadgeCyanUnlockedThreshold = 0.15;
    public const double BadgeCyanLockedThreshold = 0.06;
    public const double CompletedGreenAxpThreshold = 0.03;
    public const double CompletedGoldRightThreshold = 38.0;

    /// <summary>动态扫描底部卡片栏，返回完整可见的卡片区间及右上角徽章解锁初判。</summary>
    public static IReadOnlyList<DetectedStripCard> DetectBottomStripCards(FrameSnapshot frame, KiboAtlasBottomStrip strip)
    {
        var scanMinX = Math.Max(0, strip.ViewportLeft - 12);
        var scanMaxX = Math.Min(frame.Width - 1, strip.ViewportRight + 10);
        var scanTopY = Math.Clamp(strip.PaperScanTopY, 0, frame.Height - 1);
        var scanBottomY = Math.Clamp(strip.PaperScanBottomY, scanTopY, frame.Height - 1);
        var bandRows = scanBottomY - scanTopY + 1;
        var pixels = frame.Pixels.Span;

        var isPaperCol = new bool[scanMaxX - scanMinX + 1];
        for (var x = scanMinX; x <= scanMaxX; x++)
        {
            var hits = 0;
            for (var y = scanTopY; y <= scanBottomY; y++)
            {
                var idx = y * frame.Stride + x * 4;
                int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];
                // 纸张底色与选中金框均偏暖且亮度高，一并纳入避免选中卡片左侧被金框装饰截短。
                if (r >= 220 && g >= 185 && b >= 100 && r >= g - 6) hits++;
            }
            isPaperCol[x - scanMinX] = hits * 10 >= bandRows * 6;
        }

        var cards = new List<DetectedStripCard>();
        var i = 0;
        while (i < isPaperCol.Length)
        {
            if (!isPaperCol[i])
            {
                i++;
                continue;
            }
            var startIdx = i;
            while (i < isPaperCol.Length && isPaperCol[i]) i++;
            var runWidth = i - startIdx;
            if (runWidth < 78) continue;

            var left = scanMinX + startIdx;
            var right = left + strip.CardWidth;
            if (left < strip.ViewportLeft || right > strip.ViewportRight) continue;

            var badgeRegion = new PixelRegion(
                Math.Clamp(right - strip.BadgeWidth + 2, 0, frame.Width - 1),
                Math.Clamp(strip.TopY + strip.BadgeOffsetY, 0, frame.Height - 1),
                Math.Min(strip.BadgeWidth, frame.Width - Math.Clamp(right - strip.BadgeWidth + 2, 0, frame.Width - 1)),
                Math.Min(strip.BadgeHeight, frame.Height - Math.Clamp(strip.TopY + strip.BadgeOffsetY, 0, frame.Height - 1)));
            var cyan = CyanBadgeRatio(frame, badgeRegion);
            bool? unlocked = cyan >= BadgeCyanUnlockedThreshold
                ? true
                : cyan <= BadgeCyanLockedThreshold
                    ? false
                    : null;
            cards.Add(new DetectedStripCard(left, right, cyan, unlocked));
        }
        return cards;
    }

    /// <summary>判断总览网格某格是否实际存在卡片（末页可能不满 21 张）。</summary>
    public static bool DoesOverviewCardExist(FrameSnapshot frame, KiboAtlasOverviewGrid grid, int row, int col)
    {
        var card = grid.CardRegion(row, col);
        var x0 = Math.Clamp(card.X + 10, 0, frame.Width - 1);
        var x1 = Math.Clamp(card.X + Math.Min(120, card.Width - 10), x0 + 1, frame.Width);
        var y0 = Math.Clamp(card.Y + 4, 0, frame.Height - 1);
        var y1 = Math.Clamp(card.Y + 26, y0 + 1, frame.Height);
        var pixels = frame.Pixels.Span;
        var total = 0;
        var paper = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var idx = y * frame.Stride + x * 4;
                int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];
                if (r >= 215 && g >= 200 && b >= 180) paper++;
                total++;
            }
        }
        if (total == 0 || (double)paper / total < 0.45) return false;

        // The last page can show a bright sky in empty cells. Look for strokes in the
        // fixed number header as well as paper, excluding the border and status badge.
        var strokes = 0;
        for (var y = y0 + 1; y < y1; y++)
        {
            var offset = y * frame.Stride + x0 * 4 + 1;
            for (var x = x0; x < x1 - 8; x++, offset += 4)
                if (x >= 2 && Math.Abs(pixels[offset] - pixels[offset - 8]) > 30 && ++strokes >= 32)
                    return true;
        }
        return false;
    }

    // 翻页时标题和左右箭头不动，但两页卡片会同时出现在网格内。
    // 非末页应铺满网格，末页只允许末尾留空。
    internal static bool IsOverviewAligned(FrameSnapshot frame, KiboAtlasOverviewGrid grid, bool hasNext)
    {
        var count = 0;
        for (var row = 0; row < grid.Rows; row++)
        for (var col = 0; col < grid.Columns; col++)
        {
            if (DoesOverviewCardExist(frame, grid, row, col))
            {
                if (row * grid.Columns + col != count) return false;
                count++;
            }
            else if (hasNext) return false;
        }
        return count != 0;
    }

    // 只比对编号区域，避开动态徽章、角色图案和鼠标所在的翻页箭头。
    internal static bool SameOverviewHeaders(FrameSnapshot before, FrameSnapshot after, KiboAtlasOverviewGrid grid)
    {
        if (!before.SameClientSurface(after)) return false;
        var a = before.Pixels.Span;
        var b = after.Pixels.Span;
        for (var row = 0; row < grid.Rows; row++)
        for (var col = 0; col < grid.Columns; col++)
        {
            var box = grid.NoRegion(row, col);
            var width = Math.Min(box.Width, 112);
            var changed = 0;
            for (var y = box.Y; y < box.Y + box.Height; y++)
            {
                var offset = y * before.Stride + box.X * 4 + 1;
                for (var x = 0; x < width; x++, offset += 4)
                    if (Math.Abs(a[offset] - b[offset]) > 32) changed++;
            }
            if (changed * 20 > width * box.Height) return false;
        }
        return true;
    }

    public static double OverviewCardCyanRatio(FrameSnapshot frame, KiboAtlasOverviewGrid grid, int row, int col)
    {
        var badge = grid.BadgeRegion(row, col);
        return CyanBadgeRatio(frame, new PixelRegion(badge.X, badge.Y, badge.Width, badge.Height));
    }

    public static bool IsOverviewCardUnlocked(FrameSnapshot frame, KiboAtlasOverviewGrid grid, int row, int col) =>
        OverviewCardCyanRatio(frame, grid, row, col) >= BadgeCyanUnlockedThreshold;

    /// <summary>计算区域内青蓝色图志徽章像素占比。</summary>
    public static double CyanBadgeRatio(FrameSnapshot frame, PixelRegion region)
    {
        var x0 = Math.Clamp(region.X, 0, frame.Width);
        var y0 = Math.Clamp(region.Y, 0, frame.Height);
        var x1 = Math.Clamp(region.X + region.Width, x0, frame.Width);
        var y1 = Math.Clamp(region.Y + region.Height, y0, frame.Height);
        if (x1 <= x0 || y1 <= y0) return 0;

        var pixels = frame.Pixels.Span;
        var total = (x1 - x0) * (y1 - y0);
        var hits = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var idx = y * frame.Stride + x * 4;
                int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];
                if (b - r > 20 && g - r > 15) hits++;
            }
        }
        return total > 0 ? (double)hits / total : 0;
    }

    /// <summary>检测右侧生态记录区的每条任务卡片，同时提取完成态视觉信号（绿字 AXP / 浅金底色）。</summary>
    public static IReadOnlyList<EcoRecordBadge> DetectEcoRecordBadges(FrameSnapshot frame, KiboAtlasRegion ecoRegion)
    {
        var x0 = Math.Clamp(ecoRegion.X + 20, 0, frame.Width - 1);
        var x1 = Math.Clamp(ecoRegion.X + 100, x0 + 1, frame.Width);
        var y0 = Math.Clamp(ecoRegion.Y, 0, frame.Height - 1);
        var y1 = Math.Clamp(ecoRegion.Y + ecoRegion.Height, y0 + 1, frame.Height);
        var pixels = frame.Pixels.Span;

        var darkRows = new bool[y1 - y0];
        var cols = x1 - x0;
        for (var y = y0; y < y1; y++)
        {
            var dark = 0;
            for (var x = x0; x < x1; x++)
            {
                var idx = y * frame.Stride + x * 4;
                var avg = (pixels[idx] + pixels[idx + 1] + pixels[idx + 2]) / 3;
                if (avg < 95) dark++;
            }
            darkRows[y - y0] = dark * 100 >= cols * 45;
        }

        var rawBadges = new List<(int Top, int Bottom)>();
        var ry = 0;
        while (ry < darkRows.Length)
        {
            if (!darkRows[ry])
            {
                ry++;
                continue;
            }
            var start = ry;
            var gap = 0;
            while (ry < darkRows.Length)
            {
                if (darkRows[ry])
                {
                    gap = 0;
                }
                else
                {
                    gap++;
                    if (gap > 1) break;
                }
                ry++;
            }
            var end = ry - gap - 1;
            if (end - start + 1 >= 14)
                rawBadges.Add((y0 + start, y0 + end));
        }

        if (rawBadges.Count == 0) return [];

        var results = new List<EcoRecordBadge>(rawBadges.Count);
        var textX = Math.Clamp(ecoRegion.X + 110, 0, frame.Width - 1);
        var textW = Math.Clamp(ecoRegion.Width - 125, 20, frame.Width - textX);
        var rightX0 = Math.Clamp(ecoRegion.X + ecoRegion.Width - 85, 0, frame.Width - 1);
        var rightX1 = Math.Clamp(ecoRegion.X + ecoRegion.Width - 30, rightX0 + 1, frame.Width);
        var badgeX0 = Math.Clamp(ecoRegion.X + 15, 0, frame.Width - 1);
        var badgeX1 = Math.Clamp(ecoRegion.X + 85, badgeX0 + 1, frame.Width);

        for (var idxBadge = 0; idxBadge < rawBadges.Count; idxBadge++)
        {
            var (top, bottom) = rawBadges[idxBadge];
            var mid = (top + bottom) / 2;

            // 1. 左侧黑底内的绿色 AXP 字样（完成态特征）。
            var greenHits = 0;
            var badgeTotal = 0;
            for (var y = top; y <= bottom; y++)
            {
                for (var x = badgeX0; x < badgeX1; x++)
                {
                    var p = y * frame.Stride + x * 4;
                    int b = pixels[p], g = pixels[p + 1], r = pixels[p + 2];
                    if (g - r > 20 && g - b > 20) greenHits++;
                    badgeTotal++;
                }
            }
            var greenRatio = badgeTotal > 0 ? (double)greenHits / badgeTotal : 0;

            // 2. 卡片右端 R-B 色差（浅金色完成底色显著高于普通灰白底）。
            var ry0 = Math.Clamp(mid - 24, ecoRegion.Y, frame.Height - 1);
            var ry1 = Math.Clamp(mid + 24, ry0 + 1, frame.Height);
            long rbSum = 0;
            var rightTotal = 0;
            for (var y = ry0; y < ry1; y++)
            {
                for (var x = rightX0; x < rightX1; x++)
                {
                    var p = y * frame.Stride + x * 4;
                    rbSum += pixels[p + 2] - pixels[p];
                    rightTotal++;
                }
            }
            var goldDelta = rightTotal > 0 ? (double)rbSum / rightTotal : 0;
            var looksCompleted = greenRatio >= CompletedGreenAxpThreshold || goldDelta >= CompletedGoldRightThreshold;

            var minTop = idxBadge == 0
                ? ecoRegion.Y
                : Math.Max(ecoRegion.Y, (mid + (rawBadges[idxBadge - 1].Top + rawBadges[idxBadge - 1].Bottom) / 2) / 2);
            var maxBottom = idxBadge == rawBadges.Count - 1
                ? ecoRegion.Y + ecoRegion.Height
                : Math.Min(ecoRegion.Y + ecoRegion.Height, (mid + (rawBadges[idxBadge + 1].Top + rawBadges[idxBadge + 1].Bottom) / 2) / 2);
            var cardTop = Math.Max(minTop, mid - 43);
            var cardBottom = Math.Min(maxBottom, mid + 43);
            var textRegion = new PixelRegion(textX, cardTop, textW, Math.Max(16, cardBottom - cardTop));

            results.Add(new EcoRecordBadge(top, bottom, greenRatio, goldDelta, looksCompleted, textRegion));
        }

        return results;
    }
}
