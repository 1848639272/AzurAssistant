using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Kibo;

/// <summary>
/// <see cref="IKiboFarmDriver"/> 的实机实现：模板匹配认页面、文字识别读小屋页码、
/// 固定坐标点击与按键。所有等待都在 <see cref="TaskContext.Execution"/> 上跑，暂停与取消都能生效。
/// </summary>
public sealed class KiboFarmScreenDriver(
    TaskContext context,
    TemplateCatalog templates,
    KiboFarmLayout layout,
    PpOcrReader ocr,
    string? logDirectory = null,
    bool localMode = false) : IKiboFarmDriver
{
    /// <summary>单个页面等待上限。</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(12);
    /// <summary>轮询间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    /// <summary>点击之后的稳定等待：0.4 秒基础 + 0.5 秒冷却，等界面切换动画走完。</summary>
    public static readonly TimeSpan ActionSettle = TimeSpan.FromMilliseconds(900);
    /// <summary>重开与进出关卡的关卡重载更慢，单独给一个上限。</summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(40);
    /// <summary>单个输入动作遇到「画面失效」时的重试次数。</summary>
    public const int InputAttempts = 4;
    /// <summary>退回大世界的等待上限。</summary>
    public static readonly TimeSpan EnsureTimeout = TimeSpan.FromSeconds(90);
    /// <summary>认不出画面时最多按几次 ESC（只用来收掉浮层，不用于回主菜单）。</summary>
    public const int MaxRecoveryEscapes = 2;
    /// <summary>认不出画面时的宽限时间（loading 与转场用）。</summary>
    public static readonly TimeSpan UnknownGrace = TimeSpan.FromSeconds(3);
    private const int IntroDismissAttempts = 3;
    /// <summary>区域亮度标准差低于此值即认为是空的（空奇波栏位实测 2–3，有奇波 20 以上）。</summary>
    public const double EmptyMaxDeviation = 20;
    /// <summary>空栏位的平均饱和度上限（空底座 0.01–0.02，有奇波 0.10 以上）。</summary>
    public const double EmptyMaxSaturation = 0.06;

    /// <summary>宽限期内重新确认画面的间隔。</summary>
    public static readonly TimeSpan UnknownPollInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>可续期长按的刷新间隔。</summary>
    public static readonly TimeSpan HoldRefreshInterval = TimeSpan.FromMilliseconds(300);
    /// <summary>滚轮之后等列表停稳。</summary>
    public static readonly TimeSpan ScrollSettle = TimeSpan.FromMilliseconds(1000);
    /// <summary>暂停页不出现时最多补按几次 ESC。</summary>
    public const int EscapeRetries = 3;
    /// <summary>画面多久没更新就提示一次。</summary>
    public static readonly TimeSpan FrameStallWarning = TimeSpan.FromSeconds(3);
    /// <summary>判空时在号位中心附近找「空奇波占位图标」的搜索范围：横向 ±75，纵向 −25 至 +105。</summary>
    public const int SlotBadgeSearchX = 75;
    public const int SlotBadgeSearchTop = 25;
    public const int SlotBadgeSearchBottom = 105;
    /// <summary>判空复检的等待：云游戏单帧偏糊时容易把有奇波的格子判成空。</summary>
    public static readonly TimeSpan EmptyRecheckDelay = TimeSpan.FromMilliseconds(300);
    /// <summary>点「退出」后等回到关卡详情页的上限；云游戏读盘慢，30 秒才算稳。</summary>
    public static readonly TimeSpan LevelExitTimeout = TimeSpan.FromSeconds(30);
    /// <summary>等暂停页（ESC 之后）的上限：局内刚起跑或刚结算时转场可能要十几秒。</summary>
    public static readonly TimeSpan PauseTimeout = TimeSpan.FromSeconds(30);
    /// <summary>点「退出」后若这段时间还停在暂停页，就认为这个按钮没用，立刻走兜底路线。</summary>
    public static readonly TimeSpan ExitProbeWindow = TimeSpan.FromSeconds(3);
    /// <summary>画面多久没有新帧就判定串流/采集中断；云游戏一次断流到恢复通常几秒，给足余量。</summary>
    public static readonly TimeSpan FrameStallTolerance = TimeSpan.FromSeconds(30);
    /// <summary>「画面过期」类失败后重新观察前的短暂等待，让串流把下一帧送过来。</summary>
    public static readonly TimeSpan StaleFrameRetryDelay = TimeSpan.FromMilliseconds(400);
    /// <summary>补按 ESC 的间隔。</summary>
    public static readonly TimeSpan EscapeRetryInterval = TimeSpan.FromSeconds(4);

    /// <summary>最多尝试几轮滚动。</summary>
    /// <summary>判断栏位是否为空时采样的半径（跟实测的空栏位方块差不多大）。</summary>
    public const int CellSampleRadius = 40;
    /// <summary>上一帧认出的页面，用来判断「刚才在局内，不要按 ESC」。</summary>
    private KiboFarmPage? _lastKnownPage;

    private TimeSpan _after = Now;
    private long _lastId;
    private bool _sizeLogged;
    /// <summary>本轮是否已经因为关卡结算（挑战失败）重开过一次；有的话这一轮不算完整。</summary>
    private bool _defeatRecovered;
    private Stopwatch? _stallClock;
    private double _stalledStage;

    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    /// <summary>页面 → 素材键；顺序即识别优先级。</summary>
    private static readonly (KiboFarmPage Page, string Key)[] PageKeys =
    [
        // 暂停页盖在局内上面，标题「时序暂停」最好认，放在最前面优先判定。
        (KiboFarmPage.Paused, "pause"),
        (KiboFarmPage.LevelInside, "levelInside"),
        (KiboFarmPage.KiboReplace, "kiboReplace"),
        (KiboFarmPage.LevelDetail, "levelDetail"),
        (KiboFarmPage.PlasticShadow, "plasticShadow"),
        (KiboFarmPage.DuskShadowHome, "duskShadowHome"),
        (KiboFarmPage.DuskShadow, "duskShadow"),
        (KiboFarmPage.StarMeeting, "starMeeting"),
        (KiboFarmPage.Commission, "commission"),
        (KiboFarmPage.World, "world"),
    ];

    /// <summary>界面当前停在哪一页；都不匹配返回 null。</summary>
    internal KiboFarmPage? DetectPage(FrameSnapshot frame)
    {
        foreach (var (page, key) in PageKeys)
            if (MatchesPageTemplate(frame, key)) return page;
        return null;
    }

    private bool MatchesPageTemplate(FrameSnapshot frame, string key)
    {
        var variants = layout.TemplateVariants(key);
        return variants.Any(id => templates.Match(frame, id) is not null)
            || (frame.IsJapaneseClient && variants.Any(id => templates.MatchesJapaneseVariant(frame, id)));
    }

    /// <summary>开场横幅可交互时优先处理，暂停页覆盖时仍由暂停页接管。</summary>
    internal bool IsLevelIntroVisible(FrameSnapshot frame) =>
        MatchesPageTemplate(frame, "levelIntro") && !IsPaused(frame);

    /// <summary>暂停页是否已打开。</summary>
    internal bool IsPaused(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("pause")) is not null;

    /// <summary>把当前画面存成 PNG，用于回放定位问题；每轮最多存 <see cref="MaxDumps"/> 张。</summary>
    private string? _dumpDirectory;
    private int _dumped;
    public const int MaxDumps = 60;

    private async Task DumpAsync(string step, FrameSnapshot frame)
    {
        if (_dumped >= MaxDumps) return;
        try
        {
            _dumpDirectory ??= Path.Combine(logDirectory ?? AzurAssistant.Runtime.AssistantPaths.Current.DefaultLogDirectory,
                "kibo-" + DateTime.Now.ToString("MMdd-HHmmss", CultureInfo.InvariantCulture));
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

    /// <summary>在给定的时间窗内每 <see cref="UnknownPollInterval"/> 查一次，认出页面就返回，否则返回 null。</summary>
    private async Task<KiboFarmPage?> WaitForAnyPageAsync(TimeSpan window, CancellationToken token)
    {
        var started = context.Execution.Elapsed;
        while (context.Execution.Elapsed - started < window)
        {
            await context.Execution.DelayAsync(UnknownPollInterval, token);
            var frame = await FrameAsync(token);
            if (IsLevelIntroVisible(frame)) return KiboFarmPage.LevelInside;
            if (DetectPage(frame) is { } page) return page;
        }
        return null;
    }

    /// <summary>
    /// 格子里是不是空的（只有淡色底座、没有奇波）。
    /// 只看亮度标准差在云游戏画面里会失效：串流是 720p 放大再糊过的，空格子实测对比度 4–11，
    /// 原来门槛 8，于是整页空也被判成有奇波。改成两个条件同时成立：
    /// · 平均饱和度很低（空底座灰白：实测 0.01–0.02；有奇波 0.10–0.27）；
    /// · 亮度标准差也低（空 2–11；有奇波 40 以上）。
    /// 灰白色的奇波饱和度虽低，但轮廓会把标准差顶上去，不会被误判成空。
    /// </summary>
    internal static bool RegionLooksEmpty(FrameSnapshot frame, KiboFarmRegion region)
    {
        var (deviation, saturation) = RegionMetrics(frame, region);
        return saturation < EmptyMaxSaturation && deviation < EmptyMaxDeviation;
    }

    /// <summary>采样区的亮度标准差与平均饱和度。</summary>
    internal static (double Deviation, double Saturation) RegionMetrics(FrameSnapshot frame, KiboFarmRegion region)
    {
        long sum = 0, sumSquares = 0;
        var count = 0;
        var saturation = 0.0;
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
            for (var x = 0; x < region.Width; x++)
            {
                var index = ((region.Y + y) * frame.Width + region.X + x) * 4;
                int blue = pixels[index], green = pixels[index + 1], red = pixels[index + 2];
                var luminance = (red * 299 + green * 587 + blue * 114) / 1000;
                sum += luminance;
                sumSquares += luminance * luminance;
                var max = Math.Max(red, Math.Max(green, blue));
                var min = Math.Min(red, Math.Min(green, blue));
                if (max > 0) saturation += (max - min) / (double)max;
                count++;
            }
        if (count == 0) return (0, 0);
        var mean = (double)sum / count;
        var variance = (double)sumSquares / count - mean * mean;
        return (Math.Sqrt(Math.Max(0, variance)), saturation / count);
    }

    /// <summary>
    /// 号位上有没有奇波。判据是模板匹配「空奇波占位图标」（白色兔子 + 号）：
    /// 上一版用采样区亮度标准差猜，但号位那块是角色立绘卡片，纹路本身就重，
    /// 空号位和有奇波都测出 20–60，永远判不出空——于是「点空格子」被当成上阵成功，保险也失效。
    /// </summary>
    public async Task<bool> IsSlotEmptyAsync(int slot, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var center = layout.SlotCenter(slot);
        var search = new KiboFarmRegion(center.X - SlotBadgeSearchX, center.Y - SlotBadgeSearchTop,
            SlotBadgeSearchX * 2, SlotBadgeSearchTop + SlotBadgeSearchBottom);
        var match = templates.Match(frame, layout.TemplateId("slotEmpty"),
            new PixelRegion(search.X, search.Y, search.Width, search.Height));
        SlotEmptyScore = match?.Score ?? 0;
        return match is not null;
    }

    /// <summary>判断奇波替换页「显示名字」开关是否已开启（右侧呈金黄色）。</summary>
    internal static bool IsShowNameToggleOn(FrameSnapshot frame, KiboFarmRegion region)
    {
        var x0 = Math.Clamp(region.X, 0, frame.Width);
        var y0 = Math.Clamp(region.Y, 0, frame.Height);
        var x1 = Math.Clamp(region.X + region.Width, x0, frame.Width);
        var y1 = Math.Clamp(region.Y + region.Height, y0, frame.Height);
        if (x1 <= x0 || y1 <= y0) return false;

        var pixels = frame.Pixels.Span;
        var total = (x1 - x0) * (y1 - y0);
        var hits = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var idx = y * frame.Stride + x * 4;
                int b = pixels[idx], g = pixels[idx + 1], r = pixels[idx + 2];
                if (r > 200 && g > 140 && b < 100) hits++;
            }
        }
        return total > 0 && (double)hits / total >= 0.08;
    }

    public async Task EnsureShowNameEnabledAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (DetectPage(frame) != KiboFarmPage.KiboReplace) return;
        if (IsShowNameToggleOn(frame, layout.ShowNameToggleRegion)) return;

        context.Log("检测到「显示名字」未开启，自动点击打开");
        await ClickAsync(layout.ShowNameToggle, current => DetectPage(current) == KiboFarmPage.KiboReplace, token);
        var after = await FrameAsync(token);
        context.Log(IsShowNameToggleOn(after, layout.ShowNameToggleRegion)
            ? "已开启「显示名字」"
            : "点击「显示名字」后仍未检测到开启态，继续尝试识别");
    }

    public async Task<IReadOnlyDictionary<int, string?>> ReadVisibleRowNamesAsync(int targetCell, CancellationToken token)
    {
        if (targetCell is < 1 or > KiboFarmPlan.SlotsPerPage)
            throw new ArgumentOutOfRangeException(nameof(targetCell), "栏位应在 1 至 30。");

        var rowStart = ((targetCell - 1) / KiboFarmPlan.Columns) * KiboFarmPlan.Columns + 1;
        var result = new Dictionary<int, string?>(KiboFarmPlan.Columns);
        int? pageRows = targetCell <= KiboFarmCells.TopAnchorLastCell ? null : await PageRowsAsync(token);

        var rowPoints = new List<(int Cell, (int X, int Y) Point)>(KiboFarmPlan.Columns);
        for (var c = rowStart; c < rowStart + KiboFarmPlan.Columns; c++)
        {
            var pt = pageRows is null
                ? KiboFarmCells.TopAnchoredCell(layout.Grid, c)
                : KiboFarmCells.CellPoint(layout.Grid, c, pageRows.Value);
            if (pt is { } p) rowPoints.Add((c, p));
            else result[c] = null;
        }
        if (rowPoints.Count == 0) return result;

        var frame = await FrameAsync(token);
        var nonEmpty = new List<(int Cell, (int X, int Y) Point)>(rowPoints.Count);
        foreach (var item in rowPoints)
        {
            var sample = new KiboFarmRegion(item.Point.X - CellSampleRadius, item.Point.Y - CellSampleRadius,
                CellSampleRadius * 2, CellSampleRadius * 2);
            if (sample.X < 0 || sample.Y < 0
                || sample.X + sample.Width > frame.Width || sample.Y + sample.Height > frame.Height
                || RegionLooksEmpty(frame, sample))
            {
                result[item.Cell] = null;
                continue;
            }
            nonEmpty.Add(item);
        }
        if (nonEmpty.Count == 0) return result;

        var nameCfg = layout.CellNameRegion;
        var cellY = rowPoints[0].Point.Y;
        var bandX = Math.Clamp(rowPoints[0].Point.X + nameCfg.OffsetX, 0, frame.Width - 1);
        var bandY = Math.Clamp(cellY + nameCfg.OffsetY, 0, frame.Height - 1);
        var bandRight = Math.Clamp(rowPoints[^1].Point.X + nameCfg.OffsetX + nameCfg.Width, bandX + 1, frame.Width);
        var bandBottom = Math.Clamp(bandY + nameCfg.Height, bandY + 1, frame.Height);
        var batchRegion = new PixelRegion(bandX, bandY, bandRight - bandX, bandBottom - bandY);

        var batchTexts = await ocr.ReadAsync(frame, token, batchRegion, scale: 2);
        var halfStep = layout.Grid.ColumnStep / 2.0;

        foreach (var (cell, point) in nonEmpty)
        {
            var matched = batchTexts
                .Where(t => !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => (Block: t, Distance: Math.Abs((t.X + t.Width / 2) - point.X)))
                .Where(x => x.Distance <= halfStep)
                .OrderBy(x => x.Distance)
                .Select(x => CleanCellName(x.Block.Text))
                .FirstOrDefault(s => s is not null);

            if (matched is null)
            {
                var cx = Math.Clamp(point.X + nameCfg.OffsetX, 0, frame.Width - 1);
                var cy = Math.Clamp(point.Y + nameCfg.OffsetY, 0, frame.Height - 1);
                var cw = Math.Min(nameCfg.Width, frame.Width - cx);
                var ch = Math.Min(nameCfg.Height, frame.Height - cy);
                if (cw >= 16 && ch >= 10)
                {
                    var single = await ocr.ReadAsync(frame, token, new PixelRegion(cx, cy, cw, ch),
                        scale: 2, OcrPreprocessing.WhiteText);
                    matched = single
                        .OrderBy(t => t.Y).ThenBy(t => t.X)
                        .Select(t => CleanCellName(t.Text))
                        .FirstOrDefault(s => s is not null);
                }
            }

            result[cell] = matched;
        }
        return result;
    }

    private static string? CleanCellName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    /// <summary>最近一次号位空位判据的匹配得分，日志里带出来便于校门槛。</summary>
    public double SlotEmptyScore { get; private set; }

    /// <summary>取一帧比上次更新、且仍是当前观测的画面。</summary>
    private async Task<FrameSnapshot> FrameAsync(CancellationToken token)
    {
        while (true)
        {
            var frame = await context.Frames.ReadAfterAsync(_after, token);
            await context.Execution.WaitAsync(token);
            if (frame.SystemTimestamp <= _after || frame.Id <= _lastId)
            {
                // 画面不再更新时给出可读提示：最常见原因是窗口被最小化，或采集/串流中断。
                _stallClock ??= Stopwatch.StartNew();
                if (_stallClock.Elapsed >= FrameStallWarning)
                {
                    var stage = Math.Floor(_stallClock.Elapsed.TotalSeconds / 10);
                    if (stage > _stalledStage)
                    {
                        _stalledStage = stage;
                        context.Log($"画面已 {_stallClock.Elapsed.TotalSeconds:0} 秒未更新（窗口可能被最小化，或采集/串流中断）");
                    }
                }
                // 抖动可以等（重试会补上），但长时间没有新帧就是串流/采集断了：给出可读原因，别无限挂着。
                if (_stallClock.Elapsed >= FrameStallTolerance)
                    throw new InputUnavailableException(
                        $"画面已 {_stallClock.Elapsed.TotalSeconds:0} 秒没有新帧（云游戏串流或采集可能中断），已停止本次运行。");
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            _stallClock = null;
            _stalledStage = 0;
            if (!context.Execution.IsObservationCurrent(frame))
            {
                // 已经被更新的一帧取代，重新取一帧再判断。
                await context.Execution.DelayAsync(PollInterval, token);
                continue;
            }
            _after = frame.SystemTimestamp;
            _lastId = frame.Id;
            if (!_sizeLogged)
            {
                _sizeLogged = true;
                // 画面被缩放到基准分辨率时，模板很可能对不上，这里留一条可查的记录。
                context.Log($"画面 {frame.Width}×{frame.Height}，原生 {frame.ContentWidth}×{frame.ContentHeight}" +
                            (frame.IsNormalized ? "（已缩放，识别可能不准）" : ""));
            }
            return frame;
        }
    }

    /// <summary>
    /// 在新鲜画面上执行一次输入。窗口位置变化、帧过期或暂停打断都会让输入层抛
    /// <see cref="ObservationInvalidatedException"/>，按标准做法重新观察后重试。
    /// 云游戏串流偶发少给几帧时输入层抛的是「观察帧已过期」这类 <see cref="InputUnavailableException"/>，
    /// 此时什么都没有发出去，同样重新观察后重试——一个两三秒的抖动不该把整趟速刷判死。
    /// </summary>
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

    /// <summary>这条失败是不是「画面没有按预期更新」造成的（重新观察就能过去），而不是输入本身不可用。</summary>
    private static bool IsObservationProblem(InputUnavailableException error) =>
        error.Message.Contains("帧", StringComparison.Ordinal) || error.Message.Contains("画面", StringComparison.Ordinal);

    /// <summary>一直轮询到 <paramref name="predicate"/> 为真；超时抛异常。</summary>
    private async Task<FrameSnapshot> WaitUntilAsync(string step, Func<FrameSnapshot, bool> predicate,
        TimeSpan timeout, CancellationToken token)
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

    private async Task ClickAsync(ClientPoint point, Func<FrameSnapshot, bool> expected, CancellationToken token)
    {
        await ActAsync($"点击 ({point.X}, {point.Y})", async frame =>
        {
            RequirePage(frame, expected);
            await context.Input.ClickMenuAsync(frame, point, token);
            await context.Execution.DelayAsync(ActionSettle, token);
        }, token);
    }

    private Task ClickAsync(KiboFarmPoint point, Func<FrameSnapshot, bool> expected, CancellationToken token) =>
        ClickAsync(new ClientPoint(point.X, point.Y), expected, token);

    private static void RequirePage(FrameSnapshot frame, Func<FrameSnapshot, bool> expected)
    {
        if (!expected(frame)) throw new InputUnavailableException("新画面未确认目标页面。");
    }

    private bool IsTeamPage(FrameSnapshot frame) =>
        DetectPage(frame) is KiboFarmPage.LevelDetail or KiboFarmPage.KiboReplace && !IsTeamIncomplete(frame);

    private bool IsReturnConfirmation(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("restartConfirm")) is not null;

    private Task PressAsync(GameKey key, CancellationToken token) =>
        ActAsync($"按键 {key}", frame => context.Input.PressKeyAsync(frame, key, token), token);

    /// <summary>从大世界到关卡详情页的固定路径；顺序即前进方向。</summary>
    private static readonly KiboFarmPage[] EntryPath =
    [
        KiboFarmPage.World, KiboFarmPage.Commission, KiboFarmPage.StarMeeting, KiboFarmPage.DuskShadow,
        KiboFarmPage.DuskShadowHome, KiboFarmPage.PlasticShadow, KiboFarmPage.LevelDetail,
    ];

    /// <summary>把当前页往前推一步：点该页上对应的入口。</summary>
    private async Task AdvanceAsync(KiboFarmPage page, CancellationToken token)
    {
        bool Expected(FrameSnapshot frame) => DetectPage(frame) == page;
        switch (page)
        {
            case KiboFarmPage.World:
                await ClickAsync(layout.CommissionEntry, Expected, token);
                break;
            case KiboFarmPage.Commission:
                await ClickAsync(layout.EntryPoint("starMeeting"), Expected, token);
                break;
            case KiboFarmPage.StarMeeting:
                await ClickAsync(layout.EntryPoint("duskShadow"), Expected, token);
                break;
            case KiboFarmPage.DuskShadow:
                // 日渡尘影默认落在汐变圆影，先点右上角返回回到副本总选。
                await ClickAsync(layout.EntryPoint("duskShadowHome"), Expected, token);
                break;
            case KiboFarmPage.DuskShadowHome:
                await ClickAsync(layout.EntryPoint("plasticShadow"), Expected, token);
                break;
            case KiboFarmPage.PlasticShadow:
                await OpenFirstLevelAsync(token);
                break;
            default:
                throw new InputUnavailableException($"页面 {page} 没有登记的下一步。");
        }
    }

    /// <summary>
    /// 从「更靠后的页面」退回到路径上：局内先退出关卡；替换页本身就是详情页的下一层，
    /// 目标为详情页时可以直接当作到达。
    /// </summary>
    private async Task StepBackAsync(KiboFarmPage page, KiboFarmPage target, CancellationToken token)
    {
        if (page == KiboFarmPage.KiboReplace && target == KiboFarmPage.LevelDetail) return;
        if (page is KiboFarmPage.LevelInside or KiboFarmPage.Paused)
        {
            context.Log(page == KiboFarmPage.Paused
                ? "当前停在暂停页，点「退出」回到关卡详情页"
                : "当前在关卡内，先退出关卡");
            await ReturnFromLevelAsync(token);
            return;
        }
        if (page == KiboFarmPage.KiboReplace)
        {
            // 替换页退回详情页：ESC 一次即可回到上层的关卡详情。
            await ActAsync("退出替换页", current => context.Input.PressMenuKeyAsync(current, GameKey.Escape, token), token);
            await context.Execution.DelayAsync(ActionSettle, token);
            return;
        }
        throw new InputUnavailableException($"无法从 {page} 退回到 {target}。");
    }

    public async Task EnsurePageAsync(KiboFarmPage target, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(EnsureTimeout);
        var escapes = 0;
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (IsLevelIntroVisible(frame))
                {
                    _lastKnownPage = KiboFarmPage.LevelInside;
                    await DismissLevelIntroAsync(deadline.Token);
                    continue;
                }
                var page = DetectPage(frame);
                // 替换页就是详情页的下一层：脚本从替换页起跑时应当直接继续，
                // 而不是「退一步」——那样会什么都不做，最终空转到超时。
                if (page == target || (page == KiboFarmPage.KiboReplace && target == KiboFarmPage.LevelDetail))
                {
                    _lastKnownPage = page;
                    await DumpAsync("at-" + (page ?? target), frame);
                    return;
                }
                if (page is { } current)
                {
                    _lastKnownPage = current;
                    var from = Array.IndexOf(EntryPath, current);
                    var to = Array.IndexOf(EntryPath, target);
                    if (from >= 0 && to > from)
                    {
                        context.Log($"当前在 {current}，前往 {target}");
                        await DumpAsync("advance-from-" + current, frame);
                        await AdvanceAsync(current, deadline.Token);
                        await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                        continue;
                    }
                    await DumpAsync("step-back-from-" + current, frame);
                    await StepBackAsync(current, target, deadline.Token);
                    await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                    continue;
                }

                // 局内转场期间继续确认页面和横幅，避免按 ESC 打断。
                var wasInLevel = _lastKnownPage == KiboFarmPage.LevelInside;
                if (wasInLevel)
                    context.Log("画面未识别，但刚才在局内，先等待而不按 ESC");
                else
                {
                    await DumpAsync($"unknown-grace-{escapes}", frame);
                    context.Log($"画面未识别，等待 {UnknownGrace.TotalSeconds:0} 秒复查");
                }
                if (await WaitForAnyPageAsync(UnknownGrace, deadline.Token) is { } recovered)
                {
                    _lastKnownPage = recovered;
                    continue;
                }
                if (wasInLevel) continue;
                await ActAsync("复核未识别页面", async current =>
                {
                    if (IsLevelIntroVisible(current) || DetectPage(current) is not null) return;
                    if (escapes >= MaxRecoveryEscapes)
                        throw new InputUnavailableException(
                            $"连续 {MaxRecoveryEscapes} 次 ESC 仍无法识别当前页面，请手动回到大世界后重试。");
                    await context.Input.PressKeyAsync(current, GameKey.Escape, deadline.Token);
                    escapes++;
                    context.Log($"尝试恢复页面（{escapes}/{MaxRecoveryEscapes}）");
                    await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                }, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException(
                $"{EnsureTimeout.TotalSeconds:0} 秒内没能到达{target}，画面已存到 logs。");
        }
    }

    public async Task WaitForPageAsync(KiboFarmPage page, CancellationToken token)
    {
        var frame = await WaitUntilAsync($"等待{page}", current => DetectPage(current) == page, PageTimeout, token);
        await DumpAsync(page.ToString(), frame);
    }

    // The list title appears before the cards accept drags. Sample the card faces,
    // excluding the moving line and the controls underneath.
    internal static bool LevelCardsStable(FrameSnapshot first, FrameSnapshot current)
    {
        if (first.Width != 1920 || first.Height != 1080 || !first.SameViewport(current) ||
            current.Width != first.Width || current.Height != first.Height) return false;
        var a = first.Pixels.Span;
        var b = current.Pixels.Span;
        int changed = 0, samples = 0;
        for (int y = 320; y < 640; y += 12)
        for (int x = 160; x < 1760; x += 12)
        {
            if (Math.Abs(a[y * first.Stride + x * 4 + 1] - b[y * current.Stride + x * 4 + 1]) > 18)
                changed++;
            samples++;
        }
        return changed * 20 <= samples;
    }

    internal async Task OpenFirstLevelAsync(CancellationToken token)
    {
        const int maxDrags = 3;
        int drags = 0;
        FrameSnapshot? anchor = null;
        var generation = context.Execution.Generation;
        for (int poll = 0; poll < 36; poll++)
        {
            var frame = await FrameAsync(token);
            var page = DetectPage(frame);
            if (page == KiboFarmPage.LevelDetail) return;
            if (page != KiboFarmPage.PlasticShadow)
            {
                if (page is not null) return;
                anchor = null;
            }
            else if (anchor is null || generation != context.Execution.Generation || !LevelCardsStable(anchor, frame))
            {
                generation = context.Execution.Generation;
                anchor = frame;
            }
            else if (frame.SystemTimestamp - anchor.SystemTimestamp >= TimeSpan.FromMilliseconds(500))
            {
                if (templates.Match(frame, "level-first-card") is not null)
                {
                    await ClickAsync(layout.EntryPoint("levelDetail"),
                        fresh => DetectPage(fresh) == KiboFarmPage.PlasticShadow &&
                            templates.Match(fresh, "level-first-card") is not null, token);
                    return;
                }
                if (drags >= maxDrags)
                    throw new InputUnavailableException("关卡列表拖动 3 次仍未找到第一关，已停止。");
                anchor = null;
                try
                {
                    context.Log($"向右拖动关卡列表以露出左侧关卡（{++drags}/{maxDrags}）");
                    await context.Input.DragMenuAsync(frame, new ClientPoint(layout.SwipeFrom.X, layout.SwipeFrom.Y),
                        new ClientPoint(layout.SwipeTo.X, layout.SwipeTo.Y), token);
                    await context.Execution.DelayAsync(ActionSettle, token);
                    continue;
                }
                catch (ObservationInvalidatedException) when (!token.IsCancellationRequested) { }
                catch (InputUnavailableException ex) when (IsObservationProblem(ex) && !token.IsCancellationRequested) { }
                catch (NotSupportedException ex)
                {
                    throw new InputUnavailableException("当前输入后端不支持拖动，无法滑动关卡列表：" + ex.Message);
                }
            }
            await context.Execution.DelayAsync(PollInterval, token);
        }
        throw new InputUnavailableException("关卡列表未稳定，未选择关卡。");
    }

    public async Task<int?> ReadKiboPageNumberAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var region = layout.PageTitleRegion;
        var texts = await ocr.ReadAsync(frame, token,
            new PixelRegion(region.X, region.Y, region.Width, region.Height), scale: 2);
        var joined = string.Concat(texts.Select(text => text.Text));
        var parsed = KiboFarmPlan.ParsePageName(joined);
        // 页码读错会导致乱点翻页键，所以把原始文本一并记进日志。
        context.Log($"小屋标题识别：[{joined}] → {parsed?.ToString() ?? "读不到"}");
        if (parsed is not null) return parsed;
        // 有些渲染会把「奇波小屋」和「N号」拆成两段，逐段再试一次。
        foreach (var text in texts)
            if (KiboFarmPlan.ParsePageName(text.Text) is { } page) return page;
        await DumpAsync("page-title-unreadable", frame);
        return null;
    }

    public async Task TurnKiboPageAsync(bool next, CancellationToken token)
    {
        // 换面后列表重新渲染：记为未下滑、行数重新探，绝不主动上拉。
        _listScrolledDown = false;
        _pageRows = 0;
        await ClickAsync(next ? layout.NextPageArrow : layout.PreviousPageArrow,
            frame => DetectPage(frame) == KiboFarmPage.KiboReplace, token);
    }

    public async Task TapReplaceSlotAsync(int slot, CancellationToken token)
    {
        // 点右侧奇波图标后左侧列表必定回到本页顶部（实机确认）。
        _listScrolledDown = false;
        _pageRows = 0;
        await ClickAsync(layout.SlotCenter(slot), IsTeamPage, token);
    }

    /// <summary>
    /// 列表是否已经下滑过。点右侧奇波图标后必定回到本页顶部（实机确认），所以这里只记「有没有下滑」。
    /// 代码里**只有下滑这一个方向**：任何时候都不主动上滑——上滑那一下是多余动作，每个栏位白白多花两秒。
    /// </summary>
    private bool _listScrolledDown;

    /// <summary>本页奇波占了几行；0 表示还没探过。换页或重新选号位时清空。</summary>
    private int _pageRows;

    /// <summary>
    /// 把奇波列表往下滑一次：在网格内两列之间的空隙起手拖动，一次拖三个行距，游戏会把它夹在底部。
    /// 实机口径：指针向上移动显示更靠后的奇波。整个驱动里只有这一处会拖动奇波列表。
    /// </summary>
    private async Task ScrollListDownAsync(CancellationToken token)
    {
        var anchor = layout.GridMargin;
        var distance = layout.Grid.RowStep * 3;
        var to = new ClientPoint(anchor.X, Math.Clamp(anchor.Y - distance, 10, KiboFarmLayout.ReferenceHeight - 10));
        await ActAsync("在奇波列表内下滑一次，显示下方奇波", async frame =>
        {
            await context.Input.DragMenuAsync(frame, new ClientPoint(anchor.X, anchor.Y), to, token);
            await context.Execution.DelayAsync(ScrollSettle, token);
        }, token);
    }

    /// <summary>
    /// 需要看 21 号以后的栏位时，下滑一次（游戏会夹在底部）。已经在底部就不用再拖。
    /// </summary>
    private async Task EnsureListBottomAsync(CancellationToken token)
    {
        if (_listScrolledDown) return;
        await ScrollListDownAsync(token);
        _listScrolledDown = true;
    }

    /// <summary>
    /// 探明本页奇波占几行：把「顶部第 4 行（16–20 号）」和「下滑后倒数第二行」比指纹，
    /// 同一批奇波说明这一页只有 5 行（最后一行就是 21–25 号）；不同说明满 6 行。
    /// 只在需要点 21 号以后的栏位时探一次，结果按页缓存。
    /// </summary>
    private async Task<int> PageRowsAsync(CancellationToken token)
    {
        if (_pageRows > 0)
        {
            // 行数已经知道，只要确保列表在底部就行。
            await EnsureListBottomAsync(token);
            return _pageRows;
        }
        // 此时列表一定在顶部（点右侧奇波图标后的默认状态），先取顶部第 4 行，再下滑取倒数第二行。
        var top = await FrameAsync(token);
        var topRow = RowPrints(top, layout.Grid.FirstCellY + 3 * layout.Grid.RowStep);
        await EnsureListBottomAsync(token);
        var bottom = await FrameAsync(token);
        var secondLastRow = RowPrints(bottom, KiboFarmCells.BottomSecondLastRowY(layout.Grid));
        var same = topRow.Zip(secondLastRow).Count(pair => pair.First == pair.Second);
        _pageRows = same >= 3 ? KiboFarmCells.FullPageRows - 1 : KiboFarmCells.FullPageRows;
        context.Log($"本页奇波约 {_pageRows} 行（16–20 号那行与倒数第二行 {same}/5 相同）");
        return _pageRows;
    }

    /// <summary>取一行 5 个栏位图标的粗指纹，用来判断两行是不是同一批奇波。</summary>
    private string[] RowPrints(FrameSnapshot frame, int y) =>
    [
        .. Enumerable.Range(0, KiboFarmPlan.Columns).Select(column =>
        {
            var x = layout.Grid.FirstCellX + column * layout.Grid.ColumnStep;
            return Fingerprint(frame, new KiboFarmRegion(x - CellSampleRadius, y - CellSampleRadius,
                CellSampleRadius * 2, CellSampleRadius * 2));
        }),
    ];

    /// <summary>
    /// 点左侧奇波栏位。坐标按固定几何算（见 <see cref="KiboFarmCells"/>），不做顶/底识别：
    /// 1–20 号在顶部状态，点右侧奇波图标后列表就在顶部，所以直接点、不拖；
    /// 21–30 号才需要主动下滑一次，然后按底部状态点。
    /// 返回 false 表示这一栏是空的（或本页没有这一栏），调用方顺延到下一个栏位。
    /// </summary>
    public async Task<bool> TapCellAsync(int cell, CancellationToken token)
    {
        if (cell is < 1 or > KiboFarmPlan.SlotsPerPage)
            throw new ArgumentOutOfRangeException(nameof(cell), "栏位应在 1 至 30。");
        // 1–20 号：列表默认就在顶部（点右侧奇波图标后如此），直接点，永远不上滑确认。
        if (cell <= KiboFarmCells.TopAnchorLastCell)
        {
            if (_listScrolledDown)
            {
                // 正常流程走不到这里：换面或重新点奇波图标都会把标记清掉。
                // 真发生了也不做上滑——宁可让随后的「号位没变化」判据把它当空格跳过，也不多做一次拖动。
                context.Log($"注意：{cell} 号栏位在已下滑的状态下被要求点击，按约定不再上滑，直接按顶部坐标点");
            }
            return await ClickCellAsync(cell, KiboFarmCells.TopAnchoredCell(layout.Grid, cell), token);
        }
        var rows = await PageRowsAsync(token);
        if (KiboFarmCells.CellPoint(layout.Grid, cell, rows) is not { } point)
        {
            context.Log($"本页奇波只有 {rows} 行，{cell} 号栏位不存在，跳过");
            return false;
        }
        return await ClickCellAsync(cell, point, token);
    }

    /// <summary>这一格有奇波就点它并返回 true；是空底座就返回 false，不点。</summary>
    private async Task<bool> ClickCellAsync(int cell, (int X, int Y) point, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var region = new KiboFarmRegion(point.X - CellSampleRadius, point.Y - CellSampleRadius,
            CellSampleRadius * 2, CellSampleRadius * 2);
        if (region.X < 0 || region.Y < 0
            || region.X + region.Width > frame.Width || region.Y + region.Height > frame.Height)
        {
            context.Log($"{cell} 号栏位算出的坐标 ({point.X}, {point.Y}) 超出画面，按空栏位处理");
            return false;
        }
        var (deviation, saturation) = RegionMetrics(frame, region);
        if (RegionLooksEmpty(frame, region))
        {
            // 云游戏一帧比一帧糊，单帧判空可能误判：等 300 毫秒用新帧再确认一次，两次都空才当空栏位。
            await context.Execution.DelayAsync(EmptyRecheckDelay, token);
            var fresh = await FrameAsync(token);
            (deviation, saturation) = RegionMetrics(fresh, region);
            if (RegionLooksEmpty(fresh, region))
            {
                await DumpAsync($"empty-cell-{cell}", fresh);
                context.Log($"{cell} 号栏位是空栏位（对比度 {deviation:0.0}、饱和度 {saturation:0.00}），不点，跳过");
                return false;
            }
            context.Log($"{cell} 号栏位复检后不像空栏位（对比度 {deviation:0.0}、饱和度 {saturation:0.00}），照常点击");
        }
        context.Log($"点 {cell} 号栏位 ({point.X}, {point.Y})，对比度 {deviation:0.0}、饱和度 {saturation:0.00}");
        // 上游 1.0.3 给每次点击都带了「点完再确认一次目标页面」的校验，这里照样保留。
        await ClickAsync(new ClientPoint(point.X, point.Y), frame => DetectPage(frame) == KiboFarmPage.KiboReplace, token);
        return true;
    }

    /// <summary>号位图标的粗指纹：把采样区降成 8×8 灰度并量化，够判断「有没有变」。</summary>
    public async Task<string> SampleSlotIconAsync(int slot, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        return Fingerprint(frame, layout.IconRegion(slot));
    }

    internal static string Fingerprint(FrameSnapshot frame, KiboFarmRegion region)
    {
        const int cells = 8;
        var sums = new long[cells * cells];
        var counts = new int[cells * cells];
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
        {
            var targetY = (int)((long)y * cells / region.Height);
            for (var x = 0; x < region.Width; x++)
            {
                var index = ((region.Y + y) * frame.Width + region.X + x) * 4;
                var luminance = (pixels[index] * 114 + pixels[index + 1] * 587 + pixels[index + 2] * 299) / 1000;
                var cell = targetY * cells + (int)((long)x * cells / region.Width);
                sums[cell] += luminance;
                counts[cell]++;
            }
        }
        var builder = new System.Text.StringBuilder(cells * cells);
        for (var cell = 0; cell < sums.Length; cell++)
        {
            var average = counts[cell] == 0 ? 0 : sums[cell] / counts[cell];
            // 每格量化到 16 级，抗噪又足够区分不同奇波图标。
            builder.Append((char)('a' + Math.Clamp(average / 16, 0, 15)));
        }
        return builder.ToString();
    }

    // 仅首进、重开的本地读盘过程可交给关闭步骤一次，不能影响其他页面的横幅判定。
    private sealed record PendingIntro(FrameSnapshot Frame, int Generation, TimeSpan Expires);
    private PendingIntro? _pendingIntro;

    private bool ReadEntryIntro(FrameSnapshot frame, out bool near)
    {
        near = false;
        if (!localMode || frame.IsJapaneseClient) return IsLevelIntroVisible(frame);
        foreach (var id in layout.TemplateVariants("levelIntro"))
        {
            // 与常规 Match 共用一次匹配，未达标时仅保留底部预期位置附近的候选。
            if (templates.MatchWithCandidate(frame, id, out var best) is not null) return !IsPaused(frame);
            var centerX = id == layout.TemplateId("levelIntro") ? 990 : 960;
            near |= best.Score >= 0.81 && Math.Abs(best.Center.X - centerX) <= 12 && Math.Abs(best.Center.Y - 1039) <= 9;
        }
        return false;
    }

    private bool HasIntroPanel(FrameSnapshot frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.DeferIfObscured(120, 395, 1680, 290)
            || frame.DeferIfObscured(820, 1000, 340, 70) || IsDefeated(frame) || IsReturnConfirmation(frame)) return false;

        // 暗标题栏、浅色渐变正文、下沿明暗突变横贯屏幕。只检查图标和文案的对比度，不固定内容。
        int Luma(int x, int y)
        {
            var i = (y * frame.Width + x) * 4;
            var p = frame.Pixels.Span;
            return (p[i] * 114 + p[i + 1] * 587 + p[i + 2] * 299) / 1000;
        }
        var bands = 0;
        foreach (var x in (ReadOnlySpan<int>)[160, 320, 730, 810, 1140, 1350, 1590, 1760])
        {
            var bottom = Luma(x, 656);
            if (Luma(x, 422) < 95 && bottom > 200 && bottom - Luma(x, 488) > 45
                && bottom - Luma(x, 690) > 55) bands++;
        }
        return bands >= 7 && RegionMetrics(frame, new(860, 408, 220, 38)).Deviation >= 22
            && RegionMetrics(frame, new(481, 455, 154, 167)).Deviation >= 20
            && RegionMetrics(frame, new(854, 529, 420, 55)).Deviation >= 16;
    }

    public async Task TapStartChallengeAsync(CancellationToken token)
    {
        _defeatRecovered = false;
        _pendingIntro = null;
        await ClickAsync(layout.StartChallenge, IsTeamPage, token);
        await WaitForEntryAsync(confirmTeam: true, token);
    }

    private async Task WaitForEntryAsync(bool confirmTeam, CancellationToken token)
    {
        var expires = context.Execution.Elapsed + LoadTimeout;
        FrameSnapshot? previous = null;
        var generation = context.Execution.Generation;
        var confirmations = 0;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(LoadTimeout);
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (ReadEntryIntro(frame, out var near)) return;
                var page = DetectPage(frame);
                if (page == KiboFarmPage.LevelInside) return;
                if (confirmTeam && IsTeamIncomplete(frame))
                {
                    previous = null;
                    await DumpAsync("team-incomplete", frame);
                    context.Log("编队未满，点确认继续开始挑战");
                    await ActAsync("确认当前编队", async current =>
                    {
                        if (!IsTeamIncomplete(current)) return;
                        var point = layout.TeamIncompleteConfirm;
                        await context.Input.ClickMenuAsync(current, new ClientPoint(point.X, point.Y), deadline.Token);
                        await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                    }, deadline.Token);
                    continue;
                }
                // 未识别且底部提示接近阈值才启动；再要求同一视口的两张新帧都有横幅。
                if (page is null && near && (confirmTeam || !IsTeamIncomplete(frame))
                    && context.Input.HasObservationFocus(frame) != false && frame.IsFreshForNavigation(Now))
                {
                    if (previous is null || generation != context.Execution.Generation || !previous.SameViewport(frame))
                        confirmations = 0;
                    else if (HasIntroPanel(frame))
                    {
                        if (++confirmations == 2)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            _pendingIntro = new(frame, generation, expires);
                            return;
                        }
                    }
                    else confirmations = 0;
                    previous = frame;
                    generation = context.Execution.Generation;
                }
                else previous = null;
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException(confirmTeam
                ? $"点了开始挑战后 {LoadTimeout.TotalSeconds:0} 秒内没有进入局内。"
                : $"等待重开进入局内：等待 {LoadTimeout.TotalSeconds:0} 秒仍未出现。");
        }
    }

    /// <summary>是否弹出了「当前编队未满」的确认框。</summary>
    internal bool IsTeamIncomplete(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("teamIncomplete")) is not null;

    public async Task DismissLevelIntroAsync(CancellationToken token)
    {
        if (_pendingIntro is { } pending)
        {
            _pendingIntro = null;
            await DismissConfirmedIntroAsync(pending, token);
            return;
        }
        var arrivalStarted = context.Execution.Elapsed;
        while (!IsLevelIntroVisible(await FrameAsync(token)))
        {
            if (context.Execution.Elapsed - arrivalStarted >= UnknownGrace) return;
            await context.Execution.DelayAsync(PollInterval, token);
        }

        for (var attempt = 0; attempt < IntroDismissAttempts; attempt++)
        {
            await ActAsync("关闭开场横幅", async current =>
            {
                if (!IsLevelIntroVisible(current)) return;
                var point = layout.IntroDismiss;
                await context.Input.ClickAsync(current, new ClientPoint(point.X, point.Y), token);
                await context.Execution.DelayAsync(ActionSettle, token);
            }, token);

            TimeSpan? clearSince = null;
            while (!IsLevelIntroVisible(await FrameAsync(token)))
            {
                clearSince ??= context.Execution.Elapsed;
                if (context.Execution.Elapsed - clearSince.Value >= UnknownGrace) return;
                await context.Execution.DelayAsync(PollInterval, token);
            }
        }
        throw new InputUnavailableException($"尝试关闭开场横幅 {IntroDismissAttempts} 次后仍未关闭。");
    }

    private async Task DismissConfirmedIntroAsync(PendingIntro pending, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var remaining = pending.Expires - context.Execution.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new InputUnavailableException("开场横幅确认已超时。");
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(remaining);
        try
        {
            var frame = await FrameAsync(deadline.Token);
            var visible = ReadEntryIntro(frame, out var near);
            var page = DetectPage(frame);
            if (!visible && !near && page == KiboFarmPage.LevelInside) return;
            if (pending.Generation == context.Execution.Generation && pending.Frame.SameViewport(frame)
                && (visible || near) && page is null && !IsTeamIncomplete(frame) && HasIntroPanel(frame)
                && context.Execution.IsObservationCurrent(frame) && context.Input.HasObservationFocus(frame) != false
                && frame.IsFreshForNavigation(Now))
            {
                context.Log("已连续确认开场横幅，关闭后等待进入局内");
                var point = layout.IntroDismiss;
                await context.Input.ClickAsync(frame, new ClientPoint(point.X, point.Y), deadline.Token);
                await context.Execution.DelayAsync(ActionSettle, deadline.Token);
            }
            while (true)
            {
                frame = await FrameAsync(deadline.Token);
                if (DetectPage(frame) == KiboFarmPage.LevelInside && !ReadEntryIntro(frame, out near) && !near) return;
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"开场横幅复核后未在 {LoadTimeout.TotalSeconds:0} 秒内确认进入局内。");
        }
    }

    public async Task TapRestartAsync(CancellationToken token)
    {
        _defeatRecovered = false;
        _pendingIntro = null;
        await ClickAsync(layout.Restart, IsPaused, token);
        // 重新挑战本间没有二次确认，直接回到局内开场横幅。
        await WaitForEntryAsync(confirmTeam: false, token);
    }

    /// <summary>
    /// 退出本间、回到关卡详情页，好继续换下一组。
    /// 主路径就是暂停页的「编队调整」→ 确认框「确认」：实机长期验证过，确认后一两秒就回到详情页。
    /// 暂停页最左边那个圆形「退出」按钮只是兜底——实测点它之后要读盘一分钟以上，不能当主路径。
    /// </summary>
    public async Task ReturnFromLevelAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (!IsPaused(frame))
        {
            await PressAsync(GameKey.Escape, token);
            await WaitUntilAsync("等待暂停页", IsPaused, PauseTimeout, token);
        }
        context.Log("点「编队调整」放弃本间进度、回关卡详情页");
        await ClickAsync(layout.ReturnFromLevel, IsPaused, token);
        if (await TryConfirmReturnAsync(token))
        {
            await WaitForLevelDetailOrThrowAsync(token);
            return;
        }
        // 没弹确认框：改用暂停页最左边的「退出」按钮兜底（它会读盘，所以等久一点）。
        context.Log("点「编队调整」后没出现确认框，改用「退出」按钮回详情页");
        if (!IsPaused(await FrameAsync(token)))
            await WaitUntilAsync("等待暂停页", IsPaused, PauseTimeout, token);
        await ClickAsync(layout.ExitChallenge, IsPaused, token);
        if (await TryWaitForLevelDetailAsync(LevelExitTimeout, token)) return;
        if (await TryWaitForLevelDetailAsync(LevelExitTimeout, token)) return;
        await DumpAsync("exit-level-timeout", await FrameAsync(token));
        throw new InputUnavailableException(
            $"「编队调整」和「退出」都没能回到关卡详情页，请手动确认画面。");
    }

    /// <summary>点「编队调整」之后等确认框并点确认；没出现返回 false。</summary>
    private async Task<bool> TryConfirmReturnAsync(CancellationToken token)
    {
        try
        {
            using var deadline = context.Execution.CreateDeadline(token);
            deadline.CancelAfter(PageTimeout);
            await WaitUntilAsync("等待编队调整确认框", IsReturnConfirmation, PageTimeout, deadline.Token);
            await ClickAsync(layout.ReturnConfirm, IsReturnConfirmation, deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (InputUnavailableException) { return false; }
    }

    /// <summary>确认退出后等回到关卡详情页；云游戏读盘慢，给足 30 秒。</summary>
    private async Task WaitForLevelDetailOrThrowAsync(CancellationToken token)
    {
        if (await TryWaitForLevelDetailAsync(LevelExitTimeout, token)) return;
        if (await TryWaitForLevelDetailAsync(LevelExitTimeout, token)) return;
        await DumpAsync("return-level-timeout", await FrameAsync(token));
        throw new InputUnavailableException(
            $"确认退出后等待 {LevelExitTimeout.TotalSeconds * 2:0} 秒仍未回到关卡详情页，请手动确认画面。");
    }

    /// <summary>
    /// 等回到关卡详情页；等不到返回 false（不抛异常，交给调用方兜底）。
    /// 加载/转场画面认不出来时继续等，只有「还停在暂停页」才说明点出去没生效、可以提前返回。
    /// </summary>
    private async Task<bool> TryWaitForLevelDetailAsync(TimeSpan timeout, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timeout);
        var clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                var page = DetectPage(frame);
                if (page == KiboFarmPage.LevelDetail) return true;
                // 退出按钮也可能先弹一个确认框：认出来就点确认。
                if (IsReturnConfirmation(frame))
                {
                    context.Log("点「退出」后弹出确认框，点确认");
                    await ClickAsync(layout.ReturnConfirm, IsReturnConfirmation, deadline.Token);
                    continue;
                }
                // 点了「退出」几秒后画面还停在暂停页：这个按钮没起作用，早点回去走「编队调整 + 确认」。
                if (clock.Elapsed > ExitProbeWindow && page == KiboFarmPage.Paused) return false;
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (InputUnavailableException) { return false; }
    }

    /// <summary>
    /// 按住前进指定时长。<see cref="IGameInput.HoldKeyAsync"/> 单次上限 500ms，超过会直接抛参数异常，
    /// 所以长按必须用可续期长按，每 <see cref="HoldRefreshInterval"/> 刷新一次。
    /// </summary>
    public async Task HoldForwardAsync(int milliseconds, CancellationToken token)
    {
        var total = TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 100, 10_000));
        // 关卡可能已经结算：失败界面下角色不能移动，直接长按会等不到定位。
        var current = await FrameAsync(token);
        if (IsDefeated(current)) await RecoverFromDefeatAsync(current, token);
        context.Log($"按住前进 {total.TotalMilliseconds:0} 毫秒");
        var remaining = total;
        for (var attempt = 1; attempt <= InputAttempts && remaining > TimeSpan.Zero; attempt++)
        {
            var clock = Stopwatch.StartNew();
            IContinuousKeyHold? hold = null;
            CancellationTokenSource? deadline = null;
            var pressedAt = 0L;
            var advanced = 0;
            var maxAge = TimeSpan.Zero;
            try
            {
                var frame = await FrameAsync(token);
                hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                if (localMode) pressedAt = Stopwatch.GetTimestamp();
                while (clock.Elapsed < remaining)
                {
                    var left = remaining - clock.Elapsed;
                    if (left <= TimeSpan.Zero) break;
                    var wait = left < HoldRefreshInterval ? left : HoldRefreshInterval;
                    if (localMode)
                    {
                        var age = Stopwatch.GetElapsedTime(0) - frame.SystemTimestamp;
                        if (age > maxAge) maxAge = age;
                        // 上次续期仍以采集时间计算有效期。只在接近 800 ms 保护时给调度预留 30 ms。
                        var budget = TimeSpan.FromMilliseconds(770) - age;
                        if (wait > budget)
                        {
                            wait = budget > TimeSpan.Zero ? budget : TimeSpan.Zero;
                            advanced++;
                            if (deadline is null)
                            {
                                deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                                deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)));
                            }
                        }
                    }
                    var readToken = deadline?.Token ?? token;
                    try
                    {
                        await context.Execution.DelayAsync(wait, readToken);
                        if (deadline is not null && clock.Elapsed >= remaining) break;
                        var fresh = await FrameAsync(readToken);
                        if (deadline is not null && clock.Elapsed >= remaining) break;
                        await hold.RefreshAsync(fresh, token);
                        frame = fresh;
                    }
                    catch (OperationCanceledException) when (deadline?.IsCancellationRequested == true && !token.IsCancellationRequested)
                    {
                        // 仅提前取帧时以原结束时间截断末帧等待。到时不续期，也不补走。
                        break;
                    }
                }
                if (deadline is not null)
                {
                    token.ThrowIfCancellationRequested();
                    var tail = remaining - clock.Elapsed;
                    if (tail > TimeSpan.Zero) await context.Execution.DelayAsync(tail, token);
                    hold.VerifyActive();
                }
                return;
            }
            catch (NotSupportedException)
            {
                // 云模式等后端不支持可续期长按，退化成 500ms 以内的短步。
                await HoldInStepsAsync(remaining, token);
                return;
            }
            catch (ObservationInvalidatedException) when (attempt < InputAttempts && !token.IsCancellationRequested)
            {
                var spent = clock.Elapsed < remaining ? clock.Elapsed : remaining;
                if (deadline is not null && spent >= remaining) throw;
                remaining -= spent;
                context.Log($"前进被打断，剩 {remaining.TotalMilliseconds:0} 毫秒，重试（{attempt}/{InputAttempts}）");
                if (!localMode) await context.Execution.DelayAsync(PollInterval, token);
            }
            finally
            {
                hold?.Dispose();
                deadline?.Dispose();
                if (localMode && hold is not null)
                    context.Log($"前进按键已释放，按住约 {Stopwatch.GetElapsedTime(pressedAt).TotalMilliseconds:0} 毫秒，最大帧龄 {maxAge.TotalMilliseconds:0} 毫秒，提前取帧 {advanced} 次");
            }
            // 只有画面失效的可重试分支会走到这里，先松键再等待。
            if (localMode) await context.Execution.DelayAsync(PollInterval, token);
        }
    }

    private async Task HoldInStepsAsync(TimeSpan total, CancellationToken token)
    {
        var stepSize = TimeSpan.FromMilliseconds(400);
        for (var left = total; left > TimeSpan.Zero; left -= stepSize)
        {
            var step = left < stepSize ? left : stepSize;
            var frame = await FrameAsync(token);
            await context.Input.HoldKeyAsync(frame, GameKey.Forward, step, token);
        }
    }

    public Task PressSkillAsync(CancellationToken token) => PressAsync(GameKey.Q, token);

    public Task PressTeamSlotAsync(int slot, CancellationToken token) => slot switch
    {
        1 => PressAsync(GameKey.Slot1, token),
        2 => PressAsync(GameKey.Slot2, token),
        3 => PressAsync(GameKey.Slot3, token),
        _ => throw new ArgumentOutOfRangeException(nameof(slot), "号位应为 1 至 3。"),
    };

    /// <summary>是否停在关卡结算的失败界面（DUEL DEFEAT）。</summary>
    internal bool IsDefeated(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("defeat")) is not null;

    /// <summary>在失败界面点「重新挑战」，回到局内。</summary>
    private async Task RecoverFromDefeatAsync(FrameSnapshot frame, CancellationToken token)
    {
        await DumpAsync("duel-defeat", frame);
        context.Log("关卡挑战失败（DUEL DEFEAT），点「重新挑战」继续");
        // 结算过的这一轮不能算完整一轮，交给 ExitRoundAsync 报告为异常。
        _defeatRecovered = true;
        await ClickAsync(layout.DefeatRetry, IsDefeated, token);
        await WaitUntilAsync("等待重开进入局内",
            current => IsLevelIntroVisible(current) || DetectPage(current) == KiboFarmPage.LevelInside,
            LoadTimeout, token);
    }

    /// <summary>
    /// 等暂停页，并报告这一轮是否正常结束。关卡可能在任意时刻结算（挑战失败），
    /// 这时 ESC 打不开暂停页；首次 ESC 也可能被游戏吞掉。
    /// 两种情况都会记录下来，交给调用方决定这一轮是否算数。
    /// </summary>
    private async Task<KiboRoundExit> WaitForPauseAsync(CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        // 暂停页打不开多半是在转场/读盘：给 30 秒，别 12 秒就判死。
        deadline.CancelAfter(PauseTimeout);
        var reopens = 0;
        var clock = Stopwatch.StartNew();
        var lastEscapeAt = TimeSpan.Zero;
        // 局内已经撞上过结算框的话，这一轮无论后面 ESC 多顺利都不算完整一轮。
        var result = _defeatRecovered ? KiboRoundExit.DefeatRecovered : KiboRoundExit.Normal;
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (IsPaused(frame)) return result;
                if (IsDefeated(frame))
                {
                    await RecoverFromDefeatAsync(frame, deadline.Token);
                    result = KiboRoundExit.DefeatRecovered;
                    // 重开之后又回到局内，要再按一次 ESC 才回到暂停页。
                    if (++reopens > EscapeRetries) throw new InputUnavailableException("反复在挑战失败界面重开，已无法回到暂停页。");
                    lastEscapeAt = clock.Elapsed;
                    await PressAsync(GameKey.Escape, deadline.Token);
                    continue;
                }
                // 暂停页迟迟不出现时补按 ESC（首次按键偶尔会被游戏吞掉），最多补几次。
                if (reopens < EscapeRetries && clock.Elapsed - lastEscapeAt >= EscapeRetryInterval)
                {
                    reopens++;
                    lastEscapeAt = clock.Elapsed;
                    if (result == KiboRoundExit.Normal) result = KiboRoundExit.EscapeRetried;
                    context.Log($"暂停页仍未出现，补按一次 ESC（{reopens}/{EscapeRetries}）");
                    await PressAsync(GameKey.Escape, deadline.Token);
                    continue;
                }
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"等待暂停页：等待 {PauseTimeout.TotalSeconds:0} 秒仍未出现。");
        }
    }

    public async Task<KiboRoundExit> ExitRoundAsync(CancellationToken token)
    {
        await PressAsync(GameKey.Escape, token);
        return await WaitForPauseAsync(token);
    }
}
