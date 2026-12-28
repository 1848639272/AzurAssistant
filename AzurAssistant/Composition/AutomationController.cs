using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.NavigationTest;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
using AzurAssistant.Features.Routes;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Features.Realtime;

namespace AzurAssistant.Composition;

public sealed class AutomationController(
    CapturePreviewService preview, TaskRunner runner, SettingsStore settings, DailyLogStore log,
    Func<AssistantSettings, IGameTask> createDaily, Func<AssistantSettings, IGameTask> createRealtime,
    Func<string, Action<string>, CancellationToken, Task>? launchGame = null, bool enableStartupActions = true,
    CommissionSettingsStore? commissionSettings = null, WeeklyProgressStore? weeklyProgress = null,
    Func<TaskResult, Task>? dailyCompleted = null,
    Func<NavigationTestRequest, Action<NavigationStatus>, IGameTask>? createNavigation = null,
    Func<RouteDefinition, Action<NavigationStatus>, IGameTask>? createRoute = null,
    Func<Action<NavigationStatus>, IRouteRecordingTask>? createRouteRecording = null,
    Func<AssistantSettings, Action<int, int>?, Action<KiboAtlasSnapshot>?, IGameTask>? createKiboFarm = null,
    Func<IGameTask, Func<IGameTask>, IGameTask>? superviseKiboFarm = null,
    Func<AssistantSettings, IGameTask>? createBossFarm = null,
    Func<IGameTask, Func<IGameTask>, IGameTask>? superviseBossFarm = null,
    Func<string?, IGameTask>? createBossRecorder = null,
    IReadOnlyList<NavigationMap>? navigationMaps = null, LauncherPreparation? launcherPreparation = null,
    Func<string, AssistantSettings, string?>? validateStart = null, TimeSpan? launchGameBudget = null, TimeSpan? resumeBudget = null, string? startupTaskGroup = null,
    Func<RouteDefinition, Action<NavigationStatus>, RouteTraceRecording?, int, IGameTask>? createTrackedRoute = null,
    Func<Action<KiboAtlasSnapshot>?, Action<string>?, IGameTask>? createKiboAtlasScan = null,
    KiboAtlasStore? kiboAtlasStore = null,
    Func<AssistantSettings, IGameTask>? createBackgroundMill = null,
    KiboFarmProgressStore? kiboFarmProgressStore = null,
    KiboFarmHistoryStore? kiboFarmHistoryStore = null,
    Func<RouteDefinition, Action<NavigationStatus>, RouteTraceRecording?, int, RouteResumeState?, IGameTask>? createStandaloneRoute = null,
    Func<AssistantSettings, IGameTask>? createKiboDuel = null)
{
    internal const string DailyRunSource = "daily-sequence";
    internal const string RealtimeRunSource = "realtime-assist";
    private string? ModeError(string kind) => validateStart?.Invoke(kind, Settings);

    private readonly object _completionGate = new();
    private bool _dailyCompletionPending;
    private Task<TaskResult>? _realtimeRun;
    private AssistantSettings? _realtimeSelection;
    internal bool IsDailyRunning { get { lock (_completionGate) return _dailyCompletionPending; } }
    public AssistantSettings? RunningRealtimeSelection
    {
        get { lock (_completionGate) return _realtimeRun is { IsCompleted: false } ? _realtimeSelection : null; }
    }
    private bool _initialized;
    private NavigationStatus? _navigationStatus;
    public NavigationStatus? NavigationStatus => Volatile.Read(ref _navigationStatus);
    public IReadOnlyList<NavigationMap> NavigationMaps => navigationMaps ?? [];
    private readonly bool _connectOnStartup = settings.Current.AutoConnect;
    private readonly bool _runDailyOnStartup = settings.Current.AutoRunDaily;
    private string? _orderError;
    private string? _startError;
    public Task<TaskResult?> StartupCompletion { get; private set; } = Task.FromResult<TaskResult?>(null);
    public Task<TaskResult> DailyCompletion { get; private set; } = Task.FromResult(new TaskResult(false, "尚未运行"));
    public bool IsBusy { get { lock (_completionGate) return _dailyCompletionPending || runner.IsRunning; } }
    public TaskRunner Runner => runner;
    public AssistantSettings Settings => settings.Current;
    public CommissionSettingsStore? CommissionSettings => commissionSettings;
    public WeeklyProgressStore? WeeklyProgress => weeklyProgress;
    public bool ResetWeeklyProgress()
    {
        if (IsBusy || weeklyProgress is null) return false;
        try { weeklyProgress.Reset(); log.Write("周本本地记录已重置，下次以游戏剩余次数为准"); return true; }
        catch (Exception ex) { log.Write("周本记录重置失败：" + ex.Message); return false; }
    }
    public string? SettingsError => settings.Error ?? _orderError ?? ValidateOrder(Settings);
    internal string? SaveLogLocation(bool program) => SettingsError ?? settings.SaveLogLocation(program);

    public bool SaveSettings(AssistantSettings value)
    {
        _orderError = ValidateOrder(value);
        if (_orderError is not null) { log.Write(_orderError); return false; }
        var saved = settings.Save(value);
        if (!saved) log.Write(settings.Error ?? "设置保存失败");
        return saved;
    }

    private static string? ValidateOrder(AssistantSettings value)
    {
        try { DailyFeatureOrder.Resolve(value.DailyTaskOrder); return null; }
        catch (InvalidDataException ex) { return ex.Message; }
    }

    public void StartConfigured(bool runDailyFromCommandLine)
    {
        if (_initialized) return;
        _initialized = true;
        if (!enableStartupActions) return;
        if (runDailyFromCommandLine || _runDailyOnStartup) StartupCompletion = log.WithTaskSource(DailyRunSource,
            () => RunConfiguredDailyAsync(runDailyFromCommandLine ? startupTaskGroup ?? AssistantSettings.DefaultTaskGroup : null));
        else if (SettingsError is { } error) log.Write(error, LogLevel.Error);
        else if (_connectOnStartup) preview.Start();
    }

    private async Task<TaskResult?> RunConfiguredDailyAsync(string? groupName)
    {
        log.Write("自动运行：开始执行已保存的一条龙配置");
        Task<TaskResult> completion;
        lock (_completionGate)
        {
            if (StartDailyCore(groupName)) completion = DailyCompletion;
            else
            {
                var result = new TaskResult(false, _startError ?? "一条龙未能启动");
                log.Write($"最终结果：失败；任务=日常一条龙；未启动：{result.Message}", LogLevel.Error);
                // A rejected startup must not take over another run's completion or exit ownership.
                if (IsBusy) return result;
                _dailyCompletionPending = true;
                completion = DailyCompletion = CompleteDailyAsync(Task.FromResult(result));
            }
        }
        return await completion;
    }

    /// <summary>最近一次启动被拒绝的原因（给界面直接显示，不用去翻日志）。</summary>
    public string? LastStartError => _startError;
    private bool RejectStart(string message)
    {
        _startError = message;
        log.Write(message, LogLevel.Error);
        return false;
    }

    public bool StartDaily()
    {
        lock (_completionGate) return log.WithTaskSource(DailyRunSource, () => StartDailyCore(null));
    }

    private bool StartDailyCore(string? groupName)
    {
        _startError = null;
        if (IsBusy) return RejectStart("已有功能正在运行或收尾，请等待完成。");
        var snapshot = Settings;
        if (settings.Error is { } readError) return RejectStart(readError);
        if (groupName is not null && !string.Equals(groupName, snapshot.ActiveTaskGroup, StringComparison.OrdinalIgnoreCase))
        {
            var group = snapshot.InactiveTaskGroups.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.OrdinalIgnoreCase));
            if (group is null) return RejectStart($"找不到一条龙任务组“{groupName}”。");
            snapshot = group.Tasks.ApplyTo(snapshot) with { ActiveTaskGroup = group.Name };
        }
        if (((groupName is null ? _orderError : null) ?? ValidateOrder(snapshot)) is { } error) return RejectStart(error);
        if (validateStart?.Invoke("daily", snapshot) is { } modeError) return RejectStart(modeError);
        if (groupName is not null) log.Write($"一条龙任务组：{snapshot.ActiveTaskGroup}");
        if (snapshot.CustomRoutes && snapshot.DailyRoutes.Count == 0) return RejectStart("请先为自定义路线添加至少一条已保存的路线。");
        var requiresGameInput = snapshot.CustomRoutes || snapshot.LaunchGame || snapshot.EnterGame || DailyFeatureOrder.Choices.Any(c => c.Selected(snapshot));
        if (!(requiresGameInput || snapshot.ExitGame))
        return RejectStart("请先在一条龙页面选择功能。");
        // Cloud mode launches from the web page and needs no launcher path.
        if (snapshot.LaunchGame && launchGameBudget is null && (string.IsNullOrWhiteSpace(snapshot.GameExecutablePath)
            || !Path.IsPathFullyQualified(snapshot.GameExecutablePath) || !File.Exists(snapshot.GameExecutablePath)
            || !string.Equals(Path.GetExtension(snapshot.GameExecutablePath), ".exe", StringComparison.OrdinalIgnoreCase)))
        return RejectStart("请先在设置中选择有效的游戏启动器（.exe）。");
        var response = ResponseTiming.FromLowPerformanceMode(snapshot.LowPerformanceMode);
        var timeout = response.Scale(TimeSpan.FromMinutes(snapshot.DailyCommissions || snapshot.WeeklyEchoes || snapshot.CrisisRaids || snapshot.StoryCommissions || snapshot.AncestralWarSong ? 180 : 10))
            + TimeSpan.FromSeconds(snapshot.ExitGame ? snapshot.ExitGameDelaySeconds : 0);
        if (snapshot.CustomRoutes) timeout += TimeSpan.FromMinutes(180d * snapshot.DailyRoutes.Count);
        if (snapshot.EnterGame) timeout += StartJourneyTask.UpdateTimeout + StartJourneyTask.RestartTimeout;
        if (snapshot.LaunchGame && launchGameBudget is { } launchBudget) timeout += launchBudget;
        if (resumeBudget is { } resume) timeout += resume;
        _dailyCompletionPending = true;
        var started = Start(() => createDaily(snapshot), new TaskRunOptions(timeout,
            RequiresGameInput: requiresGameInput, ResponseTiming: response, RecoverForeground: requiresGameInput,
            MinimumClickInterval: response.Scale(DailyUiTiming.MinimumClickInterval),
            PrepareWithExecutionAsync: snapshot.LaunchGame ? (execution, input, token) => launchGame is not null
                ? launchGame(snapshot.GameExecutablePath, log.Write, token)
                : (launcherPreparation ?? throw new InvalidOperationException("游戏启动器尚未配置。"))
                    .RunAsync(snapshot.GameExecutablePath, log.Write, execution, input,
                        response.Scale(TimeSpan.FromMinutes(2)), response.Scale(TimeSpan.FromMilliseconds(250)), token) : null));
        if (!started) { _dailyCompletionPending = false; return false; }
        DailyCompletion = CompleteDailyAsync(runner.Completion);
        return true;
    }

    public bool StartRealtime()
    {
        lock (_completionGate) return log.WithTaskSource(RealtimeRunSource, StartRealtimeCore);
    }

    private bool StartRealtimeCore()
    {
        if (IsBusy) { log.Write("已有功能正在运行或收尾，请等待完成。"); return false; }
        if (ModeError("realtime") is { } modeError) { log.Write(modeError, LogLevel.Error); return false; }
        var snapshot = Settings;
        if (!snapshot.HasRealtimeSelection)
        { log.Write("请先在实时辅助页面选择功能。"); return false; }
        var response = ResponseTiming.FromLowPerformanceMode(snapshot.LowPerformanceMode);
        if (!Start(() => createRealtime(snapshot), new TaskRunOptions(null, ResponseTiming: response,
            CaptureInterval: snapshot.HasRealtimeActions ? response.Scale(RealtimeTiming.ForMode(!snapshot.LowPerformanceMode).PollInterval) : null))) return false;
        _realtimeRun = runner.Completion;
        _realtimeSelection = snapshot;
        return true;
    }

    private async Task<TaskResult> CompleteDailyAsync(Task<TaskResult> completion)
    {
        // Defer completion handling until the starting call has published this run's task.
        await Task.Yield();
        try
        {
            var result = await completion;
            if (dailyCompleted is not null)
            {
                try { await dailyCompleted(result); }
                catch (Exception ex) { log.Write($"一条龙收尾处理失败，助手保持打开：{ex.Message}", LogLevel.Error); }
            }
            return result;
        }
        finally { lock (_completionGate) _dailyCompletionPending = false; }
    }

    public bool StartNavigation(NavigationTestRequest request)
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createNavigation is null) return RejectStart("导航功能未装配。");
            if (ModeError("navigation") is { } modeError) return RejectStart(modeError);
            Volatile.Write(ref _navigationStatus, new NavigationStatus(null, DateTimeOffset.Now, "正在定位"));
            return Start(() => createNavigation(request, status => Volatile.Write(ref _navigationStatus, status)),
                new TaskRunOptions(request.Mode == NavigationTestMode.Observe ? null
                    : TimeSpan.FromMinutes(request.Mode == NavigationTestMode.Teleport ? 5 : 20), RecoverForeground: true,
                    ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
        }
    }

    private bool Start(Func<IGameTask> create, TaskRunOptions options)
    {
        if (SettingsError is { } error) return RejectStart(error);
        // 所有入口共用启动时的设置快照，具体交互由输入调用方标记。
        var configured = options with { RandomInteractionDelay = Settings.RandomInteractionDelay };
        try { return runner.Start(create(), configured); }
        catch (Exception ex) { return RejectStart($"无法启动功能：{ex.Message}"); }
    }

    public Task StopAsync() => runner.StopAsync();

    public bool StartRoute(RouteDefinition route, bool saveTrace = false, int retryCount = 0, bool checkpoint = true)
        => StartRouteCore(route, saveTrace, retryCount, checkpoint, null);

    internal bool StartRouteResume(RouteDefinition route, RouteResumeState resume, bool saveTrace = false, int retryCount = 0)
        => StartRouteCore(route, saveTrace, retryCount, true, resume);

    private bool StartRouteCore(RouteDefinition route, bool saveTrace, int retryCount, bool checkpoint, RouteResumeState? resume)
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            var standalone = checkpoint ? createStandaloneRoute : null;
            if (standalone is null && createRoute is null && createTrackedRoute is null) return RejectStart("路线功能未装配。");
            if (resume is not null)
            {
                if (standalone is null) return RejectStart("路线续跑功能未装配。");
                try
                {
                    route.Validate(NavigationMaps);
                    route.RequireRunnable();
                    if (!resume.Matches(route, NavigationMaps) || RouteResumeStore.ForCurrentUser().Read() != resume)
                        return RejectStart("路线或断点已变化，请重新检查路线。");
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return RejectStart(ex.Message); }
            }
            if (ModeError("route") is { } modeError) return RejectStart(modeError);
            Volatile.Write(ref _navigationStatus, new NavigationStatus(null, DateTimeOffset.Now, "正在启动路线"));
            var trace = saveTrace && (standalone is not null || createTrackedRoute is not null) ? new RouteTraceRecording([route], 1) : null;
            var started = Start(() => standalone is null ? BuildRoute(route, trace, retryCount)
                : standalone(route, status => Volatile.Write(ref _navigationStatus, status), trace, Math.Clamp(retryCount, 0, 99), resume),
                new TaskRunOptions(TimeSpan.FromMinutes(Math.Min(180, RouteBudgetMinutes(route) + 1)) + (resumeBudget ?? TimeSpan.Zero), RecoverForeground: true,
                    ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
            if (started && trace is not null) StartTraceExport(trace);
            return started;
        }
    }

    /// <summary>Per-point minutes for the run budget: a wait step also reserves its own duration.</summary>
    internal static double RouteBudgetMinutes(RouteDefinition route) => route.Points.Sum(point =>
        (point.TeleportId is null ? 3 : 5) + (point.Action is { Kind: "wait", Seconds: { } seconds } ? seconds / 60 : 0));

    /// <summary>速刷总预算上限：12 小时。</summary>
    public const double KiboFarmBudgetCeilingMinutes = 12 * 60;

    /// <summary>
    /// 普通模式按固定组数估算；过滤模式可能反复分段直到刷满，按图志上限预留总轮次，
    /// 每次换下已满奇波或刷完配置轮次都可能产生一段进出关卡开销。
    /// </summary>
    internal static double KiboFarmBudgetMinutes(AssistantSettings settings,
        int skillMaxCount = KiboAtlasSnapshot.DefaultSkillMaxCount)
    {
        var slots = KiboFarmPlan.Range(settings.KiboStartPage, settings.KiboStartSlot,
            settings.KiboEndPage, settings.KiboEndSlot).Count;
        if (!settings.KiboAtlasFilterEnabled)
        {
            var groups = (slots + KiboFarmPlan.GroupSize - 1) / KiboFarmPlan.GroupSize;
            return Math.Min(KiboFarmBudgetCeilingMinutes, 5 + groups * (2 + settings.KiboRounds * 0.2));
        }
        var casts = skillMaxCount > 0 ? skillMaxCount : KiboAtlasSnapshot.DefaultSkillMaxCount;
        var totalRounds = (double)slots * casts;
        var segments = slots + Math.Ceiling(totalRounds / Math.Max(1, settings.KiboRounds));
        return Math.Min(KiboFarmBudgetCeilingMinutes, 5 + segments * 2 + totalRounds * 0.2);
    }



    public KiboFarmProgress? PendingKiboFarmProgress()
    {
        var snapshot = Settings;
        var progress = kiboFarmProgressStore?.Load();
        return progress?.Matches(snapshot.KiboStartPage, snapshot.KiboStartSlot, snapshot.KiboEndPage,
            snapshot.KiboEndSlot, snapshot.KiboRounds, snapshot.KiboAtlasFilterEnabled) == true ? progress : null;
    }

    public bool StartKiboFarm(Action<KiboAtlasSnapshot>? onAtlasScanned = null)
    {
        lock (_completionGate)
        {
            _startError = null;
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createKiboFarm is null) return RejectStart("星临图志速刷未装配。");
            var snapshot = Settings;
            var atlas = snapshot.KiboAtlasFilterEnabled ? kiboAtlasStore?.Load() : null;
            var atlasMissing = snapshot.KiboAtlasFilterEnabled && atlas is null;
            if (atlasMissing && snapshot.IsCloudMode)
                return RejectStart("云游戏暂不支持自动扫描星临图志，请先在本地完成扫描或取消勾选「图鉴过滤模式」。");
            if (ModeError("kibo-farm") is { } modeError) return RejectStart(modeError);
            if (KiboFarmPlan.Validate(snapshot.KiboStartPage, snapshot.KiboStartSlot,
                    snapshot.KiboEndPage, snapshot.KiboEndSlot, snapshot.KiboRounds) is { } kiboError)
                return RejectStart(kiboError);
            // 云游戏断流会自动重进并从断点续跑：这里记着「下一组从哪个栏位开始」，重进时用它重建任务；
            // 本机模式不会重进，第一次建的任务就是全部。
            var resumePage = snapshot.KiboStartPage;
            var resumeSlot = snapshot.KiboStartSlot;
            IGameTask Create()
            {
                lock (_completionGate)
                {
                    if (kiboFarmProgressStore is not null)
                        return createKiboFarm(snapshot, null, onAtlasScanned);
                    var page = resumePage;
                    var slot = resumeSlot;
                    return createKiboFarm(
                        snapshot with { KiboStartPage = page, KiboStartSlot = slot },
                        (nextPage, nextSlot) => { lock (_completionGate) { resumePage = nextPage; resumeSlot = nextSlot; } },
                        onAtlasScanned);
                }
            }
            var first = Create();
            var task = superviseKiboFarm is null ? first : superviseKiboFarm(first, Create);
            var budgetMinutes = KiboFarmBudgetMinutes(snapshot, atlas?.SkillMaxCount ?? KiboAtlasSnapshot.DefaultSkillMaxCount)
                + (atlasMissing ? 20 : 0);
            return Start(() => task,
                new TaskRunOptions(TimeSpan.FromMinutes(budgetMinutes) + (resumeBudget ?? TimeSpan.Zero),
                    RecoverForeground: true,
                    ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
        }
    }

    public KiboAtlasStore? KiboAtlasStore => kiboAtlasStore;
    public KiboFarmHistoryStore? KiboFarmHistoryStore => kiboFarmHistoryStore;

    public bool StartKiboAtlasScan(Action<KiboAtlasSnapshot>? onCompleted = null, Action<string>? reportProgress = null)
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createKiboAtlasScan is null) return RejectStart("星临图志扫描未装配。");
            if (ModeError("kibo-atlas") is { } modeError) return RejectStart(modeError);
            var task = createKiboAtlasScan(onCompleted, reportProgress);
            return Start(() => task,
                new TaskRunOptions(TimeSpan.FromMinutes(30),
                    RecoverForeground: true,
                    ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
        }
    }

    private Task<TaskResult>? _millRun;
    public bool IsBackgroundMillRunning
    {
        get { lock (_completionGate) return _millRun is { IsCompleted: false } && runner.Completion == _millRun; }
    }

    public bool StartBackgroundMill()
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createBackgroundMill is null) return RejectStart("自动磨坊未装配。");
            var snapshot = Settings;
            if (SettingsError is { } readError) return RejectStart(readError);
            if (MillLayout.Validate(snapshot.BackgroundMillRecipes, snapshot.BackgroundMillPollSeconds) is { } error)
                return RejectStart(error);
            if (ModeError("background-mill") is { } modeError) return RejectStart(modeError);
            var response = ResponseTiming.FromLowPerformanceMode(snapshot.LowPerformanceMode);
            _startError = null;
            if (!Start(() => createBackgroundMill(snapshot),
                new TaskRunOptions(null, RequiresGameInput: true, ResponseTiming: response,
                    RecoverForeground: true,
                    MinimumClickInterval: response.Scale(DailyUiTiming.MinimumClickInterval)))) return false;
            _millRun = runner.Completion;
            return true;
        }
    }

    public Task StopBackgroundMillAsync()
    {
        lock (_completionGate) return IsBackgroundMillRunning ? runner.StopAsync() : Task.CompletedTask;
    }

    private Task<TaskResult>? _kiboDuelRun;
    public bool IsKiboDuelRunning
    {
        get { lock (_completionGate) return _kiboDuelRun is { IsCompleted: false } && runner.Completion == _kiboDuelRun; }
    }

    public bool StartKiboDuel()
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createKiboDuel is null) return RejectStart("自动奇波对决未装配。");
            var snapshot = Settings;
            if (SettingsError is { } readError) return RejectStart(readError);
            if (snapshot.KiboDuelGoalMode is not ("single" or "until-victory" or "repeat")) return RejectStart("奇波对决目标无效，请重新选择。");
            if (snapshot.KiboDuelMaxAttempts is < 1 or > 99) return RejectStart("最大尝试次数应在 1–99 之间。");
            if (ModeError("kibo-duel") is { } modeError) return RejectStart(modeError);
            var response = ResponseTiming.FromLowPerformanceMode(snapshot.LowPerformanceMode);
            _startError = null;
            // 断线后无法确认结算是否生效，不用新任务从零场重新开始。
            IGameTask task;
            try { task = createKiboDuel(snapshot); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
            {
                return RejectStart("自动奇波对决初始化失败：" + ex.Message);
            }
            var attempts = snapshot.KiboDuelGoalMode == "single" ? 1 : snapshot.KiboDuelMaxAttempts;
            var budget = TimeSpan.FromMinutes(attempts * 8 + 10);
            if (!Start(() => task,
                new TaskRunOptions(budget, RequiresGameInput: true, ResponseTiming: response,
                    RecoverForeground: !snapshot.KiboDuelObserveOnly, RandomInteractionDelay: snapshot.RandomInteractionDelay,
                    MinimumClickInterval: response.Scale(TimeSpan.FromMilliseconds(80))))) return false;
            _kiboDuelRun = runner.Completion;
            return true;
        }
    }

    public Task StopKiboDuelAsync()
    {
        lock (_completionGate) return IsKiboDuelRunning ? runner.StopAsync() : Task.CompletedTask;
    }

    /// <summary>整轮含所有补跑和云端恢复，暂停时间沿用任务框架的处理。</summary>
    public static TimeSpan BossFarmBudget => TimeSpan.FromHours(12);

    private Task<TaskResult>? _bossRun;
    public bool IsBossRunning => _bossRun is { IsCompleted: false } && _bossRun == runner.Completion;
    public bool StartBossFarm()
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createBossFarm is null) return RejectStart("每日 Boss 速刷未装配。");
            if (ModeError("boss-farm") is { } modeError) return RejectStart(modeError);
            var snapshot = Settings;
            IGameTask first;
            try { first = createBossFarm(snapshot); }
            catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.IOException or ArgumentException or UnauthorizedAccessException) { return RejectStart(ex.Message); }
            var farm = first as BossFarmTask;
            IGameTask Resume() => farm?.Restart() ?? createBossFarm(snapshot);
            var task = superviseBossFarm is null ? first : superviseBossFarm(first, Resume);
            if (farm != null) task = farm.WithReport(task, snapshot.IsCloudMode);
            var started = Start(() => task,
                new TaskRunOptions(BossFarmBudget,
                    RecoverForeground: true,
                    ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
            if (started) _bossRun = runner.Completion;
            return started;
        }
    }
    /// <summary>记录当前战位坐标（不跳转、不战斗）。</summary>
    public bool StartBossRecorder(string? label)
    {
        lock (_completionGate)
        {
            if (IsBusy) return RejectStart("已有功能正在运行，请先停止当前任务。");
            if (createBossRecorder is null) return RejectStart("记录战位工具未装配。");
            var task = createBossRecorder(label);
            var started = Start(() => task, new TaskRunOptions(null, RecoverForeground: true,
                ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
            if (started) _bossRun = runner.Completion;
            return started;
        }
    }

    public bool StartRouteQueue(IReadOnlyList<RouteDefinition> routes, int rounds, bool saveTrace = false, IReadOnlySet<int>? traceRoutes = null, int retryCount = 0)
    {
        lock (_completionGate)
        {
            if (IsBusy || createRoute is null && createTrackedRoute is null || routes.Count == 0 || rounds is < 1 or > 99) return false;
            var trace = createTrackedRoute is not null && (saveTrace || traceRoutes is { Count: > 0 })
                ? new RouteTraceRecording(routes, rounds, saveTrace ? null : traceRoutes) : null;
            var started = Start(() => new RouteQueueTask(routes.Select((route, index) =>
                BuildRoute(route, trace?.IncludesRoute(index + 1) == true ? trace : null, retryCount)).ToArray(), rounds, trace),
                new TaskRunOptions(null, RecoverForeground: true, ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)));
            if (started && trace is not null) StartTraceExport(trace);
            return started;
        }
    }

    private IGameTask BuildRoute(RouteDefinition route, RouteTraceRecording? trace, int retryCount)
    {
        void Report(NavigationStatus status) => Volatile.Write(ref _navigationStatus, status);
        return createTrackedRoute is not null ? createTrackedRoute(route, Report, trace, Math.Clamp(retryCount, 0, 99)) : createRoute!(route, Report);
    }

    private int _traceExportVersion;
    private string _routeTraceStatus = "";
    public string RouteTraceStatus => Volatile.Read(ref _routeTraceStatus);

    private void StartTraceExport(RouteTraceRecording trace)
    {
        var version = ++_traceExportVersion;
        Volatile.Write(ref _routeTraceStatus, "");
        var completion = runner.Completion;
        var maps = NavigationMaps;
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                var result = await completion.ConfigureAwait(false);
                Publish("正在导出轨迹报告…");
                var directory = Path.Combine(log.DirectoryPath, "路线轨迹报告");
                var exported = RouteTraceExporter.Save(directory, trace.Finish(result), maps);
                message = exported.ImageFailures > 0
                    ? $"轨迹 JSON 已保存，{exported.ImageFailures} 张地图导出失败。"
                    : $"轨迹报告已保存（{exported.Images} 张地图）。";
                log.Write($"{message} 目录：{exported.Directory}");
            }
            catch (Exception ex)
            {
                message = "轨迹报告导出失败，详见日志。";
                log.Write($"{message} {ex.Message}", LogLevel.Warning);
            }
            Publish(message);
        });

        void Publish(string message)
        {
            lock (_completionGate)
                if (_traceExportVersion == version) Volatile.Write(ref _routeTraceStatus, message);
        }
    }

    private IRouteRecordingTask? _recorder;
    private Task<TaskResult>? _recordingCompletion;
    public bool IsRecording { get { lock (_completionGate) return _recordingCompletion is { IsCompleted: false }; } }

    public bool StartRecording()
    {
        lock (_completionGate)
        {
            if (IsRecording) return true;
            if (IsBusy || createRouteRecording is null) return RejectStart("当前无法开始路线录制。");
            if (ModeError("recording") is { } modeError) return RejectStart(modeError);
            Volatile.Write(ref _navigationStatus, new(null, DateTimeOffset.Now, "正在定位"));
            var recording = createRouteRecording(status => Volatile.Write(ref _navigationStatus, status));
            if (!Start(() => recording, new TaskRunOptions(null, RecoverForeground: true,
                ResponseTiming: ResponseTiming.FromLowPerformanceMode(Settings.LowPerformanceMode)))) return false;
            _recorder = recording;
            _recordingCompletion = runner.Completion;
            return true;
        }
    }

    public Task<RouteRecordingResult> RecordPointAsync(string? mapId = null, string? teleportId = null)
        => RecordPointAsync(mapId, teleportId, CancellationToken.None);

    public async Task<RouteRecordingResult> RecordPointAsync(string? mapId, string? teleportId, CancellationToken cancellationToken)
    {
        Task<RouteRecordingResult> request;
        Task<TaskResult> completion;
        lock (_completionGate)
        {
            if (!IsRecording || _recorder is null) return new(null, "录制会话已结束。");
            request = _recorder.RequestPointAsync(mapId, teleportId, cancellationToken);
            completion = _recordingCompletion!;
        }
        await Task.WhenAny(request, completion);
        return request.IsCompleted ? await request : new(null, (await completion).Message);
    }

    public Task CancelRecordingAsync()
    {
        lock (_completionGate) return IsRecording ? runner.StopAsync() : Task.CompletedTask;
    }

    public void FinishRecording()
    {
        lock (_completionGate) _recorder?.Finish();
    }
}
