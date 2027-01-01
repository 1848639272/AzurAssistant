using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal enum OrderVerdict { Unknown, Compliant, LowAmount, ForbiddenGood }

internal static class OrderBoardRules
{
    public static OrderVerdict Evaluate(OrderBoardCard card, OrderBoardSettings settings, out string reason)
    {
        if (card.Type == OrderCardType.Unknown)
        {
            reason = "订单类型未识别";
            return OrderVerdict.Unknown;
        }
        if (card.Type != OrderCardType.Advanced)
        {
            reason = $"{TypeName(card.Type)}订单本期不参与刷新判定";
            return OrderVerdict.Compliant;
        }
        if (card.Amount is null)
        {
            reason = "高级订单金额未识别";
            return OrderVerdict.Unknown;
        }
        if (!card.ForbiddenKnown)
        {
            reason = "禁用货物状态未识别";
            return OrderVerdict.Unknown;
        }
        if (card.Amount < settings.MinAmount)
        {
            reason = $"低金额 {card.Amount}<{settings.MinAmount}";
            return OrderVerdict.LowAmount;
        }
        if (card.ForbiddenMatched)
        {
            reason = $"含禁用货物（匹配分 {card.ForbiddenScore:F3}）";
            return OrderVerdict.ForbiddenGood;
        }
        reason = $"金额 {card.Amount}≥{settings.MinAmount} 且不含禁用货物";
        return OrderVerdict.Compliant;
    }

    public static string TypeName(OrderCardType type) => type switch
    {
        OrderCardType.Advanced => "高级",
        OrderCardType.Intermediate => "中级",
        OrderCardType.Normal => "普通",
        _ => "未知"
    };
}

internal interface IOrderBoardHost
{
    Task<OrderBoardSnapshot> ObserveAsync(CancellationToken token);
    Task<bool> ClickAsync(ClientPoint point, CancellationToken token);
    Task DragAsync(ClientPoint from, ClientPoint to, CancellationToken token);
    Task ScrollAsync(int notches, CancellationToken token);
    Task ParkPointerAsync(CancellationToken token) => Task.CompletedTask;
    Task WaitAsync(TimeSpan delay, CancellationToken token);
    Task CloseAsync(CancellationToken token);
    TimeSpan Elapsed { get; }
    FrameSnapshot? LastFrame => null;
}

/// <summary>生产环境的订单看板交互：每次读取/点击前都用 UiNavigator 重新确认页面与新鲜帧。</summary>
internal sealed class OrderBoardHost(
    TaskContext context, UiNavigator navigator, OrderBoardReader reader, OrderBoardSettings settings) : IOrderBoardHost
{
    private const int ParkSettleMilliseconds = 200;
    private static readonly ClientPoint ParkPoint = new(628, 880);
    private FrameSnapshot? _decisionFrame;
    private bool _parkLogged;
    public TimeSpan Elapsed => context.Execution.Elapsed;
    public FrameSnapshot? LastFrame => _decisionFrame;

    public async Task<OrderBoardSnapshot> ObserveAsync(CancellationToken token)
    {
        var observed = await navigator.ObserveFreshAsync("读取订单看板", token);
        _decisionFrame = observed.Frame;
        if (observed.Ui.Page != DailyPage.OrderBoard)
            throw PageLost(observed.Ui);
        return await reader.ReadBoardAsync(observed.Frame, settings, token);
    }

    public async Task<bool> ClickAsync(ClientPoint point, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var observed = await navigator.ObserveFreshAsync("点击订单卡前确认页面", token);
            if (observed.Ui.Page != DailyPage.OrderBoard)
                throw PageLost(observed.Ui);
            context.Log($"[订单看板] 点击诊断：客户端坐标=({point.X},{point.Y})，第{attempt + 1}/3次");
            try
            {
                if (_decisionFrame is not { } previous || !context.Execution.IsObservationCurrent(previous) ||
                    !HomeActionCheck.Matches(previous, observed.Frame, point))
                    throw new OrderBoardLostException("画面或操作目标已变化，取消本次点击");
                await context.Input.ClickMenuAsync(observed.Frame, point, token);
                _decisionFrame = observed.Frame;
                return true;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[订单看板] WARN 点击未能发出：{error.Message}");
                return false;
            }
        }
        context.Log("[订单看板] WARN 点击重试 3 次仍未发出");
        return false;
    }

    public async Task ParkPointerAsync(CancellationToken token)
    {
        try
        {
            var observed = await navigator.ObserveFreshAsync("移开订单看板光标前确认页面", token);
            if (observed.Ui.Page != DailyPage.OrderBoard) return;
            await context.Input.MoveMenuPointerToAsync(observed.Frame, ParkPoint, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(ParkSettleMilliseconds), token);
            if (!_parkLogged)
            {
                _parkLogged = true;
                context.Log($"[订单看板] 光标已停到安全空白点({ParkPoint.X},{ParkPoint.Y})，避开按钮悬停遮挡");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is UiStepException or ObservationInvalidatedException
            or OrderBoardLostException or NotSupportedException or InvalidOperationException)
        {
            // 停车只用于消除悬停遮挡，失败不能改变「不盲点」主流程；后续仍由重取帧/跳过保护。
            context.Log($"[订单看板] WARN 光标移开失败：{error.Message}");
        }
    }

    public async Task DragAsync(ClientPoint from, ClientPoint to, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var observed = await navigator.ObserveFreshAsync("滚动订单看板前确认页面", token);
            if (observed.Ui.Page != DailyPage.OrderBoard)
                throw PageLost(observed.Ui);
            try
            {
                await context.Input.DragMenuAsync(observed.Frame, from, to, token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
                return;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InterruptedDragException error)
            {
                context.Log($"[订单看板] WARN 滚动被打断：{error.Message}");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[订单看板] WARN 滚动未能执行：{error.Message}");
                throw new UiStepException("订单看板滚动未能执行");
            }
        }
        throw new UiStepException("订单看板滚动重试 3 次未成功");
    }

    public async Task ScrollAsync(int notches, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var observed = await navigator.ObserveFreshAsync("滚动订单看板前确认页面", token);
            if (observed.Ui.Page != DailyPage.OrderBoard)
                throw PageLost(observed.Ui);
            try
            {
                await context.Input.ScrollMenuAsync(observed.Frame, Math.Sign(notches), token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
                return;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[订单看板] WARN 滚轮未能执行：{error.Message}");
                throw new UiStepException("订单看板滚轮未能执行");
            }
        }
        throw new UiStepException("订单看板滚轮重试 3 次未成功");
    }

    public Task WaitAsync(TimeSpan delay, CancellationToken token) => context.Execution.DelayAsync(delay, token);

    public async Task CloseAsync(CancellationToken token)
    {
        var observed = await navigator.ObserveFreshAsync("关闭订单看板前确认页面", token);
        if (observed.Ui.Page != DailyPage.OrderBoard) return;
        await navigator.TransitionAsync(observed, "order-close", "关闭订单看板", token, pages: [DailyPage.HomeCenter]);
        context.Log("[订单看板] 已关闭订单看板并确认回到家园中枢");
    }

    /// <summary>页面丢失异常携带最近一次画面识别信息，供提交确认阶段区分 Unknown/过渡态与明确其他页面。</summary>
    private static OrderBoardLostException PageLost(DailyUiObservation ui) =>
        new($"当前页面为 {ui.Page}", ui.Page, ui.SuspectedTransition, ui.Diagnostic);
}

internal sealed class OrderBoardLostException(
    string message, DailyPage? page = null, bool suspectedTransition = false, string diagnostic = "") : Exception(message)
{
    public DailyPage? Page { get; } = page;
    public bool SuspectedTransition { get; } = suspectedTransition;
    public string Diagnostic { get; } = diagnostic;
}

internal sealed class OrderBoardResetException(string message) : Exception(message);

internal sealed record OrderBoardOutcome(
    string Summary,
    bool Completed,
    int Restarts,
    int Refreshes,
    int Submitted,
    int SkippedViolations,
    int SkippedUnknown,
    int? RemainingRefreshCount,
    TimeSpan Elapsed,
    string EndReason)
{
    /// <summary>生效刷新数：刷新次数确认下降或卡片确认变化（与刷新点击数区分，仅统计口径）。</summary>
    public int EffectiveRefreshes { get; init; }
}

/// <summary>订单看板三阶段状态机：违规刷新阶段只对违规高级卡原地重刷同一张，材料不足刷新阶段对合规且材料不足的卡原地重刷，提交阶段只提交合规订单。</summary>
internal sealed class OrderBoardWorkflow(
    TaskContext context, IOrderBoardHost host, OrderBoardSettings settings, string? logDirectory = null)
{
    private const int MaxRefreshPerCard = 8;
    private const int MaxWorldRestarts = 3;
    private const int MaxDrags = 20;
    private const int MaxScrollToTop = 8;
    private const int LayoutJitter = 8;
    private const int DragSettleMilliseconds = 500;
    private const int ReobserveDelayMilliseconds = 250;
    private const int ResetConfirmDelayMilliseconds = 500;
    private const int ResetConfirmAttempts = 2;
    private const int GutterX = 628;
    private const int SubmitPageRecoveryPollMilliseconds = 350;
    private const int SubmitPageRecoveryMaxMilliseconds = 6000;
    private static readonly TimeSpan SubmitPageRecoveryPollInterval = TimeSpan.FromMilliseconds(SubmitPageRecoveryPollMilliseconds);
    private static readonly TimeSpan SubmitPageRecoveryMaxWait = TimeSpan.FromMilliseconds(SubmitPageRecoveryMaxMilliseconds);

    private enum OrderBoardPhase { Refresh, RefreshInsufficient, Submit }

    private enum RowOutcome { Continue, EndPhase }

    private sealed class Row(int top, List<OrderBoardCard> cards)
    {
        public int Top { get; } = top;
        public List<OrderBoardCard> Cards { get; } = cards;
    }

    private int? _lastRefreshCount;
    private int? _lastOrderLimit;
    private string? _lastRefreshCountText;
    private string? _lastOrderLimitText;
    private int _observationLogCount;
    private int _restarts;
    private int _refreshClicks;
    private int _submitted;
    private int _skippedViolation;
    private int _skippedUnknown;
    private int _scannedRefresh;
    private int _scannedInsufficient;
    private int _scannedSubmit;
    private int _insufficientTargets;
    private int _insufficientSkippedViolation;
    private int _insufficientSkippedUnknown;
    private int _insufficientSkippedSubmitReady;
    private int _insufficientNoRefreshButton;
    private int _insufficientLimitSkips;
    private int _insufficientRefreshClicks;
    private int _effectiveRefreshes;
    private int _insufficientEffectiveRefreshes;
    private int _insufficientNoEffectSkips;
    // 同一卡位跨违规刷新/材料不足刷新两阶段累计刷新次数；键=行序号:列，盘面重置时清零。
    private readonly Dictionary<string, int> _refreshAttemptsBySlot = new(StringComparer.Ordinal);
    private string? _activeSlotKey;
    private readonly HashSet<string> _unresolved = new(StringComparer.Ordinal);
    private string? _stopRefreshReason;
    private string? _stopInsufficientReason;
    private string? _stopSubmitReason;
    private bool _completedByZeroLimit;
    private bool _sawPotentialInsufficientInRefresh;
    private bool _submissionPending;
    private (int Limit, int Capacity, int Refresh)? _confirmedCounts;

    // 云端重进时会重建家园步骤，但同一次 TaskRunner 运行沿用原执行控制器。
    // 仅标记已请求过提交的运行，避免重建时从刷新阶段重放，不跨运行或账号保存。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TaskExecution, object> Attempted = new();

    internal static bool AlreadyAttempted(TaskContext context) =>
        context.Execution != TaskExecution.Uncontrolled && Attempted.TryGetValue(context.Execution, out _);

    private static void MarkSubmissionAttempt(TaskContext context)
    {
        if (context.Execution != TaskExecution.Uncontrolled) Attempted.GetOrCreateValue(context.Execution);
    }

    public async Task<OrderBoardOutcome> RunAsync(CancellationToken token)
    {
        var started = host.Elapsed;
        context.Log($"[订单看板] 开跑：总开关={settings.Enabled} 刷新材料不足={settings.RefreshInsufficient} 阈值={settings.MinAmount} "
            + $"已勾禁用物={OrderBoardGoods.Describe(settings.ForbiddenGoods)} 禁用物列表版本={OrderBoardGoods.ListVersion}");
        if (!settings.Enabled)
            return Outcome(started, "总开关关闭，跳过订单看板", completed: true);

        token.ThrowIfCancellationRequested();
        if (_submissionPending || _submitted > 0 || AlreadyAttempted(context))
            return Outcome(started, "当前运行已请求过提交，恢复后不重做订单", completed: false);

        string endReason;
        var completed = false;
        try
        {
            var first = await ObserveAsync(token);
            context.Log($"[订单看板] 进入成功：订单上限文本=[{first.OrderLimitText}]({first.OrderLimitCount?.ToString() ?? "未识别"}) "
                + $"刷新次数文本=[{first.RefreshCountText}]({first.RefreshCount?.ToString() ?? "未识别"}) 可见卡数={first.Cards.Count}");
            if (first.OrderLimitCount == 0)
            {
                var verifiedZero = first.Cards.Count == 0;
                if (!verifiedZero)
                {
                    context.Log($"[订单看板] WARN 进入时订单上限=0但仍有 {first.Cards.Count} 张可见卡，等待 {ReobserveDelayMilliseconds}ms 复核，避免单帧误判清空");
                    await host.WaitAsync(TimeSpan.FromMilliseconds(ReobserveDelayMilliseconds), token);
                    var recheck = await ObserveAsync(token);
                    verifiedZero = recheck.OrderLimitCount == 0 && recheck.Cards.Count == 0;
                }
                if (verifiedZero)
                {
                    endReason = "订单上限已归零，所有订单已清空";
                    completed = true;
                    context.Log("[订单看板] 进入时确认订单上限=0且无订单卡，直接正常结束，不消耗刷新次数");
                }
                else
                {
                    endReason = "";
                }
            }
            else
            {
                endReason = "";
            }
            var phase = OrderBoardPhase.Refresh;
            while (!completed)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (phase == OrderBoardPhase.Refresh)
                    {
                        _sawPotentialInsufficientInRefresh = false;
                        var complete = await ScanPhaseAsync(OrderBoardPhase.Refresh, token);
                        var reason = complete ? "刷新阶段扫描完成" : (_stopRefreshReason ?? "刷新阶段提前结束");
                        endReason = reason;
                        var violationRefreshClicks = _refreshClicks - _insufficientRefreshClicks;
                        var violationEffectiveRefreshes = _effectiveRefreshes - _insufficientEffectiveRefreshes;
                        if (settings.RefreshInsufficient && complete && _sawPotentialInsufficientInRefresh)
                        {
                            context.Log($"[订单看板] 违规刷新阶段结束，转材料不足刷新阶段：原因={reason}，刷新点击数={violationRefreshClicks}，"
                                + $"生效刷新数={violationEffectiveRefreshes}，已识别未解决违规卡={_unresolved.Count}");
                            phase = OrderBoardPhase.RefreshInsufficient;
                        }
                        else
                        {
                            var skipped = !settings.RefreshInsufficient
                                ? "；材料不足刷新开关关闭，跳过该阶段"
                                : complete && !_sawPotentialInsufficientInRefresh
                                    ? "；违规刷新阶段整板未见材料不足卡，免去多余重扫直接转提交阶段"
                                    : $"；材料不足刷新阶段按 fail-closed 跳过（原因={reason}）";
                            context.Log($"[订单看板] 停刷转提交：原因={reason}，刷新点击数={violationRefreshClicks}，"
                                + $"生效刷新数={violationEffectiveRefreshes}，已识别未解决违规卡={_unresolved.Count}{skipped}"
                                + "（仅计已识别的违规卡，按方案次数归零后不再检查剩余卡）");
                            phase = OrderBoardPhase.Submit;
                        }
                    }
                    else if (phase == OrderBoardPhase.RefreshInsufficient)
                    {
                        var complete = await ScanPhaseAsync(OrderBoardPhase.RefreshInsufficient, token);
                        var reason = complete ? "材料不足刷新阶段扫描完成" : (_stopInsufficientReason ?? "材料不足刷新阶段提前结束");
                        context.Log($"[订单看板] 材料不足刷新阶段结束：原因={reason}，扫描卡数={_scannedInsufficient}，目标卡数={_insufficientTargets}，"
                            + $"刷新点击数={_insufficientRefreshClicks}，生效刷新数={_insufficientEffectiveRefreshes}，"
                            + $"刷新未生效跳过={_insufficientNoEffectSkips}，跳过违规={_insufficientSkippedViolation}，"
                            + $"跳过未识别/卡片消失={_insufficientSkippedUnknown}，跳过已可提交={_insufficientSkippedSubmitReady}，"
                            + $"无刷新按钮={_insufficientNoRefreshButton}，单卡上限跳过={_insufficientLimitSkips}；转提交阶段");
                        phase = OrderBoardPhase.Submit;
                    }
                    else
                    {
                        var complete = await ScanPhaseAsync(OrderBoardPhase.Submit, token);
                        if (_completedByZeroLimit)
                        {
                            endReason = "订单上限已归零，所有订单已清空";
                            completed = true;
                        }
                        else if (complete)
                        {
                            endReason = "提交阶段扫描到列表末尾";
                            completed = true;
                        }
                        else
                        {
                            endReason = _stopSubmitReason ?? "提交阶段提前结束";
                        }
                        break;
                    }
                }
                catch (OrderBoardResetException reset)
                {
                    if (_submissionPending || _submitted > 0 || _restarts >= MaxWorldRestarts)
                    {
                        endReason = _submissionPending ? "提交结果不确定，盘面重置"
                            : _submitted > 0 ? "已提交后盘面异常，不重新提交" : "盘面重扫次数达到上限";
                        context.Log($"[订单看板] WARN {endReason}，停止本轮：{reset.Message}");
                        break;
                    }
                    _restarts++;
                    context.Log($"[订单看板] WARN 检测到盘面重置信号（{reset.Message}），丢弃旧盘面结果，从顶部重新读取（第{_restarts}次）");
                    _lastRefreshCount = null;
                    _lastOrderLimit = null;
                    _lastRefreshCountText = null;
                    _lastOrderLimitText = null;
                    _unresolved.Clear();
                    _refreshAttemptsBySlot.Clear();
                    _activeSlotKey = null;
                    phase = OrderBoardPhase.Refresh;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OrderBoardLostException lost)
        {
            endReason = "页面丢失：" + lost.Message;
            context.Log($"[订单看板] WARN 页面丢失：{lost.Message}");
        }
        catch (UiStepException error)
        {
            endReason = "界面操作异常：" + error.Message;
            context.Log($"[订单看板] ERROR 界面操作异常：{error.Message}");
        }

        try
        {
            token.ThrowIfCancellationRequested();
            await host.CloseAsync(token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception closeError) when (closeError is UiStepException or ObservationInvalidatedException or InvalidOperationException)
        {
            context.Log($"[订单看板] WARN 关闭订单看板未确认：{closeError.Message}");
            endReason += "；关闭订单看板未确认";
            completed = false;
        }
        return Outcome(started, endReason, completed);
    }

    private OrderBoardOutcome Outcome(TimeSpan started, string endReason, bool completed)
    {
        var elapsed = host.Elapsed - started;
        var violationRefreshClicks = _refreshClicks - _insufficientRefreshClicks;
        var violationEffectiveRefreshes = _effectiveRefreshes - _insufficientEffectiveRefreshes;
        var summary = $"[订单看板] 结束汇总：扫描卡数:违规刷新阶段={_scannedRefresh}，材料不足刷新阶段={_scannedInsufficient}，提交阶段={_scannedSubmit}；"
            + $"刷新点击数={_refreshClicks}（违规刷新阶段={violationRefreshClicks}，材料不足刷新阶段={_insufficientRefreshClicks}）；"
            + $"生效刷新数={_effectiveRefreshes}（违规刷新阶段={violationEffectiveRefreshes}，材料不足刷新阶段={_insufficientEffectiveRefreshes}）；"
            + $"材料不足刷新阶段：目标卡={_insufficientTargets}，刷新未生效跳过={_insufficientNoEffectSkips}，跳过违规={_insufficientSkippedViolation}，"
            + $"跳过未识别/卡片消失={_insufficientSkippedUnknown}，跳过已可提交={_insufficientSkippedSubmitReady}，"
            + $"无刷新按钮={_insufficientNoRefreshButton}，单卡上限跳过={_insufficientLimitSkips}；"
            + $"提交数={_submitted}，跳过违规数={_skippedViolation}，跳过未识别数={_skippedUnknown}，"
            + $"剩余刷新次数={(_lastRefreshCount?.ToString() ?? "未识别")}，耗时={elapsed.TotalSeconds:F1}s，结束原因={endReason}";
        context.Log(summary);
        return new(summary, completed, _restarts, _refreshClicks, _submitted, _skippedViolation, _skippedUnknown,
            _lastRefreshCount, elapsed, endReason) { EffectiveRefreshes = _effectiveRefreshes };
    }

    private async Task<OrderBoardSnapshot> ObserveAsync(CancellationToken token)
    {
        var snapshot = await host.ObserveAsync(token);
        snapshot = await VerifyWorldChangeAsync(snapshot, token);
        LogObservation(snapshot);
        return snapshot;
    }

    /// <summary>
    /// 盘面重置（跨4点）信号：刷新次数或订单上限增加。单帧 OCR 会把“总刷新次数：3”瞬时读成 13，
    /// 这类读数增加必须经过隔离等待后的连续复核确认，才允许丢弃旧盘面从头重扫。
    /// </summary>
    private async Task<OrderBoardSnapshot> VerifyWorldChangeAsync(OrderBoardSnapshot snapshot, CancellationToken token)
    {
        // 提交阶段没有其他应改变计数的动作。某笔确认后，不能把额外扣减或容量变化当成下一笔的基线；
        // 但单帧偶发 OCR 漏读（null）允许短暂重读复核最多 2 次，避免单帧抖动误杀整轮。
        if (_confirmedCounts is { } expected)
        {
            var current = snapshot;
            var hasMismatch = current.OrderLimitCount != expected.Limit
                || current.OrderLimitCapacity != expected.Capacity
                || current.RefreshCount != expected.Refresh;
            var onlyMissing = hasMismatch
                && (current.OrderLimitCount is null || current.OrderLimitCount == expected.Limit)
                && (current.OrderLimitCapacity is null || current.OrderLimitCapacity == expected.Capacity)
                && (current.RefreshCount is null || current.RefreshCount == expected.Refresh);
            if (onlyMissing)
            {
                for (var retry = 1; retry <= 2 && hasMismatch; retry++)
                {
                    context.Log($"[订单看板] WARN 已确认后单帧计数漏读（{DescribeWorldCounts(current)}），等待 {ReobserveDelayMilliseconds}ms 复核（{retry}/2）");
                    await host.WaitAsync(TimeSpan.FromMilliseconds(ReobserveDelayMilliseconds), token);
                    current = await host.ObserveAsync(token);
                    hasMismatch = current.OrderLimitCount != expected.Limit
                        || current.OrderLimitCapacity != expected.Capacity
                        || current.RefreshCount != expected.Refresh;
                }
                if (!hasMismatch)
                {
                    context.Log($"[订单看板] 已确认后计数漏读复核通过（{DescribeWorldCounts(current)}），继续当前流程");
                    snapshot = current;
                }
            }
            if (hasMismatch)
                throw new OrderBoardResetException($"已确认后计数发生变化或缺失，预期 {expected.Limit}/{expected.Capacity} 刷新={expected.Refresh}，{DescribeWorldCounts(current)}");
        }
        var signal = DescribeWorldIncrease(snapshot);
        if (signal is null)
        {
            RememberWorldCounts(snapshot);
            return snapshot;
        }
        context.Log($"[订单看板] 疑似盘面重置信号（{signal}），先隔离等待 {ResetConfirmDelayMilliseconds}ms 后复核，单帧读数不直接重扫");
        OrderBoardSnapshot confirm = snapshot;
        var confirmed = 0;
        for (var attempt = 1; attempt <= ResetConfirmAttempts; attempt++)
        {
            await host.WaitAsync(TimeSpan.FromMilliseconds(ResetConfirmDelayMilliseconds), token);
            confirm = await host.ObserveAsync(token);
            var again = DescribeWorldIncrease(confirm);
            if (again is null)
            {
                context.Log($"[订单看板] WARN 盘面重置信号复核未通过（第{attempt}次复核={DescribeWorldCounts(confirm)}），"
                    + $"按单帧读数抖动忽略，继续当前流程；待判定信号=[{signal}]");
                RememberWorldCounts(confirm);
                return confirm;
            }
            confirmed++;
            context.Log($"[订单看板] 重置信号复核 {attempt}/{ResetConfirmAttempts}：读数仍增加（{DescribeWorldCounts(confirm)}）");
            signal = again;
        }
        throw new OrderBoardResetException($"{signal}（连续{confirmed}次复核仍增加）");
    }

    private string? DescribeWorldIncrease(OrderBoardSnapshot snapshot)
    {
        var parts = new List<string>();
        if (snapshot.RefreshCount is int refresh && _lastRefreshCount is int previousRefresh && refresh > previousRefresh)
            parts.Add($"刷新次数增加 {previousRefresh}→{refresh}（上次原文=[{_lastRefreshCountText ?? ""}]，本次原文=[{snapshot.RefreshCountText}]）");
        if (snapshot.OrderLimitCount is int limit && _lastOrderLimit is int previousLimit && limit > previousLimit)
            parts.Add($"订单上限增加 {previousLimit}→{limit}（上次原文=[{_lastOrderLimitText ?? ""}]，本次原文=[{snapshot.OrderLimitText}]）");
        return parts.Count > 0 ? string.Join("；", parts) : null;
    }

    private void RememberWorldCounts(OrderBoardSnapshot snapshot)
    {
        if (snapshot.RefreshCount is int refresh)
        {
            _lastRefreshCount = refresh;
            _lastRefreshCountText = snapshot.RefreshCountText;
        }
        if (snapshot.OrderLimitCount is int limit)
        {
            _lastOrderLimit = limit;
            _lastOrderLimitText = snapshot.OrderLimitText;
        }
    }

    private static string DescribeWorldCounts(OrderBoardSnapshot snapshot) =>
        $"刷新次数={(snapshot.RefreshCount?.ToString() ?? "未识别")} 原文=[{snapshot.RefreshCountText}]；"
        + $"订单上限={(snapshot.OrderLimitCount?.ToString() ?? "未识别")} 原文=[{snapshot.OrderLimitText}]";

    private void LogObservation(OrderBoardSnapshot snapshot)
    {
        var rows = FullRows(snapshot.Cards);
        var refreshSource = snapshot.RefreshCountDiagnostic.Length > 0
            ? $" 刷新解析=[{snapshot.RefreshCountDiagnostic}]" : "";
        var limitSource = snapshot.OrderLimitDiagnostic.Length > 0
            ? $" 上限解析=[{snapshot.OrderLimitDiagnostic}]" : "";
        context.Log($"[订单看板] 观察 第{++_observationLogCount}次：{DescribeWorldCounts(snapshot)}{refreshSource}{limitSource} "
            + $"卡数={snapshot.Cards.Count} 完整可见行={rows.Count} "
            + $"首行Top={(rows.Count > 0 ? rows[0].Top.ToString() : "无")}");
    }

    private async Task<bool> ScanPhaseAsync(OrderBoardPhase phase, CancellationToken token)
    {
        if (phase == OrderBoardPhase.RefreshInsufficient)
            _stopInsufficientReason = null;
        if (phase is OrderBoardPhase.Refresh or OrderBoardPhase.RefreshInsufficient)
        {
            var initial = await ObserveAsync(token);
            if (initial.RefreshCount is null)
            {
                if (phase == OrderBoardPhase.Refresh)
                {
                    _stopRefreshReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 未识别到底部总刷新次数，放弃刷新阶段，直接进入提交阶段");
                }
                else
                {
                    _stopInsufficientReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 未识别到底部总刷新次数，跳过材料不足刷新阶段进入提交阶段");
                }
                return false;
            }
            if (initial.RefreshCount == 0)
            {
                if (phase == OrderBoardPhase.Refresh)
                {
                    _stopRefreshReason = "进入看板时刷新次数为0";
                    context.Log("[订单看板] 进入看板时总刷新次数为0，立即停止刷新阶段，不检查剩余订单，直接进入提交阶段");
                }
                else
                {
                    _stopInsufficientReason = "进入材料不足刷新阶段时刷新次数为0";
                    context.Log("[订单看板] 进入材料不足刷新阶段时总刷新次数为0，跳过该阶段进入提交阶段");
                }
                return false;
            }
        }
        var currentSnapshot = await ScrollToTopAsync(token);
        IReadOnlySet<string>? lastRowIdentity = null;
        var tracker = new LayoutTracker();
        var unchanged = 0;
        var drags = 0;
        var rowOrdinal = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (drags >= MaxDrags)
            {
                if (phase == OrderBoardPhase.Refresh) _stopRefreshReason = "滚动次数达到上限";
                else if (phase == OrderBoardPhase.RefreshInsufficient) _stopInsufficientReason = "滚动次数达到上限";
                else _stopSubmitReason = "滚动次数达到上限";
                context.Log($"[订单看板] WARN 滚动次数达到上限 {MaxDrags}，安全结束本阶段扫描（原因=已拖动 {drags} 次仍未判定到底）");
                return false;
            }
            var snapshot = currentSnapshot ?? await ObserveAsync(token);
            currentSnapshot = null;
            if (phase == OrderBoardPhase.Submit && snapshot.OrderLimitCount == 0 && snapshot.Cards.Count == 0)
            {
                _completedByZeroLimit = true;
                context.Log("[订单看板] 提交阶段确认订单上限=0且无订单卡，直接正常结束");
                return true;
            }
            tracker.EnsureBaseline(snapshot);
            var rows = FullRows(snapshot.Cards);
            if (rows.Count > 0)
            {
                var row = rows[0];
                if (IsSameProcessedRow(phase, row, lastRowIdentity))
                {
                    // 滚动像素略小于拖动距离时上一行可能仍在完整可见区，跳过它并再滚一段。
                    var before = snapshot;
                    var after = await DragAndObserveAsync(
                        new ClientPoint(GutterX, 880), new ClientPoint(GutterX, 880 - 220), token);
                    var progressed = tracker.Observe(after, moveUp: true);
                    unchanged = progressed ? 0 : unchanged + 1;
                    drags++;
                    LogDrag(PhaseName(phase), drags, "首行仍是上一行，跳过并继续下拖", before, after, progressed, unchanged);
                    if (unchanged >= 2)
                    {
                        LogBottom(PhaseName(phase), drags, unchanged);
                        return true;
                    }
                    currentSnapshot = after;
                    continue;
                }
                lastRowIdentity = null;
                rowOrdinal++;
                var (outcome, latestSnapshot, mutated) = await ProcessRowAsync(phase, snapshot, row, rowOrdinal, token);
                if (outcome == RowOutcome.EndPhase) return false;
                var afterProcess = mutated ? await ObserveAsync(token) : latestSnapshot;
                if (afterProcess.OrderLimitCount is int rem && rem <= 4
                    && !afterProcess.Cards.Any(c => c.Top + OrderBoardReader.CardHeight > OrderBoardReader.ListBottom)
                    && afterProcess.Cards.All(c => Math.Abs(c.Top - row.Top) <= 28))
                {
                    context.Log($"[订单看板] {PhaseName(phase)} 当前仅余 {rem} 单且下方无待露卡片，整板已扫完，免去多余拖屏");
                    return true;
                }
                lastRowIdentity = RowKeys(afterProcess, row.Top);
                tracker.Reset(afterProcess);
                var delta = Math.Clamp(row.Top - 100, 150, 360);
                var moved = await DragAndObserveAsync(
                    new ClientPoint(GutterX, 880), new ClientPoint(GutterX, 880 - delta), token);
                var movedProgress = tracker.Observe(moved, moveUp: true);
                unchanged = movedProgress ? 0 : unchanged + 1;
                drags++;
                LogDrag(PhaseName(phase), drags, $"处理后下拖 {delta}px 行顶{row.Top}", afterProcess, moved, movedProgress, unchanged);
                if (unchanged >= 2)
                {
                    LogBottom(PhaseName(phase), drags, unchanged);
                    return true;
                }
                currentSnapshot = moved;
            }
            else
            {
                var before = snapshot;
                var after = await DragAndObserveAsync(
                    new ClientPoint(GutterX, 880), new ClientPoint(GutterX, 880 - 150), token);
                var progressed = tracker.Observe(after, moveUp: true);
                unchanged = progressed ? 0 : unchanged + 1;
                drags++;
                LogDrag(PhaseName(phase), drags, "无完整可见行，下拖 150px", before, after, progressed, unchanged);
                if (unchanged >= 2)
                {
                    LogBottom(PhaseName(phase), drags, unchanged);
                    return true;
                }
                currentSnapshot = after;
            }
        }
    }

    private static bool IsSameProcessedRow(OrderBoardPhase phase, Row row, IReadOnlySet<string>? lastRowIdentity)
    {
        if (lastRowIdentity is null || lastRowIdentity.Count == 0) return false;
        var matched = row.Cards.Count(card => lastRowIdentity.Contains(CardKey(card)));
        if (matched == row.Cards.Count) return true;
        // 刷新阶段允许 4 卡行偶发 1 张卡 1 字 OCR 抖动（3/4 命中即视为同一行，避免整行重扫）；提交阶段仍要求全匹配不漏单。
        return phase != OrderBoardPhase.Submit && row.Cards.Count >= 3 && matched >= row.Cards.Count - 1;
    }

    private async Task<OrderBoardSnapshot?> ScrollToTopAsync(CancellationToken token)
    {
        var unchanged = 0;
        var tracker = new LayoutTracker();
        OrderBoardSnapshot? latest = null;
        for (var attempt = 0; attempt < MaxScrollToTop; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = latest ?? await ObserveAsync(token);
            latest = before;
            if (!before.Cards.Any(card => card.Top < OrderBoardReader.ListTop)
                && before.Cards.Any(card => card.FullyVisible && card.Top <= 200))
                return before;
            tracker.EnsureBaseline(before);
            var after = await DragAndObserveAsync(
                new ClientPoint(GutterX, 460), new ClientPoint(GutterX, 900), token);
            latest = after;
            var progressed = tracker.Observe(after, moveUp: false);
            unchanged = progressed ? 0 : unchanged + 1;
            LogDrag("回到顶部", attempt + 1, "向上回滚", before, after, progressed, unchanged);
            if (unchanged >= 2)
            {
                context.Log($"[订单看板] 回到顶部：连续 {unchanged} 次拖动签名无进展，判定已到顶部（第{attempt + 1}次拖动），按当前位置继续");
                return after;
            }
        }
        context.Log("[订单看板] WARN 回到列表顶部超过拖动上限，按当前位置继续");
        return latest;
    }

    private async Task<OrderBoardSnapshot> DragAndObserveAsync(ClientPoint from, ClientPoint to, CancellationToken token)
    {
        await host.DragAsync(from, to, token);
        await host.WaitAsync(TimeSpan.FromMilliseconds(DragSettleMilliseconds), token);
        var first = await ObserveAsync(token);
        await host.WaitAsync(TimeSpan.FromMilliseconds(ReobserveDelayMilliseconds), token);
        var second = await ObserveAsync(token);
        if (!Signature(first).CardKeys.SetEquals(Signature(second).CardKeys)
            || !SameFirstRowTop(first, second))
        {
            context.Log($"[订单看板] 拖动后两次观察不一致，以第二次为准：第一次[{DescribeSnapshot(first)}] 第二次[{DescribeSnapshot(second)}]");
        }
        return second;
    }

    private static bool SameFirstRowTop(OrderBoardSnapshot left, OrderBoardSnapshot right)
    {
        int? leftTop = Signature(left).FirstRowTop;
        int? rightTop = Signature(right).FirstRowTop;
        if (leftTop is null || rightTop is null) return leftTop == rightTop;
        return Math.Abs(leftTop.Value - rightTop.Value) <= LayoutJitter;
    }

    private static LayoutSignature Signature(OrderBoardSnapshot snapshot)
    {
        // 只取完整可见行的卡片身份：OCR 半裁切/字段不全的噪声卡不进入签名。
        var rows = FullRows(snapshot.Cards);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            foreach (var card in row.Cards)
                keys.Add(IdentityKey(card));
        return new LayoutSignature(keys, rows.Count > 0 ? rows[0].Top : null);
    }

    private static string IdentityKey(OrderBoardCard card) =>
        $"{card.Column}|{card.Title}|{card.Type}|{card.Amount}";

    /// <summary>稳定内容签名比较：卡片身份集合变化或完整可见首行 Top 连续上移超过抖动阈值才算有进展。</summary>
    private sealed class LayoutTracker
    {
        private LayoutSignature? _baseline;
        private int? _lastTop;
        private int _upStreak;

        public void EnsureBaseline(OrderBoardSnapshot snapshot)
        {
            if (_baseline is null) Reset(snapshot);
        }

        public void Reset(OrderBoardSnapshot snapshot)
        {
            _baseline = Signature(snapshot);
            _lastTop = _baseline.FirstRowTop;
            _upStreak = 0;
        }

        public bool Observe(OrderBoardSnapshot snapshot, bool moveUp)
        {
            var current = Signature(snapshot);
            if (_baseline is null)
            {
                Reset(snapshot);
                return true;
            }
            if (!current.CardKeys.SetEquals(_baseline.CardKeys))
            {
                _baseline = current;
                _lastTop = current.FirstRowTop;
                _upStreak = 0;
                return true;
            }
            if (current.FirstRowTop is int top)
            {
                if (_baseline.FirstRowTop is null)
                {
                    _baseline = current;
                    _lastTop = top;
                    _upStreak = 0;
                    return true;
                }
                if (_lastTop is int previous)
                {
                    var moved = moveUp ? top - previous : previous - top;
                    _upStreak = moved > LayoutJitter ? _upStreak + 1 : 0;
                }
                _lastTop = top;
                if (_upStreak >= 2)
                {
                    _baseline = _baseline with { FirstRowTop = top };
                    _upStreak = 0;
                    return true;
                }
            }
            return false;
        }
    }

    private void LogDrag(string label, int dragIndex, string action, OrderBoardSnapshot before,
        OrderBoardSnapshot after, bool progressed, int unchanged)
    {
        context.Log($"[订单看板] 拖动诊断 {label} 第{dragIndex}次（{action}）："
            + $"前[{DescribeSnapshot(before)}] 后[{DescribeSnapshot(after)}] "
            + $"签名变化={(progressed ? "是" : "否")} 连续不变={unchanged}");
    }

    private void LogBottom(string label, int drags, int unchanged)
    {
        context.Log($"[订单看板] {label} 连续 {unchanged} 次拖动签名无进展，判定已到列表底部，正常结束本阶段（累计拖动 {drags} 次）");
    }

    private static string DescribeSnapshot(OrderBoardSnapshot snapshot)
    {
        var rows = FullRows(snapshot.Cards);
        var identifiable = snapshot.Cards.Count(card =>
            card.Title.Length > 0 && card.Type != OrderCardType.Unknown && card.Amount is not null);
        return $"可识别卡={identifiable} 完整可见行={rows.Count} "
            + $"首行Top={(rows.Count > 0 ? rows[0].Top.ToString() : "无")}";
    }

    private async Task<(RowOutcome Outcome, OrderBoardSnapshot LatestSnapshot, bool Mutated)> ProcessRowAsync(
        OrderBoardPhase phase, OrderBoardSnapshot initialSnapshot, Row row, int rowOrdinal, CancellationToken token)
    {
        var snapshot = initialSnapshot;
        var needsObserve = false;
        var mutated = false;

        foreach (var column in row.Cards.Select(card => card.Column).Distinct().OrderBy(column => column))
        {
            token.ThrowIfCancellationRequested();
            if (needsObserve)
            {
                snapshot = await ObserveAsync(token);
                needsObserve = false;
            }
            var card = FindCard(snapshot, row.Top, column);
            if (card is null)
            {
                if (phase == OrderBoardPhase.RefreshInsufficient) _insufficientSkippedUnknown++;
                context.Log($"[订单看板] 行顶{row.Top} 列{column + 1}：卡片已不在，跳过");
                continue;
            }
            if (!card.FullyVisible)
            {
                if (phase == OrderBoardPhase.RefreshInsufficient) _insufficientSkippedUnknown++;
                context.Log($"[订单看板] WARN 行顶{row.Top} 列{column + 1}：卡片不完整可见，不点击，跳过");
                continue;
            }
            if (phase == OrderBoardPhase.Refresh)
            {
                _scannedRefresh++;
                if (snapshot.RefreshCount is null)
                {
                    _stopRefreshReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 未识别到底部总刷新次数，停止刷新阶段进入提交阶段");
                    return (RowOutcome.EndPhase, snapshot, mutated);
                }
                if (snapshot.RefreshCount == 0)
                {
                    _stopRefreshReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新次数为0，停止刷新阶段，不再检查剩余订单，直接进入提交阶段");
                    return (RowOutcome.EndPhase, snapshot, mutated);
                }
            }
            else if (phase == OrderBoardPhase.RefreshInsufficient)
            {
                _scannedInsufficient++;
                if (snapshot.RefreshCount is null)
                {
                    _stopInsufficientReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 未识别到底部总刷新次数，停止材料不足刷新阶段进入提交阶段");
                    return (RowOutcome.EndPhase, snapshot, mutated);
                }
                if (snapshot.RefreshCount == 0)
                {
                    _stopInsufficientReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新次数为0，停止材料不足刷新阶段，不再检查剩余订单，直接进入提交阶段");
                    return (RowOutcome.EndPhase, snapshot, mutated);
                }
            }
            else _scannedSubmit++;

            context.Log($"[订单看板] {PhaseName(phase)} 行顶{row.Top} 列{column + 1} 刷新次数={snapshot.RefreshCount?.ToString() ?? "未识别"} "
                + $"卡=[{card.Title}] 类型=[{card.TypeText}] 金额=[{card.AmountText}] 按钮=[{card.ButtonText}] "
                + $"刷新分={card.RefreshScore:F3} 禁用物分={card.ForbiddenScore:F3} 完整可见={card.FullyVisible}"
                + $" 刷新诊断={card.RefreshDiagnostic}");
            var verdict = OrderBoardRules.Evaluate(card, settings, out var reason);
            if (verdict == OrderVerdict.Unknown)
            {
                if (phase == OrderBoardPhase.Refresh) _sawPotentialInsufficientInRefresh = true;
                if (phase == OrderBoardPhase.RefreshInsufficient) _insufficientSkippedUnknown++;
                else _skippedUnknown++;
                context.Log($"[订单看板] WARN 识别失败，不盲点，跳过该卡：{reason}（{card.Describe()}）");
                continue;
            }
            if (phase == OrderBoardPhase.Refresh)
            {
                if (card.Button != OrderButtonState.SubmitOrder)
                    _sawPotentialInsufficientInRefresh = true;
                if (verdict == OrderVerdict.Compliant)
                {
                    context.Log($"[订单看板] 判定=合规，原因={reason}，无需刷新");
                    continue;
                }
                context.Log($"[订单看板] 判定=违规，原因={reason}，进入只刷此卡循环");
                _sawPotentialInsufficientInRefresh = true;
                mutated = true;
                needsObserve = true;
                var end = await RefreshViolationCardAsync(row.Top, column, rowOrdinal, token);
                if (end) return (RowOutcome.EndPhase, snapshot, mutated);
            }
            else if (phase == OrderBoardPhase.RefreshInsufficient)
            {
                if (verdict != OrderVerdict.Compliant)
                {
                    _insufficientSkippedViolation++;
                    context.Log($"[订单看板] 材料不足刷新阶段：违规卡不在此阶段刷新，跳过（交给提交阶段按违规跳过）：{reason}（{card.Describe()}）");
                    continue;
                }
                if (card.Button == OrderButtonState.SubmitOrder)
                {
                    _insufficientSkippedSubmitReady++;
                    context.Log($"[订单看板] 材料不足刷新阶段：已可提交，跳过刷新，留给提交阶段（{card.Describe()}）");
                    continue;
                }
                if (card.Button != OrderButtonState.Insufficient)
                {
                    _insufficientSkippedUnknown++;
                    context.Log($"[订单看板] WARN 材料不足刷新阶段：按钮状态未识别，不盲点，跳过该卡：{card.ButtonText}（{card.Describe()}）");
                    continue;
                }
                _insufficientTargets++;
                var attemptsKey = $"{rowOrdinal}:{column}";
                context.Log($"[订单看板] 材料不足刷新阶段：判定=合规且材料不足，进入只刷此卡循环"
                    + $"（跨阶段已用刷新={_refreshAttemptsBySlot.GetValueOrDefault(attemptsKey)}/{MaxRefreshPerCard}）");
                mutated = true;
                needsObserve = true;
                var end = await RefreshInsufficientCardAsync(row.Top, column, rowOrdinal, token);
                if (end) return (RowOutcome.EndPhase, snapshot, mutated);
            }
            else
            {
                if (verdict != OrderVerdict.Compliant)
                {
                    _skippedViolation++;
                    context.Log($"[订单看板] 跳过违规卡，不提交：原因={reason}（{card.Describe()}）");
                    continue;
                }
                context.Log($"[订单看板] 合规判定=合规，原因={reason}");
                if (card.Button == OrderButtonState.Insufficient)
                {
                    context.Log("[订单看板] 按钮=材料不足，不点击");
                    continue;
                }
                if (card.Button != OrderButtonState.SubmitOrder || card.ButtonPoint is null)
                {
                    _skippedUnknown++;
                    context.Log($"[订单看板] WARN 按钮状态未识别，不盲点，跳过该卡：{card.ButtonText}");
                    continue;
                }
                mutated = true;
                needsObserve = true;
                var end = await SubmitCardAsync(snapshot, card, token);
                if (end) return (RowOutcome.EndPhase, snapshot, mutated);
            }
        }
        return (RowOutcome.Continue, snapshot, mutated);
    }

    private Task<bool> RefreshViolationCardAsync(int rowTop, int column, int rowOrdinal, CancellationToken token)
        => RefreshWithSlotAsync(OrderBoardPhase.Refresh, rowTop, column, $"{rowOrdinal}:{column}", token);

    private Task<bool> RefreshInsufficientCardAsync(int rowTop, int column, int rowOrdinal, CancellationToken token)
        => RefreshWithSlotAsync(OrderBoardPhase.RefreshInsufficient, rowTop, column, $"{rowOrdinal}:{column}", token);

    private async Task<bool> RefreshWithSlotAsync(OrderBoardPhase phase, int rowTop, int column, string slotKey,
        CancellationToken token)
    {
        var previous = _activeSlotKey;
        _activeSlotKey = slotKey;
        try { return await RefreshCardCoreAsync(phase, rowTop, column, token); }
        finally { _activeSlotKey = previous; }
    }

    // 保留三参数签名供现有测试反射直接调用（违规刷新阶段行为不变）。
    private Task<bool> RefreshCardAsync(int rowTop, int column, CancellationToken token)
        => RefreshCardCoreAsync(OrderBoardPhase.Refresh, rowTop, column, token);

    private async Task<bool> RefreshCardCoreAsync(OrderBoardPhase phase, int rowTop, int column, CancellationToken token)
    {
        var isInsufficientPhase = phase == OrderBoardPhase.RefreshInsufficient;
        var phasePrefix = isInsufficientPhase ? "材料不足刷新阶段：" : "";
        var slot = $"{rowTop}:{column}";
        var attemptsKey = _activeSlotKey ?? slot;
        var snapshot = await ObserveAsync(token);
        var card = FindCard(snapshot, rowTop, column);
        var attempts = _refreshAttemptsBySlot.GetValueOrDefault(attemptsKey);
        var phaseClicks = 0;
        var pointerRetryUsed = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (card is null)
            {
                await host.WaitAsync(TimeSpan.FromMilliseconds(400), token);
                snapshot = await ObserveAsync(token);
                card = FindCard(snapshot, rowTop, column);
                if (card is null)
                {
                    _unresolved.Remove(slot);
                    if (isInsufficientPhase)
                    {
                        _insufficientSkippedUnknown++;
                        context.Log($"[订单看板] WARN 材料不足刷新阶段：刷新后同位置未识别到订单，停止刷此卡（行顶{rowTop} 列{column + 1}）");
                    }
                    else
                        context.Log($"[订单看板] WARN 行顶{rowTop} 列{column + 1}：刷新后同位置未识别到订单，停止刷此卡");
                    return false;
                }
            }
            var verdict = OrderBoardRules.Evaluate(card, settings, out var reason);
            if (phaseClicks > 0)
                context.Log($"[订单看板] {phasePrefix}1秒后重扫同卡：{card.Describe()} 判定={verdict} 原因={reason} 累计刷新={attempts}");
            if (verdict == OrderVerdict.Unknown)
            {
                _unresolved.Remove(slot);
                if (isInsufficientPhase) _insufficientSkippedUnknown++;
                else _skippedUnknown++;
                context.Log($"[订单看板] WARN {phasePrefix}刷新后同卡识别失败，不盲点，跳过该卡：{reason}（{card.Describe()}）");
                return false;
            }
            if (!isInsufficientPhase)
            {
                if (verdict == OrderVerdict.Compliant)
                {
                    _unresolved.Remove(slot);
                    if (attempts > 0) context.Log($"[订单看板] 同卡已合规，原因={reason}，停止只刷此卡");
                    return false;
                }
                _unresolved.Add(slot);
            }
            else
            {
                if (verdict == OrderVerdict.Compliant && card.Button == OrderButtonState.SubmitOrder)
                {
                    _unresolved.Remove(slot);
                    context.Log($"[订单看板] 材料不足刷新阶段：同卡已刷成合规且按钮=提交订单，停止只刷此卡，留给提交阶段"
                        + $"（累计刷新 {attempts} 次）：{card.Describe()}");
                    return false;
                }
                if (verdict == OrderVerdict.Compliant && card.Button != OrderButtonState.Insufficient)
                {
                    _unresolved.Remove(slot);
                    _insufficientSkippedUnknown++;
                    context.Log($"[订单看板] WARN 材料不足刷新阶段：同卡按钮状态未识别，不盲点，跳过该卡"
                        + $"（累计刷新 {attempts} 次）：{card.Describe()}");
                    return false;
                }
                if (attempts >= MaxRefreshPerCard)
                {
                    _unresolved.Remove(slot);
                    _insufficientLimitSkips++;
                    context.Log($"[订单看板] WARN 材料不足刷新阶段：同一卡位跨阶段累计刷新 {attempts} 次仍未达标，"
                        + $"达到上限 {MaxRefreshPerCard}，停止只刷此卡（{card.Describe()}）");
                    return false;
                }
            }
            if (snapshot.RefreshCount is null)
            {
                if (isInsufficientPhase)
                {
                    _stopInsufficientReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 底部总刷新次数未识别，停止材料不足刷新阶段进入提交阶段");
                }
                else
                {
                    _stopRefreshReason = "底部总刷新次数未识别";
                    context.Log("[订单看板] WARN 底部总刷新次数未识别，停止刷新阶段进入提交阶段");
                }
                return true;
            }
            if (snapshot.RefreshCount == 0)
            {
                if (isInsufficientPhase)
                {
                    _stopInsufficientReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新次数归零，停止材料不足刷新阶段并直接进入提交阶段");
                }
                else
                {
                    _stopRefreshReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新次数归零，停止刷新阶段并直接进入提交阶段");
                }
                return true;
            }
            if (!card.RefreshAvailable)
            {
                if (pointerRetryUsed)
                {
                    if (isInsufficientPhase)
                    {
                        _insufficientNoRefreshButton++;
                        context.Log($"[订单看板] WARN 材料不足刷新阶段：移开光标并重取帧后刷新按钮仍未识别，"
                            + $"不盲点，跳过该卡：{card.Describe()}");
                    }
                    else
                    {
                        _skippedUnknown++;
                        context.Log($"[订单看板] WARN 行顶{rowTop} 列{column + 1} 移开光标并重取帧后刷新按钮仍未识别，"
                            + $"不盲点，跳过该卡：{card.Describe()}");
                    }
                    return false;
                }
                pointerRetryUsed = true;
                context.Log($"[订单看板] WARN {phasePrefix}行顶{rowTop} 列{column + 1} 刷新按钮未识别，先移开光标、等待250ms并重取一帧再判一次："
                    + $"{card.Describe()}");
                await host.ParkPointerAsync(token);
                await host.WaitAsync(TimeSpan.FromMilliseconds(250), token);
                snapshot = await ObserveAsync(token);
                card = FindCard(snapshot, rowTop, column);
                if (card is null)
                {
                    _unresolved.Remove(slot);
                    if (isInsufficientPhase) _insufficientSkippedUnknown++;
                    context.Log($"[订单看板] WARN {phasePrefix}行顶{rowTop} 列{column + 1}：移开光标重取帧后同位置未识别到订单，停止刷此卡");
                    return false;
                }
                context.Log($"[订单看板] {phasePrefix}移开光标重取帧完成：{card.Describe()} 刷新可用={card.RefreshAvailable}");
                continue;
            }
            if (!isInsufficientPhase && attempts >= MaxRefreshPerCard)
            {
                context.Log($"[订单看板] WARN 同一卡刷新 {attempts} 次仍违规，达到上限，停止只刷此卡（{card.Describe()}）");
                return false;
            }
            var beforeCount = snapshot.RefreshCount.Value;
            var previous = card;
            var refreshPoint = card.RefreshPoint!.Value;
            context.Log($"[订单看板] {phasePrefix}点击刷新：刷新前卡={card.Describe()}，刷新次数前={beforeCount}，累计已刷={attempts}，点击=({refreshPoint.X},{refreshPoint.Y})");
            var clicked = await host.ClickAsync(refreshPoint, token);
            if (!clicked)
            {
                if (isInsufficientPhase)
                {
                    _stopInsufficientReason = "刷新点击未能发到游戏";
                    context.Log("[订单看板] WARN 材料不足刷新阶段：刷新点击重试后仍未发出，停止材料不足刷新阶段");
                }
                else
                {
                    _stopRefreshReason = "刷新点击未能发到游戏";
                    context.Log("[订单看板] WARN 刷新点击重试后仍未发出，停止刷新阶段");
                }
                return true;
            }
            attempts++;
            phaseClicks++;
            _refreshAttemptsBySlot[attemptsKey] = attempts;
            _refreshClicks++;
            if (isInsufficientPhase) _insufficientRefreshClicks++;
            pointerRetryUsed = false;
            await host.ParkPointerAsync(token);
            await host.WaitAsync(TimeSpan.FromSeconds(1), token);
            snapshot = await ObserveAsync(token);
            card = FindCard(snapshot, rowTop, column);
            var afterCount = snapshot.RefreshCount;
            context.Log($"[订单看板] {phasePrefix}刷新后重读：刷新次数 {beforeCount}→{(afterCount?.ToString() ?? "未识别")}，"
                + $"1秒后同卡={(card is null ? "未识别" : card.Describe())}");
            if (isInsufficientPhase)
            {
                var countDropped = afterCount is int firstCount && firstCount < beforeCount;
                var cardChanged = card is not null && !SameContent(previous, card);
                if (!countDropped && !cardChanged)
                {
                    if (afterCount is null)
                    {
                        _stopInsufficientReason = "底部总刷新次数未识别";
                        TrySaveRefreshFailureFrame(phase, rowTop, column);
                        context.Log("[订单看板] WARN 材料不足刷新阶段：刷新后总刷新次数未识别，停止材料不足刷新阶段进入提交阶段");
                        return true;
                    }
                    if (card is null)
                    {
                        _stopInsufficientReason = "刷新结果无法确认";
                        TrySaveRefreshFailureFrame(phase, rowTop, column);
                        context.Log("[订单看板] WARN 材料不足刷新阶段：刷新后同位置未识别到订单（识别失败），停止材料不足刷新阶段进入提交阶段");
                        return true;
                    }
                    context.Log($"[订单看板] 材料不足刷新阶段：刷新后未确认次数下降或卡片变化（次数 {beforeCount}→{afterCount}，"
                        + $"同卡={(card is null ? "未识别" : card.Describe())}），不重新点击，额外等待约1秒后重读一次");
                    await host.WaitAsync(TimeSpan.FromSeconds(1), token);
                    snapshot = await ObserveAsync(token);
                    card = FindCard(snapshot, rowTop, column);
                    afterCount = snapshot.RefreshCount;
                    if (afterCount is null)
                    {
                        if (card is not null && !SameContent(previous, card))
                        {
                            _effectiveRefreshes++;
                            _insufficientEffectiveRefreshes++;
                            context.Log("[订单看板] 材料不足刷新阶段：额外等待约1秒重读后刷新次数未识别但同卡内容已确认变化，"
                                + "计生效刷新数1；因次数未识别停止本阶段");
                        }
                        _stopInsufficientReason = "底部总刷新次数未识别";
                        TrySaveRefreshFailureFrame(phase, rowTop, column);
                        context.Log("[订单看板] WARN 材料不足刷新阶段：额外等待约1秒重读后总刷新次数未识别，停止材料不足刷新阶段进入提交阶段");
                        return true;
                    }
                    countDropped = afterCount.Value < beforeCount;
                    cardChanged = card is not null && !SameContent(previous, card);
                    var confirmed = countDropped || cardChanged;
                    context.Log($"[订单看板] 材料不足刷新阶段：额外等待约1秒重读结果：刷新次数 {beforeCount}→{afterCount}，"
                        + $"同卡={(card is null ? "未识别" : card.Describe())}，生效={(confirmed ? "是" : "否")}");
                    if (!confirmed)
                    {
                        if (card is null)
                        {
                            _stopInsufficientReason = "刷新结果无法确认";
                            TrySaveRefreshFailureFrame(phase, rowTop, column);
                            context.Log("[订单看板] WARN 材料不足刷新阶段：额外等待约1秒重读后同位置未识别到订单（识别失败），停止材料不足刷新阶段进入提交阶段");
                            return true;
                        }
                        _insufficientNoEffectSkips++;
                        TrySaveRefreshFailureFrame(phase, rowTop, column);
                        context.Log("[订单看板] WARN 该卡刷新未生效（不重试点击），跳过该卡，继续后续材料不足订单");
                        return false;
                    }
                }
                else if (afterCount is null)
                {
                    _effectiveRefreshes++;
                    _insufficientEffectiveRefreshes++;
                    _stopInsufficientReason = "底部总刷新次数未识别";
                    TrySaveRefreshFailureFrame(phase, rowTop, column);
                    context.Log("[订单看板] 材料不足刷新阶段：刷新次数未识别但同卡内容已确认变化，计生效刷新数1；"
                        + "因刷新次数未识别停止材料不足刷新阶段进入提交阶段");
                    return true;
                }
                _effectiveRefreshes++;
                _insufficientEffectiveRefreshes++;
                if (afterCount == 0)
                {
                    _stopInsufficientReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新后刷新次数归零，停止材料不足刷新阶段并直接进入提交阶段");
                    return true;
                }
            }
            else
            {
                var confirmed = IsRefreshConfirmed(beforeCount, afterCount, previous, card);
                if (!confirmed)
                {
                    _stopRefreshReason = "刷新结果无法确认";
                    TrySaveRefreshFailureFrame(phase, rowTop, column);
                    context.Log("[订单看板] 刷新后未确认次数下降或卡片变化，停止刷新");
                    return true;
                }
                _effectiveRefreshes++;
                if (afterCount == 0)
                {
                    _stopRefreshReason = "刷新次数归零";
                    context.Log("[订单看板] 刷新后刷新次数归零，停止刷新阶段并直接进入提交阶段");
                    return true;
                }
            }
        }
    }

    /// <summary>刷新生效判定＝刷新次数确认下降或卡片确认变化（沿用原有确认条件，仅用于计数/停止，不改变判定）。</summary>
    private static bool IsRefreshConfirmed(int beforeCount, int? afterCount, OrderBoardCard previous, OrderBoardCard? card) =>
        (afterCount is int count && count < beforeCount) || (card is not null && !SameContent(previous, card));

    /// <summary>保存订单看板面板裁剪图（586,140,1300,820）到本地 logs；只读诊断，任何失败都不得影响流程。</summary>
    private void TrySaveOrderBoardFailureFrame(string recipe, string reason, string detail)
    {
        if (logDirectory is null || host.LastFrame is not { } frame) return;
        try
        {
            var region = new PixelRegion(OrderBoardReader.PanelLeft, OrderBoardReader.PanelTop,
                OrderBoardReader.PanelRight - OrderBoardReader.PanelLeft, OrderBoardReader.PanelBottom - OrderBoardReader.PanelTop);
            if (frame.Width < region.X + region.Width || frame.Height < region.Y + region.Height
                || frame.Pixels.Length < checked(frame.Width * frame.Height * 4)) return;
            var pixels = new byte[checked(region.Width * region.Height * 4)];
            for (var y = 0; y < region.Height; y++)
            {
                var sourceOffset = ((region.Y + y) * frame.Width + region.X) * 4;
                frame.Pixels.Span.Slice(sourceOffset, region.Width * 4).CopyTo(pixels.AsSpan(y * region.Width * 4));
            }
            var cropped = frame with { Width = region.Width, Height = region.Height, Pixels = pixels };
            var path = DiagnosticScreenshotStore.TrySave(logDirectory, cropped, "订单看板", recipe, reason, out var error);
            if (path is not null)
                context.Log($"[订单看板] {recipe}诊断截图已保存：{path}（裁剪区域 {region.X},{region.Y},{region.Width},{region.Height}{detail}）");
            else
                context.Log($"[订单看板] WARN {recipe}诊断截图保存失败：{error}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException or ArgumentException)
        {
            context.Log($"[订单看板] WARN {recipe}诊断截图生成失败：{error.Message}");
        }
    }

    private void TrySaveRefreshFailureFrame(OrderBoardPhase phase, int rowTop, int column) =>
        TrySaveOrderBoardFailureFrame("刷新未生效",
            phase == OrderBoardPhase.RefreshInsufficient ? "材料不足刷新阶段" : "违规刷新阶段",
            $"，行顶{rowTop} 列{column + 1}");

    private void TrySaveSubmitFailureFrame(OrderBoardLostException lost) =>
        TrySaveOrderBoardFailureFrame("提交后页面未恢复",
            $"{lost.Page}{(lost.SuspectedTransition ? "-过渡态" : "")}", "");

    private readonly record struct OrderIdentity(string Title, OrderCardType Type, int Amount);

    // 列号和按钮状态可能在交付动画中变化，不能用它们区分两笔同名同价的订单。
    private static OrderIdentity? Identity(OrderBoardCard card) =>
        !string.IsNullOrWhiteSpace(card.Title) && card.Type != OrderCardType.Unknown && card.Amount is > 0
            ? new(card.Title.Trim(), card.Type, card.Amount.Value) : null;

    // 金额可能因多读或漏读一位而改变。同名同类型的卡不能仅凭金额不同就判为另一单。
    private static bool CouldBeSame(OrderBoardCard card, OrderIdentity identity) =>
        card.Title.Trim() == identity.Title && (card.Type == identity.Type || card.Type == OrderCardType.Unknown);

    private static bool CanSubmit(OrderBoardSnapshot page, OrderBoardCard card, OrderIdentity identity, OrderBoardSettings settings) =>
        card.FullyVisible && card.Button == OrderButtonState.SubmitOrder && card.ButtonPoint is not null &&
        Identity(card) == identity &&
        page.Cards.Count(other => other.Column == card.Column && Math.Abs(other.Top - card.Top) <= 28) == 1 &&
        OrderBoardRules.Evaluate(card, settings, out _) == OrderVerdict.Compliant;

    private static bool NewerInSameView(FrameSnapshot previous, FrameSnapshot current) =>
        current.SameViewport(previous) && current.Id > previous.Id && current.SystemTimestamp > previous.SystemTimestamp;

    // 返回 true 让扫描立即结束，不能继续处理下一列或拖动列表。
    private bool StopSubmitting(string reason)
    {
        _stopSubmitReason = reason;
        TrySaveOrderBoardFailureFrame("提交异常", reason, "");
        context.Log($"[订单看板] WARN {reason}，停止本轮，不追加提交、刷新或滚动");
        return true;
    }

    private async Task<bool> SubmitCardAsync(OrderBoardSnapshot first, OrderBoardCard card, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var generation = context.Execution.Generation;
        if (_submissionPending || host.LastFrame is not { } firstFrame || !context.Execution.IsObservationCurrent(firstFrame)
            || first.OrderLimitCount is not int limit || limit <= 0
            || first.OrderLimitCapacity is not int capacity || capacity < limit
            || first.RefreshCount is not int refresh || refresh < 0
            || Identity(card) is not { } identity || !CanSubmit(first, card, identity, settings))
            return StopSubmitting("提交前次数、容量或卡片身份不足以确认");

        var firstSameCount = first.Cards.Count(c => CouldBeSame(c, identity));
        await host.WaitAsync(TimeSpan.FromMilliseconds(ReobserveDelayMilliseconds), token);
        // 读取紧邻的下一张看板。通用重置复核可能返回更晚的页面，不能替代第二次读数。
        var second = await host.ObserveAsync(token);
        token.ThrowIfCancellationRequested();
        LogObservation(second);
        if (host.LastFrame is not { } baseline || !NewerInSameView(firstFrame, baseline)
            || generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(firstFrame)
            || !context.Execution.IsObservationCurrent(baseline))
            return StopSubmitting("提交前画面过期、重复或视口改变");
        if (second.OrderLimitCount != limit || second.OrderLimitCapacity != capacity || second.RefreshCount != refresh)
        {
            if (DescribeWorldIncrease(second) is not null)
                await VerifyWorldChangeAsync(second, token);
            return StopSubmitting("提交前两次读取的次数或容量不同");
        }
        var current = FindCard(second, card.Top, card.Column);
        var priorSameCount = second.Cards.Count(c => CouldBeSame(c, identity));
        if (current is null || priorSameCount != firstSameCount || priorSameCount < 1
            || Math.Abs(current.Top - card.Top) > LayoutJitter || !CanSubmit(second, current, identity, settings)
            || current.ButtonPoint is not { } point || card.ButtonPoint is not { } priorPoint
            || Math.Abs(point.X - priorPoint.X) > 24 || Math.Abs(point.Y - priorPoint.Y) > 24)
            return StopSubmitting("提交前卡片位置、身份、按钮或合规状态变化");

        var priorRowCount = second.Cards.Count(c => Math.Abs(c.Top - current.Top) <= 28);
        var priorTotalCards = second.Cards.Count;

        token.ThrowIfCancellationRequested();
        context.Log($"[订单看板] 点击提交合规卡：{current.Describe()} 上限={limit}/{capacity} 刷新={refresh} 同名卡数={priorSameCount} 点击=({point.X},{point.Y})");
        _submissionPending = true;
        MarkSubmissionAttempt(context);
        if (!await host.ClickAsync(point, token))
        {
            _submissionPending = false;
            return StopSubmitting("宿主未能发出提交点击");
        }

        // 此后只读看板。以输入宿主实际使用的帧为起点，不移动鼠标，不进入重置重扫。
        var lastFrame = host.LastFrame ?? baseline;
        await host.WaitAsync(TimeSpan.FromSeconds(2), token);
        SubmitWitness? previousWitness = null;
        var sawDecrease = false;
        for (var check = 0; check < 4; check++)
        {
            if (check > 0) await host.WaitAsync(TimeSpan.FromMilliseconds(450), token);
            var (page, recovered) = await TryObserveSubmitConfirmationAsync(baseline, token);
            if (page is null) return true;
            token.ThrowIfCancellationRequested();
            if (host.LastFrame is not { } frame || !NewerInSameView(lastFrame, frame)
                || !baseline.SameViewport(frame) || generation != context.Execution.Generation
                || !context.Execution.IsObservationCurrent(frame))
                return StopSubmitting("提交后帧失效或视口改变，结果不确定");
            lastFrame = frame;
            if ((page.OrderLimitCapacity is int cap && cap != capacity) ||
                (page.RefreshCount is int value && value != refresh) ||
                (page.OrderLimitCount is int count && (count > limit || count < limit - 1 || sawDecrease && count == limit)))
                return StopSubmitting("提交后次数或容量异常，结果不确定");

            sawDecrease |= page.OrderLimitCount == limit - 1;
            if (recovered) previousWitness = null;
            var witness = page.OrderLimitCount == limit - 1 && page.OrderLimitCapacity == capacity && page.RefreshCount == refresh
                ? SubmissionWitness(page, current, identity, priorRowCount, priorTotalCards, priorSameCount) : null;
            if (witness is not null && previousWitness is not null && StableWitness(previousWitness.Value, witness.Value))
            {
                _submitted++;
                _confirmedCounts = (limit - 1, capacity, refresh);
                _submissionPending = false;
                RememberWorldCounts(page);
                context.Log($"[订单看板] 提交已确认（累计{_submitted}），上限={limit - 1}/{capacity}，刷新={refresh}");
                if (limit - 1 == 0)
                {
                    _completedByZeroLimit = true;
                    context.Log($"[订单看板] 订单上限已归零（0/{capacity}），所有订单已提交完成，提前正常结束提交阶段");
                    return true;
                }
                return false;
            }
            previousWitness = witness;
        }
        return StopSubmitting("提交结果不确定，未连续两次确认次数与卡片变化");
    }

    private readonly record struct SubmitWitness(bool RowEmptied, int TotalCardCount, OrderBoardCard[] Cards);

    private static SubmitWitness? SubmissionWitness(
        OrderBoardSnapshot page, OrderBoardCard original, OrderIdentity identity,
        int priorRowCount, int priorTotalCards, int priorSameCount)
    {
        // 同屏允许存在多张同名同类型独立订单：只要提交后同屏同名卡数严格减少（如 2→1 或 1→0）即满足卡片消失见证。
        if (page.Cards.Count(c => CouldBeSame(c, identity)) >= priorSameCount) return null;
        // 同列的卡片若仍在移动，不能把旁边未动的卡片或空行作为提交成功的依据。
        if (page.Cards.Any(c => c.Column == original.Column &&
            Math.Abs(c.Top - original.Top) is > 28 and < OrderBoardReader.CardHeight)) return null;

        var row = page.Cards.Where(c => Math.Abs(c.Top - original.Top) <= 28).OrderBy(c => c.Column).ToArray();
        if (row.Length == 0)
        {
            // 仅当提交前本行就只剩这最后 1 张卡，且总卡数确实减少时，才允许空行作为稳定见证（如第 1 行交空后下方仅剩半截第 2 行，或整板交空）。
            if (priorRowCount != 1 || page.Cards.Count >= priorTotalCards) return null;
            var remaining = page.Cards.OrderBy(c => c.Column).ThenBy(c => c.Top).ToArray();
            return new SubmitWitness(RowEmptied: true, TotalCardCount: page.Cards.Count, Cards: remaining);
        }

        if (row.Any(c => !c.FullyVisible || Identity(c) is null)
            || row.Select(c => c.Column).Distinct().Count() != row.Length) return null;

        var replacement = row.FirstOrDefault(c => c.Column == original.Column);
        return new SubmitWitness(RowEmptied: false, TotalCardCount: page.Cards.Count, Cards: replacement is not null ? [replacement] : row);
    }

    private static bool StableWitness(SubmitWitness previous, SubmitWitness current)
    {
        if (previous.RowEmptied != current.RowEmptied || previous.Cards.Length != current.Cards.Length)
            return false;
        if (current.RowEmptied)
        {
            return previous.TotalCardCount == current.TotalCardCount && previous.Cards.Zip(current.Cards).All(pair =>
                pair.First.Column == pair.Second.Column
                && Math.Abs(pair.First.Top - pair.Second.Top) <= LayoutJitter
                && (Identity(pair.First) is not { } leftId || Identity(pair.Second) is not { } rightId || leftId == rightId));
        }
        return previous.Cards.Zip(current.Cards).All(pair =>
            pair.First.Column == pair.Second.Column && Identity(pair.First) == Identity(pair.Second) &&
            Math.Abs(pair.First.Top - pair.Second.Top) <= LayoutJitter);
    }

    /// <summary>提交确认阶段对 Unknown/过渡态做短轮询等待恢复；明确其他页面仍按页面丢失抛出；超时返回 null 由调用方 fail-closed 停提交阶段。</summary>
    private async Task<(OrderBoardSnapshot? Page, bool Recovered)> TryObserveSubmitConfirmationAsync(
        FrameSnapshot baseline, CancellationToken token)
    {
        var waited = TimeSpan.Zero;
        var polls = 0;
        TimeSpan? firstTransitionAt = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await host.ObserveAsync(token);
                LogObservation(snapshot);
                if (polls > 0)
                    context.Log($"[订单看板] 提交后页面已恢复：画面=OrderBoard，短轮询={polls}次，等待={waited.TotalMilliseconds:F0}ms，继续原有提交确认检查");
                return (snapshot, polls > 0);
            }
            catch (OrderBoardLostException lost) when (lost.Page == DailyPage.Unknown || lost.Page is null && lost.SuspectedTransition)
            {
                if (host.LastFrame is { } transition && !baseline.SameViewport(transition))
                    throw new OrderBoardLostException("提交后过渡期间视口改变，结果不确定");
                firstTransitionAt ??= host.Elapsed;
                polls++;
                if (waited >= SubmitPageRecoveryMaxWait || host.Elapsed - firstTransitionAt.Value >= SubmitPageRecoveryMaxWait)
                {
                    _stopSubmitReason = $"提交后页面未恢复：画面={lost.Page}，过渡态={lost.SuspectedTransition}";
                    TrySaveSubmitFailureFrame(lost);
                    context.Log($"[订单看板] WARN 提交后页面未恢复，停止提交阶段（不重试点击提交）：画面={lost.Page}，过渡态={lost.SuspectedTransition}，"
                        + $"轮询={polls}次，已等待={waited.TotalMilliseconds:F0}ms，最长={SubmitPageRecoveryMaxWait.TotalMilliseconds:F0}ms，诊断={lost.Diagnostic}");
                    return (null, true);
                }
                var remaining = SubmitPageRecoveryMaxWait - waited;
                var delay = remaining < SubmitPageRecoveryPollInterval ? remaining : SubmitPageRecoveryPollInterval;
                if (polls == 1 || polls % 4 == 0)
                    context.Log($"[订单看板] 提交后画面={lost.Page}（过渡态={lost.SuspectedTransition}），短轮询等待恢复：第{polls}次，"
                        + $"间隔={delay.TotalMilliseconds:F0}ms，已等待={waited.TotalMilliseconds:F0}ms/{SubmitPageRecoveryMaxWait.TotalMilliseconds:F0}ms，诊断={lost.Diagnostic}");
                await host.WaitAsync(delay, token);
                waited += delay;
            }
        }
    }

    private static OrderBoardCard? FindCard(OrderBoardSnapshot snapshot, int rowTop, int column) =>
        snapshot.Cards.FirstOrDefault(card => card.Column == column && Math.Abs(card.Top - rowTop) <= 28);

    private static List<Row> FullRows(IReadOnlyList<OrderBoardCard> cards)
    {
        var rows = new List<Row>();
        foreach (var card in cards.Where(card => card.FullyVisible).OrderBy(card => card.Top).ThenBy(card => card.Column))
        {
            var last = rows.Count > 0 ? rows[^1] : null;
            if (last is not null && Math.Abs(last.Top - card.Top) <= 24) last.Cards.Add(card);
            else rows.Add(new Row(card.Top, [card]));
        }
        return rows;
    }

    private static IReadOnlySet<string> RowKeys(OrderBoardSnapshot snapshot, int rowTop)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in snapshot.Cards.Where(card => Math.Abs(card.Top - rowTop) <= 28))
            keys.Add(CardKey(card));
        return keys;
    }

    private static string CardKey(OrderBoardCard card) =>
        $"{card.Column}|{card.Title}|{card.TypeText}|{card.AmountText}|{card.ButtonText}|{card.ForbiddenMatched}|{card.RefreshAvailable}";

    private static bool SameContent(OrderBoardCard left, OrderBoardCard right) =>
        left.Title == right.Title && left.Type == right.Type && left.Amount == right.Amount
        && left.Button == right.Button && left.ForbiddenMatched == right.ForbiddenMatched;

    private static string PhaseName(OrderBoardPhase phase) => phase switch
    {
        OrderBoardPhase.Refresh => "刷新阶段",
        OrderBoardPhase.RefreshInsufficient => "材料不足刷新阶段",
        _ => "提交阶段"
    };

    private sealed record LayoutSignature(IReadOnlySet<string> CardKeys, int? FirstRowTop);
}
