using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using AzurAssistant.UI;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Features.KiboAtlas;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Vision;
using System.IO;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using System.Net.Http;
using System.Text.Json;
using AzurAssistant.CloudGame;

namespace AzurAssistant.Composition;

public static class Bootstrapper
{
    internal static (SettingsStore Settings, DailyLogStore Log) OpenStores(AssistantPaths paths,
        string? settingsPath = null, DailyLogStore? existing = null, string? startupMessage = null)
    {
        // 设置归一化也可能写日志，先暂存，保证第一行和后续输出落在同一个目录。
        var pending = new List<string>();
        DailyLogStore? log = null;
        var settings = new SettingsStore(settingsPath ?? Path.Combine(paths.UserDirectory, "settings.json"),
            preferences => PickupAllowlistCatalog.Default.Normalize(preferences),
            message => { if (log is null) pending.Add(message); else log.Write(message); });
        log = existing ?? new LogLocation(paths).Open(settings.Current.SaveLogsInProgramDirectory);
        if (startupMessage is not null) log.Write(startupMessage);
        if (log.LocationWarning is { } warning) log.Write(warning, LogLevel.Warning);
        foreach (var message in pending) log.Write(message);
        pending.Clear();
        return (settings, log);
    }

    public static MainWindow CreateWindow(bool runDailyFromCommandLine = false, bool enableStartupActions = true, string? settingsPath = null,
        bool exitAfterDaily = false, DailyLogStore? startupLog = null, bool enableGlobalHotkeys = true, string? startupTaskGroup = null,
        SettingsStore? startupSettings = null, ManagedDailySession? managed = null, string? startupBossOnce = null)
    {
        var dataDirectory = settingsPath is null ? DataRoot() : Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        var paths = AssistantPaths.Current with { UserDirectory = dataDirectory };
        var (settings, log) = startupSettings is not null && startupLog is not null
            ? (startupSettings, startupLog) : OpenStores(paths, settingsPath, startupLog);
        log.Write("蔚蓝助手 v1.0.13 已就绪");
        // The game mode is fixed at start-up; the local client path is unchanged.
        var cloud = settings.Current.IsCloudMode ? new CloudGameHost(dataDirectory, log.Write) : null;
        if (cloud is not null) log.Write("运行模式：云游戏（官方网页）");
        Func<IFrameSource> frameSource = cloud is not null ? () => new CloudFrameSource(cloud)
            : () => new ReferenceSpaceFrameSource(new WindowsGraphicsFrameSource(GameWindow.FindGame(), log.Write));
        var preview = new CapturePreviewService(frameSource, log.Write, log.WriteDiagnostic);
        if (cloud is null) preview.RefreshIdleMode(settings.Current.LowPerformanceMode);
        var launcher = new LauncherPreparation();
        InputCoordinator input;
        if (cloud is not null) input = new InputCoordinator(new CloudGameInput(cloud));
        else
        {
            var nativeInput = new WindowsGameInput(launcher.InputWindow);
            input = new InputCoordinator(nativeInput, timing => nativeInput.SetActivationTiming(
                timing.Scale(TimeSpan.FromSeconds(3)), timing.Scale(TimeSpan.FromMilliseconds(200)), timing.Scale(TimeSpan.FromMilliseconds(40))));
        }
        log.Write(settings.Error is null
            ? HomeSettingsLog.Describe(settings.Current)
            : settings.Error + "；" + HomeSettingsLog.Describe(settings.Current));
        var commissionSettings = new CommissionSettingsStore(Path.Combine(dataDirectory, "commissions.json"));
        if (settings.Error is null && commissionSettings.Error is null)
        {
            try
            {
                var current = settings.Current;
                var migrated = CommissionOptions.MigrateDailyTaskGroups(current, commissionSettings.Current);
                if (!ReferenceEquals(current, migrated) && !settings.Save(migrated))
                    log.Write(settings.Error ?? "多日常委托配置未能保存", LogLevel.Warning);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                log.Write("日常委托配置未能迁移：" + error.Message, LogLevel.Warning);
            }
        }
        var weekly = new WeeklyProgressStore(Path.Combine(dataDirectory, "weekly-progress.json"));
        var kiboAtlasStore = new KiboAtlasStore(Path.Combine(dataDirectory, "data", "kibo-atlas.json"));
        var kiboFarmHistoryStore = new KiboFarmHistoryStore(Path.Combine(dataDirectory, "data", "kibo-farm-history.json"));
        var kiboFarmProgressStore = new KiboFarmProgressStore(Path.Combine(dataDirectory, "data", "kibo-farm-progress.json"));
        var routesDirectory = Path.Combine(settingsPath is null ? AssistantPaths.Current.LibraryDirectory : dataDirectory, "routes");
        try { Features.Routes.BuiltInRoutes.Install(Path.Combine(AppContext.BaseDirectory, "assets", "routes"), routesDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write("内置路线未能全部更新，下次启动时会重试：" + ex.Message, LogLevel.Warning);
        }
        var cloudDaily = cloud is null ? null : new CloudGameComposition(cloud, preview, () => settings.Current, log.Write, routesDirectory);
        // Cloud mode closes and restarts the game through the web page instead of AzurPromilia.exe.
        var features = new FeatureCatalog(commissionSettings, weekly, cloudDaily is not null ? cloudDaily.CloseGameAsync : async (timeout, token) =>
        {
            await preview.StopAsync();
            await GameCloser.CloseAsync(log.Write, timeout, token);
        }, cloudDaily is not null ? cloudDaily.CreateReconnect : options => new JourneyRestartConnection(preview, () => GameWindow.FindGameIfPresent(), async (context, token) =>
        {
            var path = OfficialLauncherInstallation.Resolve(options.GameExecutablePath);
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)
                || !string.Equals(Path.GetFileName(path), "launcher.exe", StringComparison.OrdinalIgnoreCase))
            {
                context.Log("未配置有效的官方启动器，请手动启动游戏；仍在等待新游戏窗口");
                return;
            }
            context.Log("更新后游戏进程已退出，正在通过官方启动器重新启动一次");
            var timing = ResponseTiming.FromLowPerformanceMode(options.LowPerformanceMode);
            await launcher.RunAsync(path, context.Log, context.Execution, context.Input, StartJourneyTask.RestartTimeout,
                timing.Scale(TimeSpan.FromMilliseconds(250)), token);
        }).ReconnectAsync, routesDirectory, pickupPreferences: () => settings.Current.PickupAllowlist,
            logDirectory: log.DirectoryPath, exitGameMessage: cloudDaily is null ? null : CloudGameCloser.DoneMessage,
            cloudTolerances: cloudDaily?.Tolerances, calibrationDirectory: Path.Combine(dataDirectory, "data"));
        var runner = new TaskRunner(preview, input, log, frameInterruption: new FrameInterruptionPolicy(
            features.IsSpecialDungeonNoticeVisible, TimeSpan.FromSeconds(10), "特殊副本提醒挡住当前目标，10 秒后复查")
            { Locate = features.LocateSpecialDungeonNotice });
        MainWindow? window = null;
        var commandLineExit = exitAfterDaily && runDailyFromCommandLine && enableStartupActions;
        Func<AssistantSettings, IGameTask> createDaily = snapshot => snapshot.CustomRoutes || snapshot.EnterGame || DailyFeatureOrder.Choices.Any(choice => choice.Selected(snapshot))
                ? features.WithWorldRecovery(features.WithExtraRewards(features.CreateDaily(snapshot), snapshot, daily: true)) : features.CreateDaily(snapshot);
        IGameTask CreateRoute(Features.Routes.RouteDefinition route, Action<Game.Navigation.NavigationStatus> report,
            Features.Routes.RouteTraceRecording? trace, int retryCount, bool checkpoint, Features.Routes.RouteResumeState? resume)
        {
            var snapshot = settings.Current;
            return cloudDaily is null ? Build(route) : cloudDaily.SuperviseRoute(route, Build, createDaily);

            IGameTask Build(Features.Routes.RouteDefinition part)
            {
                var task = features.CreateRoute(part, report, combatTemplateName: snapshot.CombatTemplateName,
                    markerSettings: snapshot, trace: trace, tracePointOffset: route.Points.Count - part.Points.Count,
                    retryCount: retryCount, checkpointRoute: checkpoint ? route : null,
                    resume: ReferenceEquals(part, route) ? resume : null);
                return features.WithWorldRecovery(route.AutoPickup == true ? features.WithExtraRewards(task) : task);
            }
        }
        var automation = new AutomationController(preview, runner, settings, log,
            // Cloud mode wraps runs in a supervisor that pauses on network trouble and re-enters after a disconnect.
            cloudDaily is null ? createDaily : snapshot => cloudDaily.SuperviseDaily(
                snapshot.DailyCommissions && commissionSettings.Error is null
                    ? snapshot with { GroupCommission = JsonSerializer.SerializeToElement(
                        CommissionOptions.ForGroup(snapshot.GroupCommission, commissionSettings.Current, snapshot.DailyCommissions)) }
                    : snapshot, createDaily,
                route => features.WithExtraRewards(features.CreateRoute(route, _ => { }, () => snapshot.PickupAllowlist,
                    snapshot.CombatTemplateName, markerSettings: snapshot), snapshot, daily: true)),
            snapshot =>
            {
                var actions = snapshot.HasRealtimeActions ? features.WithWorldRecovery(features.WithExtraRewards(features.CreateRealtime(snapshot), snapshot)) : null;
                // Cloud mode draws the UID mask inside the page; there is no game window to follow.
                if (cloudDaily is not null) return cloudDaily.CreateRealtime(snapshot, actions);
                return snapshot.HideUid ? new UidOverlayTask(actions, preview, System.Windows.Application.Current.Dispatcher) : actions!;
            }, enableStartupActions: enableStartupActions, startupTaskGroup: startupTaskGroup, startupBossOnce: startupBossOnce,
            commissionSettings: commissionSettings, weeklyProgress: weekly,
            createNavigation: (request, report) =>
            {
                var task = features.WithWorldRecovery(features.CreateNavigation(request, report));
                return cloudDaily is null ? task : cloudDaily.SuperviseNavigation(task, createDaily);
            },
            createTrackedRoute: (route, report, trace, retries) => CreateRoute(route, report, trace, retries, false, null),
            createStandaloneRoute: (route, report, trace, retries, resume) => CreateRoute(route, report, trace, retries, true, resume),
            createRouteRecording: cloudDaily is null ? features.CreateRouteRecording : report => cloudDaily.CreateRouteRecording(() => features.CreateRouteRecording(report)),
            createKiboFarm: (snapshot, onBatchDone, onAtlasScanned) => features.WithWorldRecovery(features.CreateKiboFarm(snapshot, onBatchDone, kiboAtlasStore, kiboFarmHistoryStore, onAtlasScanned, kiboFarmProgressStore)),
            superviseKiboFarm: cloudDaily is null ? null : (first, create) => cloudDaily.SuperviseFeature(first, create, createDaily),
            createBossFarm: snapshot => features.CreateBossFarm(snapshot),
            createBossRecorder: label => features.CreateBossRecorder(label),
            superviseBossFarm: (first, create) => cloudDaily is null
                ? features.WithWorldRecovery(first, watch: false)
                : cloudDaily.SuperviseFeature(features.WithWorldRecovery(first, watch: false),
                    () => features.WithWorldRecovery(create(), watch: false), createDaily),
            createKiboAtlasScan: (onCompleted, reportProgress) => features.CreateKiboAtlasScan(kiboAtlasStore, onCompleted, reportProgress),
            kiboAtlasStore: kiboAtlasStore, kiboFarmProgressStore: kiboFarmProgressStore,
            kiboFarmHistoryStore: kiboFarmHistoryStore,
            createBackgroundMill: snapshot =>
            {
                // 断线重进时重建页面会话，保留该次运行中尚未核实的领取或生产动作。
                var mill = features.WithExtraRewards(features.CreateBackgroundMill(snapshot), snapshot, daily: true);
                return cloudDaily is null ? mill : cloudDaily.SuperviseFeature(mill, () => mill, createDaily, enterAfterRelaunch: true);
            },
            createKiboDuel: snapshot => features.CreateKiboDuel(snapshot),
            createCharacterGift: snapshot => features.CreateCharacterGift(snapshot),
            navigationMaps: Game.Navigation.NavigationMapCatalog.Load(verifyFiles: false, availableOnly: true).Maps, launcherPreparation: launcher,
            dailyCompleted: async result =>
            {
                if (managed != null && window is { } hosted)
                {
                    string? error = runner.LastResult == null ? "start_rejected" : null;
                    try
                    {
                        if (cloudDaily != null && runner.LastResult != null)
                            result = await cloudDaily.OnDailyCompletedAsync(result);
                    }
                    catch (Exception) { error = "cloud_cleanup_failed"; }
                    await hosted.Dispatcher.InvokeAsync(() =>
                        managed.FinishAsync(hosted, runner.LastResult is null ? null : result, error,
                            cleanupComplete: error != "cloud_cleanup_failed")).Task.Unwrap();
                    return;
                }
                var activeWindow = window;
                if (activeWindow is null) return;
                await activeWindow.Dispatcher.InvokeAsync(() => CompleteAutomaticExitAsync(Task.FromResult<TaskResult?>(result),
                    () => activeWindow.ViewModel.RestartRequested, activeWindow.ViewModel.StopAsync,
                    code => System.Windows.Application.Current.Shutdown(code), log.Write,
                    onlyIfRequested: !commandLineExit)).Task.Unwrap();
            }, validateStart: cloudDaily is null ? null : cloudDaily.ValidateStart,
            launchGame: cloudDaily is null ? null : cloudDaily.LaunchAsync, launchGameBudget: cloudDaily is null ? null : CloudGameComposition.LaunchBudget,
            resumeBudget: cloudDaily is null ? null : CloudGameComposition.ResumeBudget)
        {
            DailyReportRoot = managed is null || managed.Rotation ? dataDirectory : null,
            ManagedRotation = managed?.Rotation == true ? managed.Report : null,
            FinishDailySession = managed is null && cloudDaily is not null ? cloudDaily.OnDailyCompletedAsync : null
        };
        TaskHotkeys? hotkeys = null;
        window = new MainWindow(new MainViewModel(preview, log, runner, null, () =>
        {
            if (AssistantRestarter.TryRestart(log.Write, elevated: true)) System.Windows.Application.Current.MainWindow?.Close();
        }, automation, runDailyFromCommandLine, applyHotkeys: (pause, stop) => hotkeys?.TryRebind(pause, stop), routesDirectory: routesDirectory)
        {
            LogPaths = new LogLocation(paths),
            InitialProgramLogs = settings.Current.SaveLogsInProgramDirectory,
            DailyReportRoot = dataDirectory
        });
        managed?.Attach(window, runner);
        if (managed is null && settingsPath is null && LoginStartup.IsAssistant(Environment.ProcessPath))
            window.ViewModel.AttachLoginStartup(LoginStartup.ForCurrentUser(refreshHost: !enableStartupActions));
        window.AttachGamePresentation(cloud is null ? () => GameWindow.FindGameIfPresent() : () => null,
            enableStartupActions && !runDailyFromCommandLine);
        window.AttachCloudGame(cloud, log.DirectoryPath, log.Write, preview);
        if (managed is null) try
        {
            var source = JsonSerializer.Deserialize<UpdateSource>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "update-source.json")))!;
            var release = JsonSerializer.Deserialize<AssistantRelease>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "release.json")))!;
            source.Validate(); release.Validate();
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var client = new GitHubReleaseClient(source);
            var mirrorApi = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var mirror = new MirrorChyanReleaseClient(mirrorApi, http, source.MirrorDeltaResource);
            window.Closed += (_, _) => mirrorApi.Dispose();
            var updates = new AssistantUpdate(source, release, client.CheckAsync, Path.Combine(dataDirectory, "update-state.json"), log.Write);
            var packages = new UpdatePackageStore(settingsPath is null ? null : Path.Combine(dataDirectory, "update-packages"),
                installDirectory: AppContext.BaseDirectory);
            window.AttachUpdates(updates, client, packages, release, http, source.IsConfigured
                ? $"GitHub · 当前构建 {release.BuildNumber}" : "GitHub 更新仓库尚未配置",
                mirror: mirror, downloadsEnabled: release.BuildNumber > 0);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException or NullReferenceException)
        { log.Write($"更新配置读取失败：{ex.Message}"); window.ViewModel.SetUpdateStatus(false, "更新配置读取失败，请重新安装完整包。"); }
        var pendingHotkeyErrors = new List<string>();
        var reportedHotkeyErrors = new HashSet<string>();
        void ReportHotkeyFailure(string message)
        {
            log.Write(message);
            if (managed != null) return;
            // Cloud mode registers the keys at every task start; report each failure once.
            if (cloud is not null && !reportedHotkeyErrors.Add(message)) return;
            if (!window.IsLoaded) { pendingHotkeyErrors.Add(message); return; }
            // Registration can run during keyboard focus routing; show diagnostics after that route settles.
            window.Dispatcher.BeginInvoke(() => window.ShowHotkeyFailure(message));
        }
        window.SourceInitialized += (_, _) =>
        {
            if (!enableGlobalHotkeys) return;
            hotkeys = new TaskHotkeys(new System.Windows.Interop.WindowInteropHelper(window).Handle,
                automation.Settings.PauseHotkey, automation.Settings.StopHotkey,
                window.TogglePauseFromHotkeyAsync, window.ViewModel.StopTaskAsync, ReportHotkeyFailure);
            SyncHotkeys(afterCapture: false);
        };
        // Cloud mode holds the pause / stop keys only while a task runs, so the game receives them otherwise.
        void SyncHotkeys(bool afterCapture)
        {
            if (hotkeys is null) return;
            var suspend = window.IsCapturingHotkey || window.CloudTaskHotkeysIdle;
            // A rebind registers the keys even while suspended.
            if (afterCapture && suspend) hotkeys.SetSuspended(false);
            hotkeys.SetSuspended(suspend);
        }
        window.HotkeyCaptureChanged += capturing => SyncHotkeys(afterCapture: !capturing);
        window.CloudTaskHotkeysChanged += () => SyncHotkeys(afterCapture: false);
        window.Loaded += (_, _) =>
        {
            if (pendingHotkeyErrors.Count == 0) return;
            var message = string.Join(Environment.NewLine, pendingHotkeyErrors);
            pendingHotkeyErrors.Clear();
            window.Dispatcher.BeginInvoke(() => window.ShowHotkeyFailure(message));
        };
        window.Closed += (_, _) => { hotkeys?.Dispose(); features.Dispose(); cloud?.Dispose(); };
        return window;
    }

    public static async Task CompleteAutomaticExitAsync(Task<TaskResult?> completion, Func<bool> restartRequested,
        Func<Task> stop, Action<int> exit, Action<string> log, bool onlyIfRequested = false)
    {
        // An installer handoff retains closing ownership even if launching the new process fails.
        var result = await completion;
        if (onlyIfRequested && result?.RequestApplicationExit != true) return;
        if (restartRequested()) return;
        await stop();
        if (restartRequested()) return;
        var exitCode = result?.Success == true ? 0 : 1;
        log($"自动运行收尾：任务和捕获已停止，助手即将退出；退出码={exitCode}；任务结果以最终结果日志为准");
        exit(exitCode);
    }

    internal static string DataRoot() => AssistantPaths.Current.UserDirectory;
}
