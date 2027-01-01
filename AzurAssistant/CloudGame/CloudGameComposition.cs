using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

/// <summary>Cloud-mode wiring used by <see cref="Bootstrapper"/>, kept here so the upstream composition stays a small diff.</summary>
internal sealed class CloudGameComposition
{
    /// <summary>The features that work on the cloud stream; <see cref="ValidateStart"/> refuses the others.</summary>
    private static readonly HashSet<string> SupportedInCloudMode =
    [
        "launch-game",
        "enter-game",
        "exit-game",
        "claim-mail",
        "claim-activity",
        "shop",
        "home-center",
        "character-gift",
        "claim-battle-pass",
        "ancestral-war-song",
        "weekly-echoes",
        "daily-commissions",
        "crisis-raids",
        "story-commissions",
        "hatchery",
        "custom-routes",
        "realtime",
        "navigation",
        "route",
        "recording",
        "kibo-farm",
        "kibo-atlas",
        "kibo-duel",
        "background-mill",
        "boss-farm",
    ];
    /// <summary>The message <c>TaskRunner</c> gives a run the user stopped (F10 or 停止); such a run keeps the game open.</summary>
    private const string UserStoppedMessage = "功能已取消";

    private readonly CloudGameHost _host;
    private readonly CapturePreviewService _preview;
    private readonly Func<AssistantSettings> _settings;
    private readonly Action<string> _log;
    private bool _runWantsExit;

    public CloudGameComposition(CloudGameHost host, CapturePreviewService preview, Func<AssistantSettings> settings, Action<string> log,
        string? routesDirectory = null)
    {
        _host = host;
        _routesDirectory = routesDirectory ?? System.IO.Path.Combine(AssistantPaths.Current.LibraryDirectory, "routes");
        _preview = preview;
        _settings = settings;
        _log = log;
        Launcher = new CloudGameLauncher(host, () => Math.Max(0, _settings().CloudMinFreeMinutes), log);
        Closer = new CloudGameCloser(host, log);
        RealtimeDiagnostics = new CloudRealtimeDiagnostics(host, () => _settings().CloudRealtimeSamples, log);
        NavigationDiagnostics = new CloudNavigationDiagnostics(host, () => _settings().CloudNavigationSamples, log);
        Tolerances = CloudTolerances.Cloud with
        {
            WrapRealtimeRecognizer = RealtimeDiagnostics.Wrap,
            WrapNavigationRecognizer = NavigationDiagnostics.Wrap,
            AncestralProgress = () => _activeRun?.Progress.Ancestral,
            PriorCommissionClaims = (kind, type) => _activeRun?.Progress.ClaimsFor(kind, type) ?? 0,
            SaveDiagnosticFrame = (frame, tag, frameLog) => CloudDiagnosticFrames.SaveAsync(host.LogDirectory, frame, tag, frameLog)
        };
    }

    internal CloudNavigationDiagnostics NavigationDiagnostics { get; }

    /// <summary>Upstream's route recording wrapped for the coexist run.</summary>
    public Features.Routes.IRouteRecordingTask CreateRouteRecording(Func<Features.Routes.IRouteRecordingTask> create) =>
        new CloudRouteRecording(_host, create, TeleportName, _log);

    private static readonly Lazy<IReadOnlyList<Game.Navigation.NavigationMap>> Maps = new(() =>
        Game.Navigation.NavigationMapCatalog.Load(verifyFiles: false, availableOnly: true).Maps);

    private static string? TeleportName(string? mapId, string teleportId) =>
        Maps.Value.Where(m => mapId is null || m.Id == mapId).SelectMany(m => m.Teleports).FirstOrDefault(t => t.Id == teleportId)?.Name;

    /// <summary>Extra run time for the re-entries (进入游戏 and the repeated part count; the queue does not).</summary>
    public static TimeSpan ResumeBudget => TimeSpan.FromMinutes(15);

    private CloudRunSupervisor? _activeRun, _lastRun;

    /// <summary>A 一条龙 inside the run supervisor; <paramref name="create"/> also builds the rest of the run after a re-entry.</summary>
    public IGameTask SuperviseDaily(AssistantSettings snapshot, Func<AssistantSettings, IGameTask> create,
        Func<Features.Routes.RouteDefinition, IGameTask> createRoute) =>
        new CloudRunSupervisor(this, _host, _preview, CloudRunKind.Daily, create(snapshot), snapshot, create, _log, createDailyRoute: createRoute);

    /// <summary>A route run inside the cloud run supervisor; <paramref name="create"/> makes upstream's route task.</summary>
    public IGameTask SuperviseRoute(Features.Routes.RouteDefinition route, Func<Features.Routes.RouteDefinition, IGameTask> create,
        Func<AssistantSettings, IGameTask> createDaily) =>
        new CloudRunSupervisor(this, _host, _preview, CloudRunKind.Route, create(route), _settings(), createDaily, _log, route, create);

    /// <summary>A navigation test inside the cloud run supervisor (pause only, no re-entry).</summary>
    public IGameTask SuperviseNavigation(IGameTask task, Func<AssistantSettings, IGameTask> createDaily) =>
        new CloudRunSupervisor(this, _host, _preview, CloudRunKind.Navigation, task, _settings(), createDaily, _log);

    /// <summary>
    /// 单个功能任务（星临图志速刷）的云游戏外壳：网络抖动时暂停等待而不是判失败，断流时自动重进，
    /// 并用 <paramref name="create"/> 按它自己上报的栏位重建任务接着跑。
    /// </summary>
    public IGameTask SuperviseFeature(IGameTask first, Func<IGameTask> create, Func<AssistantSettings, IGameTask> createDaily,
        bool enterAfterRelaunch = false) =>
        new CloudRunSupervisor(this, _host, _preview, CloudRunKind.Feature, first, _settings(), createDaily, _log, createFeature: create)
            { EnterFeatureAfterRelaunch = enterAfterRelaunch };

    internal void BeginRun(CloudRunSupervisor run) => _activeRun = _lastRun = run;
    internal void EndRun(CloudRunSupervisor run) { if (_activeRun == run) _activeRun = null; }

    /// <summary>OfflineReplay network-resume: route definitions without route files.</summary>
    internal Func<DailyRouteChoice, Features.Routes.RouteDefinition?>? RouteReaderOverride { get; set; }

    private readonly string _routesDirectory;

    /// <summary>One 一条龙 custom route as upstream reads it (null when the file cannot be read any more).</summary>
    internal Features.Routes.RouteDefinition? ReadDailyRoute(DailyRouteChoice choice)
    {
        if (RouteReaderOverride is { } reader) return reader(choice);
        try
        {
            var store = new Features.Routes.RouteStore(_routesDirectory, Maps.Value);
            return store.Read(System.IO.Path.Combine(store.DirectoryPath, Features.Routes.BuiltInRoutes.ResolveLibraryFile(store.DirectoryPath, choice.File)));
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Log($"续做时读取路线“{choice.Name}”失败：{ex.Message}"); return null; }
    }

    public CloudTolerances Tolerances { get; }
    internal CloudRealtimeDiagnostics RealtimeDiagnostics { get; }

    /// <summary>The real-time assist in cloud mode; <paramref name="actions"/> is null when only 「隐藏 UID」 is ticked.</summary>
    public IGameTask CreateRealtime(AssistantSettings snapshot, IGameTask? actions) =>
        new CloudRealtimeTask(actions, snapshot.HideUid, _host, actions is null ? null : RealtimeDiagnostics);

    public CloudGameLauncher Launcher { get; }
    public CloudGameCloser Closer { get; }

    /// <summary>Extra 一条龙 time for 启动游戏 (page, queue, first picture).</summary>
    public static TimeSpan LaunchBudget => CloudGameLauncher.Budget;

    /// <summary>Replacement launch hook of <c>AutomationController</c> (the launcher path is not used in cloud mode).</summary>
    public async Task LaunchAsync(string _, Action<string> __, CancellationToken token)
    {
        _host.RunTouchedGame = true;
        await Launcher.RunAsync(token);
    }

    /// <summary>The 关闭游戏 step: stop the frame preview, then end the cloud session through the page.</summary>
    public async Task CloseGameAsync(TimeSpan _, CancellationToken token)
    {
        await _preview.StopAsync();
        await Closer.EndAsync("一条龙「关闭游戏」", token);
    }

    public Func<FrameSnapshot, TaskContext, CancellationToken, Task<FrameSnapshot>> CreateReconnect(AssistantSettings _) =>
        new CloudJourneyReconnect(_host, _preview, Launcher, _log).ReconnectAsync;

    /// <summary>Refuses features the browser backend cannot run, with the reason, before any task starts.</summary>
    public string? ValidateStart(string kind, AssistantSettings settings)
    {
        if (Unsupported(kind, settings) is { Length: > 0 } unsupported)
            return $"云游戏模式暂不支持：{string.Join("、", unsupported)}";
        if (kind != "realtime") NoteNetworkSettings();
        switch (kind)
        {
            case "realtime":
                _host.NavigationRun = false;
                return ValidateRealtime();
            case "navigation" or "route" or "recording":
                return ValidateNavigation(kind);
            case "boss-farm":
                return ValidateFixedDisplayTool("每日 Boss 速刷");
            case "character-gift":
                return ValidateFixedDisplayTool("角色送礼");
            case "background-mill":
                return ValidateFixedDisplayTool("自动磨坊");
            case "kibo-farm" or "kibo-atlas":
                return ValidateFixedDisplayTool(kind == "kibo-atlas" ? "星临图志扫描" : "星临图志速刷");
            case "kibo-duel":
                if (!settings.KiboDuelObserveOnly) return ValidateFixedDisplayTool("自动奇波对决");
                if (!_host.IsInitialized) return "云游戏面板尚未就绪，请稍候再观察奇波对决。";
                try { _host.EnsureInputReady(); }
                catch (InvalidOperationException ex) { return ex.Message; }
                _host.NextRunMode = CloudControlMode.Coexist;
                _host.NavigationRun = false;
                Log("奇波对决仅观察模式：可以手动游玩，助手不操作。");
                return null;
        }
        _lastRun = null;
        _host.NextRunMode = CloudControlMode.Automation;
        // A layout change stops navigation (upstream rule), so custom routes keep the display fixed.
        _host.NavigationRun = settings.CustomRoutes;
        if (settings.CustomRoutes)
        {
            Log($"本次一条龙包含 {settings.DailyRoutes.Count} 条自定义路线（每条路线上游时限 180 分钟，实际通常 5–15 分钟）；" +
                "路线运行时屏蔽手动操作，显示（收起 / 全屏）暂时不能切换；免费时长只在启动前检查一次");
        }
        var tasks = DailyFeatureOrder.Choices.Where(c => c.Selected(settings)).ToArray();
        // A new run: remember whether it should end the cloud game, and that it has not touched the game yet.
        _runWantsExit = settings.ExitGame;
        _host.RunTouchedGame = false;
        Closer.CurrentRun++;
        if (!settings.LaunchGame)
        {
            if (!_host.IsInitialized) return "云游戏面板尚未就绪，请稍候再运行（或勾选「启动游戏」，助手会等待网页就绪）。";
            // Only 关闭游戏: nothing to observe; it ends the session if one is running.
            var onlyExit = settings.ExitGame && !settings.EnterGame && tasks.Length == 0;
            if (!onlyExit)
            {
                try { _host.EnsureInputReady(); }
                catch (InvalidOperationException ex)
                {
                    return _host.IsStreaming ? ex.Message
                        : $"{ex.Message}\n也可以在一条龙里勾选「启动游戏」，由助手自动点网页上的「开始游戏」。";
                }
            }
        }
        return null;
    }

    /// <summary>Names of the selected features not in <see cref="SupportedInCloudMode"/>.</summary>
    private static string[] Unsupported(string kind, AssistantSettings settings)
    {
        (bool Selected, string Id, string Name)[] wanted = kind switch
        {
            "character-gift" => [(true, kind, "角色送礼")],
            "realtime" => [(true, kind, "实时辅助")],
            "navigation" => [(true, kind, "导航测试")],
            "route" => [(true, kind, "运行路线")],
            "recording" => [(true, kind, "路线录制")],
            "kibo-farm" => [(true, kind, "星临图志速刷")],
            "kibo-duel" => [(true, kind, "自动奇波对决")],
            "boss-farm" => [(true, kind, "每日 Boss 速刷")],
            "kibo-atlas" => [(true, kind, "星临图志扫描")],
            "background-mill" => [(true, kind, "自动磨坊")],
            _ => [(settings.LaunchGame, "launch-game", "启动游戏"), (settings.EnterGame, "enter-game", "进入游戏"), (settings.ExitGame, "exit-game", "关闭游戏"),
                .. DailyFeatureOrder.Choices.Select(c => (c.Selected(settings), c.Id, c.Name)),
                (settings.HomeCenter && (settings.HomeCollectHatched || settings.HomeStartHatching), "hatchery", "家园中枢的孵化桩收取 / 孵化"),
                (settings.CustomRoutes, "custom-routes", "自定义路线")],
        };
        return [.. wanted.Where(w => w.Selected && !SupportedInCloudMode.Contains(w.Id)).Select(w => w.Name)];
    }

    /// <summary>One reminder line at task start when the page's menu showed a quality below 超清.</summary>
    private void NoteNetworkSettings()
    {
        if (_host.Network.Menu is { Quality: { } quality } menu && !menu.QualityHighEnough)
            Log($"提示：网页画质为「{quality}」。建议用「超清」或「原画」；画质偏低时画面整体偏糊，网络判断只和本次自己的清晰画面比较");
    }

    /// <summary>The real-time assist runs next to manual play: it needs the game picture now and leaves the game running.</summary>
    private string? ValidateRealtime()
    {
        if (!_host.IsInitialized) return "云游戏面板尚未就绪，请稍候再运行实时辅助。";
        try { _host.EnsureInputReady(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        _host.NextRunMode = CloudControlMode.Coexist;
        return null;
    }

    /// <summary>导航测试 and 运行路线 run in automatic mode, 路线录制 next to manual play; all need the game picture now.</summary>
    private string? ValidateNavigation(string kind)
    {
        var name = kind switch { "navigation" => "导航测试", "route" => "运行路线", _ => "路线录制" };
        if (!_host.IsInitialized) return $"云游戏面板尚未就绪，请稍候再{(kind == "recording" ? "开始" : "运行")}{name}。";
        try { _host.EnsureInputReady(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        var recording = kind == "recording";
        _host.NextRunMode = recording ? CloudControlMode.Coexist : CloudControlMode.Automation;
        _host.NavigationRun = !recording;
        Log(recording
            ? "路线录制：可以照常游玩（不屏蔽手动操作，画面固定 1080p）；按「记录当前点」快捷键记录，「前往目标传送点」时助手会接管几秒"
            : $"{name}：屏蔽手动操作（和一条龙一样），运行中显示（收起 / 全屏）暂时不能切换");
        return null;
    }

    /// <summary>
    /// 星临图志扫描、速刷与自动磨坊全程按 1920×1080 固定坐标点击，所以必须固定显示并屏蔽手动操作，
    /// 否则用户一收起重置版面，坐标就全错。
    /// </summary>
    private string? ValidateFixedDisplayTool(string name)
    {
        if (!_host.IsInitialized) return $"云游戏面板尚未就绪，请稍候再运行{name}。";
        try { _host.EnsureInputReady(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        _host.NextRunMode = CloudControlMode.Automation;
        _host.NavigationRun = true;
        Log($"{name}：固定 1080p 显示并屏蔽手动操作（和一条龙一样），运行中显示（收起 / 全屏）暂时不能切换");
        return null;
    }

    /// <summary>The Windows notification at the end of a 一条龙 (not for a run the user stopped).</summary>
    private void NotifyDailyEnd(TaskResult result)
    {
        var run = _lastRun;
        if (result.Stopped || result.Message == UserStoppedMessage) return;
        if (result.Success)
            _host.Notify("一条龙完成", result.Message + (run?.Relaunches > 0 ? $"（中途自动重进 {run.Relaunches} 次）" : ""), CloudNotifyKind.Success);
        else if (run?.StopNotified != true) _host.Notify("一条龙没有全部完成", result.Message, CloudNotifyKind.Critical);
    }

    /// <summary>
    /// Runs before upstream's "close the assistant" handling. A failed run with 关闭游戏 ticked still ends the cloud game
    /// so play time is not used up, and a run that did not fully succeed never closes the assistant.
    /// </summary>
    public async Task<TaskResult> OnDailyCompletedAsync(TaskResult result)
    {
        NotifyDailyEnd(result);
        if (result.Success || !_runWantsExit || !_host.RunTouchedGame) return result;
        var adjusted = result with { RequestApplicationExit = false };
        if (result.Stopped || result.Message == UserStoppedMessage)
        {
            Log("一条龙被手动停止，按设计不结束云游戏");
            return adjusted;
        }
        if (Closer.EndedCurrentRun || !_host.IsStreaming && _host.Status.Stage != CloudPageStage.Reconnecting) return adjusted;
        Log($"一条龙没有全部完成（{result.Message}），已勾选「关闭游戏」：先保存网页快照，再结束云游戏以免继续消耗时长");
        await CloudPageSnapshot.SaveAsync(_host, "一条龙失败后结束云游戏前");
        try
        {
            await _preview.StopAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await Closer.EndAsync("一条龙中途失败", timeout.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or TimeoutException)
        { Log($"一条龙失败后结束云游戏没有成功：{ex.Message}"); }
        return adjusted;
    }

    /// <summary>Our own log lines; the classes created here get the plain log and add the prefix themselves.</summary>
    private void Log(string message) => _log(CloudLog.Prefix + message);
}
