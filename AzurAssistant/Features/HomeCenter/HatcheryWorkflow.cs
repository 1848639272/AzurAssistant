using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryWorkflow(UiNavigator navigator, bool collect, bool incubate, TaskContext? context = null,
    string? diagnosticDirectory = null)
{
    public int Piles { get; private set; }
    public int Collected { get; private set; }
    public int Started { get; private set; }
    public bool CottageFull { get; private set; }
    private bool _cardDepleted;
    private bool _collectBlockedByCottage;
    private bool _rescuingCollect;
    private bool CanIncubate => incubate && !_cardDepleted;

    public async Task<ObservedUi> RunAsync(ObservedUi buildings, CancellationToken token)
    {
        if (!collect && !incubate) return buildings;
        Sub(collect ? "孵化收取" : "孵化开始");
        var inspected = new HashSet<int>();
        var processedPiles = new HashSet<int>();
        var highestSeen = 0;
        int? lastNumberAtBottom = null;
        // The list can reopen at any offset. Shorter passes recover cards clipped at a
        // boundary, or skipped when a drag scrolls farther than the requested distance.
        // Down to the bottom, then back to the top. Do not start a third downward pass.
        for (var pass = 0; pass < 2; pass++)
        {
            var down = pass != 1;
            var distance = pass == 0 ? 255 : 130;
            var stationary = 0;
            var drags = 0;
            while (true)
            {
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);
                var labels = NumberedTargets(buildings, "building-no:");
                if (labels.Count == 0) throw new UiStepException("未能确认生产建筑编号");
                highestSeen = Math.Max(highestSeen, labels.Keys.Max());

                var checkedCards = NumberedTargets(buildings, "building-checked:");
                var piles = buildings.Ui.Targets.Keys.Where(k => k.StartsWith("pile-", StringComparison.Ordinal))
                    .ToDictionary(k => int.Parse(k.AsSpan(k.IndexOf(':') + 1)), k => k);
                int? next = null;
                foreach (var number in checkedCards.Keys.Order())
                {
                    if (!labels.ContainsKey(number)) continue;
                    if (!piles.TryGetValue(number, out var pileKey) || processedPiles.Contains(number)
                        || !CanIncubate && pileKey.StartsWith("pile-idle:", StringComparison.Ordinal))
                        inspected.Add(number);
                    else if (!pileKey.StartsWith("pile-unknown:", StringComparison.Ordinal))
                        next ??= number;
                }

                if (next is int target)
                {
                    SaveHatcheryShot(buildings, target, "open-click", $"发出打开 NO.{target} 孵化桩点击");
                    var pile = await navigator.TransitionAsync(buildings, piles[target], $"打开 NO.{target} 孵化桩", token, "close",
                        accept: (current, _) => Task.FromResult(SlotsKnown(current)), pages: [DailyPage.Hatchery]);
                    SaveHatcheryShot(pile, target, "entered", $"已确认进入 NO.{target} 孵化桩页");
                    try
                    {
                        pile = await ProcessPileAsync(pile, token);
                    }
                    catch (UiStepException processError)
                    {
                        var rescued = await TryResumeAfterCollectUnresolvedAsync(pile, processError, token);
                        if (rescued is null) throw;
                        pile = rescued;
                    }
                    buildings = await ClosePileAsync(pile, target, token);
                    processedPiles.Add(target);
                    inspected.Add(target);
                    Piles++;
                    if (_cardDepleted && !collect) return buildings;
                    stationary = 0;
                    continue;
                }

                if (stationary >= 2)
                {
                    var unbound = buildings.Ui.Has("building-unbound");
                    if (down) lastNumberAtBottom = unbound ? null : labels.Keys.Max();
                    if (!unbound && lastNumberAtBottom == highestSeen && inspected.Count == highestSeen) return buildings;
                    break;
                }
                if (++drags > 60) throw new UiStepException("生产建筑列表在限定次数内未到达边界");
                var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                var dragStep = down ? "向下查找孵化桩" : "向上查找孵化桩";
                buildings = await DragHatcherySearchListAsync(buildings, dragStart, dragEnd, dragStep, token);
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认翻页后的生产建筑编号", token, "shelf", DailyPage.Buildings);
                var after = NumberedTargets(buildings, "building-no:");
                stationary = labels.Count == after.Count && labels.All(p => after.TryGetValue(p.Key, out var other)
                    && Math.Abs(p.Value.Y - other.Y) <= 3) ? stationary + 1 : 0;
            }
        }
        var missing = Enumerable.Range(1, highestSeen).Where(n => !inspected.Contains(n)).Take(8).ToArray();
        if (missing.Length == 0)
            throw new UiStepException(buildings.Ui.Has("building-unbound")
                ? "复查后仍有可见建筑无法确认编号" : "复查后仍未确认生产建筑列表末尾");
        throw new UiStepException("复查后仍未确认生产建筑：" + string.Join("、", missing.Select(n => $"NO.{n}")));
    }

    private async Task<ObservedUi> DragHatcherySearchListAsync(ObservedUi buildings, ClientPoint from, ClientPoint to,
        string step, CancellationToken token)
    {
        buildings = await RefreshObservationBeforeListDragAsync(step, token);
        try
        {
            return await navigator.DragRowAsync(buildings, from, to, step, token);
        }
        catch (Exception error) when (error is InterruptedDragException or InputUnavailableException
            && IsAgeOnlyObservationFailure(error))
        {
            context?.Log($"{step}：仅帧龄超限，取新鲜观察后再拖一次");
            buildings = await RefreshObservationBeforeListDragAsync(step, token);
            try
            {
                return await navigator.DragRowAsync(buildings, from, to, step, token);
            }
            catch (Exception retryError) when (retryError is InterruptedDragException or InputUnavailableException
                && IsAgeOnlyObservationFailure(retryError))
            {
                var qualified = await TryWaitForQualifiedObservationBeforeLastDragAsync(step, buildings, token);
                if (qualified is null) throw;
                return await navigator.DragRowAsync(qualified, from, to, step, token);
            }
        }
    }

    private async Task<ObservedUi?> TryWaitForQualifiedObservationBeforeLastDragAsync(string step, ObservedUi previous,
        CancellationToken token)
    {
        context?.Log($"{step}：第二次拖动仍仅帧龄超限，最多再等 2 秒取年龄在 0–1.000 秒以内的观察后再拖最后一次（2 秒是等待上限，不是帧龄上限）");
        var started = Stopwatch.GetTimestamp();
        var limit = TimeSpan.FromSeconds(2);
        while (true)
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                context?.Log($"{step}：2 秒内未取到年龄在 0–1.000 秒以内的观察，按原样中止");
                return null;
            }
            ObservedUi fresh;
            try
            {
                fresh = await navigator.ObserveFreshAsync($"{step}等待年龄在 0–1.000 秒以内的观察", token, remaining);
            }
            catch (UiStepException)
            {
                context?.Log($"{step}：2 秒内未取到年龄在 0–1.000 秒以内的观察，按原样中止");
                return null;
            }
            if (ClientGeometryChanged(previous.Frame, fresh.Frame))
            {
                context?.Log($"{step}：等待合格观察时窗口客户区几何已变化，按原样中止");
                throw new InputUnavailableException(DescribeClientGeometryChange(previous.Frame, fresh.Frame));
            }
            if (IsQualifiedObservationAge(fresh.Frame) && fresh.Ui.Page == DailyPage.Buildings)
            {
                context?.Log($"{step}：已取到年龄在 0–1.000 秒以内的观察，立刻再拖最后一次");
                return fresh;
            }
            if (!IsQualifiedObservationAge(fresh.Frame))
                context?.Log($"{step}：等待中取到的观察年龄仍大于 1.000 秒，窗口几何未变，继续等待合格观察");
        }
    }

    private static bool IsQualifiedObservationAge(FrameSnapshot frame)
    {
        var age = Stopwatch.GetElapsedTime(0) - frame.SystemTimestamp;
        return age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(1);
    }

    private static bool ClientGeometryChanged(FrameSnapshot before, FrameSnapshot after)
        => after.ClientLeft != before.ClientLeft || after.ClientTop != before.ClientTop
            || after.ContentWidth != before.ContentWidth || after.ContentHeight != before.ContentHeight;

    private static string DescribeClientGeometryChange(FrameSnapshot before, FrameSnapshot after)
        => "输入前观察帧或游戏前台已失效，请重新开始。"
            + $"；窗口客户区几何已变化（旧 X={before.ClientLeft} Y={before.ClientTop} 宽={before.ContentWidth} 高={before.ContentHeight}"
            + $"；新 X={after.ClientLeft} Y={after.ClientTop} 宽={after.ContentWidth} 高={after.ContentHeight}）";

    private async Task<ObservedUi> RefreshObservationBeforeListDragAsync(string step, CancellationToken token)
    {
        try
        {
            var fresh = await navigator.ObserveFreshAsync($"{step}前取新鲜观察", token);
            if (fresh.Ui.Page == DailyPage.Buildings) return fresh;
        }
        catch (UiStepException refreshError)
        {
            context?.Log($"{step}前取新鲜观察未完成：{refreshError.Message}；改用确认建筑列表后再拖");
        }
        return await navigator.WaitAsync($"{step}前确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);
    }

    private static bool IsAgeOnlyObservationFailure(Exception error)
    {
        var text = error.Message ?? "";
        if (error.InnerException is { Message: { Length: > 0 } inner }
            && !text.Contains(inner, StringComparison.Ordinal))
            text += "；" + inner;
        return text.Contains("观察帧年龄不在 0–1 秒", StringComparison.Ordinal)
            && !text.Contains("窗口客户区几何已变化", StringComparison.Ordinal);
    }

    private static Dictionary<int, ClientPoint> NumberedTargets(ObservedUi page, string prefix) =>
        page.Ui.Targets.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(p => int.Parse(p.Key.AsSpan(prefix.Length)), p => p.Value);

    private async Task<ObservedUi> ClosePileAsync(ObservedUi pile, int number, CancellationToken token)
    {
        var step = $"关闭 NO.{number} 孵化桩";
        if (_collectBlockedByCottage)
        {
            try
            {
                pile = await navigator.WaitAsync("小屋已满后取新鲜孵化页再关闭", token, "close", DailyPage.Hatchery);
            }
            catch (UiStepException waitError)
            {
                context?.Log($"小屋已满跳过已成立，取新鲜帧时出现：{waitError.Message}；不记为孵化未完成，仍尝试关桩");
                pile = navigator.LastObservedUi ?? pile;
            }
        }
        SaveHatcheryShot(pile, number, "close-click", $"发出关闭 NO.{number} 孵化桩点击");
        try
        {
            var buildings = await navigator.TransitionAsync(pile, "close", step, token, "shelf", pages: [DailyPage.Buildings]);
            SaveHatcheryShot(buildings, number, "closed-buildings", $"已确认关闭 NO.{number} 孵化桩并回到建筑管理");
            return buildings;
        }
        catch (UiStepException closeError) when (_collectBlockedByCottage)
        {
            context?.Log($"小屋已满跳过已成立，关桩时出现：{closeError.Message}；不记为孵化未完成，尝试回到建筑列表后继续");
            try
            {
                var resumed = await navigator.TryReturnToHomeWorkAsync(token);
                if (resumed is { Ui.Page: DailyPage.Buildings })
                {
                    SaveHatcheryShot(resumed, number, "closed-buildings", $"小屋已满关桩后已回到建筑管理（NO.{number}）");
                    return resumed;
                }
                if (resumed is { Ui.Page: DailyPage.HomeCenter })
                {
                    var buildings = await navigator.TransitionAsync(resumed, "home-buildings", "小屋已满关桩后重新打开建筑管理", token,
                        "buildings-claim-label", pages: [DailyPage.Buildings]);
                    SaveHatcheryShot(buildings, number, "closed-buildings", $"小屋已满关桩后重新打开建筑管理（NO.{number}）");
                    return buildings;
                }
            }
            catch (UiStepException recoverError)
            {
                throw new UiStepException("小屋已满跳过已成立，关桩后未能回到建筑列表：" + recoverError.Message);
            }
            throw new UiStepException("小屋已满跳过已成立，关桩后未能回到建筑列表：" + closeError.Message);
        }
    }

    private async Task<ObservedUi> ProcessPileAsync(ObservedUi pile, CancellationToken token)
    {
        pile = await CollectCompletedAsync(pile, token);
        if (_collectBlockedByCottage) return pile;
        var skipped = new HashSet<int>();
        Sub("孵化开始");
        while (CanIncubate)
        {
            if (collect && HasCompleted(pile))
            {
                pile = await CollectCompletedAsync(pile, token);
                if (_collectBlockedByCottage) return pile;
                continue;
            }
            var idle = Count(pile, "slot-idle-");
            if (idle == 0) break;
            var egg = NextEgg(pile, skipped);
            if (egg is null)
            {
                if (pile.Ui.Has("egg-list-unreadable") || !RecognizedEggList(pile))
                    throw new UiStepException("有空闲位，未能确认靠前的可用蛋或蛋列表末尾");
                break;
            }
            var index = EggIndex(egg);
            if (pile.Ui.Has("cancel-egg") && SelectedIndex(pile) == index)
            {
                skipped.Add(index);
                continue;
            }
            var start = "start-" + egg;
            var alreadyStartable = pile.Ui.Has(start) || pile.Ui.Has("start") && SelectedIndex(pile) == index;
            if (!alreadyStartable)
            {
                try
                {
                    pile = await navigator.TransitionAsync(pile, egg, "选择靠前的可用奇波蛋", token, allowRetry: false,
                        accept: (current, _) => Task.FromResult(current.Ui.Has("start") || current.Ui.Has("cancel-egg")),
                        pages: [DailyPage.Hatchery]);
                }
                catch (UiStepException)
                {
                    skipped.Add(index);
                    pile = await navigator.WaitAsync("选择后未出现开始或取消，跳过这颗蛋并确认页面", token, "close", DailyPage.Hatchery);
                    continue;
                }
                if (collect && HasCompleted(pile)) continue;
                if (pile.Ui.Has("cancel-egg") && !pile.Ui.Has("start"))
                {
                    skipped.Add(index);
                    continue;
                }
            }
            if (!pile.Ui.Has(start)) start = "start";
            if (!pile.Ui.Has(start))
            {
                skipped.Add(index);
                continue;
            }
            var occupied = Count(pile, "slot-occupied-");
            bool Confirmed(ObservedUi current) => current.Ui.Page == DailyPage.Hatchery && SlotsKnown(current)
                && Count(current, "slot-idle-") == idle - 1 && Count(current, "slot-occupied-") == occupied + 1;
            pile = await navigator.TransitionAsync(pile, start, "开始孵化奇波蛋", token, allowRetry: false,
                accept: (current, _) => Task.FromResult(current.Ui.Page is DailyPage.HatchConfirmation or DailyPage.HatchCardDepleted || Confirmed(current)),
                pages: [DailyPage.Hatchery, DailyPage.HatchConfirmation, DailyPage.HatchCardDepleted]);
            if (pile.Ui.Page == DailyPage.HatchConfirmation)
                pile = await navigator.TransitionAsync(pile, "confirm", "确认本次孵化并检查孵化队列", token, allowRetry: false,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HatchCardDepleted || Confirmed(current)),
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            if (pile.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                return await navigator.TransitionAsync(pile, "confirm-card-cancel", "默认星结卡不足，请自行补充或切换默认星结卡。", token,
                    "close", pages: [DailyPage.Hatchery]);
            }
            skipped.Add(index);
            Started++;
        }
        return pile;
    }

    private void Sub(string name) => context?.SetSubLog(name);

    private void SaveHatcheryShot(ObservedUi page, int pileNumber, string step, string description)
    {
        if (string.IsNullOrWhiteSpace(diagnosticDirectory))
        {
            context?.Log($"{description}：未配置日志目录，未保存诊断截图");
            return;
        }

        var path = DiagnosticScreenshotStore.TrySave(diagnosticDirectory, page.Frame, "hatchery", $"NO-{pileNumber}", step, out var error);
        context?.Log(path is null ? $"{description}：诊断截图保存失败：{error}" : $"{description}：诊断截图 {path}");
    }

    private async Task<ObservedUi> CollectCompletedAsync(ObservedUi pile, CancellationToken token)
    {
        if (collect) Sub("孵化收取");
        _collectBlockedByCottage = false;
        while (collect)
        {
            var readySlots = Count(pile, "slot-ready-");
            var readyEggs = Count(pile, "ready-egg-");
            if (readySlots == 0 && readyEggs == 0) break;
            if (!pile.Ui.Has("finish"))
            {
                var target = First(pile, "ready-egg-") ?? First(pile, "slot-ready-");
                if (target is null) throw new UiStepException("有已完成的孵化，未能确认绿勾蛋或完成槽位");
                pile = await navigator.TransitionAsync(pile, target, "选择孵化完成的奇波蛋", token,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HatchedPet || current.Ui.Has("finish")),
                    allowRetry: false, pages: [DailyPage.Hatchery, DailyPage.HatchedPet]);
            }
            if (pile.Ui.Page == DailyPage.Hatchery)
                pile = await CollectFinishAsync(pile, readySlots, readyEggs, token);
            if (_collectBlockedByCottage) return pile;
            if (pile.Ui.Page == DailyPage.Hatchery)
            {
                Collected++;
                context?.Log("收取后已回到孵化页，按收取成功");
                continue;
            }
            try
            {
                pile = await navigator.TransitionAsync(pile, "pet-close", "关闭奇波展示并确认收取", token,
                    accept: (current, _) => Task.FromResult(SlotsKnown(current) && (readySlots > 0
                        ? Count(current, "slot-ready-") == readySlots - 1
                        : Count(current, "ready-egg-") == readyEggs - 1)),
                    pages: [DailyPage.Hatchery]);
                Collected++;
            }
            catch (UiStepException)
            {
                var afterClose = navigator.LastObservedUi ?? pile;
                if (!CollectReturnedToHatchery(afterClose, readySlots, readyEggs)) throw;
                pile = afterClose;
                Collected++;
                context?.Log("关闭奇波展示后已回到孵化页，按收取成功");
            }
        }
        return pile;
    }

    private async Task<ObservedUi> CollectFinishAsync(ObservedUi pile, int readySlots, int readyEggs, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        const string step = "收取孵化完成的奇波";
        HatcheryRecognizer.BeginFinishWatch();
        try
        {
            try
            {
                pile = await navigator.TransitionAsync(pile, "finish", step, token,
                    allowRetry: false,
                    accept: (current, _) => Task.FromResult(FinishCollectResolved(current, readySlots, readyEggs, started)),
                    timeout: TimeSpan.FromSeconds(10),
                    settle: TimeSpan.Zero,
                    pages: [DailyPage.HatchedPet, DailyPage.Hatchery]);
            }
            catch (UiStepException)
            {
                navigator.ForgetFailedAction(DailyPage.Hatchery, "finish");
                pile = navigator.LastObservedUi ?? pile;
            }

            if (FinishAccepted(pile, readySlots, readyEggs)) return pile;

            // Continuous watch already ran up to 10s and returns as soon as a terminal
            // state is recognized. LastObservedUi may still be Unknown after a mid-watch
            // HatchedPet flash, or the showcase may have landed just after the window.
            // Recheck a fresh frame before throwing; if that is still not success, honor
            // a HatchedPet seen during the wait.
            var midWatchHatched = HatcheryRecognizer.HatchedPetSeenDuringWatch;
            context?.Log($"{step}：持续观察（上限 10 秒）未确认结果，取新鲜帧再判一次");
            try
            {
                pile = await navigator.ObserveFreshAsync($"{step}后复核", token);
            }
            catch (UiStepException)
            {
                pile = navigator.LastObservedUi ?? pile;
            }

            if (FinishAccepted(pile, readySlots, readyEggs)) return pile;
            if (midWatchHatched is { } seen)
            {
                pile = new ObservedUi(seen.Frame, seen.Ui);
                context?.Log($"{step}：等待期内已识别新奇波展示页，按收取成功");
                return pile;
            }
            throw new UiStepException($"{step}：持续观察后仍未确认收取结果或小屋已满（当前页面：{pile.Ui.Page}；识别：{pile.Ui.Diagnostic}）");
        }
        finally
        {
            HatcheryRecognizer.EndFinishWatch();
        }
    }

    private async Task<ObservedUi?> TryResumeAfterCollectUnresolvedAsync(ObservedUi pile, UiStepException error, CancellationToken token)
    {
        if (_rescuingCollect) return null;
        if (!error.Message.Contains("收取孵化完成的奇波", StringComparison.Ordinal)
            && !error.Message.Contains("关闭奇波展示", StringComparison.Ordinal))
            return null;

        ObservedUi current;
        try
        {
            current = await navigator.ObserveFreshAsync("收取未确认后查看是否已出现奇波展示或孵化页", token);
        }
        catch (UiStepException)
        {
            current = navigator.LastObservedUi ?? pile;
        }

        if (current.Ui.Page != DailyPage.HatchedPet) return null;

        context?.Log("收取未当场确认，但已出现奇波展示页，按收取成功并关闭展示后继续处理该桩其余已完成蛋");
        try
        {
            current = await navigator.TransitionAsync(current, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
        }
        catch (UiStepException)
        {
            current = navigator.LastObservedUi ?? current;
            if (current.Ui.Page != DailyPage.Hatchery) return null;
        }

        Collected++;
        if (current.Ui.Page != DailyPage.Hatchery) return current;
        _rescuingCollect = true;
        try
        {
            return await ProcessPileAsync(current, token);
        }
        finally
        {
            _rescuingCollect = false;
        }
    }

    private bool FinishAccepted(ObservedUi pile, int readySlots, int readyEggs)
    {
        if (pile.Ui.Page == DailyPage.HatchedPet) return true;
        if (CollectReturnedToHatchery(pile, readySlots, readyEggs)) return true;
        if (!IsCottageFull(pile, readySlots, readyEggs)) return false;
        CottageFull = true;
        _collectBlockedByCottage = true;
        const string reason = "奇波小屋已满或已上锁，无法领取";
        var how = pile.Ui.Has(HatcheryRecognizer.WarehouseFullToastKey) ? "已识别顶上提示" : "提示已消失，按残留界面判定";
        context?.Log($"{reason}（{how}）；立刻关闭该孵化桩，继续后面的孵化桩和后续步骤，不重复点击完成孵化");
        return true;
    }

    private static bool FinishCollectResolved(ObservedUi current, int readySlots, int readyEggs, long started)
    {
        if (current.Ui.Page == DailyPage.HatchedPet) return true;
        if (current.Ui.Has(HatcheryRecognizer.WarehouseFullToastKey)) return true;
        if (CollectReturnedToHatchery(current, readySlots, readyEggs)) return true;
        return Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(1)
            && IsCottageFull(current, readySlots, readyEggs);
    }

    private static bool CollectReturnedToHatchery(ObservedUi pile, int readySlots, int readyEggs)
    {
        if (pile.Ui.Page != DailyPage.Hatchery || !SlotsKnown(pile)) return false;
        return readySlots > 0
            ? Count(pile, "slot-ready-") < readySlots
            : Count(pile, "ready-egg-") < readyEggs;
    }

    private static bool IsCottageFull(ObservedUi pile, int readySlots, int readyEggs)
    {
        if (pile.Ui.Page != DailyPage.Hatchery) return false;
        if (pile.Ui.Has(HatcheryRecognizer.WarehouseFullToastKey)) return true;
        if (!SlotsKnown(pile)) return false;
        // After clicking 「完成孵化」, a full cottage leaves slots unchanged. The finish
        // button may be missed for a frame; still treat this residual as cottage-full.
        return readySlots > 0
            ? Count(pile, "slot-ready-") == readySlots
            : Count(pile, "ready-egg-") == readyEggs;
    }

    private static bool HasCompleted(ObservedUi pile) => Count(pile, "slot-ready-") > 0 || First(pile, "ready-egg-") is not null;
    private static bool RecognizedEggList(ObservedUi pile) =>
        pile.Ui.Has("egg-list-end") || First(pile, "egg-") is not null || First(pile, "ready-egg-") is not null
        || First(pile, "running-egg-") is not null || First(pile, "queued-egg-") is not null;
    private static string? NextEgg(ObservedUi pile, HashSet<int> skipped) =>
        Numbered(pile, "egg-").Where(item => !skipped.Contains(item.Index)).Select(item => item.Key).FirstOrDefault();
    private static int? SelectedIndex(ObservedUi pile) => Numbered(pile, "selected-egg-").Select(item => (int?)item.Index).FirstOrDefault();
    private static int EggIndex(string key) => int.Parse(key.AsSpan("egg-".Length));
    private static string? First(ObservedUi pile, string prefix) => Numbered(pile, prefix).Select(item => item.Key).FirstOrDefault();
    private static IEnumerable<(int Index, string Key)> Numbered(ObservedUi pile, string prefix) =>
        pile.Ui.Targets.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(key.AsSpan(prefix.Length), out _))
            .Select(key => (Index: int.Parse(key.AsSpan(prefix.Length)), Key: key))
            .OrderBy(item => item.Index);
    private static int Count(ObservedUi page, string prefix) => page.Ui.Targets.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
    private static bool SlotsKnown(ObservedUi page) => page.Ui.Page == DailyPage.Hatchery && Enumerable.Range(0,4).All(row =>
        new[] { "slot-idle-", "slot-ready-", "slot-occupied-" }.Count(key => page.Ui.Has(key + row)) == 1);
}
