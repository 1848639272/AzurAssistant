using System.Numerics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

// A cloud reconnect can rebuild the page session while the game still owns the last request.
internal sealed class BackgroundMillTask(IDailyUiRecognizer recognizer, IBuildingCardReader buildingReader,
    PpOcrReader? ocr, DailyUiTiming timing, CombatMenuRecovery? combat, BackgroundMillOptions options,
    IMillReader? millReader = null) : IGameTask
{
    public string Id => "background-mill";
    public string Name => "自动磨坊";
    private readonly MillProgress _progress = new();

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (MillLayout.Validate(options.Recipes, options.PollIntervalSeconds) is { } error)
            return new(false, error);
        var navigator = new UiNavigator(context, recognizer, timing, combat);
        var session = new HomeBuildingSession(navigator, buildingReader, ocr, context);
        var reader = millReader ?? new MillReader(ocr ?? throw new InvalidOperationException("自动磨坊需要 OCR 识别器。"));
        var cycle = new MillSession(context, navigator, session, recognizer, reader, timing, _progress);
        try { return await cycle.RunAsync(options, token); }
        catch (UiStepException ex) { return new(false, $"自动磨坊未完成：{ex.Message}"); }
    }
}

internal sealed class MillProgress
{
    public MillAction? Pending;
    public int Claims;
    public int Batches;
}

internal sealed record MillAction(MillQueue Before, string? Recipe, int ClaimSlot = -1);

internal readonly record struct MillQueue(int Idle, int Done)
{
    public int Free => BitOperations.PopCount((uint)Idle);
    public static MillQueue Read(ObservedUi page)
    {
        int idle = 0, done = 0;
        for (var i = 0; i < HomeCraftCatalog.QueueSlots; i++)
        {
            if (page.Ui.Has($"idle-{i}")) idle |= 1 << i;
            if (page.Ui.Has($"done-{i}")) done |= 1 << i;
        }
        if ((idle & done) != 0) throw new UiStepException("磨坊队列状态冲突。");
        return new(idle, done);
    }
}

internal sealed partial class MillSession(TaskContext context, UiNavigator navigator, HomeBuildingSession session,
    IDailyUiRecognizer recognizer, IMillReader reader, DailyUiTiming timing, MillProgress progress)
{
    public async Task<TaskResult> RunAsync(BackgroundMillOptions options, CancellationToken token)
    {
        var recipes = MillLayout.NormalizeRecipes(options.Recipes);
        var exhausted = new HashSet<string>(StringComparer.Ordinal);
        var pollDelay = TimeSpan.FromSeconds(options.PollIntervalSeconds);
        context.Log($"自动磨坊已启动：配方={string.Join("、", recipes)}，检查间隔 {options.PollIntervalSeconds} 秒");
        var interruptions = 0;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            try
            {
                if (progress.Pending is not null)
                {
                    await EnsureMillOpenAsync(token);
                    await ConfirmActionAsync(token);
                }
                var production = await EnsureMillOpenAsync(token);
                var queue = MillQueue.Read(production);
                if (queue.Done != 0)
                {
                    var slot = BitOperations.TrailingZeroCount((uint)queue.Done);
                    await ClickAsync(production, production.Ui.Targets[$"done-{slot}"], "领取磨坊完成的产物", token,
                        QueueRegions, new(queue, null, slot));
                    await ConfirmActionAsync(token);
                    interruptions = 0;
                    continue;
                }
                if (queue.Free > 0 && recipes.FirstOrDefault(r => !exhausted.Contains(r)) is { } recipe)
                {
                    var result = await FillOneAsync(production, recipe, token);
                    if (result == FillResult.Insufficient)
                    {
                        exhausted.Add(recipe);
                        context.Log($"「{recipe}」五个品级的库存均不足一份，检查下一配方");
                    }
                    interruptions = 0;
                    continue;
                }
                if (exhausted.Count == recipes.Count && queue.Free == HomeCraftCatalog.QueueSlots)
                {
                    var message = $"自动磨坊完成，已领取 {progress.Claims} 次，提交 {progress.Batches} 批。选中配方均不足一份，队列已空。";
                    context.Log(message);
                    return new(true, message);
                }
                var state = exhausted.Count == recipes.Count ? "原料不足，等待剩余队列完成"
                    : await QueueStatusAsync(production, token);
                context.Log($"{state}，已领取 {progress.Claims} 次，已提交 {progress.Batches} 批，{options.PollIntervalSeconds} 秒后复查");
                interruptions = 0;
                await context.Execution.DelayAsync(pollDelay, token);
            }
            catch (ObservationInvalidatedException) when (++interruptions <= 3)
            {
                context.Log("磨坊操作前画面变化，重新核对当前设施、配方和队列");
            }
        }
    }

    private async Task<string> QueueStatusAsync(ObservedUi page, CancellationToken token)
    {
        for (var slot = 0; slot < HomeCraftCatalog.QueueSlots; slot++)
        {
            if (!await reader.RunningAsync(page.Frame, slot, token))
                return "没有识别到空闲槽，部分槽位状态不明，暂不操作";
        }
        return "生产队列已满";
    }

    // No action can be repeated based on a timeout, a vanished label or a transient popup.
    private async Task ConfirmActionAsync(CancellationToken token)
    {
        var action = progress.Pending!;
        var claim = action.Recipe is null;
        for (var phase = 0; phase < 2; phase++)
        {
            if (phase == 1) context.Log("队列未及时响应，重新取帧核实上次操作，不重复点击");
            var until = context.Execution.Elapsed + timing.StepTimeout;
            int confirmations = 0;
            MillQueue? previous = null;
            while (context.Execution.Elapsed < until)
            {
                ObservedUi page;
                try
                {
                    page = await navigator.WaitAsync("核对磨坊操作结果", token, null, DailyPage.HomeProduction,
                        DailyPage.HomeReward, DailyPage.HomeLevelUp);
                }
                catch (UiStepException) { break; }
                if (page.Ui.Page != DailyPage.HomeProduction)
                {
                    var level = page.Ui.Page == DailyPage.HomeLevelUp;
                    await navigator.TransitionAsync(page, level ? "home-level-title" : "home-reward-close",
                        level ? "关闭家园等级提升" : "关闭收获弹窗", token, offsetY: level ? 480 : 0,
                        allowRetry: false, pages: [DailyPage.HomeReward, DailyPage.HomeLevelUp, DailyPage.HomeProduction]);
                    confirmations = 0;
                    continue;
                }
                if (await reader.TitleAsync(session, page, token) != MillLayout.MillBuildingName)
                {
                    confirmations = 0;
                    continue;
                }
                var now = MillQueue.Read(page);
                var filled = action.Before.Idle & ~now.Idle;
                var confirmed = claim
                    ? now.Free > action.Before.Free && (action.Before.Idle & ~now.Idle) == 0
                        && ((now.Done & (1 << action.ClaimSlot)) == 0
                        || BitOperations.PopCount((uint)now.Done) < BitOperations.PopCount((uint)action.Before.Done))
                    : BitOperations.PopCount((uint)filled) == 1 && now.Free == action.Before.Free - 1
                        && ((now.Done & filled) != 0 ||
                            await reader.RunningAsync(page.Frame, BitOperations.TrailingZeroCount((uint)filled), token));
                if (previous != now) confirmations = 0;
                previous = now;
                if (!confirmed || !context.Execution.IsObservationCurrent(page.Frame)) confirmations = 0;
                else if (++confirmations >= 2)
                {
                    if (claim) progress.Claims++;
                    else progress.Batches++;
                    progress.Pending = null;
                    context.Log($"已确认{(claim ? "领取" : "生产「" + action.Recipe + "」")}，空闲槽 {now.Free}/{HomeCraftCatalog.QueueSlots}");
                    return;
                }
                await context.Execution.DelayAsync(timing.PollInterval, token);
            }
        }
        throw new UiStepException($"{(claim ? "领取" : "生产「" + action.Recipe + "」")}结果仍不明确，已停止，请核对磨坊队列。");
    }

    private async Task<ObservedUi> EnsureMillOpenAsync(
        CancellationToken token)
    {
        for (var step = 0; step < 12; step++)
        {
            token.ThrowIfCancellationRequested();
            var current = await navigator.WaitAsync("确认当前所在界面以进入磨坊", token, null,
                DailyPage.HomeProduction, DailyPage.Buildings, DailyPage.HomeCenter,
                DailyPage.Menu, DailyPage.World, DailyPage.HomeReward, DailyPage.HomeLevelUp, DailyPage.Unknown);

            switch (current.Ui.Page)
            {
                case DailyPage.HomeLevelUp:
                    await navigator.DismissHomeLevelUpAsync(current, token,
                        DailyPage.HomeProduction, DailyPage.HomeReward, DailyPage.Buildings, DailyPage.HomeCenter);
                    continue;
                case DailyPage.HomeReward:
                    await navigator.TransitionAsync(current, "home-reward-close", "关闭制作收获弹窗", token,
                        pages: [DailyPage.HomeProduction, DailyPage.HomeLevelUp, DailyPage.Buildings]);
                    continue;
                case DailyPage.HomeProduction:
                {
                    var title = await reader.TitleAsync(session, current, token);
                    if (string.IsNullOrEmpty(title)) continue;
                    if (HomeCraftCatalog.CanonicalName(title) == MillLayout.MillBuildingName)
                        return current;
                    context.Log($"当前打开的是「{title}」，关闭后前往磨坊");
                    await session.CloseFacilityAsync(current, title, token);
                    continue;
                }
                case DailyPage.Buildings:
                    return await OpenMillFromBuildingsAsync(current, token);
                case DailyPage.HomeCenter:
                    await navigator.TransitionAsync(current, "home-buildings", "打开建筑管理", token,
                        "buildings-claim-label", pages: [DailyPage.Buildings]);
                    continue;
                case DailyPage.Menu:
                case DailyPage.World:
                    await navigator.EnterFromMenuAsync("menu-home", "进入家园中枢", token,
                        "home-buildings", pages: [DailyPage.HomeCenter]);
                    continue;
                default:
                    if (await reader.PopupAsync(current.Frame, token) is not null)
                    {
                        await ClickAsync(current, MillLayout.StarPopupClosePoint, "关闭残留的原料品级弹窗", token, PopupRegions);
                        continue;
                    }
                    if (progress.Pending is not null) continue;
                    var recovered = await new MenuRecovery(recognizer, timing with { StepTimeout = TimeSpan.FromSeconds(5) })
                        .EnsureAsync(context, token, acceptHomeCenter: true);
                    if (!recovered.Success) throw new UiStepException(recovered.Message);
                    continue;
            }
        }
        throw new UiStepException("未能在限定步骤内进入磨坊界面。");
    }

    private async Task<ObservedUi> OpenMillFromBuildingsAsync(
        ObservedUi buildings, CancellationToken token)
    {
        var probedUnnamed = new HashSet<int>();
        foreach (var probeUnnamed in new[] { false, true })
        {
            var preferUp = ShouldStartUpward(buildings, session);
            for (var pass = 0; pass < 2; pass++)
            {
                var down = preferUp ? pass == 1 : pass == 0;
                var distance = pass == 0 ? 255 : 130;
                var triedNamed = new HashSet<int>();
                var stationary = 0;
                var drags = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!buildings.Ui.Has("shelf"))
                        buildings = await navigator.WaitAsync("确认生产建筑列表已显示", token, "shelf", DailyPage.Buildings);

                    int? candidate = null;
                    string? intended = null;
                    foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
                    {
                        if (triedNamed.Contains(number)) continue;
                        var identity = await session.TryIdentifyVisibleAsync(buildings, number, token);
                        if (identity is null || identity.IsHatchery) continue;
                        if (HomeCraftCatalog.CanonicalName(identity.Name) == MillLayout.MillBuildingName)
                        {
                            candidate = number;
                            intended = MillLayout.MillBuildingName;
                            break;
                        }
                    }

                    if (candidate is null && probeUnnamed)
                    {
                        foreach (var number in HomeBuildingSession.VisibleOpenNumbers(buildings))
                        {
                            if (probedUnnamed.Contains(number) || session.TryGetCached(number, out _)) continue;
                            candidate = number;
                            probedUnnamed.Add(number);
                            break;
                        }
                    }

                    if (candidate is int targetNumber)
                    {
                        triedNamed.Add(targetNumber);
                        var label = intended ?? "未读到名称的设施";
                        OpenedFacility opened;
                        try
                        {
                            opened = await session.OpenAndIdentifyAsync(targetNumber, label, token);
                        }
                        catch (UiStepException error)
                        {
                            context.Log($"打开 NO.{targetNumber} {label} 未确认：{error.Message}");
                            navigator.ForgetFailedAction(DailyPage.Buildings, "building-open:" + targetNumber);
                            buildings = await session.CloseUnexpectedOrRethrowAsync(label, token, error);
                            stationary = 0;
                            continue;
                        }

                        if (opened.Page.Ui.Page == DailyPage.HomeProduction
                            && HomeCraftCatalog.CanonicalName(opened.Identity?.Name ?? "") == MillLayout.MillBuildingName)
                        {
                            return opened.Page;
                        }

                        buildings = await session.CloseFacilityAsync(opened.Page, opened.Identity?.Name ?? label, token);
                        stationary = 0;
                        continue;
                    }

                    if (stationary >= 2) break;
                    if (++drags > 60) throw new UiStepException("建筑列表翻页超过上限，仍未找到磨坊。");

                    var before = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                    var dragStart = new ClientPoint(stationary == 0 ? 1120 : 790, down ? 785 : 445);
                    var dragEnd = dragStart with { Y = dragStart.Y + (down ? -distance : distance) };
                    (buildings, _) = await session.DragBuildingsListAsync(buildings, dragStart, dragEnd,
                        down ? "向下查找磨坊" : "向上查找磨坊", token);
                    if (!buildings.Ui.Has("shelf"))
                        buildings = await navigator.WaitAsync("确认翻页后的建筑列表", token, "shelf", DailyPage.Buildings);
                    var after = HomeBuildingSession.NumberedTargets(buildings, "building-no:");
                    stationary = before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out var o)
                        && Math.Abs(p.Value.Y - o.Y) <= 3) ? stationary + 1 : 0;
                }
            }
        }
        throw new UiStepException("未在建筑列表中找到磨坊。");
    }

    private static bool ShouldStartUpward(ObservedUi buildings, HomeBuildingSession session)
    {
        var cached = session.Identities
            .Where(p => !p.Value.IsHatchery && HomeCraftCatalog.CanonicalName(p.Value.Name) == MillLayout.MillBuildingName)
            .Select(p => p.Key)
            .ToArray();
        if (cached.Length == 0) return false;
        var visible = HomeBuildingSession.NumberedTargets(buildings, "building-no:").Keys;
        return visible.Any() && cached.All(number => number < visible.Min());
    }
}
