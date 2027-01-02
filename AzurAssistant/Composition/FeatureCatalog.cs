using System.Collections.Frozen;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.ClaimMail;
using AzurAssistant.Features.Shop;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.ActivityClaims;
using AzurAssistant.Features.BattlePass;
using AzurAssistant.Features.CharacterGift;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.Realtime;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Features.ExitGame;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Features.NavigationTest;
using AzurAssistant.Features.Jenga;
using AzurAssistant.Features.LinkGame;
using AzurAssistant.Features.Lockpick;
using AzurAssistant.Features.Rhythm;
using AzurAssistant.Features.Routes;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Features.KiboDuel;
using AzurAssistant.Game.Kibo;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Platform;

namespace AzurAssistant.Composition;

public sealed class FeatureCatalog : IDisposable
{
    private readonly string _routesDirectory;
    private readonly string? _logDirectory;
    private readonly PpOcrReader _ocr = new();
    private readonly Lazy<TemplateCatalog> _dailyTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "daily")));
    private readonly Lazy<TemplateCatalog> _characterGiftTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "character-gift")));
    private readonly Lazy<DailyUiRecognizer> _daily;
    private readonly Lazy<SpecialDungeonNoticeReader> _specialDungeonNotice;
    private readonly Lazy<ShopRecognizer> _shop;
    private readonly Lazy<StartJourneyRecognizer> _journey;
    private readonly Lazy<InteractionAssets> _realtimeAssets = new(() =>
        InteractionAssets.Load(Path.Combine(AppContext.BaseDirectory, "assets", "realtime")));
    private readonly Func<PickupPreferences>? _pickupPreferences;
    private readonly Lazy<DiningSatietyReader> _dining;
    private readonly Lazy<TemplateCatalog> _hatcheryTemplates;
    private readonly Lazy<BuildingNumberReader> _buildingReader;
    private readonly Lazy<HatcheryRecognizer> _hatchery;
    private readonly Lazy<TemplateCatalog> _homeCraftTemplates;
    private readonly Lazy<ActivityRecognizer> _activity;
    private readonly Lazy<BattlePassRecognizer> _battlePass;
    private readonly Lazy<TemplateCatalog> _commissionTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "commissions")));
    private readonly Lazy<CommissionRecognizer> _commissions;
    private readonly Lazy<NavigationRecognizer> _navigation;
    private readonly Lazy<TemplateCatalog> _rhythmTemplates = new(() => new(Path.Combine(AppContext.BaseDirectory, "assets", "rhythm")));
    private readonly Lazy<TemplateCatalog> _linkGameTemplates = new(() => new(Path.Combine(AppContext.BaseDirectory, "assets", "linkgame")));
    private readonly Lazy<TemplateCatalog> _lockpickTemplates = new(() => new(Path.Combine(AppContext.BaseDirectory, "assets", "lockpick")));
    private readonly Lazy<TemplateCatalog> _jengaTemplates = new(() => new(Path.Combine(AppContext.BaseDirectory, "assets", "jenga")));
    private readonly Lazy<CommissionLayout> _commissionLayout = new(() => CommissionLayout.Load());
    private readonly CommissionSettingsStore _commissionSettings;
    private readonly WeeklyProgressStore _weekly;
    private readonly Func<TimeSpan, CancellationToken, Task>? _closeGame;
    private readonly string? _exitGameMessage;
    private readonly FlightTurnCalibration _flightCalibration;
    private readonly CloudGame.CloudTolerances? _cloud;
    private readonly Func<AssistantSettings, Func<FrameSnapshot, TaskContext, CancellationToken, Task<FrameSnapshot>>>? _reconnect;

    /// <param name="cloudTolerances">Cloud mode only; null keeps every recognizer and task as upstream.</param>
    public FeatureCatalog(CommissionSettingsStore? commissionSettings = null, WeeklyProgressStore? weekly = null,
        Func<TimeSpan, CancellationToken, Task>? closeGame = null,
        Func<AssistantSettings, Func<FrameSnapshot, TaskContext, CancellationToken, Task<FrameSnapshot>>>? reconnect = null, string? routesDirectory = null,
        Func<PickupPreferences>? pickupPreferences = null, string? logDirectory = null, string? exitGameMessage = null, CloudGame.CloudTolerances? cloudTolerances = null,
        string? calibrationDirectory = null)
    {
        _cloud = cloudTolerances;
        _flightCalibration = new(calibrationDirectory, _cloud is not null);
        _commissionSettings = commissionSettings ?? new(Path.Combine(AssistantPaths.Current.UserDirectory, "commissions.json"));
        _weekly = weekly ?? new(Path.Combine(AssistantPaths.Current.UserDirectory, "weekly-progress.json"));
        _closeGame = closeGame;
        _exitGameMessage = exitGameMessage;
        _reconnect = reconnect;
        _routesDirectory = routesDirectory ?? Path.Combine(AssistantPaths.Current.LibraryDirectory, "routes");
        _logDirectory = logDirectory;
        _specialDungeonNotice = new(() => new SpecialDungeonNoticeReader(_dailyTemplates.Value));
        _daily = new(() => new DailyUiRecognizer(_dailyTemplates.Value,
            new WorldHudReader(_ocr)));
        _journey = new(() => JourneyAssets.CreateRecognizer(_ocr, _daily.Value, _dailyTemplates.Value));
        _shop = new(() => new ShopRecognizer(_daily.Value, new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "shop"))));
        _pickupPreferences = pickupPreferences;
        _navigation = new(() => new NavigationRecognizer(_daily.Value, _ocr));
        _dining = new(() => new DiningSatietyReader(_ocr));
        _hatcheryTemplates = new(() => new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "hatchery")));
        _buildingReader = new(() => new BuildingNumberReader(_hatcheryTemplates.Value, _ocr));
        _hatchery = new(() => new HatcheryRecognizer(_daily.Value, _hatcheryTemplates.Value, _ocr, _cloud, _buildingReader.Value));
        _homeCraftTemplates = new(() => new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "home-craft")));
        _activity = new(() => new ActivityRecognizer(_daily.Value, _ocr));
        _battlePass = new(() => BattlePassRecognizer.Load(_daily.Value, _cloud));
        _commissions = new(() => new CommissionRecognizer(_daily.Value, _ocr,
            _commissionTemplates.Value, _commissionLayout.Value, _cloud));
    }

    public bool IsSpecialDungeonNoticeVisible(FrameSnapshot frame) => _specialDungeonNotice.Value.IsVisible(frame);
    public System.Drawing.Rectangle? LocateSpecialDungeonNotice(FrameSnapshot frame) => _specialDungeonNotice.Value.Locate(frame);

    public IGameTask WithWorldRecovery(IGameTask task, bool watch = true) =>
        new WorldRecoveryTask(task, frame => _realtimeAssets.Value.HasWorldHud(frame), watch);

    public IGameTask WithExtraRewards(IGameTask task, AssistantSettings? settings = null, bool daily = false)
    {
        if (settings is null) return new ExtraRewardTask(task, _dailyTemplates.Value);
        var response = ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode);
        var realtime = RealtimeTiming.ForMode(!settings.LowPerformanceMode);
        return daily
            ? new ExtraRewardTask(task, _dailyTemplates.Value, response.Scale(DailyUiTiming.Default.PollInterval),
                response.Scale(DailyUiTiming.Default.StableDuration), response.Scale(DailyUiTiming.Default.ActionSettle))
            : new ExtraRewardTask(task, _dailyTemplates.Value, response.Scale(realtime.PollInterval),
                afterClick: response.Scale(realtime.DialogueCooldown), singleObservation: !settings.LowPerformanceMode);
    }

    public IGameTask CreateBackgroundMill(AssistantSettings settings)
    {
        var timing = DailyTiming(ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode));
        var combat = CombatMenuRecovery.ForVillage(new CombatRestrictionReader(_ocr), _daily.Value, timing, () => Navigation);
        var recognizer = new HomeCraftRecognizer(_hatchery.Value, _dailyTemplates.Value, _homeCraftTemplates.Value, millQueue: true);
        var options = new BackgroundMillOptions(MillLayout.NormalizeRecipes(settings.BackgroundMillRecipes),
            settings.BackgroundMillPollSeconds);
        return new BackgroundMillTask(recognizer, _buildingReader.Value, _ocr, timing, combat, options);
    }

    public IGameTask CreateCharacterGift(AssistantSettings settings, DailyUiTiming? timing = null, bool keepMenuOpen = false,
        CombatMenuRecovery? combat = null)
    {
        var resolvedTiming = timing ?? DailyTiming(ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode));
        var resolvedCombat = combat ?? CombatMenuRecovery.ForVillage(new CombatRestrictionReader(_ocr), _daily.Value, resolvedTiming, () => Navigation);
        var recognizer = new CharacterGiftRecognizer(_daily.Value, _characterGiftTemplates.Value, _ocr);
        return new CharacterGiftTask(_daily.Value, recognizer, CharacterGiftSettings.From(settings),
            resolvedTiming, keepMenuOpen, resolvedCombat, _logDirectory);
    }

    private static DailyUiTiming DailyTiming(ResponseTiming response)
    {
        var defaults = DailyUiTiming.Default;
        return new DailyUiTiming(response.Scale(defaults.StepTimeout), response.Scale(defaults.PollInterval),
            response.Scale(defaults.ActionSettle))
        {
            StableDuration = response.Scale(defaults.StableDuration),
            RetryDelay = response.Scale(defaults.RetryDelay),
            InvalidFrameDelay = response.Scale(defaults.InvalidFrameDelay)
        };
    }

    public IGameTask CreateDaily(AssistantSettings settings)
    {
        if (AccountSwitchTask.ConfigurationError(settings.JourneyAccount, settings.EnterGame, settings.IsCloudMode || _cloud is not null) is { } accountError)
            throw new InvalidOperationException(accountError);
        var response = ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode);
        var timing = DailyTiming(response);
        var tasks = new List<IGameTask>();
        var combat = new Lazy<CombatMenuRecovery>(() => CombatMenuRecovery.ForVillage(
            new CombatRestrictionReader(_ocr), _daily.Value, timing, () => Navigation));
        var needsCommission = settings.DailyCommissions || settings.WeeklyEchoes || settings.CrisisRaids || settings.StoryCommissions || settings.AncestralWarSong;
        if (needsCommission && settings.GroupCommission is null && _commissionSettings.Error is { } error)
            throw new InvalidOperationException(error);
        var commissionOptions = needsCommission
            ? CommissionOptions.ForGroup(settings.GroupCommission, _commissionSettings.Current, settings.DailyCommissions)
            : new CommissionOptions();
        if (settings.EnterGame) tasks.Add(new StartJourneyTask(_journey.Value,
            recognitionTimeout: response.Scale(StartJourneyTask.InitialPageTimeout), entryTimeout: response.Scale(_cloud?.EnterGameTimeout ?? TimeSpan.FromSeconds(60)),
            timing: timing, updateTimeout: StartJourneyTask.UpdateTimeout, reconnect: _reconnect?.Invoke(settings), windowClosed: WindowClosed)
            {
                LocalLoading = _cloud is null && !settings.IsCloudMode,
                AutoContinueHardwareWarning = settings.AutoContinueHardwareWarning,
                AccountSwitch = settings.JourneyAccount.Length == 0 ? null :
                    new AccountSwitchTask(settings.JourneyAccount, timing, new AccountSwitchRecognizer(
                        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "start-journey"), "account.json"),
                        _journey.Value, _ocr).ObserveAsync)
            });
        var menuTasks = DailyFeatureOrder.Resolve(settings.DailyTaskOrder).Where(c => c.Selected(settings))
            .SelectMany(c => c.Id == "daily-commissions"
                ? commissionOptions.DailyEntries.Select((entry, index) => (Id: c.Id, Entry: (DailyCommissionEntry?)entry, Index: index))
                    .Where(slot => slot.Entry!.Enabled)
                : [(Id: c.Id, Entry: (DailyCommissionEntry?)null, Index: 0)]).ToArray();
        var loadingTimeout = response.Scale(TimeSpan.FromSeconds(90));
        var battleTimeout = response.Scale(TimeSpan.FromMinutes(10));
        var actionTiming = new CommissionActionTiming(response.Scale(CommissionActionTiming.Default.AutoBattleDelay),
            response.Scale(CommissionActionTiming.Default.ResultDelay), response.Scale(CommissionActionTiming.Default.MvpDelay))
            { AutoBattlePollInterval = response.Scale(CommissionActionTiming.Default.AutoBattlePollInterval) };
        var scheduled = new IGameTask[menuTasks.Length];
        var keepMenuOpen = false;
        // Plan backwards so a skipped commission does not request a menu handoff. Execute in the selected order.
        for (var i = menuTasks.Length - 1; i >= 0; i--)
        {
            scheduled[i] = menuTasks[i].Id switch
            {
                "claim-mail" => new ClaimMailTask(_daily.Value, timing, keepMenuOpen, combat.Value, _ocr),
                "shop" => new ShopTask(_shop.Value, timing, keepMenuOpen, combat.Value),
                "home-center" => CreateHomeCenter(settings, timing, keepMenuOpen, combat.Value),
                "character-gift" => CreateCharacterGift(settings, timing, keepMenuOpen, combat.Value),
                "ancestral-war-song" => new AncestralWarSongTask(
                    new AncestralWarSongRecognizer(_commissions.Value, _commissionTemplates.Value, _ocr, _commissionLayout.Value),
                    _commissionLayout.Value, timing, actionTiming, loadingTimeout, battleTimeout, keepMenuOpen, combat.Value,
                    commissionOptions.AncestralClaimLimitEnabled ? commissionOptions.AncestralClaimLimit : null,
                    commissionOptions.AncestralChapter, _cloud?.AncestralProgress),
                "claim-activity" => new ActivityClaimsTask(_activity.Value, timing, keepMenuOpen, combat.Value),
                "claim-battle-pass" => new BattlePassTask(_battlePass.Value, timing, keepMenuOpen, combat.Value),
                "daily-commissions" => CreateCommission(CommissionKind.Daily, keepMenuOpen, menuTasks[i].Entry, menuTasks[i].Index),
                "weekly-echoes" => CreateCommission(CommissionKind.Weekly, keepMenuOpen),
                "crisis-raids" => CreateCommission(CommissionKind.Crisis, keepMenuOpen),
                "story-commissions" => CreateCommission(CommissionKind.Story, keepMenuOpen),
                _ => throw new InvalidOperationException("未登记的一条龙功能。")
            };
            if (scheduled[i] is not CommissionTask { EntrySkipReason: not null }) keepMenuOpen = true;
        }
        tasks.AddRange(scheduled);
        if (settings.CustomRoutes)
        {
            if (settings.DailyRoutes.Count == 0) throw new InvalidDataException("自定义路线列表为空。");
            var store = new RouteStore(_routesDirectory, Navigation.Maps);
            foreach (var choice in settings.DailyRoutes)
            {
                var path = Path.Combine(store.DirectoryPath, BuiltInRoutes.ResolveLibraryFile(store.DirectoryPath, choice.File));
                if (Path.GetFileName(choice.File) != choice.File || !File.Exists(path))
                    throw new InvalidDataException($"找不到自定义路线“{choice.Name}”，请在一条龙中重新选择。");
                var definition = store.Read(path);
                definition.RequireRunnable();
                tasks.Add(new RouteTask(Navigation, definition, _ => { },
                    definition.AutoPickup == true ? new PickupRecognizer(_ocr, _realtimeAssets.Value, _pickupPreferences ?? (() => settings.PickupAllowlist)) : null,
                    definition.AutoPickup == true, settings.RetryDailyRoute ? Math.Clamp(settings.DailyRouteRetries, 1, 99) : 0, logDirectory: _logDirectory ?? Path.Combine(Path.GetDirectoryName(_routesDirectory)!, "logs"),
                    combat: CombatTemplateSelection.Route(definition.AutoCombat, definition.CombatTemplateName, settings.CombatTemplateName))
                { FlightCalibration = _flightCalibration, ScreenshotOnSpecialKibo = settings.ScreenshotOnSpecialKibo,
                    AutoCatchSpecialKibo = settings.AutoCatchSpecialKibo, AllowCaptureNearBoss = settings.AllowCaptureNearBoss,
                    RecordRouteEggs = settings.RecordRouteEggs, PauseOnSpecialKibo = settings.PauseOnSpecialKibo,
                    StopOnSpecialKibo = settings.StopOnSpecialKibo });
            }
        }
        var recovery = tasks.Count == 0 ? null : new MenuRecovery(_daily.Value,
            timing with { StepTimeout = response.Scale(TimeSpan.FromSeconds(5)) });
        var exit = settings.ExitGame ? new ExitGameTask(token => (_closeGame
            ?? throw new InvalidOperationException("关闭游戏能力未装配。"))(response.Scale(TimeSpan.FromSeconds(5)), token),
            settings.ExitGameDelaySeconds, settings.CloseAssistantAfterExitGame, _exitGameMessage) : null;
        return new TaskSequence(tasks,
            (task, context, token) => task.Id == "start-journey" && !settings.RecoverBeforeAccountSwitch
                ? Task.FromResult(new TaskResult(true, "进入游戏自行确认登录起点"))
                : task is RouteTask ? Task.FromResult(new TaskResult(true, "路线自行确认导航起点")) : recovery!.EnsureAsync(context, token),
            recovery is null ? null : (context, token) => recovery.EnsureAsync(context, token, acceptHomeCenter: true),
            exit is null ? null : exit.ExecuteAsync, afterTaskName: exit?.Name,
            requireInitialGameFrame: settings.LaunchGame && tasks.Count == 0);

        CommissionTask CreateCommission(CommissionKind kind, bool keepMenuOpen, DailyCommissionEntry? dailyEntry = null,
            int dailyIndex = 0) => new(kind, commissionOptions, _commissions.Value,
            _commissionLayout.Value, _weekly.ForAccount(settings.JourneyAccount), timing, battleTimeout, loadingTimeout, actionTiming, keepMenuOpen: keepMenuOpen,
            combat: combat.Value, cloud: _cloud, dailyEntry: dailyEntry, dailyIndex: dailyIndex);
    }

    public IGameTask CreateRealtime(AssistantSettings settings)
    {
        var response = ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode);
        var defaults = RealtimeTiming.ForMode(!settings.LowPerformanceMode);
        var timing = new RealtimeTiming(response.Scale(defaults.PollInterval), response.Scale(defaults.DialogueCooldown),
            response.Scale(defaults.PickupCooldown), response.Scale(defaults.ResultTimeout))
        {
            ConfirmationSettle = response.Scale(defaults.ConfirmationSettle),
            TeleportRetryInterval = response.Scale(defaults.TeleportRetryInterval),
            RequiredObservations = defaults.RequiredObservations
        };
        IRealtimeRecognizer recognizer = new RealtimeRecognizer(_ocr, _realtimeAssets.Value, _pickupPreferences ?? (() => settings.PickupAllowlist));
        // The cloud recognition record observes results without changing them.
        if (_cloud?.WrapRealtimeRecognizer is { } wrap) recognizer = wrap(recognizer, _ocr, _realtimeAssets.Value);
        var miniGames = new List<IRealtimeMiniGame>();
        if (_cloud is null && !settings.IsCloudMode && settings.MinigamesEnabled)
        {
            if (settings.AutoRhythm) miniGames.Add(new RhythmCoordinator(new RhythmRecognizer(), new RhythmPageGate(_rhythmTemplates.Value),
                new RhythmSession(RhythmTiming.Default)));
            if (settings.AutoLinkGame) miniGames.Add(new LinkGameCoordinator(new LinkGamePageGate(_linkGameTemplates.Value), new LinkGameBoardRecognizer()));
            if (settings.AutoLockpick) miniGames.Add(new LockpickCoordinator(new LockpickPageGate(_lockpickTemplates.Value), new LockpickRecognizer()));
            if (settings.AutoLadder) miniGames.Add(new JengaCoordinator(new JengaPageGate(_jengaTemplates.Value),
                new JengaVisionTracker(), new JengaMotionPredictor()));
        }
        return new RealtimeTask(recognizer, settings.AutoSkipDialogue, settings.AutoPickup, timing,
            autoMining: settings.AutoMining, autoLogging: settings.AutoLogging, autoTeleport: settings.AutoTeleport, preferTeleportInList: settings.PreferTeleportInList,
            combatTemplate: CombatTemplateSelection.Realtime(settings.AutoCombat, settings.CombatTemplateName), miniGames: miniGames);
    }

    private HomeCenterTask CreateHomeCenter(AssistantSettings settings, DailyUiTiming timing, bool keepMenuOpen, CombatMenuRecovery combat)
    {
        var production = new HomeProductionOptions(settings.HomeAddSeeds, settings.HomeCraftMaterials, settings.HomeCraftFood,
            settings.HomeCraftGoods, (settings.HomeDisabledRecipes ?? []).ToFrozenSet(StringComparer.Ordinal),
            (settings.HomeDisabledBuildings ?? []).ToFrozenSet(StringComparer.Ordinal),
            settings.HomeRecipeLimits);
        var needBuildings = settings.HomeHatchery && (settings.HomeCollectHatched || settings.HomeStartHatching) || production.AnyCraft;
        // 仅在家园任务启用相关选项时附加标题 OCR，避免增加普通导航和战斗每帧的开销。
        var readExtras = settings.HomeOrderBoard || settings.HomeShinyTreasure;
        var homeDaily = readExtras ? new DailyUiRecognizer(_dailyTemplates.Value, new WorldHudReader(_ocr), _ocr) : _daily.Value;
        IDailyUiRecognizer recognizer = !needBuildings ? homeDaily : !readExtras ? _hatchery.Value
            : new HatcheryRecognizer(homeDaily, _hatcheryTemplates.Value, _ocr, _cloud, _buildingReader.Value);
        if (needBuildings || production.Any) recognizer = new HomeCraftRecognizer(recognizer, _dailyTemplates.Value, _homeCraftTemplates.Value);
        var seeds = settings.HomeBuySeeds
            ? HomeSeed.Choices.Where(seed => (settings.HomeSeedsToBuy ?? []).Contains(seed.Id, StringComparer.Ordinal)).ToArray()
            : [];
        return new HomeCenterTask(recognizer, _dining.Value, timing, keepMenuOpen, settings.HomeCakesOnly,
            settings.HomeCollectHatched, settings.HomeStartHatching, combat, production, _ocr,
            settings.HomeDining, settings.HomeHatchery, _logDirectory, needBuildings ? _buildingReader.Value : null,
            new OrderBoardReader(_dailyTemplates.Value, _ocr), OrderBoardSettings.From(settings),
            new ShinyTreasureReader(_ocr), ShinyTreasureSettings.From(settings))
        {
            HatchEggFilter = HatchEggFilterOptions.From(settings.HomeHatchTraitQuality, settings.HomeHatchTraitSunburst,
                settings.HomeHatchTraitShine, settings.HomeHatchExcludeNoTrait, settings.HomeHatchSpecialSmooth,
                settings.HomeHatchSpecialEverglow, settings.HomeHatchSpecialDawn),
            HatchEggReader = new HatcheryEggDetailReader(_ocr),
            SeedsToBuy = seeds,
            CreateSeedShop = settings.HomeBuySeeds
                ? context => new HomeSeedShop(context, _daily.Value, _realtimeAssets.Value, _ocr, timing,
                    (frame, canInteract, token) => HomeShopTravel.MoveAsync(context, _daily.Value, _ocr, frame, canInteract, token),
                    _logDirectory) : null
        };
    }

    private static bool WindowClosed(FrameSnapshot frame) => !GameWindow.Exists(frame.WindowHandle, frame.ProcessId);

    public void Dispose()
    {
        if (_navigation.IsValueCreated) _navigation.Value.Dispose();
        if (_journey.IsValueCreated) _journey.Value.Dispose();
        _ocr.Dispose();
    }
    private INavigationRecognizer? _cloudNavigation;
    private INavigationRecognizer Navigation => _cloud?.WrapNavigationRecognizer is { } wrap
        ? _cloudNavigation ??= wrap(_navigation.Value, _ocr) : _navigation.Value;
    public IGameTask CreateNavigation(NavigationTestRequest request, Action<NavigationStatus> report)
        => new NavigationTestTask(Navigation, request, report);
    public IGameTask CreateRoute(RouteDefinition route, Action<NavigationStatus> report, Func<PickupPreferences>? preferences = null,
        string? combatTemplateName = null, AssistantSettings? markerSettings = null, RouteTraceRecording? trace = null, int tracePointOffset = 0, int retryCount = 0,
        RouteDefinition? checkpointRoute = null, RouteResumeState? resume = null)
        => new RouteTask(Navigation, route, report,
            route.AutoPickup == true ? new PickupRecognizer(_ocr, _realtimeAssets.Value, _pickupPreferences ?? preferences) : null, route.AutoPickup == true, retryCount: retryCount, logDirectory: _logDirectory ?? Path.Combine(Path.GetDirectoryName(_routesDirectory)!, "logs"),
            combat: CombatTemplateSelection.Route(route.AutoCombat, route.CombatTemplateName, combatTemplateName))
        {
            FlightCalibration = _flightCalibration,
            AutoCatchSpecialKibo = markerSettings?.AutoCatchSpecialKibo ?? false,
            AllowCaptureNearBoss = markerSettings?.AllowCaptureNearBoss ?? false,
            RecordRouteEggs = markerSettings?.RecordRouteEggs ?? true,
            ScreenshotOnSpecialKibo = markerSettings?.ScreenshotOnSpecialKibo ?? true,
            PauseOnSpecialKibo = markerSettings?.PauseOnSpecialKibo ?? false,
            StopOnSpecialKibo = markerSettings?.StopOnSpecialKibo ?? false,
            Trace = trace,
            TracePointOffset = tracePointOffset,
            CheckpointRoute = checkpointRoute,
            Resume = resume
        };
    public RouteRecordingTask CreateRouteRecording(Action<NavigationStatus> report) => new(Navigation, report);

    private readonly Lazy<KiboFarmLayout> _kiboLayout = new(() =>
        KiboFarmLayout.Load(Path.Combine(AppContext.BaseDirectory, "assets", "kibo")));
    private readonly Lazy<TemplateCatalog> _kiboTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "kibo")));

    /// <summary>星临图志速刷：按设置里的起止面与栏位，一组一组做上阵替换与局内循环。</summary>
    public IGameTask CreateKiboFarm(
        AssistantSettings settings,
        Action<int, int>? onBatchDone = null,
        KiboAtlasStore? atlasStore = null,
        KiboFarmHistoryStore? historyStore = null,
        Action<KiboAtlasSnapshot>? onAtlasScanned = null,
        KiboFarmProgressStore? progressStore = null)
    {
        var layout = _kiboLayout.Value;
        var templates = _kiboTemplates.Value;
        if (layout.MissingTemplates(templates) is { Count: > 0 } missing)
            throw new InvalidDataException($"速刷素材缺失：{string.Join("、", missing)}。");

        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter>>? prepareAtlasFilter =
            settings.KiboAtlasFilterEnabled && atlasStore is not null && historyStore is not null
                ? async (context, token) =>
                {
                    var atlas = atlasStore.Load();
                    if (atlas is null)
                    {
                        context.Log("图鉴过滤模式：未找到星临图志扫描数据，先自动执行星临图志扫描…");
                        var scanTask = CreateKiboAtlasScan(atlasStore, onAtlasScanned);
                        var scanResult = await scanTask.ExecuteAsync(context, token);
                        if (!scanResult.Success)
                            throw new InputUnavailableException("前置星临图志扫描失败：" + scanResult.Message);
                        atlas = atlasStore.Load()
                            ?? throw new InputUnavailableException("星临图志扫描完成但未能读取数据文件。");
                    }
                    return new KiboFarmAtlasFilter(atlas, historyStore);
                }
                : null;

        Func<TaskContext, CancellationToken, Task<KiboFarmAtlasFilter?>>? prepareHistory =
            !settings.KiboAtlasFilterEnabled && atlasStore is not null && historyStore is not null
                ? (context, token) =>
                {
                    var atlas = atlasStore.Load();
                    return Task.FromResult(atlas is null ? null : new KiboFarmAtlasFilter(atlas, historyStore));
                }
                : null;

        return new KiboFarmTask(
            context => new KiboFarmScreenDriver(context, templates, layout, _ocr, _logDirectory,
                localMode: _cloud is null && !settings.IsCloudMode),
            settings.KiboStartPage, settings.KiboStartSlot, settings.KiboEndPage, settings.KiboEndSlot,
            settings.KiboRounds, onBatchDone, pageCount: layout.PageCount, prepareAtlasFilter: prepareAtlasFilter,
            progressStore: progressStore, prepareHistory: prepareHistory);
    }

    private readonly Lazy<KiboAtlasLayout> _kiboAtlasLayout = new(() =>
        KiboAtlasLayout.Load(Path.Combine(AppContext.BaseDirectory, "assets", "kibo-atlas")));
    private readonly Lazy<TemplateCatalog> _kiboAtlasTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "kibo-atlas")));

    private readonly Lazy<KiboDuelLayout> _kiboDuelLayout = new(() =>
        KiboDuelLayout.Load(Path.Combine(AppContext.BaseDirectory, "assets", "kibo-duel")));
    private readonly Lazy<TemplateCatalog> _kiboDuelTemplates = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "kibo-duel")));

    /// <summary>创建可复用的奇波对决服务（供实用工具与未来自动寻路/连打流程共用）。</summary>
    public IKiboDuelService CreateKiboDuelService(
        AssistantSettings settings,
        KiboDuelStrategySet? strategies = null,
        bool? saveDiagnosticsOverride = null,
        bool? observeOnlyOverride = null)
    {
        var layout = _kiboDuelLayout.Value;
        var templates = _kiboDuelTemplates.Value;
        var response = ResponseTiming.FromLowPerformanceMode(settings.LowPerformanceMode);
        var timing = KiboDuelTiming.ForMode(response, _cloud is not null);
        var recognizer = new KiboDuelRecognizer(
            templates,
            layout,
            _ocr,
            isWorldPageAsync: async (frame, ct) =>
            {
                var obs = await _daily.Value.ObserveAsync(frame, ct).ConfigureAwait(false);
                return obs.Page == DailyPage.World;
            },
            cloud: _cloud,
            thresholdOffset: timing.TemplateThresholdOffset);
        var observeOnly = observeOnlyOverride ?? settings.KiboDuelObserveOnly;
        IKiboDuelExecutor executor = observeOnly
            ? new DryRunKiboDuelExecutor()
            : new KiboDuelScreenExecutor(layout, timing, recognizer);
        var saveDiag = saveDiagnosticsOverride ?? settings.KiboDuelSaveDiagnostics;
        var diagnostics = saveDiag ? new KiboDuelDiagnostics(_logDirectory) : null;
        return new KiboDuelRunner(recognizer, executor, strategies ?? KiboDuelStrategySet.CreateDefault(layout), timing, diagnostics);
    }

    public IGameTask CreateKiboDuel(AssistantSettings settings)
    {
        var goal = settings.KiboDuelGoalMode switch
        {
            "single" => DuelMatchGoalKind.SingleMatch,
            "repeat" => DuelMatchGoalKind.RepeatCount,
            _ => DuelMatchGoalKind.UntilVictory
        };
        var request = new KiboDuelRequest(
            GoalKind: goal,
            MaxAttempts: goal == DuelMatchGoalKind.SingleMatch ? 1 : Math.Clamp(settings.KiboDuelMaxAttempts, 1, 99),
            LineupMode: DuelLineupMode.KeepIfReady,
            ExitToWorldWhenDone: settings.KiboDuelExitToWorld,
            SaveDiagnostics: settings.KiboDuelSaveDiagnostics,
            ObserveOnly: settings.KiboDuelObserveOnly,
            AllowLineupEdits: settings.KiboDuelAllowLineupEdits);
        return new KiboDuelTask(CreateKiboDuelService(settings), request);
    }

    /// <summary>星临图志扫描：进入星临图志逐条读取解锁状态与技能任务剩余次数，落盘单一 JSON。</summary>
    public IGameTask CreateKiboAtlasScan(
        KiboAtlasStore store,
        Action<KiboAtlasSnapshot>? onCompleted = null,
        Action<string>? reportProgress = null)
    {
        var layout = _kiboAtlasLayout.Value;
        var templates = _kiboAtlasTemplates.Value;
        if (layout.MissingTemplates(templates) is { Count: > 0 } missing)
            throw new InvalidDataException($"星临图志素材缺失：{string.Join("、", missing)}。");
        return new KiboAtlasScanTask(
            context => new KiboAtlasScreenDriver(context, templates, layout, _ocr, _logDirectory),
            store,
            layout.SkillMaxCount,
            onCompleted,
            reportProgress);
    }

    /// <summary>「记录战位」：定位一次并输出当前坐标，供把点位填进 points.json。</summary>
    /// <summary>
    /// 记录与标定工具：
    /// <c>calibrate</c> = 走位标定；<c>walk:&lt;点位Id&gt;</c> = 只测走位；
    /// <c>spot</c>/空 = 记战位；其余当作点位 Id 逐只录地图坐标。
    /// </summary>
    public IGameTask CreateBossRecorder(string? label)
    {
        if (label is not null && label.StartsWith("walk:", StringComparison.Ordinal))
            return new BossWalkTestTask(Navigation, label[5..]);
        if (label is not null && label.StartsWith("route:", StringComparison.Ordinal))
            return new BossMapPointRecorderTask(Navigation, label[6..], waypoints: true);
        if (label is not null && label.StartsWith("clearrow:", StringComparison.Ordinal))
            return new BossRouteClearTask(label[9..]);
        return string.IsNullOrWhiteSpace(label) || label == "spot"
            ? new BossPointRecorderTask(Navigation, null)
            : new BossMapPointRecorderTask(Navigation, label);
    }

    /// <summary>
    /// 每日 Boss 速刷：按设置里勾选的点位，逐个「开地图传送 → 走到战位 → 打到今天刷满」。
    /// 点位数据来自 <c>assets/boss/points.json</c>，与导航共用同一套地图与像素坐标系。
    /// </summary>
    public IGameTask CreateBossFarm(AssistantSettings settings)
    {
        var points = BossFarmPoints.Select(BossFarmPoints.Load(), Navigation.Maps, settings.BossPointIds);
        var combat = CombatTemplateSelection.Boss(settings.BossFarmWalkOnly, settings.BossCombatTemplate);
        points = ApplyRunSpec(points, settings.BossRunSpec);
        return new BossFarmTask(Navigation, points, combat, null, _ocr, settings.BossFarmWalkOnly, _logDirectory)
        {
            ExtendedProbeMs = _cloud is null ? FlightCourse.LocalProbeMs : FlightCourse.CloudProbeMs,
            CentreStepLimitMs = _cloud is null ? CentrePlan.LocalLimitMs : CentrePlan.CloudLimitMs,
            CounterMobs = !settings.BossFarmWalkOnly && settings.BossFarmCounterMobs,
            StopOnSpecialKibo = settings.BossFarmStopOnSpecialKibo
        };
    }

    // 保留原有的指定位置、指定名单和裸名称写法。排除名单逐项校验，避免拼错后误跑全部。
    internal static IReadOnlyList<BossFarmPoint> ApplyRunSpec(IReadOnlyList<BossFarmPoint> points, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return points;
        var text = spec.Replace("　", " ").Trim().TrimEnd('；', ';', '。', '，', ',', '：', ':');
        var list = points.ToList();
        BossFarmPoint Lookup(string name)
        {
            var hits = list.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                p.Id.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0 && name.Length >= 2)
                hits = list.Where(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count != 1) throw new InvalidDataException($"「{name}」没有唯一匹配的 Boss，请核对名称。");
            return hits[0];
        }
        if (text.StartsWith("指定位置", StringComparison.Ordinal))
        {
            var first = Lookup(TrimSpecValue(text["指定位置".Length..]));
            return list.Skip(list.IndexOf(first)).ToArray();
        }
        var command = text.Replace(" ", "");
        bool exclude = command.StartsWith("排除boss", StringComparison.OrdinalIgnoreCase);
        bool include = command.StartsWith("指定boss", StringComparison.OrdinalIgnoreCase);
        var names = TrimSpecValue(exclude || include ? command[6..] : text)
            .Split([',','，','、',';','；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0) throw new InvalidDataException("请填写 Boss 名称。");
        var ids = names.Select(name => Lookup(name).Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = list.Where(p => ids.Contains(p.Id) != exclude).ToArray();
        if (selected.Length == 0) throw new InvalidDataException("请至少保留一只 Boss。");
        return selected;
    }

    private static string TrimSpecValue(string value) =>
        value.TrimStart('：', ':', ' ', '　').Trim().TrimEnd('；', ';', '。', '，', ',');


}
