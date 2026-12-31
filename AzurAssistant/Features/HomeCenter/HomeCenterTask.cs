using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

public sealed class HomeCenterTask(IDailyUiRecognizer recognizer, IDiningSatietyReader dining, DailyUiTiming? timing = null,
    bool keepMenuOpen = false, bool cakesOnly = false, bool collectHatched = false, bool startHatching = false,
    CombatMenuRecovery? combat = null, HomeProductionOptions? production = null, PpOcrReader? ocr = null,
    bool diningEnabled = true, bool hatcheryEnabled = true, string? logDirectory = null,
    BuildingNumberReader? buildingReader = null, OrderBoardReader? orderBoardReader = null,
    OrderBoardSettings? orderBoardSettings = null, ShinyTreasureReader? shinyReader = null,
    ShinyTreasureSettings? shinySettings = null) : IGameTask
{
    public string Id => "home-center";
    public string Name => "家园中枢";
    internal Func<TaskContext, HomeSeedShop>? CreateSeedShop { get; init; }
    internal IReadOnlyList<HomeSeed> SeedsToBuy { get; init; } = [];
    /// <summary>孵化词条筛选条件（默认三类「概率增高」、只孵普通蛋）。</summary>
    internal HatchEggFilterOptions? HatchEggFilter { get; init; }
    /// <summary>右侧详情读取器；为空时回退旧的「优先靠前的蛋」逻辑。</summary>
    internal HatcheryEggDetailReader? HatchEggReader { get; init; }

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var delays = timing ?? DailyUiTiming.Default;
        var claims = new HomeClaimRecognizer(recognizer, ocr);
        var navigator = new UiNavigator(context, claims, delays, combat);
        var buildingSession = new HomeBuildingSession(navigator, buildingReader, ocr, context);
        var pendingClaim = "";
        var diningDiagnostic = "";
        var collectionOutcomes = new List<string>();
        var incomplete = new List<string>();
        ObservedUi? center = null;
        ObservedUi? buildings = null;
        var plan = production ?? new(false, false, false, false, new HashSet<string>());
        var diningOutcome = "餐桌未执行";
        var shinyOutcome = "";
        var seedIssues = new List<string>();
        void Sub(string? name) => context.SetSubLog(name);
        context.Log("本轮家园中枢使用："
            + $"餐桌={HomeSettingsLog.On(diningEnabled)}（只做波波饼={HomeSettingsLog.On(cakesOnly)}），"
            + $"孵化={HomeSettingsLog.On(hatcheryEnabled)}（收取={HomeSettingsLog.On(collectHatched)}，开始={HomeSettingsLog.On(startHatching)}），"
            + $"添种={HomeSettingsLog.On(plan.AddSeeds)}，"
            + $"制作材料={HomeSettingsLog.On(plan.CraftMaterials)}，制作食物={HomeSettingsLog.On(plan.CraftFood)}，制作商品={HomeSettingsLog.On(plan.CraftGoods)}，"
            + $"禁用建筑={HomeSettingsLog.Join(plan.DisabledBuildings is null ? [] : plan.DisabledBuildings.ToList())}，未勾选配方={HomeSettingsLog.Join(plan.DisabledRecipes.ToList())}，"
            + $"订单看板={HomeSettingsLog.On(orderBoardSettings is { Enabled: true })}，闪亮奇珍={HomeSettingsLog.On(shinySettings is { Enabled: true })}");

        async Task<ObservedUi> CollectAsync(ObservedUi source, string target, string name, int offsetY = 0)
        {
            pendingClaim = name + "收取";
            context.Log($"准备收取{name}产出；{DescribeVisibleBuildings(source)}");
            var attempt = context.Execution.Elapsed;
            Task<bool> AcceptResult(ObservedUi observed, CancellationToken cancellation) => Task.FromResult(
                observed.Ui.Page != source.Ui.Page || (observed.Ui.Has(target)
                    || source.Ui.Page == DailyPage.Ranch && observed.Ui.Has("ranch-basket-empty"))
                && context.Execution.Elapsed - attempt >= delays.ActionSettle + delays.RetryDelay);
            var reward = await claims.CollectAsync(navigator, source, target, $"收取{name}产出", offsetY, AcceptResult, token);
            if (reward.Ui.Page == DailyPage.HomeLevelUp)
                reward = await navigator.DismissHomeLevelUpAsync(reward, token, DailyPage.HomeReward, source.Ui.Page);
            pendingClaim = "";
            if (reward.Ui.Page == source.Ui.Page)
            {
                var outcome = $"{name}已尝试收取，未出现收获弹窗";
                context.Log(outcome + "；已确认原页面稳定，不重复收取，继续后续步骤");
                collectionOutcomes.Add(outcome);
                return reward;
            }
            collectionOutcomes.Add(name + "已确认收获");
            var rewardTargets = string.Join("、", reward.Ui.Targets.Keys.OrderBy(key => key, StringComparer.Ordinal));
            context.Log($"已确认{name}收获物品；现有识别未提供收获物品名称，仅确认出现收获弹窗；弹窗目标={((rewardTargets.Length == 0) ? "无" : rewardTargets)}");
            var returned = await navigator.TransitionAsync(reward, "home-reward-close", $"关闭{name}收获结果", token,
                pages: [source.Ui.Page, DailyPage.HomeLevelUp]);
            if (returned.Ui.Page == DailyPage.HomeLevelUp)
                returned = await navigator.DismissHomeLevelUpAsync(returned, token, source.Ui.Page);
            return returned;
        }

        async Task<bool> RecoverAsync(string step, UiStepException error, bool recordIncomplete = true)
        {
            var reason = pendingClaim.Length > 0 ? pendingClaim + "结果未确认；" + error.Message : error.Message;
            if (diningDiagnostic.Length > 0) reason += "；" + diningDiagnostic;
            if (recordIncomplete)
            {
                incomplete.Add($"{step}：{reason}");
                context.Log($"{step}未完成：{reason}；先尝试回到家园中枢后继续后续步骤");
            }
            else
                context.Log($"{step}：{reason}；已成功的小屋已满跳过不记为未完成，先尝试回到家园中枢后继续后续步骤");
            pendingClaim = "";
            diningDiagnostic = "";
            try
            {
                var resumed = await navigator.TryReturnToHomeWorkAsync(token);
                if (resumed is null)
                {
                    buildingSession.Clear();
                    context.Log("未能恢复到可继续的家园中枢页面，结束剩余子项");
                    return false;
                }
                if (resumed.Ui.Page == DailyPage.Buildings) { buildings = resumed; center = null; }
                else if (resumed.Ui.Page == DailyPage.HomeCenter) { center = resumed; buildings = null; }
                else
                {
                    buildingSession.Clear();
                    center = null;
                    buildings = null;
                }
                context.Log(resumed.Ui.Page == DailyPage.Buildings ? "已回到建筑列表，继续后续步骤" : "已回到家园中枢，继续后续步骤");
                return true;
            }
            catch (UiStepException recoverError)
            {
                buildingSession.Clear();
                context.Log($"回到家园中枢未完成：{recoverError.Message}；结束剩余子项");
                return false;
            }
        }

        async Task<ObservedUi> EnsureCenterAsync()
        {
            // Never treat a cached HomeCenter observation as current after leaving it.
            var current = await navigator.WaitAsync("确认是否已在家园中枢", token, null, DailyPage.HomeCenter, DailyPage.Buildings);
            if (current.Ui.Page == DailyPage.HomeCenter)
            {
                center = current;
                buildings = null;
                return center;
            }
            buildings = current;
            center = null;
            var from = await navigator.TryReturnFromBuildingsAsync(buildings, token);
            if (from.Ui.Page == DailyPage.HomeCenter)
            {
                center = from;
                buildings = null;
                return center;
            }
            buildings = from;
            throw new UiStepException("建筑列表未识别到返回家园中枢，无法进入家园中枢");
        }

        async Task<ObservedUi> EnsureBuildingsAsync()
        {
            if (buildings is { Ui.Page: DailyPage.Buildings })
            {
                center = null;
                return buildings;
            }
            var from = await EnsureCenterAsync();
            buildings = await navigator.TransitionAsync(from, "home-buildings", "打开建筑管理", token, "buildings-claim-label",
                pages: [DailyPage.Buildings]);
            center = null;
            return buildings;
        }

        TaskResult StopRemaining() => new(false, string.Join("；", seedIssues.Concat(incomplete)));

        if (CreateSeedShop is not null)
        {
            Sub("自动买种");
            if (SeedsToBuy.Count == 0)
                context.Log("未勾选种子，跳过购买");
            else
            {
                var seedShop = CreateSeedShop(context);
                try
                {
                    var result = await seedShop.BuyAsync(SeedsToBuy, token);
                    context.Log(result);
                    collectionOutcomes.Add(result);
                }
                catch (UiStepException error)
                {
                    seedIssues.Add("自动买种：" + error.Message);
                    context.Log("自动买种未完成：" + error.Message);
                    if (logDirectory is not null && seedShop.FailureFrame is { } frame)
                    {
                        var path = DiagnosticScreenshotStore.TrySave(logDirectory, frame, "自动买种", "操作未确认", error.Message, out var saveError);
                        context.Log(path is null ? $"买种现场保存失败：{saveError}" : $"买种现场已保存：{path}");
                    }
                }
            }
        }

        try
        {
            Sub(null);
            center = await navigator.EnterFromMenuAsync("menu-home", "进入家园中枢", token, "home-dining", pages: [DailyPage.HomeCenter]);
        }
        catch (UiStepException error)
        {
            return new(false, error.Message);
        }

        try
        {
            Sub("建筑收取");
            buildings = await EnsureBuildingsAsync();
            // The fixed claim label sits 98 px above the chest's click area in the supported 1080p layout.
            buildings = await CollectAsync(buildings, "buildings-claim-label", "建筑", offsetY: 98);
        }
        catch (UiStepException error)
        {
            if (!await RecoverAsync("建筑收取", error)) return StopRemaining();
        }

        if (hatcheryEnabled && (collectHatched || startHatching))
        {
            HatcheryWorkflow? hatchery = null;
            try
            {
                Sub(collectHatched ? "孵化收取" : "孵化开始");
                if (startHatching)
                    context.Log("孵化词条筛选：" + (HatchEggFilter ?? HatchEggFilterOptions.Default).Describe());
                buildings = await EnsureBuildingsAsync();
                hatchery = new HatcheryWorkflow(navigator, buildingSession, collectHatched, startHatching, async current =>
                {
                    context.Log("仍有建筑未能辨认，收取一次新产出后复查编号");
                    if (!current.Ui.Has("buildings-claim-label"))
                        current = await navigator.WaitAsync("确认建筑收取入口", token, "buildings-claim-label", DailyPage.Buildings);
                    return await CollectAsync(current, "buildings-claim-label", "建筑", offsetY: 98);
                }, HatchEggFilter, HatchEggReader);
                buildings = await hatchery.RunAsync(buildings, token);
                collectionOutcomes.Add(HatcheryOutcome(hatchery));
            }
            catch (UiStepException error)
            {
                if (logDirectory is not null && navigator.LastObservedUi is { } failure)
                {
                    var path = DiagnosticScreenshotStore.TrySave(logDirectory, failure.Frame, "孵化桩", failure.Ui.Page.ToString(), "操作未确认", out var saveError);
                    context.Log(path is null ? $"孵化现场保存失败：{saveError}" : $"孵化现场已保存：{path}");
                }
                if (!await RecoverAsync("孵化", error))
                    return StopRemaining();
                if (hatchery is not null)
                    collectionOutcomes.Add(HatcheryOutcome(hatchery));
            }
        }
        else if (!hatcheryEnabled && (collectHatched || startHatching))
            context.Log("孵化桩未开启，跳过收取与孵化");

        if (plan.AnyCraft)
        {
            try
            {
                Sub("制作");
                if (ocr is null) throw new InvalidOperationException("家园制作需要 OCR 识别器。");
                buildings = await EnsureBuildingsAsync();
                var craft = new HomeCraftWorkflow(navigator, buildingSession, ocr, plan, context, logDirectory);
                buildings = await craft.RunAsync(buildings, token);
                collectionOutcomes.Add(craft.Summary);
            }
            catch (UiStepException error)
            {
                if (!await RecoverAsync("制作", error)) return StopRemaining();
            }
        }

        if (plan.AddSeeds)
        {
            try
            {
                Sub("添加种子");
                center = await EnsureCenterAsync();
                var farm = new HomeFarmWorkflow(navigator);
                center = await farm.RunAsync(center, context, token);
                collectionOutcomes.Add(farm.Summary);
            }
            catch (UiStepException error)
            {
                if (!await RecoverAsync("添加种子", error)) return StopRemaining();
            }
        }

        try
        {
            Sub("牧场");
            center = await EnsureCenterAsync();
            if (center.Ui.Has("home-ranch-locked"))
            {
                collectionOutcomes.Add("奇波牧场尚未解锁");
                context.Log("奇波牧场入口显示锁标，跳过牧场");
            }
            else
            {
                var ranch = await navigator.TransitionAsync(center, "home-ranch", "打开奇波牧场", token,
                    accept: (observed, _) => Task.FromResult(observed.Ui.Has("ranch-claim") != observed.Ui.Has("ranch-basket-empty")),
                    pages: [DailyPage.Ranch]);
                if (ranch.Ui.Has("ranch-basket-empty"))
                {
                    const string outcome = "牧场篮子为空，无可收获产出";
                    context.Log(outcome + "；跳过收取，继续返回");
                    collectionOutcomes.Add(outcome);
                }
                else ranch = await CollectAsync(ranch, "ranch-claim", "牧场");
                center = ranch.Ui.Page == DailyPage.HomeCenter ? ranch
                    : await navigator.TransitionAsync(ranch, ranch.Ui.Has("ranch-close") ? "ranch-close" : "ranch-title",
                        "返回家园中枢", token, pages: [DailyPage.HomeCenter]);
            }
        }
        catch (UiStepException error)
        {
            if (!await RecoverAsync("牧场", error)) return StopRemaining();
        }

        if (!diningEnabled)
        {
            diningOutcome = "餐桌未开启";
            context.Log("奇波餐桌未开启，跳过餐桌");
        }
        else try
        {
            Sub("餐桌");
            center = await EnsureCenterAsync();
            DiningSatiety? previous = null;
            DiningSatiety? baseline = null;
            var diningGeneration = context.Execution.Generation;
            async Task<bool> ReadBaseline(ObservedUi observed, CancellationToken cancellation)
            {
                if (diningGeneration != context.Execution.Generation)
                { diningGeneration = context.Execution.Generation; previous = null; }
                var value = await dining.ReadAsync(observed.Frame, cancellation);
                if (!context.Execution.IsObservationCurrent(observed.Frame)) { previous = null; return false; }
                diningDiagnostic = value is null ? "饱腹值未能读取" : $"最后饱腹值 {value.Current}/{value.Capacity}";
                var stable = value is not null && value == previous;
                previous = value;
                if (stable) baseline = value;
                return stable;
            }
            var table = await navigator.TransitionAsync(center, "home-dining", "打开奇波餐桌并确认饱腹值", token,
                cakesOnly ? "dining-close" : "dining-add", accept: ReadBaseline, pages: [DailyPage.DiningTable]);
            var before = baseline;
            if (before is null)
                context.Log("餐桌打开后饱腹值读不到");
            else
                context.Log($"餐桌打开时饱腹值 {before.Current}/{before.Capacity}");
            diningOutcome = "餐桌饱腹值已满，无需补充";
            if (before is not null && before.Current < before.Capacity && cakesOnly)
            {
                (table, diningOutcome) = await FeedCakesAsync(table, before, navigator, context, token);
                context.Log(diningOutcome);
            }
            else if (before is not null && before.Current < before.Capacity)
            {
                pendingClaim = "餐桌补充";
                context.Log($"餐桌添加前饱腹值 {before.Current}/{before.Capacity}");
                (table, var confirmed) = await AddDiningFoodAsync(table, before, "dining-add", "餐桌一键添加并观察结果",
                    navigator, context, token, value => diningDiagnostic = value is null
                        ? "饱腹值未能读取" : $"最后饱腹值 {value.Current}/{value.Capacity}");
                pendingClaim = "";
                if (confirmed.Current > before.Current)
                {
                    diningOutcome = "餐桌已补充";
                    context.Log($"已确认餐桌饱腹值增加：{before.Current}/{before.Capacity} → {confirmed.Current}/{confirmed.Capacity}");
                }
                else
                {
                    diningOutcome = "餐桌已尝试添加，饱腹值未增加";
                    context.Log($"{diningOutcome}（{confirmed.Current}/{confirmed.Capacity}）；不重复添加，关闭餐桌后收尾");
                }
            }
            else if (before is not null) context.Log($"餐桌饱腹值已满 {before.Current}/{before.Capacity}，无需补充");
            center = await navigator.TransitionAsync(table, "dining-close", "关闭奇波餐桌", token, "home-buildings", pages: [DailyPage.HomeCenter]);
            diningDiagnostic = "";
        }
        catch (UiStepException error)
        {
            if (!await RecoverAsync("餐桌", error)) return StopRemaining();
        }

        var orderOutcome = "";
        if (orderBoardSettings is { Enabled: true })
        {
            if (OrderBoardWorkflow.AlreadyAttempted(context))
            {
                orderOutcome = "当前运行已请求过订单提交，恢复后跳过看板，请核对结果";
                incomplete.Add(orderOutcome);
                context.Log($"[订单看板] WARN {orderOutcome}");
            }
            else if (orderBoardReader is null)
            {
                orderOutcome = "订单看板已开启但未配置识别器，跳过";
                Sub("订单看板");
                context.Log("订单看板已开启但未配置识别器，跳过该子项（WARN）");
                Sub(null);
            }
            else try
            {
                Sub("订单看板");
                center = await EnsureCenterAsync();
                var orderBoard = await navigator.TransitionAsync(center, "home-order-board", "打开订单看板", token,
                    "order-close", pages: [DailyPage.OrderBoard]);
                context.Log("已进入订单看板，开始刷新/提交流程");
                var host = new OrderBoardHost(context, navigator, orderBoardReader, orderBoardSettings);
                var outcome = await new OrderBoardWorkflow(context, host, orderBoardSettings, logDirectory).RunAsync(token);
                orderOutcome = outcome.Summary;
                if (!outcome.Completed) incomplete.Add("订单看板：" + outcome.EndReason);
                center = await EnsureCenterAsync();
            }
            catch (UiStepException error)
            {
                if (!await RecoverAsync("订单看板", error)) return StopRemaining();
                orderOutcome = "订单看板未完成：" + error.Message;
            }
            finally
            {
                Sub(null);
            }
        }

        if (shinySettings is { Enabled: true })
        {
            if (shinyReader is null)
            {
                shinyOutcome = "闪亮奇珍已开启但未配置识别器，跳过";
                Sub("闪亮奇珍");
                context.Log("闪亮奇珍已开启但未配置识别器，跳过该子项（WARN）");
                Sub(null);
            }
            else try
            {
                Sub("闪亮奇珍");
                center = await EnsureCenterAsync();
                var host = new ShinyTreasureHost(context, navigator, shinyReader);
                var outcome = await new ShinyTreasureWorkflow(context, host, shinySettings, logDirectory).RunAsync(token);
                shinyOutcome = outcome.Summary;
                if (!outcome.Completed) incomplete.Add("闪亮奇珍：" + outcome.EndReason);
                center = await EnsureCenterAsync();
            }
            catch (UiStepException error)
            {
                if (!await RecoverAsync("闪亮奇珍", error)) return StopRemaining();
                shinyOutcome = "闪亮奇珍未完成：" + error.Message;
            }
            finally
            {
                Sub(null);
            }
        }

        Sub(null);
        string endpoint;
        try
        {
            endpoint = await navigator.FinishAtBoundaryAsync(keepMenuOpen, token);
        }
        catch (UiStepException error)
        {
            context.Log("任务收尾未完成：" + error.Message + "；不因此停止整项家园中枢");
            endpoint = "收尾未完成：" + error.Message;
        }
        var message = string.Join("；", collectionOutcomes.Append(diningOutcome).Append(orderOutcome).Append(shinyOutcome).Append(endpoint));
        var stayInHome = endpoint.Contains("建筑列表", StringComparison.Ordinal)
            || endpoint.Contains("收尾未完成", StringComparison.Ordinal)
            || endpoint.Contains("未能返回", StringComparison.Ordinal);
        if (incomplete.Count > 0 || seedIssues.Count > 0)
            return new(false, $"未完成并已继续后续步骤：{string.Join("；", seedIssues.Concat(incomplete))}；{message}")
            {
                AllowPageRecovery = endpoint is "已返回大世界" or "已保留主菜单"
            };
        return stayInHome
            ? new(true, message) { AllowPageRecovery = false }
            : new(true, message);
    }

    private static string HatcheryOutcome(HatcheryWorkflow hatchery)
    {
        var note = $"孵化桩已处理 {hatchery.Piles} 个，收取 {hatchery.Collected}，开始孵化 {hatchery.Started}";
        if (hatchery.SiftSummary.Length > 0) note += $"；词条筛选：{hatchery.SiftSummary}";
        return note;
    }

    private async Task<(ObservedUi Table, string Outcome)> FeedCakesAsync(ObservedUi table, DiningSatiety satiety,
        UiNavigator navigator, TaskContext context, CancellationToken token)
    {
        var added = 0;
        var drags = 0;
        var stationaryDrags = 0;
        while (satiety.Current < satiety.Capacity)
        {
            if (!table.Ui.Has("dining-cake"))
            {
                if (++drags > 10) throw new UiStepException("餐桌食材列表未确认到达右端，停止查找波波饼");
                var previousShelf = table.Frame;
                table = await DragDiningSearchListAsync(table, new(1420, 957), new(825, 957), "向右查找波波饼", navigator, context, token);
                table = await navigator.WaitForStableRegionAsync(table, "等待食材列表停稳", SameShelf, token);
                stationaryDrags = !table.Ui.Has("dining-cake") && SameShelf(previousShelf, table.Frame)
                    ? stationaryDrags + 1 : 0;
                if (stationaryDrags >= 2) break;
                continue;
            }
            (table, var confirmed) = await AddDiningFoodAsync(table, satiety, "dining-cake", "添加波波饼并观察结果",
                navigator, context, token);
            if (confirmed.Current == satiety.Current)
            {
                var outcome = $"餐桌已尝试添加波波饼，饱腹值未增加（{confirmed.Current}/{confirmed.Capacity}）";
                return (table, added == 0 ? outcome : $"已添加波波饼 {added} 份；{outcome}");
            }
            satiety = confirmed;
            added++;
            stationaryDrags = 0;
        }
        return (table, added == 0
            ? $"已查至食材列表右端，未发现波波饼（饱腹值 {satiety.Current}/{satiety.Capacity}）"
            : $"已添加波波饼，饱腹值 {satiety.Current}/{satiety.Capacity}");
    }

    private async Task<(ObservedUi Table, DiningSatiety Satiety)> AddDiningFoodAsync(ObservedUi table, DiningSatiety before,
        string target, string step, UiNavigator navigator, TaskContext context, CancellationToken token,
        Action<DiningSatiety?>? report = null)
    {
        var generation = context.Execution.Generation;
        DiningSatiety? previous = null;
        async Task<bool> ConfirmResult(ObservedUi observed, CancellationToken ct)
        {
            if (generation != context.Execution.Generation) { previous = null; generation = context.Execution.Generation; }
            var value = await dining.ReadAsync(observed.Frame, ct);
            if (!context.Execution.IsObservationCurrent(observed.Frame)) { previous = null; return false; }
            report?.Invoke(value);
            var confirmed = value is not null && value == previous && value.Capacity == before.Capacity && value.Current >= before.Current;
            previous = value;
            return confirmed;
        }

        table = await navigator.TransitionAsync(table, target, step, token, "dining-close",
            allowRetry: false, accept: ConfirmResult, pages: [DailyPage.DiningTable]);
        return (table, previous!);
    }

    private async Task<ObservedUi> DragDiningSearchListAsync(ObservedUi table, ClientPoint from, ClientPoint to,
        string step, UiNavigator navigator, TaskContext context, CancellationToken token)
    {
        table = await RefreshObservationBeforeListDragAsync(step, navigator, context, token);
        try
        {
            return await navigator.DragRowAsync(table, from, to, step, token);
        }
        catch (Exception error) when (error is InterruptedDragException or InputUnavailableException
            && IsAgeOnlyObservationFailure(error))
        {
            context.Log($"{step}：仅帧龄超限，取新鲜观察后再拖一次");
            table = await RefreshObservationBeforeListDragAsync(step, navigator, context, token);
            return await navigator.DragRowAsync(table, from, to, step, token);
        }
    }

    private async Task<ObservedUi> RefreshObservationBeforeListDragAsync(string step, UiNavigator navigator,
        TaskContext context, CancellationToken token)
    {
        try
        {
            var fresh = await navigator.ObserveFreshAsync($"{step}前取新鲜观察", token);
            if (fresh.Ui.Page == DailyPage.DiningTable) return fresh;
        }
        catch (UiStepException refreshError)
        {
            context.Log($"{step}前取新鲜观察未完成：{refreshError.Message}；改用确认餐桌后再拖");
        }
        return await navigator.WaitAsync($"{step}前确认奇波餐桌已显示", token, "dining-close", DailyPage.DiningTable);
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

    private static string DescribeVisibleBuildings(ObservedUi page)
    {
        var numbers = page.Ui.Targets.Keys
            .Where(key => key.StartsWith("building-no:", StringComparison.Ordinal))
            .Select(key => "NO." + key["building-no:".Length..])
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        return numbers.Length == 0 ? "当时列表未见建筑编号（现有识别未给出）" : "当时列表可见 " + string.Join("、", numbers);
    }

    private static bool SameShelf(FrameSnapshot left, FrameSnapshot right)
    {
        if (!left.SameClientSurface(right) || left.Width != 1920 || left.Height != 1080
            || left.Pixels.Length < left.Stride * left.Height || right.Pixels.Length < right.Stride * right.Height) return false;
        var a = left.Pixels.Span;
        var b = right.Pixels.Span;
        // A settled carousel can rest one or two pixels either side of its previous position.
        foreach (var offset in new[] { 0, -1, 1, -2, 2 })
        {
            var changed = 0;
            var total = 0;
            for (var y = 924; y <= 973; y += 5)
            for (var x = 355; x <= 1520; x += 5)
            {
                var i = y * left.Stride + x * 4;
                var j = y * right.Stride + (x + offset) * 4;
                if (Math.Abs(a[i] - b[j]) + Math.Abs(a[i+1] - b[j+1]) + Math.Abs(a[i+2] - b[j+2]) > 60) changed++;
                total++;
            }
            if (changed < total * .04) return true;
        }
        return false;
    }
}

internal sealed class HomeClaimRecognizer(IDailyUiRecognizer inner, PpOcrReader? ocr) : IDailyUiRecognizer
{
    private const string Confirm = "home-element-limit-confirm";
    private bool _checkingLimit;

    public async Task<ObservedUi> CollectAsync(UiNavigator navigator, ObservedUi source, string target, string action,
        int offsetY, Func<ObservedUi, CancellationToken, Task<bool>> accept, CancellationToken token)
    {
        DailyPage[] results = [DailyPage.HomeReward, DailyPage.HomeLevelUp, source.Ui.Page];
        ObservedUi result;
        _checkingLimit = source.Ui.Page == DailyPage.Buildings && target == "buildings-claim-label";
        try
        {
            result = await navigator.TransitionAsync(source, target, action, token, offsetY: offsetY,
                allowRetry: false, accept: accept, pages: _checkingLimit ? [.. results, DailyPage.HomeElementLimit] : results);
        }
        finally { _checkingLimit = false; }

        if (result.Ui.Page != DailyPage.HomeElementLimit) return result;
        return await navigator.TransitionAsync(result, Confirm, "部分元素微粒已满，确认领取其余产出", token,
            allowRetry: false, accept: accept, pages: results);
    }

    public async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
    {
        var observed = await inner.ObserveAsync(frame, token);
        if (!_checkingLimit || ocr is null || observed.Page != DailyPage.Unknown ||
            observed.ConfirmationCandidate is not { } button || frame.Width < 1200 || frame.Height < 578)
            return observed;

        static string ReadText(IReadOnlyList<TextRegion> lines) =>
            string.Concat(lines.Where(line => line.Confidence >= 0.85).SelectMany(line => line.Text).Where(char.IsLetterOrDigit));
        var title = ReadText(await ocr.ReadAsync(frame, token, new PixelRegion(540, 410, 180, 60), 2));
        if (title != "上限已满") return observed;
        var body = ReadText(await ocr.ReadAsync(frame, token, new PixelRegion(720, 488, 480, 90), 2));
        if (body != "部分元素微粒存储上限已满是否仍要领取只能领取未达到存储上限的元素微粒") return observed;
        return new DailyUiObservation(DailyPage.HomeElementLimit, new Dictionary<string, ClientPoint> { [Confirm] = button })
            { Diagnostic = "部分元素微粒存储上限已满" };
    }
}
