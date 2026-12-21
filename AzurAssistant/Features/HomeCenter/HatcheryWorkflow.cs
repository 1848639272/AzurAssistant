using System.Diagnostics;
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
    /// <summary>W982 词条筛选统计：扫描/通过/孵化/详情失败/跳过分布/结束原因（跨桩累计）。</summary>
    public int SiftScanned { get; private set; }
    public int SiftPassed { get; private set; }
    public int SiftHatched { get; private set; }
    public int SiftDetailFailures { get; private set; }
    public int SiftPrefixSkipped { get; private set; }
    public int SiftBusyCards { get; private set; }
    public string SiftSummary { get; private set; } = "";
    private bool _cardDepleted;
    private readonly HashSet<int> _processedPiles = [];
    private readonly HatchEggFilterOptions _eggFilter = eggFilter ?? HatchEggFilterOptions.Default;
    private readonly HatcheryEggDetailReader? _eggReader = eggReader;
    /// <summary>W990：本次日常运行内的选蛋起点记忆（S = 不符跳过数 + 已并入脚本孵化数；k；B）；不落盘，一轮日常一个实例。</summary>
    private readonly HatchRunState _hatchRun = new();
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
        var pollDelay = HatchSiftDecisions.PollDelay;

        static string Elements(ObservedUi page) => page.Ui.Targets.Count == 0
            ? "无"
            : string.Join("、", page.Ui.Targets.Keys);

        // 页面变成 Unknown（例如弹窗）：按 ESC 取消弹窗并重新取帧，最多 2 次；仍恢复不了就明确报错停止孵化阶段。
        async Task<ObservedUi> DismissUnknownAsync(ObservedUi page, string where, CancellationToken ct)
        {
            navigator.Log($"{pileName} {where}：页面为 Unknown（识别：{page.Ui.Diagnostic}），按 ESC 关闭弹窗后重新取帧");
            for (var round = 0; round < 2 && page.Ui.Page == DailyPage.Unknown; round++)
            {
                navigator.ForgetFailedAction(page.Ui.Page, null);
                try
                {
                    page = await navigator.TransitionAsync(page, null, "按 ESC 关闭异常弹窗", ct,
                        timeout: HatchSiftDecisions.UnknownRecoverTimeout,
                        pages: [DailyPage.Hatchery, DailyPage.Unknown]);
                }
                catch (UiStepException error)
                {
                    navigator.Log($"{pileName} {where}：按 ESC 未确认关闭：{error.Message}");
                }
                try { page = await navigator.ObserveFreshAsync("恢复后重新取帧", ct); }
                catch (UiStepException error)
                {
                    navigator.Log($"{pileName} {where}：恢复后取帧失败：{error.Message}");
                    break;
                }
            }
            if (page.Ui.Page == DailyPage.Unknown)
                throw new HatchStageFatalException(
                    $"{pileName} 孵化桩页面异常（Unknown 无法自动恢复；识别：{page.Ui.Diagnostic}），停止孵化阶段，避免误操作");
            navigator.Log($"{pileName} {where}：已从 Unknown 恢复为 {page.Ui.Page}");
            return page;
        }

        // 取一张新鲜帧；若页面是 Unknown 先尝试 ESC 恢复；仍非孵化桩页面时交给调用方判断或直接致命报错。
        async Task<ObservedUi> FreshPageAsync(string where, CancellationToken ct)
        {
            ObservedUi page;
            try { page = await navigator.ObserveFreshAsync(where, ct); }
            catch (UiStepException error)
            {
                throw new HatchStageFatalException($"{pileName} {where}：取新鲜帧失败（{error.Message}），停止孵化阶段");
            }
            if (page.Ui.Page == DailyPage.Unknown)
                page = await DismissUnknownAsync(page, where, ct);
            return page;
        }

        async Task<HatchPileView> ReadPile(CancellationToken ct)
        {
            current = await FreshPageAsync("确认孵化桩界面", ct);
            if (current.Ui.Page == DailyPage.HatchedPet)
                current = await navigator.TransitionAsync(current, "pet-close", "关闭奇波展示", ct, pages: [DailyPage.Hatchery]);
            else if (current.Ui.Page == DailyPage.HatchConfirmation)
                current = await navigator.TransitionAsync(current, "confirm", "确认上一次孵化", ct,
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            else if (current.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                current = await navigator.TransitionAsync(current, "confirm-card-cancel",
                    "默认星结卡不足，请自行补充或切换默认星结卡。", ct, "close", pages: [DailyPage.Hatchery]);
                return new HatchPileView(0, 0, [], true, false);
            }
            if (current.Ui.Page != DailyPage.Hatchery)
                throw new HatchStageFatalException(
                    $"{pileName} 孵化桩页面异常（当前页面：{current.Ui.Page}；识别：{current.Ui.Diagnostic}），停止孵化阶段");
            if (current.Ui.Has("cancel-egg"))
                navigator.Log($"{pileName} 进入筛选时按钮为「取消孵化」：有一张蛋已被选中且在孵化中（busy）；"
                    + "不点击取消孵化、保留该选中态，直接按 busy 跳过它，用其余蛋卡做候选");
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

        // W1034：只读当前选中后已显示详情帧上的蛋名（不点选、不额外取帧/等待、不改末次详情状态），供前缀/busy 跳过日志使用。
        async Task<string?> ReadSelectedName(FrameSnapshot frame, CancellationToken inner)
            => _eggReader is null ? null : await _eggReader.ReadNameAsync(frame, inner);

        // W989：只点选并判定「取消孵化(busy) / 开始孵化(非 busy)」，不读词条详情；非 busy 时返回按需读取词条详情的闭包。
        // W1034：两类探测都附带 ReadName 闭包（仅读选中后已显示详情帧的蛋名，供跳过日志使用），不改变点选/判定流程。
        async Task<HatchEggProbe> Probe(HatchEggCard card, CancellationToken ct)
        {
            var sameAsLast = card.Index == _lastSelectedIndex;
            var previousName = _lastDetailName;
            HatchEggProbe? probed = null;
            // 每次尝试前强制取新帧：绝不复用上一张蛋的旧帧去点选/判定（帧过期就重新观察）。
            await HatchSiftDecisions.AttemptWithFreshFrameAsync(
                async inner =>
                {
                    var page = await FreshPageAsync($"点选第 {card.Index + 1} 张蛋前取新帧", inner);
                    if (page.Ui.Page != DailyPage.Hatchery)
                        throw new HatchStageFatalException(
                            $"{pileName} 点选前页面异常（{page.Ui.Page}；识别：{page.Ui.Diagnostic}），停止孵化阶段");
                    return page;
                },
                async (fresh, inner) =>
                {
                    navigator.ForgetFailedAction(DailyPage.Hatchery, "egg-" + card.Index);
                    current = await navigator.TransitionAsync(fresh, "egg-" + card.Index,
                        $"选择第 {card.Index + 1} 张奇波蛋", inner, allowRetry: false, timeout: TimeSpan.FromSeconds(3),
                        pages: [DailyPage.Hatchery]);
                    // 选中后按钮若变成「取消孵化」，说明这张蛋已经在孵化中：按 busy 处理。
                    // 严禁点击「取消孵化」（会真的取消一个正在孵的蛋并弹确认框）；保留选中态，点下一张蛋卡会自然切换。
                    if (current.Ui.Has("cancel-egg") || current.Ui.Has($"busy-egg-{card.Index}"))
                    {
                        navigator.Log($"{pileName} 卡位={card.Index} 选中后按钮为「取消孵化」/徽章 busy：该蛋已在孵化中；"
                            + "不点取消孵化、保留选中态，按 busy 跳过该蛋（仅读已显示详情蛋名）");
                        var selectedFrame = current.Frame;
                        probed = new HatchEggProbe(true, "该蛋已在孵化中（busy）", null,
                            inner2 => ReadSelectedName(selectedFrame, inner2));
                        return true;
                    }
                    if (current.Ui.Has("start") || current.Ui.Has($"start-egg-{card.Index}"))
                    {
                        var selectedFrame = current.Frame;
                        probed = new HatchEggProbe(false, "", inner2 => ReadDetail(card, sameAsLast, previousName, inner2),
                            inner2 => ReadSelectedName(selectedFrame, inner2));
                        return true;
                    }
                    throw new UiStepException("选中后未出现「开始孵化」或「取消孵化」按钮，无法判定该蛋状态");
                },
                ct, navigator.Log);
            if (probed is not null) return probed;
            navigator.Log($"{pileName} 卡位={card.Index} 点选后未确认按钮状态（非 busy 卡以开始孵化/取消孵化按钮为准），不盲判，下轮原地重试");
            navigator.ForgetFailedActions(DailyPage.Hatchery);
            return new HatchEggProbe(null, "点选后按钮状态未确认", null);
        }

        async Task<HatchEggPick> ReadDetail(HatchEggCard card, bool sameAsLast, string previousName, CancellationToken inner)
        {
            HatchEggDetail? stableSameName = null;
            // 详情轮询：每轮真实等待 200ms、总时长 ≤2s，每次读之前重新取新帧。
            var pollStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            string? stable = null;
            while (System.Diagnostics.Stopwatch.GetElapsedTime(pollStarted) < HatchSiftDecisions.CardBudget)
            {
                inner.ThrowIfCancellationRequested();
                var detail = await _eggReader!.ReadAsync(current.Frame, inner);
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
                await Task.Delay(pollDelay, inner);
                current = await navigator.ObserveFreshAsync("读取奇波蛋详情", inner);
                if (current.Ui.Page == DailyPage.Unknown)
                    current = await DismissUnknownAsync(current, "读取详情", inner);
                if (current.Ui.Page != DailyPage.Hatchery)
                    return new HatchEggPick(null, "详情读取时离开孵化桩界面");
            }
            // 蛋名与上一张相同可能只是重名：若金色描边确认该卡已被选中，接受这次稳定读数（不做其它猜测）。
            if (stableSameName is { } fallback && current.Ui.Has($"start-egg-{card.Index}"))
            {
                navigator.Log($"{pileName} 卡位={card.Index} 蛋名与上一张相同，但金色描边确认该卡已选中，按同蛋名接受详情（可能重名）");
                _lastDetailName = fallback.Name;
                _lastSelectedIndex = card.Index;
                return new HatchEggPick(fallback, "");
            }
            navigator.Log($"{pileName} 卡位={card.Index} 取新帧点选后详情未刷新（每次轮询间隔 {pollDelay.TotalMilliseconds:0}ms、"
                + $"≤{HatchSiftDecisions.CardBudget.TotalSeconds:0}s），不盲判；不点「取消孵化」，保留选中态");
            navigator.ForgetFailedActions(DailyPage.Hatchery);
            return new HatchEggPick(null, "详情未刷新");
        }

        async Task<bool> StartHatch(CancellationToken ct)
        {
            var idle = Count(current, "slot-idle-");
            var occupied = Count(current, "slot-occupied-");
            bool Confirmed(ObservedUi page) => page.Ui.Page == DailyPage.Hatchery && SlotsKnown(page)
                && Count(page, "slot-idle-") == idle - 1 && Count(page, "slot-occupied-") == occupied + 1;
            navigator.ForgetFailedAction(DailyPage.Hatchery, "start");
            var page = await navigator.TransitionAsync(current, "start", "开始孵化奇波蛋", ct, allowRetry: false,
                accept: (observed, _) => Task.FromResult(observed.Ui.Page is DailyPage.HatchConfirmation
                    or DailyPage.HatchCardDepleted || Confirmed(observed)),
                pages: [DailyPage.Hatchery, DailyPage.HatchConfirmation, DailyPage.HatchCardDepleted]);
            if (page.Ui.Page == DailyPage.HatchConfirmation)
            {
                navigator.ForgetFailedAction(DailyPage.Hatchery, "confirm");
                page = await navigator.TransitionAsync(page, "confirm", "确认本次孵化并检查孵化队列", ct,
                    allowRetry: false,
                    accept: (observed, _) => Task.FromResult(observed.Ui.Page == DailyPage.HatchCardDepleted
                        || Confirmed(observed)),
                    pages: [DailyPage.Hatchery, DailyPage.HatchCardDepleted]);
            }
            if (page.Ui.Page == DailyPage.HatchCardDepleted)
            {
                _cardDepleted = true;
                current = await navigator.TransitionAsync(page, "confirm-card-cancel",
                    "默认星结卡不足，请自行补充或切换默认星结卡。", ct, "close", pages: [DailyPage.Hatchery]);
                return false;
            }
            var confirmed = Confirmed(page);
            current = page;
            if (current.Ui.Page != DailyPage.Hatchery || !confirmed)
            {
                // 页面可能是 Unknown/弹窗/未变化：重新取帧确认，不让陈旧 current 拖坏后续点选。
                try
                {
                    var fresh = await navigator.ObserveFreshAsync("确认孵化结果后取新帧", ct);
                    if (fresh.Ui.Page == DailyPage.Unknown)
                        fresh = await DismissUnknownAsync(fresh, "确认孵化结果", ct);
                    current = fresh;
                }
                catch (UiStepException error)
                {
                    navigator.Log($"{pileName} 孵化结果确认后取新帧失败：{error.Message}");
                }
            }
            if (confirmed) Started++;
            return confirmed;
        }

        async Task<HatchStartResult> StartHatchWithRetryAsync(CancellationToken ct)
        {
            navigator.Log($"{pileName} 开始孵化定位：模板 id={HatchStartRetrier.TemplateId}；"
                + $"单次上限 {HatchStartRetrier.AttemptTimeout.TotalSeconds:0}s，总预算 {HatchStartRetrier.TotalBudget.TotalSeconds:0}s；"
                + $"当帧元素=[{Elements(current)}]；存在取消孵化={current.Ui.Has("cancel-egg")}");
            var retrier = new HatchStartRetrier(RelocateStartAsync, ClickStartAsync,
                navigator.Log, ct2 => Task.Delay(TimeSpan.FromMilliseconds(500), ct2));

            async Task<ObservedUi?> RelocateStartAsync(CancellationToken inner)
            {
                var locateStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                ObservedUi? last = null;
                while (System.Diagnostics.Stopwatch.GetElapsedTime(locateStarted) < HatchStartRetrier.AttemptTimeout)
                {
                    inner.ThrowIfCancellationRequested();
                    try
                    {
                        last = await navigator.ObserveFreshAsync("定位「开始孵化」取新帧", inner, TimeSpan.FromMilliseconds(900));
                    }
                    catch (UiStepException error)
                    {
                        navigator.Log($"{pileName} 定位「开始孵化」取新帧失败：{error.Message}");
                        await Task.Delay(pollDelay, inner);
                        continue;
                    }
                    if (last.Ui.Page == DailyPage.Unknown)
                    {
                        last = await DismissUnknownAsync(last, "定位「开始孵化」", inner);
                        continue;
                    }
                    // 口径：新鲜帧里页面=Hatchery 且命中 id=start（即使同帧还有 start-egg-4）就直接用它，
                    // 不再等整页目标集合 500ms 稳定（旧 WaitAsync 的整页稳定判定会因徽章/描边抖动而不命中）。
                    if (HatchSiftDecisions.StartReady(last)) return last;
                    if (last.Ui.Page == DailyPage.Hatchery && HatchSiftDecisions.IsBusyButton(last))
                        return last; // 交 ClickStartAsync 给出「按钮为取消孵化」跳过原因
                    await Task.Delay(pollDelay, inner);
                }
                navigator.Log($"{pileName} 3 秒内未取到带「开始孵化」(id=start) 的新鲜帧：最后页面={last?.Ui.Page}；"
                    + $"start 命中={last?.Ui.Has("start")}；元素=[{(last is null ? "无" : Elements(last))}]；诊断={last?.Ui.Diagnostic}");
                return null;
            }

            async Task<HatchStartResult> ClickStartAsync(ObservedUi fresh, CancellationToken inner)
            {
                if (fresh.Ui.Page != DailyPage.Hatchery)
                    return new HatchStartResult(false, "开始孵化按钮未识别", false);
                if (fresh.Ui.Has("cancel-egg"))
                    return new HatchStartResult(false, "按钮为取消孵化（该蛋已在孵化中/busy）", false);
                current = fresh;
                var started = await StartHatch(inner);
                if (started) return new HatchStartResult(true, "", false);
                if (_cardDepleted) return new HatchStartResult(false, "星结卡不足", true);
                return new HatchStartResult(false, "开始孵化未确认（队列未变化）", false);
            }

            var outcome = await retrier.RunAsync(ct);
            if (!outcome.Started && !outcome.StageEnded)
            {
                // 不点「取消孵化」（会真的取消正在孵化的蛋）；重新取新帧并清掉失败动作锁，避免后续点选被「此前操作未完成」封死。
                navigator.ForgetFailedActions(DailyPage.Hatchery);
                try
                {
                    var fresh = await navigator.ObserveFreshAsync("开始孵化失败后取新帧", ct);
                    if (fresh.Ui.Page == DailyPage.Unknown)
                        fresh = await DismissUnknownAsync(fresh, "开始孵化失败后", ct);
                    current = fresh;
                }
                catch (UiStepException error)
                {
                    navigator.Log($"{pileName} 开始孵化失败后取新帧失败：{error.Message}");
                }
            }
            return outcome;
        }

        var engine = new HatchSiftEngine(_eggFilter,
            new HatchSiftIo(ReadPile,
                (_, _) => Task.FromException<HatchEggPick>(new InvalidOperationException("已提供 Probe，不应调用 SelectAndRead")),
                StartHatchWithRetryAsync, navigator.Log, Probe),
            pileName, _hatchRun, pileNumber);
        await engine.RunAsync(token);
        SiftScanned += engine.Scanned;
        SiftPassed += engine.Passed;
        SiftHatched += engine.Hatched;
        SiftDetailFailures += engine.DetailFailures;
        SiftPrefixSkipped += engine.PrefixSkipped;
        SiftBusyCards += engine.BusySkipped;
        SiftSummary = $"扫描 {SiftScanned}，通过 {SiftPassed}，孵化 {SiftHatched}，详情失败 {SiftDetailFailures}，"
            + $"不符跳过 {_hatchRun.MismatchSkipped}，脚本孵化 {_hatchRun.ScriptHatched}，S 终值 {_hatchRun.GlobalSkipped}，"
            + $"busy 卡 {SiftBusyCards}，已跳过前缀跳过 {SiftPrefixSkipped}，"
            + $"跳过={engine.DescribeSkips()}，结束（末桩）={engine.EndReason}";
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
