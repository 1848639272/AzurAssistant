using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Ui;

public sealed record DailyUiTiming(TimeSpan StepTimeout, TimeSpan PollInterval, TimeSpan ActionSettle)
{
    public static TimeSpan MinimumClickInterval { get; } = TimeSpan.FromMilliseconds(1200);
    public TimeSpan StableDuration { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InvalidFrameDelay { get; init; } = TimeSpan.FromMilliseconds(10);
    public static DailyUiTiming Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(1000));
}

internal sealed record ObservedUi(FrameSnapshot Frame, DailyUiObservation Ui);
internal sealed class UiStepException(string message) : Exception(message);

internal sealed class UiNavigator(TaskContext context, IDailyUiRecognizer recognizer, DailyUiTiming timing,
    CombatMenuRecovery? combat = null)
{
    private TimeSpan _after = Now;
    private long _lastId;
    private readonly MainMenuEvidence _menu = MainMenuEvidence.For(context);
    internal bool ReturnedFromShowcaseSince(FrameSnapshot frame) => ExtraRewardTask.ReturnedAfter(context, frame);
    private TimeSpan _sentAt;
    private readonly HashSet<(DailyPage Page, string? Target)> _failedActions = [];
    internal void ForgetFailedActions(DailyPage page) => _failedActions.RemoveWhere(entry => entry.Page == page);
    internal void ForgetFailedAction(DailyPage page, string? target) => _failedActions.Remove((page, target));
    internal void Log(string message) => context.Log(message);
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private static bool Fresh(FrameSnapshot frame) => Now - frame.SystemTimestamp is var age && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1);
    internal TimeSpan? LastSendFrameAge { get; private set; }
    internal bool LastSendClickIssued { get; private set; }
    internal string? LastSendTarget { get; private set; }
    internal ClientPoint? LastSendPoint { get; private set; }
    internal FrameSnapshot? LastSendFrame { get; private set; }
    internal ObservedUi? LastObservedUi { get; private set; }
    internal string DescribeLastSend()
    {
        var age = LastSendFrameAge is { } value ? $"{value.TotalMilliseconds:0}ms" : "未知";
        return $"帧龄 {age}，已发出点击={(LastSendClickIssued ? "是" : "否")}";
    }

    public async Task<ObservedUi> WaitAsync(string step, CancellationToken token, string? target = null, params DailyPage[] pages)
        => await WaitCoreAsync(step, token, target, pages);

    // One fresh observation, without the stable-page window used by WaitAsync.
    public async Task<ObservedUi> ObserveFreshAsync(string step, CancellationToken token, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(2);
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(limit);
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(_after, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                if (frame.SystemTimestamp <= _after || frame.Id <= _lastId || !Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
                {
                    await context.Execution.DelayAsync(timing.PollInterval, deadline.Token);
                    continue;
                }
                _after = frame.SystemTimestamp;
                _lastId = frame.Id;
                var ui = await recognizer.ObserveAsync(frame, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(deadline.Token);
                if (!context.Execution.IsObservationCurrent(frame)) continue;
                var current = new ObservedUi(frame, ui);
                LastObservedUi = current;
                if (ui.Page != DailyPage.Menu) _menu.Clear();
                return current;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiStepException($"{step}：未能取得新鲜识别帧");
        }
    }

    public Task<ObservedUi> WaitForStableRegionAsync(ObservedUi initial, string step, Func<FrameSnapshot, FrameSnapshot, bool> same,
        CancellationToken token)
    {
        var anchor = initial.Frame;
        return WaitCoreAsync(step, token, null, [initial.Ui.Page], accept: (current, _) =>
        {
            if (!context.Execution.IsObservationCurrent(anchor) || !same(anchor, current.Frame)) anchor = current.Frame;
            return Task.FromResult(current.Frame.SystemTimestamp - anchor.SystemTimestamp >= timing.StableDuration);
        });
    }

    public async Task<ObservedUi> DragRowAsync(ObservedUi source, ClientPoint from, ClientPoint to, string step, CancellationToken token,
        params DailyPage[] revealedPages)
    {
        var page = source.Ui.Page;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timing.StepTimeout);
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                if (!Fresh(source.Frame) || !context.Execution.IsObservationCurrent(source.Frame))
                    source = await WaitAsync(step + "前确认页面", deadline.Token, null, page);
                try
                {
                    await context.Input.DragMenuAsync(source.Frame, from, to, deadline.Token);
                    break;
                }
                catch (ObservationInvalidatedException) { source = await WaitAsync(step + "前重新确认页面", deadline.Token, null, page); }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiStepException(step + "：未能在有效画面上拖动");
        }
        catch (Exception error) when (error is InterruptedDragException or InputUnavailableException)
        {
            var detail = error.Message;
            if (error.InnerException is { Message: { Length: > 0 } inner } && !detail.Contains(inner, StringComparison.Ordinal))
                detail += "；" + inner;
            context.Log($"{step}：{detail}");
            throw;
        }
        _after = Now;
        context.Log(step);
        await context.Execution.DelayAsync(timing.ActionSettle, token);
        return await WaitAsync(step + "后确认页面", token, null, [page, .. revealedPages]);
    }

    public async Task<ObservedUi> TransitionAsync(ObservedUi source, string? actionTarget, string step,
        CancellationToken token, string? resultTarget = null, int offsetY = 0, bool allowRetry = true,
        Func<ObservedUi, CancellationToken, Task<bool>>? accept = null, TimeSpan? timeout = null,
        TimeSpan? settle = null, bool allowSourceRefresh = true, params DailyPage[] pages)
    {
        if (_failedActions.Contains((source.Ui.Page, actionTarget))) throw new UiStepException($"{step}：此前操作未完成");
        LastSendFrameAge = null;
        LastSendClickIssued = false;
        LastSendTarget = null;
        LastSendPoint = null;
        LastSendFrame = null;
        LastObservedUi = source;
        var watch = combat is not null && (source.Ui.Page == DailyPage.Menu && actionTarget is not null
            || source.Ui.Page == DailyPage.World && actionTarget is null && pages.Contains(DailyPage.Menu));
        // Some actions depend on evidence outside the page targets. Let their caller revalidate it after invalidation.
        source = await SendAsync(source, actionTarget, step, token, offsetY, permitRefresh: allowSourceRefresh);
        try { return await WaitCoreAsync(step, token, resultTarget, pages, source, actionTarget, offsetY, allowRetry, accept, watch, timeout, settle); }
        catch (UiStepException) { _failedActions.Add((source.Ui.Page, actionTarget)); throw; }
    }

    private async Task<ObservedUi> WaitCoreAsync(string step, CancellationToken token, string? target, DailyPage[] pages,
        ObservedUi? origin = null, string? actionTarget = null, int offsetY = 0, bool allowRetry = true,
        Func<ObservedUi, CancellationToken, Task<bool>>? accept = null, bool watchCombat = false, TimeSpan? timeout = null,
        TimeSpan? settle = null)
    {
        var limit = timeout ?? timing.StepTimeout;
        var settleFor = settle ?? timing.ActionSettle;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(limit);
        ObservedUi? previous = null;
        var stableSince = TimeSpan.Zero;
        var pendingSlow = false;
        var actionAt = origin is null ? context.Execution.Elapsed : _sentAt;
        var readyAt = origin is null ? actionAt : actionAt + settleFor;
        var generation = context.Execution.Generation;
        var canRetry = origin is not null && allowRetry;
        var retryReason = origin is null ? "只观察，未发送动作" : allowRetry ? "尚未满足原页持续稳定条件" : "本动作禁止重复执行";
        var lastDiagnostic = "无有效观察";
        var lastPage = DailyPage.Unknown;
        try
        {
            while (true)
            {
                var early = watchCombat && context.Execution.Elapsed < readyAt;
                var frame = early ? await context.Frames.ReadForInputCheckAsync(_after, deadline.Token) : null;
                frame ??= await context.Frames.ReadAfterAsync(_after, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                if (generation != context.Execution.Generation)
                {
                    generation = context.Execution.Generation;
                    previous = null;
                    canRetry = false;
                    watchCombat = false;
                    retryReason = "暂停后重新观察，不补发暂停前的动作";
                }
                if (frame.SystemTimestamp <= _after || frame.Id <= _lastId || !Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
                {
                    previous = null;
                    canRetry = false;
                    retryReason = "出现过期或重复帧，不补点";
                    await context.Execution.DelayAsync(timing.PollInterval, deadline.Token);
                    continue;
                }
                // A gap over 1s only forbids a retry click. Do not clear the stability
                // window: a correctly recognized page would otherwise never stay stable.
                if (frame.SystemTimestamp - _after > TimeSpan.FromSeconds(1)) { canRetry = false; retryReason = "取帧中断超过1秒，不补点"; }
                _after = frame.SystemTimestamp;
                _lastId = frame.Id;
                var checkRefusal = watchCombat && origin is not null && origin.Frame.SameViewport(frame)
                    && context.Execution.IsObservationCurrent(origin.Frame);
                if (checkRefusal && early) await combat!.CheckFrameAsync(context, frame, deadline.Token);
                var ui = await recognizer.ObserveAsync(frame, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                await context.Execution.WaitAsync(deadline.Token);
                if (!context.Execution.IsObservationCurrent(frame)) { previous = null; canRetry = false; continue; }
                var current = new ObservedUi(frame, ui);
                LastObservedUi = current;
                if (ui.Page != DailyPage.Menu) _menu.Clear();
                if (checkRefusal && !early &&
                    ui.Page is DailyPage.World or DailyPage.Menu && !pages.Contains(ui.Page))
                    await combat!.CheckFrameAsync(context, frame, deadline.Token);
                lastPage = ui.Page;
                lastDiagnostic = ui.Diagnostic;
                var unchanged = origin is not null && Same(origin, current);
                if (canRetry && (!unchanged || !Fresh(frame)))
                {
                    canRetry = false;
                    retryReason = $"页面/锚点/视口改变或识别过期（{ui.Page}），不沿用原坐标补点";
                }
                // A slow static observation may seed stability, never authorize a click or retry.
                // The next independent recognition must match every anchor, not just the requested one.
                if (context.Execution.LowPerformance && !watchCombat && accept is null &&
                    CanRecheckStatic(current, Now) && pages.Contains(ui.Page) && context.Execution.Elapsed >= readyAt &&
                    (target is null || ui.Has(target)) && context.Input.HasObservationFocus(frame) != false)
                {
                    canRetry = false;
                    previous = current;
                    stableSince = frame.SystemTimestamp;
                    pendingSlow = true;
                    _after = Now;
                    context.Diagnostic?.Invoke($"{step} 静止菜单识别耗时较长，等待独立新帧确认 {ui.Page}");
                    continue;
                }
                if (pendingSlow)
                {
                    pendingSlow = false;
                    if (previous is null || !Same(previous, current) || context.Input.HasObservationFocus(frame) == false)
                    {
                        previous = null;
                        continue;
                    }
                }
                if (Fresh(frame) && (ui.Page != DailyPage.Unknown || pages.Contains(DailyPage.Unknown)) && context.Execution.Elapsed >= readyAt)
                {
                    var reuseMenu = origin is null && accept is null && ui.Page == DailyPage.Menu && pages.Contains(ui.Page)
                        && (target is null || ui.Has(target)) && _menu.CanReuse(frame, context.Execution);
                    if (!reuseMenu && (previous is null || !(pages.Contains(ui.Page) ? SameResult(previous, current, target) : Same(previous, current))))
                    {
                        previous = current;
                        stableSince = frame.SystemTimestamp;
                    }
                    else if (reuseMenu || frame.SystemTimestamp - stableSince >= timing.StableDuration)
                    {
                        if (pages.Contains(ui.Page) && (target is null || ui.Has(target)))
                        {
                            var accepted = accept is null || await accept(current, deadline.Token);
                            deadline.Token.ThrowIfCancellationRequested();
                            await context.Execution.WaitAsync(deadline.Token);
                            // accept may OCR and legitimately take more than Fresh(<1s). The frame
                            // was already Fresh when this stable window started; do not discard a
                            // successful read just because the clock moved. SendAsync still requires
                            // Fresh before any click.
                            if (accepted && context.Execution.IsObservationCurrent(frame))
                            {
                                if (ui.Page == DailyPage.Menu) _menu.Remember(frame, context.Execution);
                                return current;
                            }
                        }
                        if (canRetry && unchanged && context.Execution.Elapsed - actionAt >= timing.RetryDelay)
                        {
                            canRetry = false;
                            retryReason = "已重试1/1，次数用尽";
                            context.Log($"{step}：页面仍未切换，再试一次");
                            try { await SendAsync(current, actionTarget, step, deadline.Token, offsetY, permitRefresh: false); }
                            catch (ObservationInvalidatedException) { retryReason = "暂停打断补点，取消重试并重新观察结果"; }
                            readyAt = _sentAt + settleFor;
                            previous = null;
                        }
                    }
                }
                else previous = null;
                var delay = early && timing.PollInterval > TimeSpan.FromMilliseconds(60) ? TimeSpan.FromMilliseconds(60) : timing.PollInterval;
                using var stableMenu = previous is not null && !watchCombat && !canRetry && origin is null &&
                    accept is null && pages.Contains(ui.Page) && Fresh(frame) && delay.TotalMilliseconds >= 300 &&
                    ui.Page is DailyPage.Menu or DailyPage.HomeCenter or DailyPage.Buildings
                    ? context.Execution.ObserveAtInterval?.Invoke(300) : null;
                await context.Execution.DelayAsync(delay, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new UiStepException($"{step}：等待 {limit.TotalSeconds:0.#} 秒后未确认结果（当前页面：{lastPage}；{retryReason}；识别：{lastDiagnostic}）");
        }
    }

    private async Task<ObservedUi> SendAsync(ObservedUi source, string? target, string action, CancellationToken token, int offsetY,
        bool permitRefresh = true)
    {
        if (source.Ui.Page == DailyPage.Menu && target is not null && permitRefresh)
        {
            if (source.Frame.SystemTimestamp > _after) _after = source.Frame.SystemTimestamp;
            var beforeRefresh = source;
            source = await WaitAsync("核对主菜单入口", token, target, DailyPage.Menu);
            if (!context.Execution.IsObservationCurrent(beforeRefresh.Frame)
                && (!beforeRefresh.Frame.SameClientSurface(source.Frame) || !SameEvidence(beforeRefresh, source)))
                throw new UiStepException("恢复后主菜单入口已变化，未点击。");
        }
        while (true)
        {
            await context.Execution.WaitAsync(token);
            if (!context.Execution.IsObservationCurrent(source.Frame) ||
                permitRefresh && context.Execution.LowPerformance && CanRecheckStatic(source, Now))
            {
                if (!permitRefresh) throw new ObservationInvalidatedException();
                var expected = source;
                source = await WaitCoreAsync(action + "：继续前重新确认", token, target, [source.Ui.Page],
                    accept: (current, _) => Task.FromResult(expected.Frame.SameClientSurface(current.Frame) && SameEvidence(expected, current)));
            }
            token.ThrowIfCancellationRequested();
            LastSendFrameAge = Now - source.Frame.SystemTimestamp;
            LastSendClickIssued = false;
            LastSendTarget = null;
            LastSendPoint = null;
            LastSendFrame = null;
            if (!Fresh(source.Frame)) throw new UiStepException("识别帧已过期，请重新观察页面");
            _menu.Clear();
            try
            {
                if (target is null)
                {
                    context.Log(action);
                    await context.Input.PressMenuKeyAsync(source.Frame, GameKey.Escape, token);
                    LastSendClickIssued = true;
                    LastSendFrame = source.Frame;
                }
                else
                {
                    if (!source.Ui.Targets.TryGetValue(target, out var point))
                        throw new UiStepException("识别帧已过期或按钮不存在，未发送点击");
                    point = point with { Y = point.Y + offsetY };
                    context.Log(action);
                    await context.Input.ClickMenuAsync(source.Frame, point, token);
                    LastSendClickIssued = true;
                    LastSendTarget = target;
                    LastSendPoint = point;
                    LastSendFrame = source.Frame;
                }
            }
            catch (ObservationInvalidatedException) when (permitRefresh) { continue; }
            _after = Now;
            _sentAt = context.Execution.Elapsed;
            return source;
        }
    }

    public async Task<ObservedUi> OpenMenuAsync(CancellationToken token)
    {
        var current = await WaitAsync("确认大世界或主菜单", token, null, DailyPage.World, DailyPage.Menu);
        if (current.Ui.Page == DailyPage.Menu) return current;
        return await TransitionAsync(current, null, "打开主菜单", token, pages: [DailyPage.Menu]);
    }

    public Task<ObservedUi> EnterFromMenuAsync(string target, string step, CancellationToken token,
        string? resultTarget = null, Func<ObservedUi, CancellationToken, Task<bool>>? accept = null, params DailyPage[] pages)
    {
        async Task<ObservedUi> Enter()
        {
            var menu = await OpenMenuAsync(token);
            if (!menu.Ui.Has(target))
                menu = await WaitAsync(step + "前确认主菜单入口", token, target, DailyPage.Menu);
            return await TransitionAsync(menu, target, step, token, resultTarget, accept: accept, pages: pages);
        }
        return combat is null ? Enter() : combat.EnterAsync(context, Enter, token);
    }

    // The supported 1080p level-up panel has blank space 480 px below its title center.
    public Task<ObservedUi> DismissHomeLevelUpAsync(ObservedUi source, CancellationToken token, params DailyPage[] pages)
        => TransitionAsync(source, "home-level-title", "点击空白处关闭家园等级提升", token, offsetY: 480, pages: pages);

    public async Task<ObservedUi?> TryReturnToHomeWorkAsync(CancellationToken token)
    {
        var pages = new[]
        {
            DailyPage.World, DailyPage.Menu, DailyPage.HomeCenter, DailyPage.Buildings, DailyPage.Ranch,
            DailyPage.HomeReward, DailyPage.DiningTable, DailyPage.HomeLevelUp, DailyPage.FarmHut, DailyPage.SeedWarehouse,
            DailyPage.HomeProduction, DailyPage.Hatchery, DailyPage.HatchConfirmation, DailyPage.HatchedPet,
            DailyPage.HatchCardDepleted, DailyPage.OrderBoard, DailyPage.ShinyTreasure, DailyPage.Unknown
        };
        for (var transitions = 0; transitions < 6; transitions++)
        {
            var current = await WaitAsync("确认是否还能回到家园中枢", token, null, pages);
            switch (current.Ui.Page)
            {
                case DailyPage.HomeCenter:
                case DailyPage.Buildings:
                    return current;
                case DailyPage.HomeProduction:
                    await TransitionAsync(current, "close", "关闭生产建筑", token, pages: [DailyPage.Buildings]);
                    break;
                case DailyPage.Hatchery:
                    await TransitionAsync(current, "close", "关闭孵化桩", token, pages: [DailyPage.Buildings]);
                    break;
                case DailyPage.HatchedPet:
                    await TransitionAsync(current, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
                    break;
                case DailyPage.HatchCardDepleted:
                    await TransitionAsync(current, "confirm-card-cancel", "关闭星结卡不足提示", token, "close",
                        pages: [DailyPage.Hatchery]);
                    break;
                case DailyPage.DiningTable:
                    await TransitionAsync(current, "dining-close", "关闭奇波餐桌", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.OrderBoard:
                    await TransitionAsync(current, "order-close", "关闭订单看板", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.ShinyTreasure:
                    await TransitionAsync(current, null, "按 ESC 返回家园中枢（闪亮奇珍）", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.Ranch:
                    await TransitionAsync(current, current.Ui.Has("ranch-close") ? "ranch-close" : "ranch-title", "返回家园中枢",
                        token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.HomeReward:
                    await TransitionAsync(current, "home-reward-close", "关闭家园收获结果", token,
                        pages: [DailyPage.Buildings, DailyPage.Ranch, DailyPage.HomeLevelUp, DailyPage.HomeProduction]);
                    break;
                case DailyPage.HomeLevelUp:
                    await DismissHomeLevelUpAsync(current, token, DailyPage.Buildings, DailyPage.Ranch, DailyPage.HomeReward,
                        DailyPage.HomeProduction, DailyPage.HomeCenter);
                    break;
                case DailyPage.SeedWarehouse:
                    await TransitionAsync(current, "close", "关闭种子管理", token, pages: [DailyPage.FarmHut]);
                    break;
                case DailyPage.FarmHut:
                    await TransitionAsync(current, "close", "关闭耕作小屋", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.HatchConfirmation:
                    context.Log("当前在孵化确认弹窗，为避免误确认而不在此关闭，无法在家园内继续");
                    return null;
                case DailyPage.Unknown:
                    if (current.Ui.Has("close"))
                    {
                        context.Log("识别到未知画面且有关闭键，尝试关闭后继续恢复");
                        await TransitionAsync(current, "close", "关闭未识别页面", token,
                            pages:
                            [
                                DailyPage.Buildings, DailyPage.HomeCenter, DailyPage.HomeProduction, DailyPage.Hatchery,
                                DailyPage.Menu, DailyPage.Ranch, DailyPage.DiningTable, DailyPage.FarmHut,
                                DailyPage.SeedWarehouse
                            ]);
                        break;
                    }
                    context.Log("识别到未知画面但未找到关闭键，无法在此继续恢复");
                    return null;
                default:
                    return null;
            }
        }
        return null;
    }

    public async Task<ObservedUi> TryReturnFromBuildingsAsync(ObservedUi source, CancellationToken token, string step = "返回家园中枢")
    {
        if (source.Ui.Page != DailyPage.Buildings) return source;
        source = await WaitAsync(step + "前确认建筑列表", token, null, DailyPage.Buildings);
        if (!source.Ui.Has("buildings-back"))
        {
            context.Log(step + "：建筑列表未识别到返回键，不重复点击");
            return source;
        }
        ForgetFailedAction(DailyPage.Buildings, "buildings-back");
        try
        {
            return await TransitionAsync(source, "buildings-back", step, token, pages: [DailyPage.HomeCenter]);
        }
        catch (UiStepException error)
        {
            context.Log(step + "未完成：" + error.Message + "；留在建筑列表，不因此停止整项");
            try
            {
                return await WaitAsync("确认仍在建筑列表", token, null, DailyPage.Buildings);
            }
            catch (UiStepException)
            {
                return source;
            }
        }
    }

    public async Task<string> FinishAtBoundaryAsync(bool keepMenuOpen, CancellationToken token)
    {
        // MailEmpty belongs to the mail feature's acknowledgement flow.
        var pages = new[] { DailyPage.World, DailyPage.Menu, DailyPage.Mail, DailyPage.MailReward,
            DailyPage.HomeCenter, DailyPage.Buildings, DailyPage.Ranch, DailyPage.HomeReward, DailyPage.DiningTable, DailyPage.HomeLevelUp,
            DailyPage.FarmHut, DailyPage.SeedWarehouse, DailyPage.HomeProduction, DailyPage.OrderBoard, DailyPage.ShinyTreasure };
        for (var transitions = 0; transitions < 5; transitions++)
        {
            var current = await WaitAsync("确认返回页面", token, null, pages);
            switch (current.Ui.Page)
            {
                case DailyPage.World: return "已返回大世界";
                case DailyPage.Menu:
                    if (keepMenuOpen) return "已保留主菜单";
                    await TransitionAsync(current, null, "关闭主菜单", token, pages: [DailyPage.World]);
                    return "已返回大世界";
                case DailyPage.Mail:
                    await TransitionAsync(current, "mail-close", "关闭邮箱", token, pages: [DailyPage.Menu]);
                    break;
                case DailyPage.MailReward:
                    await this.DismissRewardLayersAsync(current, "关闭邮件奖励", token, allowRetry: true, pages: [DailyPage.Mail]);
                    break;
                case DailyPage.Buildings:
                    current = await TryReturnFromBuildingsAsync(current, token);
                    if (current.Ui.Page == DailyPage.Buildings)
                        return "已停在建筑列表，未能返回家园中枢";
                    break;
                case DailyPage.DiningTable:
                    await TransitionAsync(current, "dining-close", "关闭奇波餐桌", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.OrderBoard:
                    await TransitionAsync(current, "order-close", "关闭订单看板", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.ShinyTreasure:
                    await TransitionAsync(current, null, "按 ESC 返回家园中枢（闪亮奇珍）", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.Ranch:
                    await TransitionAsync(current, current.Ui.Has("ranch-close") ? "ranch-close" : "ranch-title", "返回家园中枢", token, pages: [DailyPage.HomeCenter]);
                    break;
                case DailyPage.HomeCenter:
                    await TransitionAsync(current, "home-close", "返回主菜单", token, pages: [DailyPage.Menu]);
                    break;
                case DailyPage.HomeReward:
                    await TransitionAsync(current, "home-reward-close", "关闭家园收获结果", token, pages: [DailyPage.Buildings, DailyPage.Ranch, DailyPage.HomeLevelUp]);
                    break;
                case DailyPage.HomeLevelUp:
                    await DismissHomeLevelUpAsync(current, token, DailyPage.Buildings, DailyPage.Ranch, DailyPage.HomeReward, DailyPage.HomeProduction);
                    break;
                case DailyPage.HomeProduction:
                    await TransitionAsync(current, "close", "关闭生产建筑", token, pages: [DailyPage.Buildings]);
                    break;
                case DailyPage.SeedWarehouse:
                    await TransitionAsync(current, "close", "关闭种子管理", token, pages: [DailyPage.FarmHut]);
                    break;
                case DailyPage.FarmHut:
                    await TransitionAsync(current, "close", "关闭耕作小屋", token, pages: [DailyPage.HomeCenter]);
                    break;
            }
        }
        throw new UiStepException("任务收尾超过已知页面路径上限，停止操作");
    }

    private static bool Near(ClientPoint left, ClientPoint right) => Math.Abs(left.X - right.X) <= 6 && Math.Abs(left.Y - right.Y) <= 6;
    internal static bool CanRecheckStatic(ObservedUi observed, TimeSpan now) =>
        observed.Ui.Page is DailyPage.Menu or DailyPage.HomeCenter or DailyPage.Buildings &&
        now - observed.Frame.SystemTimestamp >= TimeSpan.FromSeconds(1) &&
        now - observed.Frame.SystemTimestamp < TimeSpan.FromSeconds(2);

    private static bool SameWindow(ObservedUi left, ObservedUi right) => left.Ui.Page == right.Ui.Page
        && left.Frame.SameViewport(right.Frame);

    // Center and building-list entrances are independent; only the page title and requested target must stay stable.
    // Retry evidence stays stricter and compares every observed target.
    private static bool SameResult(ObservedUi left, ObservedUi right, string? target) =>
        left.Ui.Page switch
        {
            DailyPage.HomeCenter => SameWindow(left, right) && TargetNear(left, right, "home-title") && (target is null || TargetNear(left, right, target)),
            DailyPage.Buildings => SameWindow(left, right) && TargetNear(left, right, "buildings-title") && (target is null || TargetNear(left, right, target)),
            DailyPage.OrderBoard => SameWindow(left, right) && TargetNear(left, right, "order-title") && (target is null || TargetNear(left, right, target)),
            DailyPage.ShinyTreasure => SameWindow(left, right) && TargetNear(left, right, "shiny-title") && (target is null || TargetNear(left, right, target)),
            _ => Same(left, right)
        };
    private static bool TargetNear(ObservedUi left, ObservedUi right, string target) =>
        left.Ui.Targets.TryGetValue(target, out var point) && right.Ui.Targets.TryGetValue(target, out var other) && Near(point, other);
    private static bool Same(ObservedUi left, ObservedUi right) => SameWindow(left, right) && SameEvidence(left, right);
    private static bool SameEvidence(ObservedUi left, ObservedUi right) => left.Ui.Page == right.Ui.Page
        && left.Ui.EvidenceKey == right.Ui.EvidenceKey
        && left.Ui.Targets.Count == right.Ui.Targets.Count
        && left.Ui.Targets.All(pair => right.Ui.Targets.TryGetValue(pair.Key, out var point) && Near(pair.Value, point));
}
