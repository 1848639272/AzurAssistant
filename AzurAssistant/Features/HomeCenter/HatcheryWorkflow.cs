using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryWorkflow(UiNavigator navigator, HomeBuildingSession session, bool collect, bool incubate,
    Func<ObservedUi, Task<ObservedUi>>? collectObscuringOutput = null)
{
    public int Piles { get; private set; }
    public int Collected { get; private set; }
    public int Started { get; private set; }
    private bool _cardDepleted;
    private readonly HashSet<int> _processedPiles = [];
    private bool CanIncubate => incubate && !_cardDepleted;

    public async Task<ObservedUi> RunAsync(ObservedUi buildings, CancellationToken token)
    {
        if (!collect && !incubate) return buildings;
        var inspected = new HashSet<int>();
        var seenNumbers = new HashSet<int>();
        var retriedCollection = false;
        var highestSeen = 0;
        int? lastNumberAtBottom = null;
        // The list can reopen at any offset. Shorter passes recover cards clipped at a
        // boundary, or skipped when a drag scrolls farther than the requested distance.
        var detailAttempts = new Dictionary<int, int>();
        // Pass 0 & 1 use non-click identification (cache -> templates -> list OCR);
        // Pass 2 falls back to opening any still-unidentified cards to confirm via detail view.
        for (var pass = 0; pass < 3; pass++)
        {
            var down = pass != 1;
            var distance = pass == 0 ? 255 : 130;
            var stationary = 0;
            var drags = 0;
            var interruptedWithoutMovement = 0;
            var deferred = new HashSet<int>();
            while (true)
            {
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);
                var labels = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                if (labels.Count == 0) throw new UiStepException("未能确认生产建筑编号");
                highestSeen = Math.Max(highestSeen, labels.Keys.Max());
                seenNumbers.UnionWith(labels.Where(p => p.Value.Y + 204 <= 932).Select(p => p.Key));

                var completeNumbers = HomeBuildingSession.VisibleOpenNumbers(buildings).ToArray();
                foreach (var number in completeNumbers)
                {
                    if (inspected.Contains(number) || deferred.Contains(number)) continue;
                    var identity = await session.TryIdentifyVisibleAsync(buildings, number, token);
                    if (identity is null) continue;
                    if (!identity.IsHatchery)
                    {
                        inspected.Add(number);
                        continue;
                    }
                    if (_processedPiles.Contains(number))
                    {
                        inspected.Add(number);
                        continue;
                    }
                    var state = session.ReadCardState(buildings, number);
                    if (!CanIncubate && state == BuildingCardState.Idle)
                    {
                        inspected.Add(number);
                        continue;
                    }
                    (buildings, var confirmed) = await OpenAndProcessPileAsync(buildings, number, state, token);
                    if (confirmed) inspected.Add(number);
                    else deferred.Add(number);
                    if (_cardDepleted && !collect) return buildings;
                    stationary = 0;
                    goto NextObservation;
                }

                if (pass == 2)
                {
                    var unknown = completeNumbers.Where(n => !inspected.Contains(n) && !session.TryGetCached(n, out _)
                        && detailAttempts.GetValueOrDefault(n) < 2).ToArray();
                    if (unknown.Length > 0)
                    {
                        var number = unknown[0];
                        detailAttempts[number] = detailAttempts.GetValueOrDefault(number) + 1;
                        buildings = await ProbeUnknownCardAsync(buildings, number, token);
                        if (session.TryGetCached(number, out _)) inspected.Add(number);
                        if (_cardDepleted && !collect) return buildings;
                        stationary = 0;
                        goto NextObservation;
                    }
                }

                if (stationary >= 2)
                {
                    var unbound = buildings.Ui.Has("building-unbound");
                    if (down) lastNumberAtBottom = unbound ? null : labels.Keys.Max();
                    if (!unbound && lastNumberAtBottom == highestSeen && inspected.Count == highestSeen) return buildings;
                    // A complete card remained unreadable when we reached an edge. Clear new
                    // yield bubbles once before the next pass, retaining confirmed IDs.
                    if (!retriedCollection && collectObscuringOutput != null && pass < 2 && seenNumbers.Any(n => !inspected.Contains(n)))
                    {
                        retriedCollection = true;
                        buildings = await navigator.WaitAsync("复收前重新确认建筑列表", token, "shelf", DailyPage.Buildings);
                        buildings = await collectObscuringOutput(buildings);
                    }
                    break;
                }
                if (++drags > 60) throw new UiStepException("生产建筑列表在限定次数内未到达边界");
                var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                (buildings, var interrupted) = await session.DragBuildingsListAsync(buildings, dragStart, dragEnd,
                    down ? "向下查找孵化桩" : "向上查找孵化桩", token);
                if (!buildings.Ui.Has("shelf"))
                    buildings = await navigator.WaitAsync("确认翻页后的生产建筑编号", token, "shelf", DailyPage.Buildings);
                var after = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                var unchanged = labels.Count == after.Count && labels.All(p => after.TryGetValue(p.Key, out var other)
                    && Math.Abs(p.Value.Y - other.Y) <= 3);
                interruptedWithoutMovement = interrupted && unchanged ? interruptedWithoutMovement + 1 : 0;
                if (interruptedWithoutMovement >= 2)
                    throw new UiStepException("建筑列表连续两次翻页中断且编号未移动");
                stationary = !interrupted && unchanged ? stationary + 1 : 0;
                NextObservation:;
            }
        }
        var missing = Enumerable.Range(1, highestSeen).Where(n => !inspected.Contains(n)).Take(8).ToArray();
        if (missing.Length == 0)
            throw new UiStepException(buildings.Ui.Has("building-unbound")
                ? "复查后仍有可见建筑无法确认编号" : "复查后仍未确认生产建筑列表末尾");
        throw new UiStepException("复查后仍未确认生产建筑：" + string.Join("、", missing.Select(n => $"NO.{n}")));
    }

    private async Task<(ObservedUi List, bool Confirmed)> OpenAndProcessPileAsync(ObservedUi buildings, int number,
        BuildingCardState state, CancellationToken token)
    {
        var key = "building-open:" + number;
        var step = $"复核 NO.{number} 孵化桩";
        // A scan may have spent its entire frame budget reading unrelated names.
        // Recheck only this card, and never retry an opening once input was dispatched.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var previous = buildings;
            try
            {
                buildings = attempt == 0
                    ? await navigator.ObserveFreshAsync(step, token)
                    : await navigator.WaitAsync(step, token, "shelf", DailyPage.Buildings);
            }
            catch (UiStepException) when (attempt == 0)
            {
                navigator.Log($"{step}未能取得新帧，等待建筑列表重新稳定");
                continue;
            }
            if (!previous.Frame.SameClientSurface(buildings.Frame))
                throw new UiStepException($"{step}时游戏窗口或客户区尺寸已变化");
            if (buildings.Ui.Page != DailyPage.Buildings || !buildings.Ui.Has("shelf")
                || !buildings.Ui.Targets.TryGetValue("building-no:" + number, out var label)
                || !buildings.Ui.Targets.TryGetValue(key, out var point)
                || buildings.Frame.DeferIfObscured(label.X - 30, label.Y - 12, 180, 216))
                continue;

            var latest = session.ReadCardState(buildings, number);
            var stable = previous.Frame.SameViewport(buildings.Frame)
                && previous.Ui.Targets.TryGetValue(key, out var old)
                && Math.Abs(old.X - point.X) <= 3 && Math.Abs(old.Y - point.Y) <= 3 && latest == state;
            state = latest;
            if (!stable || state == BuildingCardState.Unknown) continue;
            var identity = await session.ReadVisibleIdentityAsync(buildings, number, token);
            if (identity?.IsHatchery != true || !HomeBuildingSession.IsQualifiedObservationAge(buildings.Frame)) continue;
            if (!CanIncubate && state == BuildingCardState.Idle) return (buildings, true);

            ObservedUi pile;
            try
            {
                pile = await navigator.TransitionAsync(buildings, key, $"打开 NO.{number} 孵化桩", token, "close",
                    allowRetry: false, allowSourceRefresh: false,
                    accept: (current, _) => Task.FromResult(SlotsKnown(current)), pages: [DailyPage.Hatchery]);
            }
            catch (ObservationInvalidatedException) when (!navigator.LastSendClickIssued) { continue; }
            catch (UiStepException) when (!navigator.LastSendClickIssued && navigator.LastSendFrameAge >= TimeSpan.FromSeconds(1))
            {
                continue;
            }
            navigator.ForgetFailedAction(DailyPage.Buildings, key);
            pile = await ProcessPileAsync(pile, token);
            _processedPiles.Add(number);
            Piles++;
            return (await session.CloseFacilityAsync(pile, $"NO.{number} 孵化桩", token), true);
        }
        navigator.Log($"{step}未确认编号、身份、状态或有效位置，保留待检查");
        return (buildings, false);
    }

    private async Task<ObservedUi> ProbeUnknownCardAsync(ObservedUi buildings, int number, CancellationToken token)
    {
        navigator.Log($"列表无法识别 NO.{number}，点开详情页兜底确认");
        var opened = await session.OpenAndIdentifyAsync(number, "未知建筑", token);
        if (opened.Page.Ui.Page == DailyPage.Buildings) return opened.Page;

        if (opened.Page.Ui.Page is DailyPage.Hatchery or DailyPage.HatchedPet || opened.Identity?.IsHatchery == true)
        {
            var pile = opened.Page;
            if (pile.Ui.Page == DailyPage.HatchedPet && pile.Ui.Has("pet-close"))
                pile = await navigator.TransitionAsync(pile, "pet-close", "关闭奇波展示", token, pages: [DailyPage.Hatchery]);
            if (pile.Ui.Page == DailyPage.Hatchery)
            {
                if (!SlotsKnown(pile))
                    pile = await WaitForHatcherySlotsAsync(pile, $"确认 NO.{number} 孵化桩槽位", token);
                var hasReady = Count(pile, "slot-ready-") > 0;
                var hasIdle = Count(pile, "slot-idle-") > 0;
                if (collect && hasReady || CanIncubate && hasIdle)
                {
                    pile = await ProcessPileAsync(pile, token);
                    _processedPiles.Add(number);
                    Piles++;
                }
                else
                {
                    _processedPiles.Add(number);
                    navigator.Log($"NO.{number} 孵化桩当前无需处理，关闭继续");
                }
            }
            return await session.CloseFacilityAsync(pile, $"NO.{number} 孵化桩", token);
        }

        var name = opened.Identity?.Name ?? "未知建筑";
        navigator.Log(opened.Identity is null
            ? $"未确认 NO.{number} 的建筑身份，关闭后保留待检查"
            : $"详情页确认 NO.{number} 为「{name}」，已缓存并关闭");
        return await session.CloseFacilityAsync(opened.Page, $"NO.{number} {name}", token);
    }

    private async Task<ObservedUi> WaitForHatcherySlotsAsync(ObservedUi pile, string step, CancellationToken token)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            pile = await navigator.WaitAsync(step, token, "close", DailyPage.Hatchery);
            if (SlotsKnown(pile)) return pile;
            await Task.Delay(200, token);
        }
        return pile;
    }

    private async Task<ObservedUi> ProcessPileAsync(ObservedUi pile, CancellationToken token)
    {
        while (collect)
        {
            var ready = Count(pile, "slot-ready-");
            if (ready == 0) break;
            if (!pile.Ui.Has("finish"))
            {
                var target = First(pile, "ready-egg-") ?? pile.Ui.Targets.Keys.First(k => k.StartsWith("slot-ready-"));
                pile = await navigator.TransitionAsync(pile, target, "选择孵化完成的奇波蛋", token,
                    accept: (current, _) => Task.FromResult(current.Ui.Page == DailyPage.HatchedPet || current.Ui.Has("finish")),
                    allowRetry: false, pages: [DailyPage.Hatchery, DailyPage.HatchedPet]);
            }
            if (pile.Ui.Page == DailyPage.Hatchery)
                pile = await navigator.TransitionAsync(pile, "finish", "收取孵化完成的奇波", token, "pet-close",
                    allowRetry: false, pages: [DailyPage.HatchedPet]);
            pile = await navigator.TransitionAsync(pile, "pet-close", "关闭奇波展示并确认收取", token,
                accept: (current, _) => Task.FromResult(SlotsKnown(current) && Count(current,"slot-ready-") == ready - 1),
                pages: [DailyPage.Hatchery]);
            Collected++;
        }
        var nextEggIndex = 0;
        while (CanIncubate)
        {
            var idle = Count(pile, "slot-idle-");
            if (idle == 0) break;
            var candidate = FirstEgg(pile, nextEggIndex);
            if (candidate is null)
            {
                if (pile.Ui.Has("egg-list-end") || nextEggIndex > 0) break;
                throw new UiStepException("有空闲孵化位，未能确认靠前的可用蛋或蛋列表末尾");
            }
            var (eggIndex, egg) = candidate.Value;
            var start = "start-" + egg;
            if (!pile.Ui.Has(start))
            {
                pile = await navigator.TransitionAsync(pile, egg, "选择靠前的可用奇波蛋", token,
                    allowRetry: true,
                    accept: (current, _) => Task.FromResult(current.Ui.Has(start) || current.Ui.Has("busy-" + egg)),
                    pages: [DailyPage.Hatchery]);
                if (!pile.Ui.Has(start))
                {
                    nextEggIndex = eggIndex + 1;
                    continue;
                }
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
            Started++;
            nextEggIndex = eggIndex + 1;
        }
        return pile;
    }

    private static string? First(ObservedUi pile, string prefix) => pile.Ui.Targets.Keys.FirstOrDefault(k =>
        k.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(k.AsSpan(prefix.Length), out _));
    private static (int Index, string Key)? FirstEgg(ObservedUi pile, int minIndex)
    {
        int? best = null;
        string? key = null;
        foreach (var candidate in pile.Ui.Targets.Keys)
        {
            if (!candidate.StartsWith("egg-", StringComparison.Ordinal) || !int.TryParse(candidate.AsSpan(4), out var index) || index < minIndex)
                continue;
            if (best is null || index < best) { best = index; key = candidate; }
        }
        return best is int found ? (found, key!) : null;
    }
    private static int Count(ObservedUi page, string prefix) => page.Ui.Targets.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
    private static bool SlotsKnown(ObservedUi page)
    {
        if (page.Ui.Page != DailyPage.Hatchery) return false;
        for (var row = 0; row < 4; row++)
        {
            if (new[] { "slot-idle-", "slot-ready-", "slot-occupied-" }.Count(key => page.Ui.Has(key + row)) == 1) continue;
            page.Frame.DeferIfObscured(286, 550 + row * 99, 143, 92);
            return false;
        }
        return true;
    }
}
