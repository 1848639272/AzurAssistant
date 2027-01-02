using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.StartJourney;

public sealed class StartJourneyTask(IJourneyRecognizer recognizer, TimeSpan? recognitionTimeout = null, TimeSpan? entryTimeout = null,
    DailyUiTiming? timing = null, TimeSpan? updateTimeout = null,
    Func<FrameSnapshot, TaskContext, CancellationToken, Task<FrameSnapshot>>? reconnect = null,
    Func<FrameSnapshot, bool>? windowClosed = null) : IGameTask
{
    public static readonly TimeSpan InitialPageTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RestartTimeout = TimeSpan.FromMinutes(2);
    public TimeSpan EntryWorldStableDuration { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan GiftClaimStableDuration { get; init; } = TimeSpan.FromSeconds(1);
    internal bool LocalLoading { get; init; } = true;
    internal bool AutoContinueHardwareWarning { get; init; }
    internal AccountSwitchTask? AccountSwitch { get; init; }
    public string Id => "start-journey";
    public string Name => "进入游戏";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (AccountSwitch is not null)
        {
            var check = await AccountSwitch.ExecuteAsync(context, token);
            if (!check.Success) return check;
        }
        var recognitionBudget = recognitionTimeout ?? InitialPageTimeout;
        var entryBudget = entryTimeout ?? TimeSpan.FromSeconds(60);
        var updateBudget = updateTimeout ?? UpdateTimeout;
        var pace = timing ?? DailyUiTiming.Default;
        if (recognitionBudget <= TimeSpan.Zero || entryBudget <= TimeSpan.Zero || updateBudget <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(recognitionTimeout), "进入游戏的等待时限必须大于零。");
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(recognitionBudget);
        var after = Now;
        long lastId = 0;
        FrameSnapshot? viewport = null;
        JourneyObservation? previous = null;
        JourneyObservation? actionSource = null;
        var stableSince = TimeSpan.Zero;
        var readyAt = context.Execution.Elapsed;
        var actionAt = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        var canRetry = false;
        ClientPoint actionPoint = default;
        var actionName = "";
        var entering = false;
        LoadingScreenWait? loading = null;
        var awaitingLoad = false;
        var waitingUpdate = false;
        var updateClicks = 0;
        var updateViewport = (Frame: (FrameSnapshot?)null, Generation: 0);
        var restartConfirmed = false;
        var observations = 0;
        var initialHits = 0;
        double? bestInitialScore = null;
        var lastPage = JourneyPage.Unknown;
        var startClicked = false;
        int? selectedCard = null;
        IReadOnlyList<int>? batch = null;
        FrameSnapshot? giftPanel = null;
        TimeSpan? cardVerifiedAt = null;
        var giftDismissed = false;
        var confirmedGiftDisplay = false;
        var incompleteBatchPanel = false;
        var blankTried = false;
        FrameSnapshot? dismissedPopup = null, changedPopup = null;
        var loginClosed = false;
        var monthlyObserved = false;
        var monthlyRewardObserved = false;
        var rewardClosed = false;
        var menuDismissed = false;
        var mailNoticeClicked = false;
        var hardwareWarningClicks = 0;

        async Task ReconnectAsync(FrameSnapshot oldWindow)
        {
            deadline.Token.ThrowIfCancellationRequested();
            restartConfirmed = waitingUpdate = true;
            canRetry = false;
            deadline.CancelAfter(RestartTimeout);
            viewport = await reconnect!(oldWindow, context, deadline.Token);
            after = viewport.SystemTimestamp;
            lastId = viewport.Id;
            previous = actionSource = null;
        }

        context.Log($"观察游戏入口和登录奖励，起点最长等待 {recognitionBudget.TotalSeconds:0.#} 秒");
        try
        {
            while (true)
            {
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    FrameSnapshot frame;
                    using (loading?.BeginNextRead())
                    {
                        await context.Execution.DelayAsync(pace.PollInterval, deadline.Token);
                        frame = await context.Frames.ReadAfterAsync(after, deadline.Token);
                    }
                    await context.Execution.WaitAsync(deadline.Token);
                    if (generation != context.Execution.Generation)
                    { generation = context.Execution.Generation; previous = null; canRetry = false; loading?.ResetEvidence(); }
                    if (frame.SystemTimestamp <= after || frame.Id <= lastId || !Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
                    {
                        previous = null;
                        canRetry = false;
                        loading?.ResetEvidence();
                        await context.Execution.DelayAsync(pace.InvalidFrameDelay, deadline.Token);
                        continue;
                    }
                    if (frame.SystemTimestamp - after > TimeSpan.FromSeconds(1)) { canRetry = false; previous = null; }
                    after = frame.SystemTimestamp;
                    lastId = frame.Id;
                    if (viewport is not null && !viewport.SameClientSurface(frame))
                        throw new InputUnavailableException("进入游戏期间窗口身份或客户区尺寸发生变化。");
                    if (viewport is not null && !viewport.SameViewport(frame))
                    {
                        previous = null;
                        canRetry = false;
                    }
                    var waitingForMonthlyReward = monthlyObserved && !monthlyRewardObserved;
                    if (viewport is not null && ExtraRewardTask.ObservedAfter(context, viewport))
                    { previous = null; canRetry = false; }
                    if (dismissedPopup is not null && ExtraRewardTask.ReturnedAfter(context, dismissedPopup))
                        dismissedPopup = changedPopup = null;
                    // A return receipt belongs to the showcase handled between these two observations.
                    if (!waitingForMonthlyReward && giftPanel is not null && viewport is not null && ExtraRewardTask.ReturnedAfter(context, viewport))
                    {
                        giftDismissed = confirmedGiftDisplay = true;
                        incompleteBatchPanel = false;
                        loginClosed = canRetry = false;
                        previous = null;
                        readyAt = context.Execution.Elapsed + pace.ActionSettle;
                        context.Log("已确认登录领取后的特殊奖励展示返回");
                    }
                    viewport = frame;
                    var observed = await recognizer.ObserveAsync(frame, deadline.Token, blankTried || waitingForMonthlyReward ? null : giftPanel);
                    await context.Execution.WaitAsync(deadline.Token);
                    observations++;
                    lastPage = observed.Page;
                    if (observed.Page == JourneyPage.Start) initialHits++;
                    if (observed.InitialPageScore is { } score)
                        bestInitialScore = Math.Max(bestInitialScore ?? 0, score);
                    if (actionSource is not null && !SameObservation(actionSource, observed)) canRetry = false;
                    if (!Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
                    { previous = null; canRetry = false; loading?.ResetEvidence(); continue; }
                    if (loading is not null && startClicked)
                    {
                        loading.CheckDeadline();
                        if (observed.Page == JourneyPage.InGame) loading.SawWorld();
                        if (observed.Page is not (JourneyPage.Start or JourneyPage.Unknown)) awaitingLoad = false;
                        if (awaitingLoad && observed.Page == JourneyPage.Unknown)
                            loading.Observe(frame, deadline, context.Log, "进入游戏");
                        else loading.ResetEvidence();
                    }
                    if (observed.Page == JourneyPage.Unknown || context.Execution.Elapsed < readyAt) { previous = null; continue; }
                    var stable = previous is not null && SameObservation(previous, observed);
                    previous = observed;
                    if (!stable) { stableSince = frame.SystemTimestamp; continue; }
                    var stableFor = frame.SystemTimestamp - stableSince;
                    if (stableFor < pace.StableDuration || (observed is { Page: JourneyPage.LoginReward, ClaimPoint: not null }
                        && stableFor < GiftClaimStableDuration)) continue;
                    if (observed.Page == JourneyPage.HardwareWarning)
                    {
                        if (!AutoContinueHardwareWarning)
                            return new(false, "检测到游戏的“硬件兼容性提示”，请手动查看并处理提示后重新运行。") { AllowPageRecovery = false };
                        if (observed.ConfirmPoint is not { } continuePoint) continue;
                        if (hardwareWarningClicks > 0)
                        {
                            if (context.Execution.Elapsed - actionAt < pace.RetryDelay) continue;
                            if (hardwareWarningClicks >= 2)
                                return new(false, "已尝试点击“硬件兼容性提示”的“继续游戏”，但提示仍存在，请手动处理。") { AllowPageRecovery = false };
                            context.Log("硬件兼容性提示仍在，重新点击一次“继续游戏”");
                        }
                        await ClickAsync(continuePoint, "确认硬件兼容性提示，点击继续游戏", retry: hardwareWarningClicks > 0);
                        hardwareWarningClicks++;
                        canRetry = false;
                        if (entering)
                        {
                            if (LocalLoading && entryBudget.TotalSeconds is 60 or 90)
                                loading = new(context.Execution, entryBudget);
                            if (startClicked && loading is not null) awaitingLoad = true;
                            deadline.CancelAfter(entryBudget);
                        }
                        continue;
                    }
                    if (observed.Page is JourneyPage.UpdatePrompt or JourneyPage.Updating or JourneyPage.RestartPrompt)
                    {
                        if (entering || restartConfirmed) continue;
                        if (observed.Page == JourneyPage.RestartPrompt)
                        {
                            if (observed.ConfirmPoint is not { } restartPoint) continue;
                            if (reconnect is null) throw new InputUnavailableException("重启后无法重新连接游戏窗口。");
                            await ClickAsync(restartPoint, "确认资源更新并重启游戏");
                            context.Log("等待游戏自行重启并重新连接窗口");
                            await ReconnectAsync(frame);
                            continue;
                        }
                        if (observed.Page == JourneyPage.UpdatePrompt)
                        {
                            if (waitingUpdate) continue;
                            if (observed.ConfirmPoint is not { } confirmPoint) continue;
                            if (updateClicks > 0)
                            {
                                if (context.Execution.Elapsed - actionAt < pace.RetryDelay) continue;
                                if (updateClicks >= 2 || updateViewport.Frame is not { } original
                                    || !original.SameViewport(frame) || updateViewport.Generation != context.Execution.Generation
                                    || actionSource is null || !SameObservation(actionSource, observed))
                                    return new(false, "资源更新弹窗仍存在，未确认开始更新。") { AllowPageRecovery = false };
                                context.Log("资源更新弹窗仍在，重新确认一次");
                            }
                            await ClickAsync(confirmPoint, "确认游戏资源更新", retry: updateClicks > 0);
                            updateClicks++;
                            updateViewport = (frame, context.Execution.Generation);
                            canRetry = false;
                            var confirmationBudget = pace.ActionSettle + pace.StableDuration + pace.RetryDelay + TimeSpan.FromSeconds(1);
                            deadline.CancelAfter(confirmationBudget < updateBudget ? confirmationBudget : updateBudget);
                            continue;
                        }
                        if (waitingUpdate) continue;
                        waitingUpdate = true;
                        deadline.CancelAfter(updateBudget);
                        context.Log($"等待资源更新完成，最长 {updateBudget.TotalMinutes:0.#} 分钟");
                        continue;
                    }
                    if ((waitingUpdate || updateClicks > 0 && !entering) && observed.Page != JourneyPage.Start) continue;
                    if (!entering)
                    {
                        entering = true;
                        waitingUpdate = false;
                        if (LocalLoading && entryBudget.TotalSeconds is 60 or 90)
                            loading = new(context.Execution, entryBudget);
                        deadline.CancelAfter(entryBudget);
                    }
    
                    if (observed.Page == JourneyPage.MailNotice)
                    {
                        // 只关闭通知。既不绕过邮件任务的开关，也不在弹窗消失前重复点击。
                        if (!mailNoticeClicked && observed.ClosePoint is { } closeNotice)
                        {
                            await ClickAsync(closeNotice, "关闭收到新邮件提示");
                            mailNoticeClicked = true;
                            canRetry = false;
                        }
                        continue;
                    }

                    var newItems = observed.Page == JourneyPage.Reward && dismissedPopup is not null
                        && RewardLayers.ItemCardsChanged(dismissedPopup, frame);
                    if (newItems) canRetry = false;
                    if (canRetry && context.Execution.Elapsed - actionAt >= pace.RetryDelay)
                    {
                        context.Log($"{actionName}：页面仍未切换，再试一次");
                        await ClickAsync(observed.ClaimPoint ?? actionPoint, actionName, retry: true);
                        continue;
                    }
    
                    if (observed.Page != JourneyPage.Reward) dismissedPopup = null;
                    if (!newItems) changedPopup = null;
                    if (observed.Page != JourneyPage.Menu) menuDismissed = false;
    
                    switch (observed.Page)
                    {
                        case JourneyPage.InGame:
                        case JourneyPage.Menu:
                            if (selectedCard is not null && (!giftDismissed || incompleteBatchPanel ||
                                cardVerifiedAt is null && (batch is null || !confirmedGiftDisplay))) continue;
                            if (waitingForMonthlyReward) continue;
                            giftPanel = null;
                            if (observed.Page == JourneyPage.Menu)
                            {
                                if (!menuDismissed)
                                {
                                    await context.Input.PressMenuKeyAsync(frame, GameKey.Escape, deadline.Token);
                                    menuDismissed = true;
                                    after = Now;
                                    previous = null;
                                    readyAt = context.Execution.Elapsed + pace.ActionSettle;
                                    context.Log("已确认主菜单，返回大世界观察登录奖励");
                                }
                                continue;
                            }
                            if (frame.SystemTimestamp - stableSince < EntryWorldStableDuration) continue;
                            if (startClicked && loading is not null) context.Log($"进入游戏完成，{loading.Timing}");
                            return new(true, $"大世界已连续稳定 {EntryWorldStableDuration.TotalSeconds:0.##} 秒，进入游戏完成");
                        case JourneyPage.Start:
                            if (startClicked || selectedCard is not null || loginClosed || monthlyObserved || rewardClosed) break;
                            if (observed.StartPoint is not { } startPoint) break;
                            await ClickAsync(startPoint, "开始旅程");
                            startClicked = true;
                            if (loading is not null)
                            {
                                awaitingLoad = true;
                                canRetry = false;
                            }
                            context.Log("已点击开始旅程，等待游戏加载");
                            break;
                        case JourneyPage.LoginReward:
                            if (loginClosed) break;
                            var claimVerified = selectedCard is int cardIndex && observed.ClaimedCards is { } checks &&
                                (batch is null ? checks.Contains(cardIndex) : observed.LoginRewardComplete && batch.All(checks.Contains));
                            if (batch is not null && giftDismissed) incompleteBatchPanel = !claimVerified;
                            if (claimVerified && cardVerifiedAt is null)
                            {
                                cardVerifiedAt = context.Execution.Elapsed;
                                context.Log(batch is null ? $"已确认第 {selectedCard + 1} 张登录奖励卡片的领取勾选"
                                    : $"已确认本批 {batch.Count} 张登录奖励卡片全部勾选");
                            }
                            if ((claimVerified && giftDismissed && cardVerifiedAt is { } checkedAt
                                 && context.Execution.Elapsed - checkedAt >= pace.ActionSettle)
                                || (selectedCard is null && observed.LoginRewardComplete && observed.ClaimPoint is null))
                            {
                                if (observed.ClosePoint is not { } close) break;
                                await ClickAsync(close, "关闭已确认领取的登录奖励面板");
                                loginClosed = true;
                            }
                            else if (selectedCard is null && observed.ClaimPoint is { } claim && observed.ClaimCardIndex is { } card && card >= 0
                                && observed.ClaimedCards?.Contains(card) != true)
                            {
                                await ClickAsync(claim, observed.BatchCards is { } batchCards
                                    ? $"点击第 {card + 1} 张卡片，一次领取本批 {batchCards.Count} 份登录奖励"
                                    : $"领取第 {card + 1} 张登录奖励卡片");
                                batch = observed.BatchCards;
                                if (batch is not null) canRetry = false;
                                selectedCard = card;
                                giftPanel = frame;
                                context.Log(batch is null ? "已点击登录奖励卡片，等待奖励展示与同卡勾选"
                                    : "已发起批量领取，等待奖励展示与领取结果");
                            }
                            break;
                        case JourneyPage.MonthlyPending:
                            if (!monthlyObserved)
                            {
                                monthlyRewardObserved = false;
                                context.Log("已识别月卡展示，等待奖励自动发放");
                            }
                            monthlyObserved = true;
                            break;
                        case JourneyPage.Reward:
                            if (observed.ClosePoint is not { } dismiss) break;
                            if (dismissedPopup is not null)
                            {
                                if (!newItems) break;
                                var confirmed = changedPopup is not null && changedPopup.SameViewport(frame)
                                    && !RewardLayers.ItemCardsChanged(changedPopup, frame);
                                changedPopup = frame;
                                if (!confirmed) break;
                            }
                            await ClickAsync(dismiss, "关闭已确认的获得弹窗");
                            dismissedPopup = frame;
                            changedPopup = null;
                            rewardClosed = true;
                            if (monthlyObserved && !monthlyRewardObserved) monthlyRewardObserved = true;
                            else
                            {
                                if (selectedCard is not null)
                                {
                                    giftDismissed = confirmedGiftDisplay = true;
                                    incompleteBatchPanel = false;
                                }
                                loginClosed = false;
                            }
                            break;
                        case JourneyPage.PossibleGiftReward:
                            if (giftPanel is null || waitingForMonthlyReward || blankTried || observed.ClosePoint is not { } blank) break;
                            await ClickAsync(blank, "登录领取后出现未知奖励样式，尝试点击空白处关闭");
                            blankTried = giftDismissed = true;
                            loginClosed = canRetry = false;
                            break;
                    }
    
                    async Task ClickAsync(ClientPoint point, string action, bool retry = false)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        if (!Fresh(frame)) throw new InputUnavailableException("识别帧已过期，未发送点击。");
                        if (point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
                            throw new InvalidOperationException("进入游戏识别目标超出客户区，未发送点击。");
                        await context.Input.ClickMenuAsync(frame, point, deadline.Token);
                        context.Log(action);
                        deadline.Token.ThrowIfCancellationRequested();
                        after = Now;
                        previous = null;
                        actionAt = context.Execution.Elapsed;
                        readyAt = actionAt + pace.ActionSettle;
                        actionSource = observed;
                        actionPoint = point;
                        actionName = action;
                        canRetry = !retry;
                    }
                }
                catch (ObservationInvalidatedException) { previous = null; canRetry = false; loading?.ResetEvidence(); }
                catch (InvalidOperationException) when ((waitingUpdate || updateClicks > 0 && !entering) && !restartConfirmed && viewport is not null
                    && reconnect is not null && windowClosed?.Invoke(viewport) == true)
                {
                    context.Log("资源更新期间原游戏窗口已关闭，等待新游戏窗口");
                    await ReconnectAsync(viewport);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log($"进入游戏识别诊断：新帧 {observations}，初始页命中 {initialHits}，适龄标识最高分 {bestInitialScore?.ToString("F3") ?? "无"}，最后页面 {lastPage}");
            var reason = waitingUpdate && restartConfirmed ? "重启后未确认新的游戏窗口和开始旅程页面"
                : waitingUpdate ? "资源更新后未确认开始旅程页面"
                : updateClicks > 0 && !entering ? "已点击资源更新，未确认开始更新"
                : lastPage == JourneyPage.MailNotice ? "新邮件提示仍在，请手动核对"
                : lastPage == JourneyPage.HardwareWarning ? "硬件兼容性提示仍在，请手动核对"
                : batch is not null && cardVerifiedAt is null ? "批量登录奖励未确认全部勾选或展示结束后返回稳定大世界"
                : selectedCard is not null && cardVerifiedAt is null ? "登录奖励未确认同一卡片勾选"
                : selectedCard is not null && !giftDismissed ? "已确认卡片勾选，未等到登录奖励展示，已保留当前面板"
                : selectedCard is not null && !loginClosed ? "登录奖励关闭后未确认礼赠面板或游戏界面"
                : monthlyObserved && !monthlyRewardObserved ? "未确认月卡奖励到账"
                : !entering ? "未稳定识别到初始页、登录奖励或游戏界面，未发送点击"
                : "未确认进入游戏，任务已停止";
            if (startClicked && loading is not null) context.Log($"进入游戏超时，{loading.Timing}");
            var budget = waitingUpdate ? (restartConfirmed ? RestartTimeout : updateBudget) : entering ? loading?.Budget ?? entryBudget : recognitionBudget;
            return new(false, updateClicks > 0 && !entering && !waitingUpdate ? reason : $"{budget.TotalSeconds:0.#} 秒等待超时；{reason}")
                { AllowPageRecovery = false };
        }
    }

    private static bool SameObservation(JourneyObservation left, JourneyObservation right) => left.Page == right.Page
        && Near(left.StartPoint, right.StartPoint) && Near(left.ClaimPoint, right.ClaimPoint)
        && Near(left.ClosePoint, right.ClosePoint) && left.ClaimCardIndex == right.ClaimCardIndex
        && Near(left.ConfirmPoint, right.ConfirmPoint)
        && left.LoginRewardComplete == right.LoginRewardComplete
        && (left.BatchCards ?? []).SequenceEqual(right.BatchCards ?? [])
        && (left.ClaimedCards ?? []).Order().SequenceEqual((right.ClaimedCards ?? []).Order());

    private static bool Near(ClientPoint? left, ClientPoint? right) => left is null || right is null
        ? left == right : Math.Abs(left.Value.X - right.Value.X) <= 6 && Math.Abs(left.Value.Y - right.Value.Y) <= 6;

    private static bool Fresh(FrameSnapshot frame) => Now - frame.SystemTimestamp is var age
        && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1);
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
}
