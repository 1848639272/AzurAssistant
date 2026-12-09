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
    PpOcrReader ocr) : IKiboFarmDriver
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
    /// <summary>区域亮度标准差低于此值即认为是空的（空奇波栏位实测 2–3，有奇波 20 以上）。</summary>
    public const double EmptyRegionDeviation = 8;

    /// <summary>宽限期内重新确认画面的间隔。</summary>
    public static readonly TimeSpan UnknownPollInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>可续期长按的刷新间隔。</summary>
    public static readonly TimeSpan HoldRefreshInterval = TimeSpan.FromMilliseconds(300);
    /// <summary>滚轮之后等列表停稳。</summary>
    public static readonly TimeSpan ScrollSettle = TimeSpan.FromMilliseconds(1000);
    /// <summary>暂停页不出现时最多补按几次 ESC。</summary>
    public const int EscapeRetries = 3;
    /// <summary>横幅可能在入场动画后才显示；关闭失败时有限重试。</summary>
    public const int IntroDismissAttempts = 3;
    /// <summary>画面多久没更新就提示一次。</summary>
    public static readonly TimeSpan FrameStallWarning = TimeSpan.FromSeconds(3);
    /// <summary>画面多久没有新帧就判定串流/采集中断；云游戏一次断流到恢复通常几秒，给足余量。</summary>
    public static readonly TimeSpan FrameStallTolerance = TimeSpan.FromSeconds(30);
    /// <summary>「画面过期」类失败后重新观察前的短暂等待，让串流把下一帧送过来。</summary>
    public static readonly TimeSpan StaleFrameRetryDelay = TimeSpan.FromMilliseconds(400);
    /// <summary>补按 ESC 的间隔。</summary>
    public static readonly TimeSpan EscapeRetryInterval = TimeSpan.FromSeconds(4);

    /// <summary>最多尝试几轮滚动。</summary>
    public const int ScrollAttempts = 6;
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

    private bool MatchesPageTemplate(FrameSnapshot frame, string key) =>
        layout.TemplateVariants(key).Any(id => templates.Match(frame, id) is not null);

    /// <summary>开场横幅是否还在（局内刚进入时会有）。</summary>
    internal bool IsLevelIntroVisible(FrameSnapshot frame) =>
        MatchesPageTemplate(frame, "levelIntro");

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
            _dumpDirectory ??= Path.Combine(AppContext.BaseDirectory, "logs",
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
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < window)
        {
            await context.Execution.DelayAsync(UnknownPollInterval, token);
            var frame = await FrameAsync(token);
            if (DetectPage(frame) is { } page) return page;
        }
        return null;
    }

    /// <summary>号位图标采样区几乎没结构时，认为该号位是空的（没有奇波）。</summary>
    internal static bool RegionLooksEmpty(FrameSnapshot frame, KiboFarmRegion region)
    {
        long sum = 0, sumSquares = 0;
        var count = 0;
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < region.Height; y++)
            for (var x = 0; x < region.Width; x++)
            {
                var index = ((region.Y + y) * frame.Width + region.X + x) * 4;
                var luminance = (pixels[index] * 114 + pixels[index + 1] * 587 + pixels[index + 2] * 299) / 1000;
                sum += luminance;
                sumSquares += luminance * luminance;
                count++;
            }
        if (count == 0) return true;
        var mean = (double)sum / count;
        var variance = (double)sumSquares / count - mean * mean;
        return Math.Sqrt(Math.Max(0, variance)) < EmptyRegionDeviation;
    }

    public async Task<bool> IsSlotEmptyAsync(int slot, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        return RegionLooksEmpty(frame, layout.IconRegion(slot));
    }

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
            await context.Input.ClickAsync(frame, point, token);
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
                // 列表默认停在 III 之后，先要把左侧的第一关拉出来。
                await SwipeLevelListAsync(token);
                await ClickAsync(layout.EntryPoint("levelDetail"),
                    frame => Expected(frame) && templates.Match(frame, "level-first-card") is not null, token);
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
        if (page == KiboFarmPage.LevelInside)
        {
            context.Log("当前在关卡内，先退出关卡");
            await ReturnFromLevelAsync(token);
            return;
        }
        if (page == KiboFarmPage.KiboReplace)
        {
            // 替换页退回详情页：ESC 一次即可回到上层的关卡详情。
            await PressAsync(GameKey.Escape, token);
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
                // 横幅遮住局内标题时仍要先收掉，不能把它当成未知页面反复按 ESC。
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

                // 认不出画面：可能是 loading 或转场。局内尤其常见，此时绝不能按 ESC
                // （ESC 会打开暂停页打断关卡）。宽限期内每 0.5 秒重新确认一次，
                // 一认出画面立刻继续，不要傻等满 3 秒。
                if (_lastKnownPage == KiboFarmPage.LevelInside)
                {
                    context.Log("画面未识别，但刚才在局内，先等待而不按 ESC");
                    await context.Execution.DelayAsync(UnknownGrace, deadline.Token);
                    continue;
                }
                await DumpAsync($"unknown-grace-{escapes}", frame);
                context.Log($"画面未识别，{UnknownGrace.TotalSeconds:0} 秒内每 {UnknownPollInterval.TotalMilliseconds:0} 毫秒复查");
                if (await WaitForAnyPageAsync(UnknownGrace, deadline.Token) is { } recovered)
                {
                    _lastKnownPage = recovered;
                    continue;
                }
                if (++escapes > MaxRecoveryEscapes)
                    throw new InputUnavailableException(
                        $"连续 {MaxRecoveryEscapes} 次 ESC 仍无法识别当前画面，请手动回到大世界后重试（画面已存到 logs）。");
                await DumpAsync($"unknown-{escapes}", await FrameAsync(deadline.Token));
                context.Log($"仍然认不出画面，按 ESC 收掉浮层（{escapes}/{MaxRecoveryEscapes}）");
                await PressAsync(GameKey.Escape, deadline.Token);
                await context.Execution.DelayAsync(ActionSettle, deadline.Token);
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

    private async Task SwipeLevelListAsync(CancellationToken token)
    {
        // 「向左滑动」指把内容往左拉出，也就是要把屏幕左侧没显示出来的关卡拉出来，
        // 所以指针轨迹是从左往右。layout 里 SwipeFrom 在左、SwipeTo 在右。
        await ActAsync("向右拖动关卡列表以露出左侧关卡", async frame =>
        {
            RequirePage(frame, current => DetectPage(current) == KiboFarmPage.PlasticShadow);
            try
            {
                await context.Input.DragAsync(frame, new ClientPoint(layout.SwipeFrom.X, layout.SwipeFrom.Y),
                    new ClientPoint(layout.SwipeTo.X, layout.SwipeTo.Y), token);
            }
            catch (NotSupportedException ex)
            {
                throw new InputUnavailableException("当前输入后端不支持拖动，无法滑动关卡列表：" + ex.Message);
            }
            await context.Execution.DelayAsync(ActionSettle, token);
        }, token);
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

    public async Task TurnKiboPageAsync(bool next, CancellationToken token) =>
        await ClickAsync(next ? layout.NextPageArrow : layout.PreviousPageArrow,
            frame => DetectPage(frame) == KiboFarmPage.KiboReplace, token);

    public Task TapReplaceSlotAsync(int slot, CancellationToken token) =>
        ClickAsync(layout.SlotCenter(slot), IsTeamPage, token);

    /// <summary>网格名字条的搜索带（比格子区域略宽一点，避开右侧角色面板）。</summary>
    private KiboFarmRegion GridBand => new(Math.Max(0, layout.Grid.FirstCellX - 120), 140, 900, 900);

    /// <summary>读当前网格的滚动状态。</summary>
    internal KiboGridState GridState(FrameSnapshot frame) => KiboFarmGridReader.DetectState(frame, GridBand);

    private static string Describe(KiboGridState state) => state switch
    {
        KiboGridState.Top => "顶部（可点 1–20）",
        KiboGridState.Bottom => "底部（可点 6–30）",
        _ => "既不是顶部也不是底部",
    };

    /// <summary>
    /// 滚动奇波列表：在网格内两列之间的空隙起手拖动。
    /// 实机口径——指针向上移动显示更靠后的奇波（11–30），向下移动显示更靠前的（1–20）；
    /// 移动约四分之一个窗口高度，松手后等 1 秒再继续定位。
    /// </summary>
    private async Task ScrollGridAsync(bool toLaterCells, CancellationToken token)
    {
        var anchor = layout.GridMargin;
        var distance = layout.Grid.RowStep * 3;
        var targetY = toLaterCells ? anchor.Y - distance : anchor.Y + distance;
        var to = new ClientPoint(anchor.X, Math.Clamp(targetY, 10, KiboFarmLayout.ReferenceHeight - 10));
        await ActAsync($"在奇波列表内拖动，显示{(toLaterCells ? "下方" : "上方")}奇波", async frame =>
        {
            RequirePage(frame, current => DetectPage(current) == KiboFarmPage.KiboReplace);
            await context.Input.DragAsync(frame, new ClientPoint(anchor.X, anchor.Y), to, token);
            await context.Execution.DelayAsync(ScrollSettle, token);
        }, token);
    }

    /// <summary>
    /// 把列表滚到某一端并停住：连续朝同一方向拖动，直到名字条位置不再变化。
    /// 只有两个「硬边界」是可锚定的——最顶上第一行必是 1–5 号，最底下最后一行必是 26–30 号。
    /// </summary>
    private async Task<(IReadOnlyList<KiboGridRow> Rows, FrameSnapshot Frame)> ScrollToEdgeAsync(
        bool toLater, CancellationToken token)
    {
        var frame = await FrameAsync(token);
        var rows = KiboFarmGridReader.LabelRows(frame, GridBand);
        var signature = KiboFarmGridReader.RowSignature(rows);
        for (var attempt = 1; attempt <= ScrollAttempts; attempt++)
        {
            await ScrollGridAsync(toLater, token);
            frame = await FrameAsync(token);
            rows = KiboFarmGridReader.LabelRows(frame, GridBand);
            var next = KiboFarmGridReader.RowSignature(rows);
            if (next == signature)
            {
                context.Log($"奇波列表已滚到{(toLater ? "底" : "顶")}端（{rows.Count} 个完整行）");
                return (rows, frame);
            }
            signature = next;
        }
        context.Log($"滚动 {ScrollAttempts} 次仍未到头，按当前位置继续");
        return (rows, frame);
    }

    public async Task<bool> TapCellAsync(int cell, CancellationToken token)
    {
        // 先看当前是不是就在某一端：在端点就直接按该端的锚点换算，不浪费一次拖动。
        var preferTop = cell <= KiboFarmGridReader.TopAnchorMaxCell;
        for (var attempt = 1; attempt <= ScrollAttempts; attempt++)
        {
            var frame = await FrameAsync(token);
            var rows = KiboFarmGridReader.LabelRows(frame, GridBand);
            var atTop = KiboFarmGridReader.IsAtTopEdge(rows);
            var atBottom = KiboFarmGridReader.IsAtBottomEdge(rows);
            var mapped = atTop
                ? KiboFarmGridReader.TryMapFromTop(rows, layout.Grid, cell)
                : atBottom
                    ? KiboFarmGridReader.TryMapFromBottom(rows, layout.Grid, cell)
                    : null;
            if (mapped is { } point)
            {
                var (x, y) = point;
                // 空栏位是浅灰占位方块（亮度标准差 2 左右），先认出来直接跳过，省一次点击。
                var region = new KiboFarmRegion(x - CellSampleRadius, y - CellSampleRadius,
                    CellSampleRadius * 2, CellSampleRadius * 2);
                if (region.X >= 0 && region.Y >= 0
                    && region.X + region.Width <= frame.Width && region.Y + region.Height <= frame.Height
                    && RegionLooksEmpty(frame, region))
                {
                    context.Log($"{cell} 号栏位是空栏位，跳过");
                    await DumpAsync($"empty-cell-{cell}", frame);
                    return false;
                }
                context.Log($"奇波列表在{(atTop ? "顶部" : "底部")}端点，点 {cell} 号栏位 ({x}, {y})");
                await ClickAsync(new ClientPoint(x, y), current =>
                {
                    if (DetectPage(current) != KiboFarmPage.KiboReplace) return false;
                    var currentRows = KiboFarmGridReader.LabelRows(current, GridBand);
                    var currentPoint = atTop && KiboFarmGridReader.IsAtTopEdge(currentRows)
                        ? KiboFarmGridReader.TryMapFromTop(currentRows, layout.Grid, cell)
                        : !atTop && KiboFarmGridReader.IsAtBottomEdge(currentRows)
                            ? KiboFarmGridReader.TryMapFromBottom(currentRows, layout.Grid, cell)
                            : null;
                    return currentPoint is { } target && Math.Abs(target.X - x) <= 4 && Math.Abs(target.Y - y) <= 4;
                }, token);
                return true;
            }
            // 当前端点覆盖不到这个栏位，需要换到另一端；都不在端点时朝目标那一端拖。
            var toLater = atTop || (!atBottom && !preferTop);
            await DumpAsync($"grid-cell{cell}-attempt{attempt}", frame);
            context.Log($"奇波列表不在{(preferTop ? "顶" : "底")}端或覆盖不到 {cell} 号栏位，" +
                        $"向{(toLater ? "下" : "上")}拖动（{attempt}/{ScrollAttempts}）");
            await ScrollGridAsync(toLater, token);
        }
        throw new InputUnavailableException(
            $"拖了 {ScrollAttempts} 次仍未把 {cell} 号栏位滚进可视区。请手动把奇波列表滚到顶或底后重试。");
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

    public async Task TapStartChallengeAsync(CancellationToken token)
    {
        _defeatRecovered = false;
        await ClickAsync(layout.StartChallenge, IsTeamPage, token);
        // 号位上阵的奇波不满时会弹「当前编队未满，是否开始挑战？」，点确认继续，避免卡住。
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(LoadTimeout);
        try
        {
            while (true)
            {
                var frame = await FrameAsync(deadline.Token);
                if (IsLevelIntroVisible(frame) || DetectPage(frame) == KiboFarmPage.LevelInside) return;
                if (IsTeamIncomplete(frame))
                {
                    await DumpAsync("team-incomplete", frame);
                    context.Log("编队未满，点确认继续开始挑战");
                    await ActAsync("确认当前编队", async current =>
                    {
                        if (!IsTeamIncomplete(current)) return;
                        var point = layout.TeamIncompleteConfirm;
                        await context.Input.ClickAsync(current, new ClientPoint(point.X, point.Y), deadline.Token);
                        await context.Execution.DelayAsync(ActionSettle, deadline.Token);
                    }, deadline.Token);
                    continue;
                }
                await context.Execution.DelayAsync(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InputUnavailableException($"点了开始挑战后 {LoadTimeout.TotalSeconds:0} 秒内没有进入局内。");
        }
    }

    /// <summary>是否弹出了「当前编队未满」的确认框。</summary>
    internal bool IsTeamIncomplete(FrameSnapshot frame) =>
        templates.Match(frame, layout.TemplateId("teamIncomplete")) is not null;

    public async Task DismissLevelIntroAsync(CancellationToken token)
    {
        // 局内标题可能先于横幅出现；避免只看一帧就误以为不需要关闭。
        var arrival = Stopwatch.StartNew();
        while (true)
        {
            if (IsLevelIntroVisible(await FrameAsync(token))) break;
            if (arrival.Elapsed >= UnknownGrace) return;
            await context.Execution.DelayAsync(PollInterval, token);
        }

        for (var attempt = 1; attempt <= IntroDismissAttempts; attempt++)
        {
            await ActAsync($"关闭开场横幅（{attempt}/{IntroDismissAttempts}）", async current =>
            {
                if (!IsLevelIntroVisible(current)) return;
                var point = layout.IntroDismiss;
                await context.Input.ClickAsync(current, new ClientPoint(point.X, point.Y), token);
                await context.Execution.DelayAsync(ActionSettle, token);
            }, token);
            // 持续观察一个稳定窗口；一帧漏检不能被当作横幅已经关闭。
            var stable = Stopwatch.StartNew();
            var visible = false;
            while (stable.Elapsed < UnknownGrace)
            {
                if (IsLevelIntroVisible(await FrameAsync(token)))
                {
                    visible = true;
                    break;
                }
                await context.Execution.DelayAsync(PollInterval, token);
            }
            if (!visible) return;
        }
        throw new InputUnavailableException($"开场横幅连续 {IntroDismissAttempts} 次关闭失败，已停止，避免在遮挡界面下执行战斗操作。");
    }

    public async Task TapRestartAsync(CancellationToken token)
    {
        _defeatRecovered = false;
        await ClickAsync(layout.Restart, IsPaused, token);
        // 重新挑战本间没有二次确认，直接回到局内开场横幅。
        await WaitUntilAsync("等待重开进入局内",
            frame => IsLevelIntroVisible(frame) || DetectPage(frame) == KiboFarmPage.LevelInside,
            LoadTimeout, token);
    }

    public async Task ReturnFromLevelAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token);
        if (!IsPaused(frame)) await PressAsync(GameKey.Escape, token);
        await WaitUntilAsync("等待暂停页", current => IsPaused(current), PageTimeout, token);
        await ClickAsync(layout.ReturnFromLevel, IsPaused, token);
        // 编队调整会弹确认框（标题「编队调整」），确认后回到关卡详情页。
        await WaitUntilAsync("等待编队调整确认框", IsReturnConfirmation, PageTimeout, token);
        await ClickAsync(layout.ReturnConfirm, IsReturnConfirmation, token);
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
            try
            {
                var frame = await FrameAsync(token);
                hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                while (clock.Elapsed < remaining)
                {
                    var wait = remaining - clock.Elapsed;
                    await context.Execution.DelayAsync(wait < HoldRefreshInterval ? wait : HoldRefreshInterval, token);
                    var fresh = await FrameAsync(token);
                    await hold.RefreshAsync(fresh, token);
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
                remaining -= spent;
                context.Log($"前进被打断，剩 {remaining.TotalMilliseconds:0} 毫秒，重试（{attempt}/{InputAttempts}）");
                await context.Execution.DelayAsync(PollInterval, token);
            }
            finally
            {
                hold?.Dispose();
            }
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
        deadline.CancelAfter(LoadTimeout);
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
            throw new InputUnavailableException($"等待暂停页：等待 {LoadTimeout.TotalSeconds:0} 秒仍未出现。");
        }
    }

    public async Task<KiboRoundExit> ExitRoundAsync(CancellationToken token)
    {
        await PressAsync(GameKey.Escape, token);
        return await WaitForPauseAsync(token);
    }
}
