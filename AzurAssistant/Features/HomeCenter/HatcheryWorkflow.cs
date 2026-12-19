using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HatcheryWorkflow(UiNavigator navigator, HomeBuildingSession session, bool collect, bool incubate,
    Func<ObservedUi, Task<ObservedUi>>? collectObscuringOutput = null, HatchEggFilterOptions? eggFilter = null,
    HatcheryEggDetailReader? eggReader = null)
{
    public int Piles { get; private set; }
    public int Collected { get; private set; }
    public int Started { get; private set; }
    /// <summary>W982 词条筛选统计：扫描/通过/孵化/详情失败/跳过分布/结束原因。</summary>
    public int SiftScanned { get; private set; }
    public int SiftPassed { get; private set; }
    public int SiftDetailFailures { get; private set; }
    public string SiftSummary { get; private set; } = "";
    private bool _cardDepleted;
    private readonly HashSet<int> _processedPiles = [];
    private readonly HatchEggFilterOptions _eggFilter = eggFilter ?? HatchEggFilterOptions.Default;
    private readonly HatcheryEggDetailReader? _eggReader = eggReader;
    private string _lastDetailName = "";
    private int _lastSelectedIndex = -1;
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
            pile = await ProcessPileAsync(pile, token, number);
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
                    pile = await ProcessPileAsync(pile, token, number);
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

    private async Task<ObservedUi> ProcessPileAsync(ObservedUi pile, CancellationToken token, int? pileNumber = null)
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
        if (CanIncubate)
            pile = _eggReader is null ? await IncubateLegacyAsync(pile, token) : await SiftAndHatchAsync(pile, pileNumber, token);
        return pile;
    }

    /// <summary>未装配详情读取器时的旧「优先靠前的蛋」逻辑（保留作兜底，正常路径走 SiftAndHatchAsync）。</summary>
    private async Task<ObservedUi> IncubateLegacyAsync(ObservedUi pile, CancellationToken token)
    {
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

    /// <summary>
    /// W982：逐张蛋卡筛选。遍历可见蛋卡（行优先、左→右）→ 点选读右侧详情 → 三类词条逐条判定；
    /// 通过则点「开始孵化」，不通过直接点下一张。四桩共用同一条件；没有合格蛋属正常结束。
    /// </summary>
    private async Task<ObservedUi> SiftAndHatchAsync(ObservedUi pile, int? pileNumber, CancellationToken token)
    {
        var current = pile;
        // 每个桩位重新开始确认：上一个桩的已选卡索引不能用于判断"详情是否变化"。
        _lastDetailName = "";
        _lastSelectedIndex = -1;

        var pileName = pileNumber is int number ? $"NO.{number}" : "孵化桩";

        async Task<HatchPileView> ReadPile(CancellationToken ct)
        {
            current = await navigator.WaitAsync("确认孵化桩界面", ct, "close", DailyPage.Hatchery,
                DailyPage.HatchedPet, DailyPage.HatchConfirmation, DailyPage.HatchCardDepleted);
            if (current.Ui.Page == DailyPage.HatchedPet)
                current = await navigator.TransitionAsync(current, "pet-close", "关闭奇波展示", ct, pages: [DailyPage.Hatchery]);
            if (current.Ui.Page == DailyPage.HatchConfirmation)
                current = await navigator.TransitionAsync(current, "confirm", "确认上一次孵化", ct,
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            if (current.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                current = await navigator.TransitionAsync(current, "confirm-card-cancel",
                    "默认星结卡不足，请自行补充或切换默认星结卡。", ct, "close", pages: [DailyPage.Hatchery]);
                return new HatchPileView(0, 0, [], true, false);
            }
            if (current.Ui.Page != DailyPage.Hatchery)
                throw new UiStepException($"筛选时当前不在孵化桩界面（{current.Ui.Page}）");
            // 进桩时若按钮已是「取消孵化」，说明有残留选中态（且该蛋可能正在孵化）：先清掉再筛选。
            if (current.Ui.Has("cancel-egg"))
                current = await ClearSelectionAsync(current, "进入筛选前发现残留选中态（按钮为取消孵化）", ct);
            if (!SlotsKnown(current))
                current = await WaitForHatcherySlotsAsync(current, "确认孵化桩槽位", ct);
            var (cards, busy) = HatchEggTargetPicker.Select(current.Ui.Targets);
            var idle = Count(current, "slot-idle-");
            var occupied = Count(current, "slot-occupied-");
            if (busy.Count > 0)
                navigator.Log($"{pileName} busy 蛋卡不参与筛选（已在孵化中/已选中）：卡位="
                    + string.Join("、", busy.Select(index => index + 1))
                    + $"；槽位 空闲={idle} 占用={occupied}；候选卡位="
                    + (cards.Count == 0 ? "无" : string.Join("、", cards.Select(card => card.Index + 1))));
            if (cards.Count == 0 && busy.Count == 0)
                navigator.Log($"{pileName} 本屏没有可点选的蛋卡（egg-* 一个都没命中），槽位 空闲={idle} 占用={occupied}");
            return new HatchPileView(idle, occupied, cards, false, cards.Count + busy.Count >= 25);
        }

        async Task<ObservedUi> ClearSelectionAsync(ObservedUi page, string reason, CancellationToken ct)
        {
            if (!page.Ui.Has("cancel-egg")) return page;
            navigator.Log($"{pileName} 清理选中态（{reason}）：点击「取消孵化」");
            try
            {
                return await navigator.TransitionAsync(page, "cancel-egg", "取消当前选中的奇波蛋", ct,
                    allowRetry: false, pages: [DailyPage.Hatchery]);
            }
            catch (UiStepException error)
            {
                navigator.Log($"{pileName} 清理选中态失败（{reason}）：{error.Message}");
                return page;
            }
        }

        async Task<HatchEggPick> SelectAndRead(HatchEggCard card, CancellationToken ct)
        {
            var sameAsLast = card.Index == _lastSelectedIndex;
            var previousName = _lastDetailName;
            HatchEggDetail? stableSameName = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) navigator.ForgetFailedAction(DailyPage.Hatchery, "egg-" + card.Index);
                try
                {
                    current = await navigator.TransitionAsync(current, "egg-" + card.Index,
                        $"选择第 {card.Index + 1} 张奇波蛋", ct, allowRetry: false, pages: [DailyPage.Hatchery]);
                }
                catch (UiStepException error)
                {
                    navigator.Log($"{pileName} 卡位={card.Index} 点选未能确认，准备重试：{error.Message}");
                    continue;
                }
                // 选中后按钮若变成「取消孵化」，说明这张蛋已经在孵化中：按 busy 跳过并清掉选中态。
                if (current.Ui.Has("cancel-egg") || current.Ui.Has($"busy-egg-{card.Index}"))
                {
                    navigator.Log($"{pileName} 卡位={card.Index} 选中后按钮为「取消孵化」/徽章 busy，判定该蛋已在孵化中，"
                        + "清理选中态并跳过");
                    current = await ClearSelectionAsync(current, "该蛋已在孵化中（busy）", ct);
                    return new HatchEggPick(null, "该蛋已在孵化中（busy）");
                }
                string? stable = null;
                for (var poll = 0; poll < 8; poll++)
                {
                    ct.ThrowIfCancellationRequested();
                    var detail = await _eggReader!.ReadAsync(current.Frame, ct);
                    if (detail is { Name.Length: > 0 })
                    {
                        var changed = sameAsLast || detail.Name != previousName;
                        if (detail.Name == stable && changed)
                        {
                            _lastDetailName = detail.Name;
                            _lastSelectedIndex = card.Index;
                            return new HatchEggPick(detail, "");
                        }
                        if (detail.Name == stable && !changed) stableSameName = detail;
                        stable = detail.Name;
                    }
                    if (poll >= 3) await Task.Delay(180, ct);
                    current = await navigator.ObserveFreshAsync("读取奇波蛋详情", ct);
                    if (current.Ui.Page != DailyPage.Hatchery)
                    {
                        return new HatchEggPick(null, "详情读取时离开孵化桩界面");
                    }
                }
            }
            // 蛋名与上一张相同可能只是重名：若金色描边确认该卡已被选中，接受这次稳定读数（不做其它猜测）。
            if (stableSameName is { } fallback && current.Ui.Has($"start-egg-{card.Index}"))
            {
                navigator.Log($"{pileName} 卡位={card.Index} 蛋名与上一张相同，但金色描边确认该卡已选中，按同蛋名接受详情（可能重名）");
                _lastDetailName = fallback.Name;
                _lastSelectedIndex = card.Index;
                return new HatchEggPick(fallback, "");
            }
            navigator.Log($"{pileName} 卡位={card.Index} 点选后详情未刷新（蛋名未变化/不读可），跳过，不盲判");
            current = await ClearSelectionAsync(current, "详情未刷新", ct);
            return new HatchEggPick(null, "详情未刷新");
        }

        async Task<bool> StartHatch(CancellationToken ct)
        {
            var idle = Count(current, "slot-idle-");
            var occupied = Count(current, "slot-occupied-");
            bool Confirmed(ObservedUi page) => page.Ui.Page == DailyPage.Hatchery && SlotsKnown(page)
                && Count(page, "slot-idle-") == idle - 1 && Count(page, "slot-occupied-") == occupied + 1;
            var page = await navigator.TransitionAsync(current, "start", "开始孵化奇波蛋", ct, allowRetry: false,
                accept: (observed, _) => Task.FromResult(observed.Ui.Page is DailyPage.HatchConfirmation
                    or DailyPage.HatchCardDepleted || Confirmed(observed)),
                pages: [DailyPage.Hatchery, DailyPage.HatchConfirmation, DailyPage.HatchCardDepleted]);
            if (page.Ui.Page == DailyPage.HatchConfirmation)
                page = await navigator.TransitionAsync(page, "confirm", "确认本次孵化并检查孵化队列", ct,
                    allowRetry: false,
                    accept: (observed, _) => Task.FromResult(observed.Ui.Page == DailyPage.HatchCardDepleted
                        || Confirmed(observed)),
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            if (page.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                current = await navigator.TransitionAsync(page, "confirm-card-cancel",
                    "默认星结卡不足，请自行补充或切换默认星结卡。", ct, "close", pages: [DailyPage.Hatchery]);
                return false;
            }
            var confirmed = Confirmed(page);
            current = page.Ui.Page == DailyPage.Hatchery
                ? page
                : await navigator.WaitAsync("确认孵化结果", ct, "close", DailyPage.Hatchery);
            if (confirmed) Started++;
            return confirmed;
        }

        async Task<HatchStartResult> StartHatchWithRetryAsync(CancellationToken ct)
        {
            navigator.Log($"{pileName} 开始孵化定位：模板 id={HatchStartRetrier.TemplateId}；"
                + $"单次上限 {HatchStartRetrier.AttemptTimeout.TotalSeconds:0}s，总预算 {HatchStartRetrier.TotalBudget.TotalSeconds:0}s；"
                + $"当帧元素=[{string.Join("、", current.Ui.Targets.Keys)}]；存在取消孵化={current.Ui.Has("cancel-egg")}");
            var retrier = new HatchStartRetrier(RelocateStartAsync, ClickStartAsync,
                navigator.Log, ct2 => Task.Delay(TimeSpan.FromMilliseconds(500), ct2));

            async Task<ObservedUi?> RelocateStartAsync(CancellationToken inner)
            {
                navigator.ForgetFailedAction(DailyPage.Hatchery, "start");
                try
                {
                    return await navigator.WaitAsync("点击开始孵化前取新帧并重新定位按钮", inner, "start", DailyPage.Hatchery);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new UiStepException($"「开始孵化」id={HatchStartRetrier.TemplateId} 在本帧未识别（等待超时）；"
                        + $"当前元素=[{string.Join("、", current.Ui.Targets.Keys)}]；存在取消孵化={current.Ui.Has("cancel-egg")}");
                }
            }

            async Task<HatchStartResult> ClickStartAsync(ObservedUi fresh, CancellationToken inner)
            {
                if (fresh.Ui.Page != DailyPage.Hatchery)
                    return new HatchStartResult(false, "开始孵化按钮未识别", false);
                if (fresh.Ui.Has("cancel-egg"))
                    return new HatchStartResult(false, "按钮为取消孵化（该蛋已在孵化中/busy）", false);
                current = fresh;
                var depletedBefore = _cardDepleted;
                var started = await StartHatch(inner);
                if (started) return new HatchStartResult(true, "", false);
                if (_cardDepleted && !depletedBefore) return new HatchStartResult(false, "星结卡不足", true);
                if (_cardDepleted) return new HatchStartResult(false, "星结卡不足", true);
                return new HatchStartResult(false, "开始孵化未确认（队列未变化）", false);
            }

            var outcome = await retrier.RunAsync(ct);
            if (!outcome.Started && !outcome.StageEnded)
            {
                // 任何跳过分支都先清掉选中态，避免残留选中影响后续蛋的判定。
                current = await ClearSelectionAsync(current, "本张蛋开始孵化失败", ct);
            }
            return outcome;
        }

        var engine = new HatchSiftEngine(_eggFilter,
            new HatchSiftIo(ReadPile, SelectAndRead, StartHatchWithRetryAsync, navigator.Log),
            pileName);
        await engine.RunAsync(token);
        SiftScanned += engine.Scanned;
        SiftPassed += engine.Passed;
        SiftDetailFailures += engine.DetailFailures;
        SiftSummary = $"扫描 {engine.Scanned}，通过 {engine.Passed}，孵化 {engine.Hatched}，"
            + $"详情失败 {engine.DetailFailures}，跳过={engine.DescribeSkips()}，结束={engine.EndReason}";
        navigator.Log("孵化词条筛选汇总：" + SiftSummary);
        return current;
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
