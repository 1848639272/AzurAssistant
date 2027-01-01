using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 观测详情「查看详情（概率说明）」页的完整读取，就四步：
/// ① 读当前屏；② 见到「详情说明」→ 读完收工；③ 没见到就上滑一点再看；④ 画面不动 = 已到底，停。
/// 手势只用拖动（本作滚轮在观测详情弹窗上无效，真机 2026-12-20 实测两个方向画面都不动；
/// 拖动翻页是图志功能在同款游戏画面上验证过的手势），不做方向/手势探测。
/// </summary>
public static class GachaDetailScanner
{
    public sealed record Options
    {
        /// <summary>最多上滑次数（防止页面异常时无限翻页）。</summary>
        public int MaxScrolls { get; set; } = 12;
        /// <summary>每次拖动后等待画面稳定的时间。</summary>
        public int ScrollDelayMs { get; set; } = 650;
        /// <summary>打开详情页后等待「概率说明 + 概率提升对象」显示完整的轮询次数（转场/渐显没完成就读会漏）。</summary>
        public int ReadyPolls { get; set; } = 8;
        /// <summary>首屏读不到标题时（弹窗保留了上次滚动位置）向下拖回顶部的最多次数。</summary>
        public int RewindDrags { get; set; } = 4;
    }

    /// <summary>拖动手势的起止点（必须在弹窗范围内）。实拍 2560×1440 面板 279,307,1990,761。</summary>
    public const double DragXRatio = 0.44;
    public const double DragFromYRatio = 0.50;
    public const double DragToYRatio = 0.28;
    /// <summary>拖动后光标归位的固定点（弹窗内容区中心，归一化约 0.443,0.371）。</summary>
    public const double PointerXRatio = 0.44;
    public const double PointerYRatio = 0.37;

    /// <summary>滚动读取整页 UP 名单；读不到任何条目返回 null。</summary>
    public static async Task<GachaProbabilityReading?> ScanAsync(IGachaGameSession session, IGachaOcrEngine ocr,
        FrameSnapshot startFrame, Action<string>? log, CancellationToken token, Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(ocr);
        var cfg = options ?? new Options();
        await session.ActivateAsync(token).ConfigureAwait(false);

        // 一次拖动翻页：downward=true 从下往上拖 = 内容下翻；false 从上往下拖 = 内容上翻（回顶）。
        // 返回滚动后的帧与画面是否变化。拖动会把光标留在终点 → 拖完把光标移回固定点再截帧，
        // 否则前后两帧光标像素不同，SameVisual 会把「光标移动」误判成「页面滚动」。
        async Task<(FrameSnapshot Frame, bool Changed)> DragStepAsync(bool downward, CancellationToken ct)
        {
            FrameSnapshot before;
            for (var attempt = 0; ; attempt++)
            {
                before = await session.CaptureAsync(ct).ConfigureAwait(false);
                var from = new ClientPoint((int)(before.Width * DragXRatio), (int)(before.Height * (downward ? DragFromYRatio : DragToYRatio)));
                var to = new ClientPoint((int)(before.Width * DragXRatio), (int)(before.Height * (downward ? DragToYRatio : DragFromYRatio)));
                try
                {
                    await session.DragAsync(before, from, to, ct).ConfigureAwait(false);
                    break;
                }
                catch (ObservationInvalidatedException) when (attempt < 2)
                {
                    // 行动前画面过期（截帧/缩放偶发超限）：重抓一帧再拖；连 3 次都失败就抛给上层按「单池失败」处理。
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }
            }
            try
            {
                var home = await session.CaptureAsync(ct).ConfigureAwait(false);
                await session.MovePointerAsync(home,
                    new ClientPoint((int)(home.Width * PointerXRatio), (int)(home.Height * PointerYRatio)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 归位失败只影响变化判定精度，不中断读取 */ }
            await Task.Delay(cfg.ScrollDelayMs, ct).ConfigureAwait(false);
            var after = await session.CaptureAsync(ct).ConfigureAwait(false);
            return (after, !SameVisual(before, after));
        }

        // ① 先等页面显示完整（转场/渐显没完成就读会漏，真机「第二个卡池没显示全就切走」）。
        // ProbeAsync 同时带回画面是否带概率说明页特征文字：停在概率说明页但滚动位置不在顶部（重开弹窗
        // 不回顶 → 往下拖回顶再读）与根本不是概率说明页（如角色常驻详情页，读不到「概率说明 / 概率提升对象 /
        // 出率行」→ 3 次轮询确认后直接放弃，不拖动空转——真机 2026-12-21 00:13 恒常观测详情页曾空转约 80 秒）。
        var frame = startFrame;
        var ready = false;
        var looksLikePage = false;
        for (var wait = 0; wait < Math.Max(1, cfg.ReadyPolls); wait++)
        {
            frame = await session.CaptureAsync(token).ConfigureAwait(false);
            var probe = await GachaProbabilityReader.ProbeAsync(frame, ocr, token).ConfigureAwait(false);
            ready = probe.Reading is not null;
            looksLikePage |= probe.LooksLikeProbabilityPage;
            if (ready) break;
            // 逐次留痕：这段等待此前完全没有日志，真机 23:12 曾静默 10 秒以上无法定位。
            log?.Invoke($"[抽卡 OCR] 查看详情：概率说明标题未读到，等待页面显示完整（{wait + 1}/{cfg.ReadyPolls}）");
            if (wait >= 2 && !looksLikePage)
            {
                log?.Invoke("[抽卡 OCR] 查看详情：当前详情页不是「概率说明」页（读不到「概率说明 / 概率提升对象 / 出率行」），放弃本池详情页");
                return null;
            }
            await Task.Delay(cfg.ScrollDelayMs, token).ConfigureAwait(false);
        }
        if (!ready)
        {
            if (!looksLikePage)
            {
                log?.Invoke("[抽卡 OCR] 查看详情：当前详情页不是「概率说明」页（读不到「概率说明 / 概率提升对象 / 出率行」），放弃本池详情页");
                return null;
            }
            // 首屏读不到标题：多半是弹窗保留了上次的滚动位置（重开不回顶）→ 向下拖回顶部再读。
            for (var i = 0; i < Math.Max(1, cfg.RewindDrags); i++)
            {
                (frame, var changed) = await DragStepAsync(downward: false, token).ConfigureAwait(false);
                if (await GachaProbabilityReader.ReadAsync(frame, ocr, token).ConfigureAwait(false) is not null || !changed)
                    break;
            }
        }

        // 光标移到弹窗内固定点：拖动手势用绝对坐标不依赖光标位置，这里只是让每次截帧时光标位置一致。
        // 先重抓一帧再移：上面的 OCR 等待可能已超过观察帧有效期，拿旧帧移光标会报「行动前画面过期」。
        try
        {
            frame = await session.CaptureAsync(token).ConfigureAwait(false);
            await session.MovePointerAsync(frame,
                new ClientPoint((int)(frame.Width * PointerXRatio), (int)(frame.Height * PointerYRatio)), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log?.Invoke($"[抽卡 OCR] 查看详情：光标移入弹窗失败（{ex.Message}），继续读取");
        }

        // ③④ 逐屏读取：读当前屏 → 见到「详情说明」就停；没见到就上滑一点再看；画面不动 = 已到底。
        var readings = new List<GachaProbabilityReading>();
        var sawFooter = false;
        for (var step = 0; step <= cfg.MaxScrolls; step++)
        {
            // 首屏要看到「概率提升对象」标题；上滑后标题被卷走，按已知页面继续读下半页。
            var reading = await GachaProbabilityReader.ReadAsync(frame, ocr, token, requireTitle: readings.Count == 0).ConfigureAwait(false)
                ?? await GachaProbabilityReader.ReadAsync(frame, ocr, token, requireTitle: false).ConfigureAwait(false);
            if (reading is not null)
            {
                readings.Add(reading);
                sawFooter |= reading.DetailFooterVisible;
                log?.Invoke($"[抽卡 OCR] 查看详情第 {step + 1} 屏：UP {reading.Entries.Count} 项，详情说明={reading.DetailFooterVisible}");
            }
            else
            {
                log?.Invoke($"[抽卡 OCR] 查看详情第 {step + 1} 屏：未读到概率提升对象");
            }
            if (!sawFooter) sawFooter = await GachaProbabilityReader.DetailFooterVisibleAsync(frame, ocr, token).ConfigureAwait(false);
            if (sawFooter || step == cfg.MaxScrolls) break;
            // 首屏什么都没读到（不是概率说明页/内容完全不符）：再上滑也是空转，直接放弃。
            if (step == 0 && readings.Count == 0)
            {
                log?.Invoke("[抽卡 OCR] 查看详情：首屏未读到「概率提升对象」，放弃本池详情页");
                return null;
            }
            (frame, var changed) = await DragStepAsync(downward: true, token).ConfigureAwait(false);
            if (!changed)
            {
                log?.Invoke("[抽卡 OCR] 查看详情上滑后画面未变化，已到页面底部");
                break;
            }
        }

        // 跨屏按角色名去重合并（同一角色在滚动重叠区域出现两次只留一份）。
        var merged = GachaProbabilityReader.Merge(readings);
        if (merged.Entries.Count == 0)
        {
            log?.Invoke($"[抽卡 OCR] 查看详情未读到任何 UP（详情说明={sawFooter}），放弃本池详情页");
            return null;
        }
        log?.Invoke($"[抽卡 OCR] 查看详情读全={merged.DetailFooterVisible}：池「{merged.PoolName}」，UP {merged.Entries.Count} 项");
        return merged;
    }

    /// <summary>两帧画面是否基本一致（抽样比对），用于判断拖动后页面是否真的滚动了。</summary>
    public static bool SameVisual(FrameSnapshot a, FrameSnapshot b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        var pa = a.Pixels.Span;
        var pb = b.Pixels.Span;
        if (pa.Length != pb.Length) return false;
        var step = Math.Max(4, pa.Length / 2000);
        var different = 0;
        for (var i = 0; i < pa.Length; i += step)
            if (Math.Abs(pa[i] - pb[i]) > 14 && ++different >= 5) return false;
        return true;
    }

    /// <summary>区域内两帧是否基本一致（抽样比对），用于判断点击缩略图后海报区是否真的换了卡池。</summary>
    public static bool SameRegion(FrameSnapshot a, FrameSnapshot b, PixelRegion region)
    {
        if (a.Width != b.Width || a.Height != b.Height || a.Stride != b.Stride) return false;
        var pa = a.Pixels.Span;
        var pb = b.Pixels.Span;
        var stride = a.Stride;
        var x0 = Math.Clamp(region.X, 0, a.Width - 1);
        var y0 = Math.Clamp(region.Y, 0, a.Height - 1);
        var x1 = Math.Clamp(region.X + region.Width, x0 + 1, a.Width);
        var y1 = Math.Clamp(region.Y + region.Height, y0 + 1, a.Height);
        var different = 0;
        var stepY = Math.Max(2, (y1 - y0) / 40);
        for (var y = y0; y < y1; y += stepY)
        {
            for (var x = x0; x < x1; x += 7)
            {
                var i = y * stride + x * 4;
                if (i + 2 >= pa.Length || i + 2 >= pb.Length) continue;
                if ((Math.Abs(pa[i] - pb[i]) > 14 || Math.Abs(pa[i + 1] - pb[i + 1]) > 14 || Math.Abs(pa[i + 2] - pb[i + 2]) > 14)
                    && ++different >= 5)
                    return false;
            }
        }
        return true;
    }
}

/// <summary>
/// 观测主界面左侧卡池列表：从像素亮度分带找出卡池缩略图的纵向中心，逐个点击并读右侧类别徽标，
/// 直到选中目标分类（如「灵子常驻」）。缩略图只有选中项显示池名，所以不能靠文字定位未选中项。
/// 分带位置来自实拍 1920×1080 主界面截图实测：x 10..80 列亮度 >75 的连续带中心约 257/412/582/742。
/// </summary>
public static class GachaPoolSwitcher
{
    public const double ColumnLeft = 0.005;
    public const double ColumnRight = 0.042;
    public const double ClickX = 0.045;
    public const double TopRatio = 0.14;
    public const double BottomRatio = 0.82;
    public const int BrightnessThreshold = 75;
    public const double MinBandRatio = 0.04;
    /// <summary>相邻亮带间隙小于帧高 2% 时视为同一张海报（海报内的暗色装饰会把一张图切成多段）。</summary>
    public const double MergeGapRatio = 0.02;
    /// <summary>两张不同海报的中心至少相隔帧高 9%，过滤装饰亮块造成的误检。</summary>
    public const double MinCenterGapRatio = 0.09;

    /// <summary>
    /// 切池校验区：右侧海报/展示区。点击列在 x≈4.5%，光标不会落进本区，前后帧对比不受光标像素干扰。
    /// 真机换池后海报区必然变化；配合 GachaDetailScanner.SameRegion 判定「点击后画面未变化」
    /// （该位置本来就是当前选中池，或点击未生效），全程不看池名。
    /// </summary>
    public static PixelRegion SwitchCheckRegion(FrameSnapshot frame) =>
        new((int)(frame.Width * 0.32), (int)(frame.Height * 0.58), (int)(frame.Width * 0.65), (int)(frame.Height * 0.22));

    /// <summary>选中左侧列表中指定分类的卡池，返回该池的主界面读取结果；找不到返回 null。</summary>
    public static async Task<GachaBannerReading?> SelectCategoryAsync(IGachaGameSession session, IGachaOcrEngine ocr,
        string category, Action<string>? log, CancellationToken token)
    {
        await session.ActivateAsync(token).ConfigureAwait(false);
        var frame = await session.CaptureAsync(token).ConfigureAwait(false);
        var rows = DetectBannerRows(frame);
        log?.Invoke($"[抽卡 OCR] 左侧卡池列表检出 {rows.Count} 个缩略图，寻找「{category}」");
        foreach (var y in rows)
        {
            var current = await GachaBannerReader.ReadAsync(frame, ocr, token).ConfigureAwait(false);
            if (current is not null && current.Category == category) return current;
            // OCR 读当前池名耗时较长，点击前必须重抓新帧（导航输入只接受 600ms 内的观察）。
            var clickFrame = await session.CaptureAsync(token).ConfigureAwait(false);
            await session.ClickAsync(clickFrame, new ClientPoint((int)(clickFrame.Width * ClickX), (int)y), token).ConfigureAwait(false);
            await Task.Delay(650, token).ConfigureAwait(false);
            frame = await session.CaptureAsync(token).ConfigureAwait(false);
        }
        var last = await GachaBannerReader.ReadAsync(frame, ocr, token).ConfigureAwait(false);
        return last is not null && last.Category == category ? last : null;
    }

    /// <summary>纯函数：在左侧缩略图列里按亮度分带，返回候选缩略图中心的 y（参考帧坐标）。</summary>
    public static List<double> DetectBannerRows(FrameSnapshot frame)
    {
        var pixels = frame.Pixels.Span;
        var stride = frame.Stride;
        var x0 = Math.Clamp((int)(frame.Width * ColumnLeft), 0, Math.Max(0, frame.Width - 1));
        var x1 = Math.Clamp((int)(frame.Width * ColumnRight), x0 + 1, frame.Width);
        var y0 = Math.Clamp((int)(frame.Height * TopRatio), 0, Math.Max(0, frame.Height - 1));
        var y1 = Math.Clamp((int)(frame.Height * BottomRatio), y0 + 1, frame.Height);
        var bands = new List<(int Begin, int End)>();
        var start = -1;
        for (var y = y0; y <= y1; y++)
        {
            long sum = 0;
            var count = 0;
            for (var x = x0; x < x1; x++)
            {
                var i = y * stride + x * 4;
                if (i + 2 >= pixels.Length) break;
                sum += (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
                count++;
            }
            var bright = count > 0 && sum / count >= BrightnessThreshold;
            if (bright)
            {
                if (start < 0) start = y;
                if (y == y1) bands.Add((start, y));
                continue;
            }
            if (start >= 0) bands.Add((start, y - 1));
            start = -1;
        }
        if (start >= 0) bands.Add((start, y1));

        // 海报内部常有暗色装饰/文字把一张图切成多个亮带：间隙很近的合并成一张海报。
        var minBand = frame.Height * MinBandRatio;
        var mergeGap = frame.Height * MergeGapRatio;
        var merged = new List<(int Begin, int End)>();
        foreach (var band in bands)
        {
            // 必须先合并再按最小高度过滤：一张海报被暗装饰切成两段时，每段都可能不足最小高度，
            // 若先过滤会把整张海报丢掉（实测真机误检正是这个形态）。
            if (merged.Count > 0 && band.Begin - merged[^1].End <= mergeGap)
                merged[^1] = (merged[^1].Begin, band.End);
            else
                merged.Add(band);
        }
        merged.RemoveAll(b => b.End - b.Begin + 1 < minBand);
        // 合并后若中心仍过近（装饰亮块），保留面积更大的那张。
        var rows = new List<double>();
        foreach (var band in merged.OrderByDescending(b => b.End - b.Begin))
        {
            var center = (band.Begin + band.End) / 2.0;
            if (rows.Any(r => Math.Abs(r - center) < frame.Height * MinCenterGapRatio)) continue;
            rows.Add(center);
        }
        rows.Sort();
        return rows;
    }
}
