using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.CharacterGift;

/// <summary>角色送礼 1920×1080 基准布局、ROI 与像素特征工具。</summary>
public static class CharacterGiftLayout
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;

    // ── 页面标题与通用锚点 ──
    public static readonly PixelRegion TopLeftTitleRegion = new(65, 20, 150, 58);
    public static readonly PixelRegion BottomDetailTabRegion = new(680, 995, 160, 55);

    // ── 角色界面（按 C 进入） ──
    public const int AvatarColumnX = 82;
    public const int AvatarFirstY = 152;
    public const int AvatarPitchY = 98;
    public const int VisibleAvatarSlots = 9;
    public static readonly PixelRegion AvatarColumnSignatureRegion = new(42, 118, 82, 845);
    public static readonly ClientPoint AvatarScrollDownFrom = new(82, 740);
    public static readonly ClientPoint AvatarScrollDownTo = new(82, 250);
    public static readonly ClientPoint AvatarScrollUpFrom = new(82, 250);
    public static readonly ClientPoint AvatarScrollUpTo = new(82, 740);

    public static readonly PixelRegion CharacterNameRegion = new(1450, 238, 280, 66);
    public static readonly ClientPoint AffinityBadgeClick = new(1160, 860);
    public static readonly PixelRegion AffinityProgressRegion = new(1070, 820, 185, 102);

    // ── 赠礼对话界面（点击好感度花朵进入） ──
    public static readonly PixelRegion DialogueGiftButtonRegion = new(1430, 545, 340, 72);
    public static readonly ClientPoint DialogueGiftButtonFallback = new(1545, 582);
    public static readonly PixelRegion DialogueCharacterNameRegion = new(810, 815, 300, 68);

    // ── 赠礼底部礼物栏 ──
    public static readonly PixelRegion AffinityRewardRegion = new(650, 119, 620, 76);
    public static readonly PixelRegion DailyLimitRegion = new(1455, 38, 325, 50);
    public static readonly PixelRegion DailyLimitValueRegion = new(1650, 38, 130, 50);

    public const int GiftCardFirstX = 342;
    public const int GiftCardWidth = 122;
    public const int GiftCardPitchX = 143;
    public const int GiftCardTopY = 896;
    public const int GiftCardHeight = 134;
    public const int VisibleGiftCardSlots = 8;

    public static readonly PixelRegion GiftStripSignatureRegion = new(340, 896, 1130, 136);
    public static readonly ClientPoint GiftStripScrollRightFrom = new(1320, 960);
    public static readonly ClientPoint GiftStripScrollRightTo = new(460, 960);

    // ── 动态数量条（以检测到的蓝底白勾确认按钮中心为基准反推） ──
    public static readonly PixelRegion ConfirmButtonSearchRegion = new(200, 815, 1520, 70);
    public const int ConfirmOffsetMinX = -320;
    public const int ConfirmOffsetMinusX = -277;
    public const int ConfirmOffsetPlusX = -101;
    public const int ConfirmOffsetMaxX = -60;
    public const int ConfirmQtyRoiLeftOffset = -245;
    public const int ConfirmQtyRoiWidth = 110;
    public const int ConfirmQtyRoiTopY = 832;
    public const int ConfirmQtyRoiHeight = 36;

    public static ClientPoint AvatarSlotCenter(int slotIndex) =>
        new(AvatarColumnX, AvatarFirstY + slotIndex * AvatarPitchY);

    public static PixelRegion GiftCardRect(int slotIndex) =>
        new(GiftCardFirstX + slotIndex * GiftCardPitchX, GiftCardTopY, GiftCardWidth, GiftCardHeight);

    public static ClientPoint GiftCardCenter(int slotIndex) => GiftCardCenter(GiftCardRect(slotIndex));

    public static ClientPoint GiftCardCenter(PixelRegion cardRect) =>
        new(cardRect.X + cardRect.Width / 2, cardRect.Y + cardRect.Height / 2);

    public static PixelRegion GiftCardHeartSearchRect(int slotIndex) => GiftCardHeartSearchRect(GiftCardRect(slotIndex));

    public static PixelRegion GiftCardHeartSearchRect(PixelRegion cardRect) =>
        new(Math.Max(0, cardRect.X - 2), Math.Max(0, cardRect.Y - 4), 34, 32);

    public static PixelRegion GiftCardStockRect(int slotIndex) => GiftCardStockRect(GiftCardRect(slotIndex));

    public static PixelRegion GiftCardStockRect(PixelRegion cardRect) =>
        new(cardRect.X + 6, cardRect.Y + 104, cardRect.Width - 12, 30);

    /// <summary>
    /// 动态检测底部礼物栏中所有实际存在的礼物卡片区域（按 X 从左到右排序）。
    /// 兼容“≥9 种礼物左对齐”与“≤8 种礼物居中排布（1~8 张任意数量）”，彻底不依赖固定的首卡 X 坐标。
    /// 原理：每张礼物卡底部（y=1004..1026）具稳定深灰中性库存条，卡身上下内缘（y=902,906,994,998）呈高亮浅底，
    /// 卡片间距恒定约 143px；按列聚合特征后滑动窗口打分 + 非极大值抑制（NMS）。
    /// </summary>
    public static IReadOnlyList<PixelRegion> DetectGiftCardRects(FrameSnapshot frame)
    {
        if (frame.Width < ReferenceWidth || frame.Height < ReferenceHeight)
            return [];

        const int scanMinX = 180;
        const int scanMaxX = 1740;
        const int candMinX = 220;
        const int candMaxX = 1580;
        const int minCardPitch = 128;

        var span = frame.Pixels.Span;
        var colBar = new double[frame.Width];
        var colTop = new double[frame.Width];

        ReadOnlySpan<int> barRows = [1004, 1006, 1024, 1026];
        ReadOnlySpan<int> topRows = [902, 906, 994, 998];

        for (var x = scanMinX; x < scanMaxX; x++)
        {
            var barHits = 0;
            for (var r = 0; r < barRows.Length; r++)
            {
                var off = barRows[r] * frame.Stride + x * 4;
                var b = span[off];
                var g = span[off + 1];
                var red = span[off + 2];
                var lum = (red * 299 + g * 587 + b * 114) / 1000;
                var sat = Math.Max(red, Math.Max(g, b)) - Math.Min(red, Math.Min(g, b));
                if (lum <= 115 && sat <= 35) barHits++;
            }
            colBar[x] = barHits / 4.0;

            var topHits = 0;
            for (var r = 0; r < topRows.Length; r++)
            {
                var off = topRows[r] * frame.Stride + x * 4;
                var b = span[off];
                var g = span[off + 1];
                var red = span[off + 2];
                var lum = (red * 299 + g * 587 + b * 114) / 1000;
                if (lum >= 165) topHits++;
            }
            colTop[x] = topHits / 4.0;
        }

        var candidates = new List<(int X, double Score)>();
        for (var cx = candMinX; cx <= candMaxX; cx += 2)
        {
            double sumBar = 0;
            double sumTop = 0;
            var samples = 0;
            for (var x = cx + 8; x < cx + GiftCardWidth - 8; x += 2)
            {
                sumBar += colBar[x];
                sumTop += colTop[x];
                samples++;
            }

            var barMean = sumBar / samples;
            var topMean = sumTop / samples;
            if (barMean < 0.78 || topMean < 0.48)
                continue;

            double flankBar = 0;
            for (var d = 1; d <= 10; d += 2)
                flankBar += colBar[cx - d] + colBar[cx + GiftCardWidth + d];
            var flankMean = flankBar / 10.0;

            var score = barMean * 1.5 + topMean - flankMean * 1.2;
            if (score >= 1.65)
                candidates.Add((cx, score));
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var picked = new List<int>(VisibleGiftCardSlots);
        foreach (var cand in candidates)
        {
            var overlap = false;
            for (var i = 0; i < picked.Count; i++)
            {
                if (Math.Abs(cand.X - picked[i]) < minCardPitch)
                {
                    overlap = true;
                    break;
                }
            }
            if (!overlap)
                picked.Add(cand.X);
        }

        picked.Sort();
        var rects = new List<PixelRegion>(picked.Count);
        for (var i = 0; i < picked.Count; i++)
            rects.Add(new PixelRegion(picked[i], GiftCardTopY, GiftCardWidth, GiftCardHeight));
        return rects;
    }

    public static QuantityBarControls QuantityBarFromConfirm(ClientPoint confirmCenter)
    {
        var y = Math.Clamp(confirmCenter.Y, 820, 875);
        var minBtn = new ClientPoint(Math.Clamp(confirmCenter.X + ConfirmOffsetMinX, 40, ReferenceWidth - 40), y);
        var minusBtn = new ClientPoint(Math.Clamp(confirmCenter.X + ConfirmOffsetMinusX, 40, ReferenceWidth - 40), y);
        var plusBtn = new ClientPoint(Math.Clamp(confirmCenter.X + ConfirmOffsetPlusX, 40, ReferenceWidth - 40), y);
        var maxBtn = new ClientPoint(Math.Clamp(confirmCenter.X + ConfirmOffsetMaxX, 40, ReferenceWidth - 40), y);
        var qtyX = Math.Clamp(confirmCenter.X + ConfirmQtyRoiLeftOffset, 0, ReferenceWidth - ConfirmQtyRoiWidth);
        var qtyY = Math.Clamp(y - 17, 0, ReferenceHeight - ConfirmQtyRoiHeight);
        var qtyRoi = new PixelRegion(qtyX, qtyY, ConfirmQtyRoiWidth, ConfirmQtyRoiHeight);
        return new(minBtn, minusBtn, qtyRoi, plusBtn, maxBtn, confirmCenter);
    }

    /// <summary>统计区域内鲜红/珊瑚红像素数量（用于二次核验红心偏好标记，避免模板误报）。</summary>
    public static int CountRedHeartPixels(FrameSnapshot frame, PixelRegion region)
    {
        var span = frame.Pixels.Span;
        var count = 0;
        var xEnd = Math.Min(frame.Width, region.X + region.Width);
        var yEnd = Math.Min(frame.Height, region.Y + region.Height);
        for (var y = Math.Max(0, region.Y); y < yEnd; y++)
        {
            var rowOff = y * frame.Stride;
            for (var x = Math.Max(0, region.X); x < xEnd; x++)
            {
                var off = rowOff + x * 4;
                var b = span[off];
                var g = span[off + 1];
                var r = span[off + 2];
                if (r >= 145 && r - g >= 40 && r - b >= 40) count++;
            }
        }
        return count;
    }

    /// <summary>检测卡片槽位是否实际存在礼物卡片（卡片中部具有非暗色高亮面板与底栏深灰库存条）。</summary>
    public static bool HasGiftCardSurface(FrameSnapshot frame, int slotIndex)
    {
        var rect = GiftCardRect(slotIndex);
        var span = frame.Pixels.Span;
        // 卡片底栏（y+106..y+128）呈深灰半透明条，而卡片上部（y+12..y+92）通常较亮且色彩丰富。
        // 空槽位时该区域为背景景深，亮度分布与边框对比弱。
        long brightPixels = 0;
        long darkBarPixels = 0;
        long sampleTop = 0;
        long sampleBar = 0;
        for (var y = rect.Y + 10; y < rect.Y + 95; y += 3)
        {
            var rowOff = y * frame.Stride;
            for (var x = rect.X + 8; x < rect.X + rect.Width - 8; x += 3)
            {
                var off = rowOff + x * 4;
                var b = span[off];
                var g = span[off + 1];
                var r = span[off + 2];
                var lum = (r * 299 + g * 587 + b * 114) / 1000;
                var sat = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (lum >= 145 || sat >= 45) brightPixels++;
                sampleTop++;
            }
        }
        for (var y = rect.Y + 106; y < rect.Y + 128; y += 2)
        {
            var rowOff = y * frame.Stride;
            for (var x = rect.X + 10; x < rect.X + rect.Width - 10; x += 3)
            {
                var off = rowOff + x * 4;
                var lum = (span[off + 2] * 299 + span[off + 1] * 587 + span[off] * 114) / 1000;
                if (lum <= 115) darkBarPixels++;
                sampleBar++;
            }
        }
        return sampleTop > 0 && sampleBar > 0
            && (double)brightPixels / sampleTop >= 0.18
            && (double)darkBarPixels / sampleBar >= 0.45;
    }

    /// <summary>测量浅底深字区域内深色墨迹的水平跨度（像素），用于在单字 1 模板兜底时排除 10/11 等多位数。</summary>
    public static int MeasureDarkGlyphWidth(FrameSnapshot frame, PixelRegion region)
    {
        var span = frame.Pixels.Span;
        var minX = int.MaxValue;
        var maxX = int.MinValue;
        var xEnd = Math.Min(frame.Width, region.X + region.Width);
        var yEnd = Math.Min(frame.Height, region.Y + region.Height);
        for (var y = Math.Max(0, region.Y); y < yEnd; y++)
        {
            var rowOff = y * frame.Stride;
            for (var x = Math.Max(0, region.X); x < xEnd; x++)
            {
                var off = rowOff + x * 4;
                var lum = (span[off + 2] * 299 + span[off + 1] * 587 + span[off] * 114) / 1000;
                if (lum < 140)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                }
            }
        }
        return minX <= maxX ? maxX - minX + 1 : 0;
    }

    /// <summary>两帧指定区域的平均绝对像素差（用于稳定等待与滚动判底）。</summary>
    public static double MeanAbsoluteDifference(FrameSnapshot a, FrameSnapshot b, PixelRegion region, int step = 3)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 255.0;
        var sa = a.Pixels.Span;
        var sb = b.Pixels.Span;
        long total = 0;
        long count = 0;
        var xEnd = Math.Min(a.Width, region.X + region.Width);
        var yEnd = Math.Min(a.Height, region.Y + region.Height);
        for (var y = Math.Max(0, region.Y); y < yEnd; y += step)
        {
            var rowOffA = y * a.Stride;
            var rowOffB = y * b.Stride;
            for (var x = Math.Max(0, region.X); x < xEnd; x += step)
            {
                var offA = rowOffA + x * 4;
                var offB = rowOffB + x * 4;
                total += Math.Abs(sa[offA] - sb[offB])
                    + Math.Abs(sa[offA + 1] - sb[offB + 1])
                    + Math.Abs(sa[offA + 2] - sb[offB + 2]);
                count += 3;
            }
        }
        return count > 0 ? (double)total / count : 0.0;
    }
}

/// <summary>动态反推得到的数量条各控件位置。</summary>
public sealed record QuantityBarControls(
    ClientPoint MinButton,
    ClientPoint MinusButton,
    PixelRegion QuantityTextRegion,
    ClientPoint PlusButton,
    ClientPoint MaxButton,
    ClientPoint ConfirmButton);
