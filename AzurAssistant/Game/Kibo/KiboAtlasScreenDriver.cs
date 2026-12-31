using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Kibo;

/// <summary>
/// <see cref="IKiboAtlasDriver"/> 的本地客户端实现：模板匹配认页面、像素度量识别底部卡片与任务状态、
/// PP-OCRv5 识别编号/名称/生态记录，并通过拖动或底部栏滚轮翻页。
/// </summary>
public sealed class KiboAtlasScreenDriver(
    TaskContext context,
    TemplateCatalog templates,
    KiboAtlasLayout layout,
    PpOcrReader ocr,
    string? logDirectory = null) : IKiboAtlasDriver
{
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan EnsureTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(220);
    public static readonly TimeSpan ActionSettle = TimeSpan.FromMilliseconds(550);
    public static readonly TimeSpan ScrollSettle = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan UnknownGrace = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan FrameStallWarning = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan FrameStallTolerance = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StaleFrameRetryDelay = TimeSpan.FromMilliseconds(350);
    public const int InputAttempts = 4;
    public const int MaxRecoveryEscapes = 3;
    public const int MaxPrevPageTurns = 30;
    public const int MaxDumps = 40;

    private static readonly (KiboAtlasPage Page, string Key)[] PageKeys =
    [
        (KiboAtlasPage.Detail, "detail"),
        (KiboAtlasPage.Overview, "overview"),
    ];

    private TimeSpan _after = Stopwatch.GetElapsedTime(0);
    private long _lastId;
    private FrameSnapshot? _overviewFrame;
    private bool _sizeLogged;
    private Stopwatch? _stallClock;
    private double _stalledStage;
    private string? _dumpDirectory;
    private int _dumped;

    internal KiboAtlasPage DetectPage(FrameSnapshot frame)
    {
        foreach (var (page, key) in PageKeys)
            if (MatchesTemplate(frame, key)) return page;
        // 与家园中枢一致：同时确认左上角邮件锚点与底部「星临图志」纯文字模板才判定为主菜单。
        if (MatchesTemplate(frame, "mainMenuAnchor") && MatchTemplate(frame, "mainMenu") is not null)
            return KiboAtlasPage.MainMenu;
        return KiboAtlasPage.Unknown;
    }

    private TemplateMatch? MatchTemplate(FrameSnapshot frame, string key)
    {
        foreach (var id in layout.TemplateVariants(key))
            if (templates.Match(frame, id) is { } match) return match;
        return null;
    }

    private bool MatchesTemplate(FrameSnapshot frame, string key) =>
        MatchTemplate(frame, key) is not null;

    public async Task<KiboAtlasPage> DetectCurrentPageAsync(CancellationToken token) =>
        DetectPage(await FrameAsync(token));

    public async Task EnsureOverviewFirstPageAsync(CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(EnsureTimeout);
        var escapes = 0;

        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                var page = DetectPage(frame);

                if (page == KiboAtlasPage.Overview)
                    break;

                if (page == KiboAtlasPage.Detail)
                {
                    context.Log("当前在详情页，按 ESC 返回图志总览页");
                    await PressEscapeAsync(deadline.Token);
                    await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                    continue;
                }

                if (page == KiboAtlasPage.MainMenu)
                {
                    context.Log("当前在主菜单，点击「星临图志」进入总览页");
                    await ActAsync("点击主菜单「星临图志」", async current =>
                    {
                        if (DetectPage(current) != KiboAtlasPage.MainMenu)
                            throw new InputUnavailableException("点击前画面已离开主菜单。");
                        var target = MatchTemplate(current, "mainMenu")?.Center
                            ?? new ClientPoint(layout.MainMenuEntry.X, layout.MainMenuEntry.Y);
                        await context.Input.ClickMenuAsync(current, target, deadline.Token);
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), deadline.Token);
                    }, deadline.Token);
                    await WaitUntilAsync("等待星临图志总览页", current => DetectPage(current) == KiboAtlasPage.Overview, PageTimeout, deadline.Token);
                    break;
                }

                // 大世界或转场中：先短等一帧稳定，再按 ESC 呼出主菜单。
                await context.Execution.DelayAsync(UnknownGrace, deadline.Token);
                var fresh = await FrameAsync(deadline.Token);
                if (DetectPage(fresh) != KiboAtlasPage.Unknown) continue;

                if (escapes >= MaxRecoveryEscapes)
                {
                    await DumpAsync("atlas-entry-failed", fresh);
                    throw new InputUnavailableException($"连续 {MaxRecoveryEscapes} 次按 ESC 仍未能进入主菜单或星临图志。");
                }

                escapes++;
                context.Log($"未识别到图志界面，按 ESC 尝试打开主菜单（{escapes}/{MaxRecoveryEscapes}）");
                await PressEscapeAsync(deadline.Token);
                await context.Execution.DelayAsync(ActionSettle, deadline.Token);
            }

            // 如果停在总览第 2 页及以后，先翻回第 1 页。
            for (var turn = 0; turn < MaxPrevPageTurns; turn++)
            {
                var frame = await StableOverviewAsync(deadline.Token);
                if (!MatchesTemplate(frame, "overviewPrevArrow"))
                    return;
                context.Log($"总览页存在上一页箭头，向左翻页（{turn + 1}/{MaxPrevPageTurns}）");
                await TurnOverviewPageAsync(next: false, deadline.Token);
            }
            throw new InputUnavailableException("总览页向左翻页次数超过上限，未能回到第 1 页。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"等待进入星临图志总览第 1 页超时（{EnsureTimeout.TotalSeconds:0} 秒）。");
        }
    }

    private async Task<FrameSnapshot> StableOverviewAsync(CancellationToken token)
    {
        FrameSnapshot? previous = null;
        var grid = layout.OverviewGrid;
        var stable = await WaitUntilAsync("等待图志总览卡片停稳", frame =>
        {
            if (DetectPage(frame) != KiboAtlasPage.Overview ||
                !KiboAtlasImageMetrics.IsOverviewAligned(frame, grid, MatchesTemplate(frame, "overviewNextArrow")))
            {
                previous = null;
                return false;
            }
            if (previous is not null && context.Execution.IsObservationCurrent(previous) &&
                frame.SystemTimestamp - previous.SystemTimestamp >= TimeSpan.FromMilliseconds(120) &&
                KiboAtlasImageMetrics.SameOverviewHeaders(previous, frame, grid))
                return true;
            previous = frame;
            return false;
        }, PageTimeout, token);
        _overviewFrame = stable;
        return stable;
    }

    public async Task<IReadOnlyList<OverviewCardInfo>> ReadOverviewPageAsync(CancellationToken token)
    {
        var frame = await StableOverviewAsync(token);

        var grid = layout.OverviewGrid;
        var results = new List<OverviewCardInfo>(grid.Rows * grid.Columns);
        for (var r = 0; r < grid.Rows; r++)
        {
            for (var c = 0; c < grid.Columns; c++)
            {
                token.ThrowIfCancellationRequested();
                if (!KiboAtlasImageMetrics.DoesOverviewCardExist(frame, grid, r, c))
                    continue;

                var noRegion = grid.NoRegion(r, c);
                var texts = await ocr.ReadAsync(frame, token,
                    new PixelRegion(noRegion.X, noRegion.Y, noRegion.Width, noRegion.Height), scale: 2);
                var no = texts
                    .Select(t => KiboAtlasParser.NormalizeNo(t.Text))
                    .FirstOrDefault(n => n is not null);
                if (no is null || results.Count > 0 && KiboAtlasParser.CompareNo(results[^1].No, no) >= 0)
                {
                    var retry = await ocr.ReadAsync(frame, token,
                        new PixelRegion(noRegion.X, noRegion.Y, noRegion.Width, noRegion.Height), scale: 3);
                    no = retry.Select(t => KiboAtlasParser.NormalizeNo(t.Text)).FirstOrDefault(n => n is not null);
                }
                var unlocked = KiboAtlasImageMetrics.IsOverviewCardUnlocked(frame, grid, r, c);
                var center = grid.CardCenter(r, c);
                results.Add(new OverviewCardInfo(r, c, no, unlocked, center.X, center.Y));
            }
        }
        return results;
    }

    public async Task<bool> HasOverviewNextPageAsync(CancellationToken token)
    {
        var frame = _overviewFrame ?? await StableOverviewAsync(token);
        return MatchesTemplate(frame, "overviewNextArrow");
    }

    public async Task TurnOverviewPageAsync(bool next, CancellationToken token)
    {
        var point = next ? layout.OverviewNextArrow : layout.OverviewPrevArrow;
        var arrow = next ? "overviewNextArrow" : "overviewPrevArrow";
        var source = _overviewFrame ?? await StableOverviewAsync(token);
        await ActAsync($"图志总览向{(next ? "右" : "左")}翻页", async current =>
        {
            if (DetectPage(current) != KiboAtlasPage.Overview)
                throw new InputUnavailableException("翻页前已离开图志总览。");
            // 补点前若页面已在变化，直接观察结果，不能再翻一页。
            if (!MatchesTemplate(current, arrow) ||
                !KiboAtlasImageMetrics.SameOverviewHeaders(source, current, layout.OverviewGrid)) return;
            await context.Input.ClickMenuAsync(current, new ClientPoint(point.X, point.Y), token);
            await context.Execution.DelayAsync(PollInterval, token);
        }, token);
        _overviewFrame = null;
        await context.Execution.DelayAsync(ActionSettle, token);
        // ReadAfterAsync 可能立即返回动画中缓存的帧。以等待结束为新的取帧起点。
        _after = Stopwatch.GetElapsedTime(0);
    }

    public async Task ClickOverviewCardAsync(OverviewCardInfo card, CancellationToken token)
    {
        _overviewFrame = null;
        await ClickAsync(new KiboAtlasPoint(card.CenterX, card.CenterY),
            frame => DetectPage(frame) == KiboAtlasPage.Overview, token);
        await WaitUntilAsync($"等待进入 {card.No ?? "奇波"} 详情页",
            frame => DetectPage(frame) == KiboAtlasPage.Detail, PageTimeout, token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
    }

    public async Task ReturnToOverviewAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (DetectPage(frame) == KiboAtlasPage.Overview) return;
        await PressEscapeAsync(token);
        await WaitUntilAsync("等待退回星临图志总览页",
            current => DetectPage(current) == KiboAtlasPage.Overview, PageTimeout, token);
    }

    public async Task ReturnToMainMenuAsync(CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(PageTimeout);
        const int maxEscapes = 4;
        try
        {
            for (var escapes = 0; escapes < maxEscapes; escapes++)
            {
                var frame = await FrameAsync(deadline.Token);
                if (DetectPage(frame) == KiboAtlasPage.MainMenu)
                {
                    context.Log("已退出星临图志并回到主菜单");
                    return;
                }
                await PressEscapeAsync(deadline.Token);
                await context.Execution.DelayAsync(ActionSettle, deadline.Token);
            }

            var final = await FrameAsync(deadline.Token);
            if (DetectPage(final) == KiboAtlasPage.MainMenu)
            {
                context.Log("已退出星临图志并回到主菜单");
                return;
            }
            throw new InputUnavailableException("退出星临图志后未能在主菜单稳定落位。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"退出星临图志返回主菜单超时（{PageTimeout.TotalSeconds:0} 秒）。");
        }
    }

    public async Task<IReadOnlyList<VisibleStripCard>> ReadBottomStripAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var detected = KiboAtlasImageMetrics.DetectBottomStripCards(frame, layout.BottomStrip);
        if (detected.Count == 0) return [];

        // 对整条底部编号带做一次批量 OCR，比逐张裁剪快 5–7 倍；漏掉的卡片再单独补读。
        var stripNo = layout.BottomStripNoRegion;
        var batchTexts = await ocr.ReadAsync(frame, token,
            new PixelRegion(stripNo.X, stripNo.Y, stripNo.Width, stripNo.Height), scale: 2);

        var cards = new List<VisibleStripCard>(detected.Count);
        var stripCenterY = (layout.BottomStrip.TopY + layout.BottomStrip.BottomY) / 2;

        foreach (var card in detected)
        {
            string? no = null;
            foreach (var block in batchTexts)
            {
                var boxCenter = block.X + block.Width / 2;
                if (boxCenter < card.Left - 14 || boxCenter > card.Left + 95) continue;
                no = KiboAtlasParser.NormalizeNo(block.Text);
                if (no is not null) break;
            }

            if (no is null)
            {
                var rx = Math.Clamp(card.Left - 6, 0, frame.Width - 1);
                var ry = Math.Clamp(layout.BottomStrip.TopY, 0, frame.Height - 1);
                var rw = Math.Min(96, frame.Width - rx);
                var rh = Math.Min(34, frame.Height - ry);
                if (rw >= 16 && rh >= 12)
                {
                    var singleTexts = await ocr.ReadAsync(frame, token, new PixelRegion(rx, ry, rw, rh), scale: 2);
                    no = singleTexts.Select(t => KiboAtlasParser.NormalizeNo(t.Text)).FirstOrDefault(n => n is not null);
                }
            }

            cards.Add(new VisibleStripCard(no, card.Unlocked, card.CenterX, stripCenterY));
        }

        return cards;
    }

    public async Task ClickStripCardAsync(VisibleStripCard card, CancellationToken token)
    {
        await ClickAsync(new KiboAtlasPoint(card.CenterX, card.CenterY),
            frame => DetectPage(frame) == KiboAtlasPage.Detail, token);
        await WaitForDetailReadyAsync(card.No, token);
    }

    private async Task WaitForDetailReadyAsync(string? targetNo, CancellationToken token)
    {
        // 切换奇波时右侧生态记录面板有淡入动画，先等 350ms 让旧卡片退出、新面板开始渲染。
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
        var clock = Stopwatch.StartNew();
        var checkedLocked = false;
        while (clock.Elapsed < TimeSpan.FromMilliseconds(2200))
        {
            token.ThrowIfCancellationRequested();
            var frame = await FrameAsync(token);
            if (DetectPage(frame) != KiboAtlasPage.Detail)
                return;

            var badges = KiboAtlasImageMetrics.DetectEcoRecordBadges(frame, layout.DetailEcoRecordsRegion);
            if (badges.Count > 0)
            {
                // 若有编号可核对，尽量确认左侧标题也已切到目标奇波；随后再留 200ms 等透明度与 Rank 徽章完全稳住。
                if (targetNo is not null)
                {
                    var titleTexts = await OcrRegionAsync(frame, layout.DetailLeftTitle, token);
                    var (readNo, _) = KiboAtlasParser.ParseLeftTitle(titleTexts);
                    if (readNo is not null && !string.Equals(readNo, targetNo, StringComparison.OrdinalIgnoreCase))
                    {
                        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
                        continue;
                    }
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                return;
            }

            if (!checkedLocked && clock.Elapsed >= TimeSpan.FromMilliseconds(600))
            {
                checkedLocked = true;
                var lockedTexts = await OcrRegionAsync(frame, layout.DetailLockedHint, token);
                if (KiboAtlasParser.IsLockedHintText(lockedTexts))
                    return;
            }

            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
        }
    }

    public async Task<DetailReadResult> ReadCurrentDetailAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (DetectPage(frame) != KiboAtlasPage.Detail)
            throw new InputUnavailableException("读取详情页时当前不在详情界面。");

        var lockedTexts = await OcrRegionAsync(frame, layout.DetailLockedHint, token);
        var titleTexts = await OcrRegionAsync(frame, layout.DetailLeftTitle, token);
        var (no, name) = KiboAtlasParser.ParseLeftTitle(titleTexts);

        if (KiboAtlasParser.IsLockedHintText(lockedTexts) && string.IsNullOrWhiteSpace(name))
            return new DetailReadResult(no, Unlocked: false);

        var badges = KiboAtlasImageMetrics.DetectEcoRecordBadges(frame, layout.DetailEcoRecordsRegion);
        if (badges.Count == 0)
        {
            // 若已解锁但生态卡片还没渲染出来，再等 350ms 取一帧补读。
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(350), token);
            frame = await FrameAsync(token);
            if (DetectPage(frame) != KiboAtlasPage.Detail)
                throw new InputUnavailableException("补读生态记录时已离开星临图志详情页。");
            // Keep the title and progress on the same frame when the panel changes during rendering.
            (no, name) = KiboAtlasParser.ParseLeftTitle(await OcrRegionAsync(frame, layout.DetailLeftTitle, token));
            badges = KiboAtlasImageMetrics.DetectEcoRecordBadges(frame, layout.DetailEcoRecordsRegion);
        }

        var rankTexts = await OcrRegionAsync(frame, layout.DetailRankRegion, token);
        var nextLevelTexts = await OcrRegionAsync(frame, layout.DetailNextLevelRegion, token);
        var starBondTexts = await OcrRegionAsync(frame, layout.DetailStarBondRegion, token);
        var survey = KiboAtlasParser.ParseSurveyHeader(rankTexts, nextLevelTexts);
        var starBondTask = KiboAtlasParser.ParseStarBondTask(starBondTexts);

        var ecoTasks = new List<KiboEcoTask>(badges.Count + 1);
        foreach (var badge in badges)
        {
            token.ThrowIfCancellationRequested();
            var lines = (await ocr.ReadAsync(frame, token, badge.TextRegion, scale: 2, OcrPreprocessing.Original))
                .OrderBy(t => t.Y)
                .ThenBy(t => t.X)
                .Select(t => t.Text)
                .ToArray();
            if (lines.Length == 0) continue;

            var task = KiboAtlasParser.ParseEcoTask(lines, badge.LooksCompleted, layout.SkillMaxCount);

            // 淡橘色 0/3 在 Original 模式下偶发漏识：用 LocalContrast + 更高放大倍数补扫一次。
            if (task.Kind is "skill" or "level" or "potential" && task.Current is null && !badge.LooksCompleted)
            {
                var contrastScale = (long)badge.TextRegion.Width * 3 <= 6000 && (long)badge.TextRegion.Height * 3 <= 6000 ? 3 : 2;
                var contrastLines = (await ocr.ReadAsync(frame, token, badge.TextRegion, scale: contrastScale, OcrPreprocessing.LocalContrast))
                    .OrderBy(t => t.Y)
                    .ThenBy(t => t.X)
                    .Select(t => t.Text)
                    .ToArray();
                if (contrastLines.Length > 0)
                {
                    var merged = task.Kind == "skill"
                        ? KiboAtlasParser.ParseEcoTask([task.RawText, .. contrastLines], false, layout.SkillMaxCount)
                        : KiboAtlasParser.ParseEcoTask([.. lines, .. contrastLines], badge.LooksCompleted, layout.SkillMaxCount);
                    if (merged.Current is not null || merged.RawText.Length > task.RawText.Length)
                        task = merged;
                }
            }

            ecoTasks.Add(task);
        }

        if (starBondTask is not null)
            ecoTasks.Add(starBondTask);

        return new DetailReadResult(
            No: no,
            Unlocked: true,
            Name: name,
            Survey: survey,
            EcoTasks: ecoTasks);
    }

    public async Task<bool> AdvanceBottomStripAsync(CancellationToken token)
    {
        var before = await ReadBottomStripAsync(token);
        var beforeSig = StripSignature(before);
        var strip = layout.BottomStrip;

        var dragSupported = true;
        try
        {
            await ActAsync($"拖动底部卡片栏 ({strip.DragFromX} -> {strip.DragToX})", async frame =>
            {
                if (DetectPage(frame) != KiboAtlasPage.Detail)
                    throw new InputUnavailableException("拖动底部栏前画面已离开详情页。");
                await context.Input.DragMenuAsync(
                    frame,
                    new ClientPoint(strip.DragFromX, strip.DragY),
                    new ClientPoint(strip.DragToX, strip.DragY),
                    token);
                await context.Execution.DelayAsync(ScrollSettle, token);
            }, token);
        }
        catch (NotSupportedException)
        {
            dragSupported = false;
        }
        catch (InputUnavailableException ex) when (ex.Message.Contains("不支持拖动", StringComparison.Ordinal))
        {
            dragSupported = false;
        }

        var afterDrag = await ReadBottomStripAsync(token);
        if (!string.Equals(beforeSig, StripSignature(afterDrag), StringComparison.Ordinal))
            return true;

        // 拖动未产生位移或后端不支持拖动时，使用滚轮兜底（滚轮上滑 = +1 向下翻页）。
        if (!dragSupported)
        {
            var anchorX = before.Count > 0 ? before[before.Count / 2].CenterX : strip.DragToX;
            var anchorY = (strip.TopY + strip.BottomY) / 2;
            await ClickAsync(new KiboAtlasPoint(anchorX, anchorY),
                frame => DetectPage(frame) == KiboAtlasPage.Detail, token);
        }

        context.Log("拖动底部栏未产生明显位移，改用滚轮兜底翻页");
        for (var i = 0; i < strip.ScrollWheelNotches; i++)
        {
            token.ThrowIfCancellationRequested();
            await ActAsync("滚轮向上滚动底部卡片栏", async frame =>
            {
                if (DetectPage(frame) != KiboAtlasPage.Detail)
                    throw new InputUnavailableException("滚轮翻页期间画面已离开详情页。");
                await context.Input.ScrollMenuAsync(frame, 1, token);
            }, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        }
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);

        var afterScroll = await ReadBottomStripAsync(token);
        return !string.Equals(beforeSig, StripSignature(afterScroll), StringComparison.Ordinal);
    }

    private static string StripSignature(IReadOnlyList<VisibleStripCard> cards) =>
        string.Join("|", cards.Select(c => $"{c.No ?? "?"}@{c.CenterX}"));

    private Task<IReadOnlyList<TextRegion>> OcrRegionAsync(FrameSnapshot frame, KiboAtlasRegion region, CancellationToken token) =>
        ocr.ReadAsync(frame, token, new PixelRegion(region.X, region.Y, region.Width, region.Height), scale: 2);

    private Task ClickAsync(KiboAtlasPoint point, Func<FrameSnapshot, bool> expected, CancellationToken token) =>
        ActAsync($"点击 ({point.X}, {point.Y})", async frame =>
        {
            if (!expected(frame)) throw new InputUnavailableException("点击前画面已离开目标页面。");
            await context.Input.ClickMenuAsync(frame, new ClientPoint(point.X, point.Y), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
        }, token);

    private Task PressEscapeAsync(CancellationToken token) =>
        ActAsync("按键 Escape", frame => context.Input.PressMenuKeyAsync(frame, GameKey.Escape, token), token);

    private async Task<FrameSnapshot> FrameAsync(CancellationToken token)
    {
        while (true)
        {
            var frame = await context.Frames.ReadAfterAsync(_after, token);
            await context.Execution.WaitAsync(token);
            if (frame.SystemTimestamp <= _after || frame.Id <= _lastId)
            {
                _stallClock ??= Stopwatch.StartNew();
                if (_stallClock.Elapsed >= FrameStallWarning)
                {
                    var stage = Math.Floor(_stallClock.Elapsed.TotalSeconds / 10);
                    if (stage > _stalledStage)
                    {
                        _stalledStage = stage;
                        context.Log($"画面已 {_stallClock.Elapsed.TotalSeconds:0} 秒未更新（窗口可能被最小化，或采集中断）");
                    }
                }
                if (_stallClock.Elapsed >= FrameStallTolerance)
                    throw new InputUnavailableException($"画面已 {_stallClock.Elapsed.TotalSeconds:0} 秒没有新帧，已停止扫描。");
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            _stallClock = null;
            _stalledStage = 0;
            if (!context.Execution.IsObservationCurrent(frame))
            {
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            _after = frame.SystemTimestamp;
            _lastId = frame.Id;
            if (!_sizeLogged)
            {
                _sizeLogged = true;
                context.Log($"图志扫描画面 {frame.Width}×{frame.Height}，原生 {frame.ContentWidth}×{frame.ContentHeight}"
                            + (frame.IsNormalized ? "（已缩放归一到 1080p）" : ""));
            }
            return frame;
        }
    }

    private async Task ActAsync(string step, Func<FrameSnapshot, Task> action, CancellationToken token)
    {
        for (var attempt = 1; attempt <= InputAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var frame = await FrameAsync(token);
            try
            {
                context.Log(step);
                await action(frame);
                return;
            }
            catch (ObservationInvalidatedException) when (attempt < InputAttempts && !token.IsCancellationRequested)
            {
                context.Log($"{step}：画面已失效，重新观察后重试（{attempt}/{InputAttempts}）");
                await context.Execution.DelayAsync(PollInterval, token);
            }
            catch (InputUnavailableException ex) when (attempt < InputAttempts && !token.IsCancellationRequested && IsObservationProblem(ex))
            {
                context.Log($"{step}：{ex.Message.TrimEnd('。')}，重新观察后重试（{attempt}/{InputAttempts}）");
                await context.Execution.DelayAsync(StaleFrameRetryDelay, token);
            }
        }
        throw new InputUnavailableException($"{step}：连续 {InputAttempts} 次未能在有效画面上完成。");
    }

    private static bool IsObservationProblem(InputUnavailableException error) =>
        error.Message.Contains("帧", StringComparison.Ordinal) || error.Message.Contains("画面", StringComparison.Ordinal);

    private async Task<FrameSnapshot> WaitUntilAsync(
        string step, Func<FrameSnapshot, bool> predicate, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (predicate(frame)) return frame;
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"{step}：等待 {timeout.TotalSeconds:0} 秒仍未出现。");
        }
    }

    private async Task DumpAsync(string step, FrameSnapshot frame)
    {
        if (_dumped >= MaxDumps) return;
        try
        {
            _dumpDirectory ??= Path.Combine(logDirectory ?? AzurAssistant.Runtime.AssistantPaths.Current.DefaultLogDirectory,
                "kibo-atlas-" + DateTime.Now.ToString("MMdd-HHmmss", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(_dumpDirectory);
            _dumped++;
            var name = $"{_dumped:00}-{Sanitize(step)}.png";
            using var mat = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
            Marshal.Copy(frame.Pixels.ToArray(), 0, mat.Data, frame.Width * frame.Height * 4);
            Cv2.ImWrite(Path.Combine(_dumpDirectory, name), mat);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OpenCVException)
        {
            context.Log($"保存画面失败：{error.Message}");
        }
    }

    private static string Sanitize(string step)
    {
        var builder = new System.Text.StringBuilder(step.Length);
        foreach (var c in step)
            builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        return builder.ToString();
    }
}
