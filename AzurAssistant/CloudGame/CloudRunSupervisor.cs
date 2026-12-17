using System.Diagnostics;
using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

internal enum CloudRunKind { Daily, Route, Navigation, Feature }

/// <summary>
/// Wraps a 一条龙, a route run, a navigation test or a single feature run (星临图志速刷) in cloud mode: upstream's tasks
/// run unchanged under the network pause gate, and when the stream ends the game is started again (free buttons only) and
/// the run continues where it was. Progress is read from the tasks' own log lines (<see cref="CloudRunProgress"/>);
/// a feature run resumes from the point its factory reports instead.
/// </summary>
internal sealed class CloudRunSupervisor : IGameTask
{
    private const int MaxRelaunches = 2;
    private const int MaxNetworkResumes = 3;
    private static readonly TimeSpan NetworkFailureWindow = TimeSpan.FromSeconds(30);

    private readonly CloudGameComposition _owner;
    private readonly CloudGameHost _host;
    private readonly CapturePreviewService _preview;
    private readonly CloudRunKind _kind;
    private readonly IGameTask _first;
    private readonly AssistantSettings _settings;
    private readonly Func<AssistantSettings, IGameTask> _createDaily;
    private readonly RouteDefinition? _route;
    private readonly Func<RouteDefinition, IGameTask>? _createRoute;
    private readonly Func<RouteDefinition, IGameTask>? _createDailyRoute;
    /// <summary>Rebuilds a feature task (星临图志速刷) from the point it last reported, for the resume after a re-entry.</summary>
    private readonly Func<IGameTask>? _createFeature;
    private readonly Action<string> _log;
    private int _relaunches, _simulatedRelaunches, _networkResumes;
    private Phase? _current;
    private TimeSpan _lastPauseEnded = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private readonly List<string> _skippedPhases = [];

    public CloudRunSupervisor(CloudGameComposition owner, CloudGameHost host, CapturePreviewService preview, CloudRunKind kind, IGameTask first,
        AssistantSettings settings, Func<AssistantSettings, IGameTask> createDaily, Action<string> log, RouteDefinition? route = null,
        Func<RouteDefinition, IGameTask>? createRoute = null, Func<RouteDefinition, IGameTask>? createDailyRoute = null,
        Func<IGameTask>? createFeature = null)
    {
        _owner = owner;
        _host = host;
        _preview = preview;
        _kind = kind;
        _first = first;
        _settings = settings;
        _createDaily = createDaily;
        _log = log;
        _route = route;
        _createRoute = createRoute;
        _createDailyRoute = createDailyRoute;
        _createFeature = createFeature;
    }

    internal bool EnterFeatureAfterRelaunch { get; init; }

    public string Id => _first.Id;
    public string Name => _first.Name;
    public CloudRunProgress Progress { get; } = new();
    /// <summary>A notification about the end of this run was already sent (the 一条龙 completion does not send another).</summary>
    public bool StopNotified { get; private set; }
    public int Relaunches => _relaunches + _simulatedRelaunches;

    private string KindName => _kind switch
    {
        CloudRunKind.Daily => "一条龙",
        CloudRunKind.Route => "路线",
        CloudRunKind.Feature => _first.Name,
        _ => "导航测试",
    };
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    /// <summary>One step of the run: upstream's task, and for a resumed route which route and from which point.</summary>
    /// <param name="Route">The whole route (not only the part this phase runs).</param>
    private sealed record Phase(IGameTask Task, string? RouteKey = null, RouteDefinition? Route = null, int StartPoint = 1, bool Partial = false);

    /// <param name="Simulated">Caused by the network simulation: the re-entry only pretends and has its own count.</param>
    /// <param name="RealTest">The confirmed 「真实断开测试」: the game is ended and entered for real.</param>
    private sealed record Interruption(string Reason, bool Resumable, bool StillConnected, bool Simulated = false, bool NetworkOnly = false,
        bool RealTest = false);

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        // Only the task runner's own execution can be paused; anything else runs as it is.
        if (context.ExecutionControl is not TaskPauseController execution) return await _first.ExecuteAsync(context, token);
        var observed = new TaskContext(context.Frames, context.Input, message => { Progress.Observe(message); _log(message); },
            context.Failures, context.ExecutionControl)
        {
            StopRequest = context.StopRequest,
            Diagnostic = context.Diagnostic
        }.ForTask(Name);
        if (_kind == CloudRunKind.Route) Progress.BeginStandalone(Name);
        _owner.BeginRun(this);
        try
        {
            var result = await RunAsync(observed, execution, token);
            if (!result.Success && _kind != CloudRunKind.Daily && !StopNotified)
                Notify($"{KindName}已停止", $"{Name}：{result.Message}", CloudNotifyKind.Critical);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (_kind != CloudRunKind.Daily && !StopNotified) Notify($"{KindName}已停止", $"{Name}：{ex.Message}", CloudNotifyKind.Critical);
            throw;
        }
        finally
        {
            // The run is over, so a simulated outage must not keep the page looking disconnected.
            _host.Simulator.EndSimulatedDisconnect();
            _owner.EndRun(this);
        }
    }

    private async Task<TaskResult> RunAsync(TaskContext context, TaskPauseController execution, CancellationToken token)
    {
        var phases = new Queue<Phase>([new Phase(_first, _kind == CloudRunKind.Route ? Name : null, _route)]);
        TaskResult? last = null;
        var routeFallbackUsed = false;
        while (phases.Count > 0)
        {
            var phase = phases.Peek();
            var (result, interruption) = await RunAttemptAsync(phase, context, execution, token);
            if (interruption is null)
            {
                phases.Dequeue();
                last = result!;
                // A resumed route runs outside upstream's sequence, which would have logged its end.
                if (phase.RouteKey is { } finishedKey) Progress.FinishItem(finishedKey, last.Success);
                if (last.Success) continue;
                // A resumed route that could not start where it stopped: start again at the teleport before that point.
                if (phase.Partial && phase.Route is { } route && !routeFallbackUsed
                    && (Progress.RoutePointOf(phase.RouteKey!) ?? 1) <= 1
                    && CloudRunProgress.RemainingRoute(route, phase.StartPoint, fromTeleport: true, out var teleportStart) is { } fromTeleport
                    && teleportStart < phase.StartPoint)
                {
                    routeFallbackUsed = true;
                    Log($"续走路线没能从第 {phase.StartPoint} 个点开始（{last.Message}），改从第 {teleportStart} 个点（之前最近的传送点）开始");
                    var replacement = phase with { Task = MakeRouteTask(fromTeleport), StartPoint = teleportStart };
                    phases = new Queue<Phase>([replacement, .. phases]);
                    continue;
                }
                // Inside 一条龙 a failed route is skipped like upstream does, and the run goes on.
                if (_kind == CloudRunKind.Daily && phase.Partial && phases.Count > 0)
                {
                    _skippedPhases.Add(phase.Task.Name);
                    Log($"续走的{phase.Task.Name}没有完成（{last.Message}），跳过并继续后面的项目");
                    continue;
                }
                return Finish(last);
            }

            if (interruption.NetworkOnly)
            {
                if (++_networkResumes > MaxNetworkResumes)
                    return Stop($"串流暂停后{KindName}多次中断（已续做 {MaxNetworkResumes} 次）：{interruption.Reason}");
                Log($"{interruption.Reason}：不重新进入游戏，从当前进度继续（本次运行第 {_networkResumes} 次）");
                phases = BuildResume(withJourney: false);
                continue;
            }
            if (!interruption.Resumable || _kind == CloudRunKind.Navigation)
                return Stop(_kind == CloudRunKind.Navigation ? $"导航测试遇到断开不自动重进：{interruption.Reason}" : $"云游戏已断开，不能自动重进：{interruption.Reason}");
            var simulated = interruption.Simulated;
            var count = simulated ? ++_simulatedRelaunches : ++_relaunches;
            if (count > MaxRelaunches)
                return Stop($"{(simulated ? "【模拟】" : "")}已自动重进 {MaxRelaunches} 次后又断开（{interruption.Reason}），任务停止");
            var from = ResumeDescription();
            Log($"{(simulated ? "【模拟】" : "")}断开：{interruption.Reason}；时间 {DateTime.Now:HH:mm:ss}；本次运行第 {count} 次自动重进（最多 {MaxRelaunches} 次）；{from}");
            Notify($"{(simulated ? "【模拟】" : "")}断开了，正在自动重进（第 {count} 次，共 {MaxRelaunches} 次）", $"{Name}：{interruption.Reason}。{from}", CloudNotifyKind.Critical);
            var watch = Stopwatch.StartNew();
            if (await ReconnectAsync(context, execution, interruption, token) is { } failure)
                return Stop($"{(simulated ? "【模拟】" : "")}自动重进失败：{failure}");
            // A simulated re-entry never left the game, and 进入游戏 would wait 120 s inside a menu; skip it.
            Log(simulated
                ? $"【模拟】重进完成，用时 {watch.Elapsed.TotalSeconds:0} 秒；真实游戏没有离开，不再走「进入游戏」；{from}（菜单项目开始前照常确认大世界或主菜单，路线开始前照常确认导航起点）"
                : $"重进完成，用时 {watch.Elapsed.TotalSeconds:0} 秒（含排队），接着进入游戏；{from}");
            Notify($"{(simulated ? "【模拟】" : "")}重进成功，任务已继续", $"{Name}：{from}（重进用了 {watch.Elapsed.TotalSeconds:0} 秒）", CloudNotifyKind.Info);
            phases = BuildResume(withJourney: !simulated);
        }
        return Finish(last ?? new TaskResult(true, $"{Name}完成"));
    }

    /// <summary>One phase under the pause gate, watching for a disconnect.</summary>
    private async Task<(TaskResult? Result, Interruption? Interruption)> RunAttemptAsync(Phase phase, TaskContext context, TaskPauseController execution, CancellationToken token)
    {
        var guard = new CloudNetworkGuard(_host, _preview, execution, context.Input, KindName, () => Progress.ExitStarted);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var watching = new CancellationTokenSource();
        Interruption? interruption = null;
        void Interrupt(Interruption cause)
        {
            lock (watching) { if (interruption is not null) return; interruption = cause; }
            try { attempt.Cancel(); } catch (ObjectDisposedException) { }
        }
        guard.DisconnectSuggested += reason => Interrupt(new(reason, true, StillConnected(), Simulated: _host.Simulator.OutageActive));
        guard.GiveUp += reason => Interrupt(new(reason, false, StillConnected()));
        // A route a network pause broke continues from its point instead of being skipped like upstream does.
        void OnIncomplete(string task, string text)
        {
            if (_kind != CloudRunKind.Daily || !task.StartsWith(CloudRunProgress.RoutePrefix, StringComparison.Ordinal)
                || _networkResumes >= MaxNetworkResumes || !RecentPause()) return;
            Progress.Reopen(task);
            _ = Task.Run(() => Interrupt(new($"{task}在串流暂停后不久没有完成（{text["未完成：".Length..]}）", true, true, NetworkOnly: true)));
        }
        Progress.ItemIncomplete += OnIncomplete;
        _guard = guard;
        var watcher = WatchAsync(execution, Interrupt, watching.Token);
        try
        {
            // A resumed part never logs 「开始执行」, so mark it as the current item here.
            if (phase.RouteKey is { } key) { Progress.ResetRoute(key); Progress.BeginStandalone(key); _routeStarts[key] = phase.StartPoint; }
            _current = phase;
            var result = await phase.Task.ExecuteAsync(context, attempt.Token);
            if (result.Success) return (result, null);
            // A failure that the stream ending caused, or a route the network pause broke, is not upstream's own failure.
            if ((interruption ?? Disconnection()) is { } ended) return (null, ended);
            if (IsNetworkFailure(phase, result.Message)) return (null, new(result.Message, true, true, NetworkOnly: true));
            return (result, null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && interruption is not null) { return (null, interruption); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OperationCanceledException)
        {
            if ((interruption ?? Disconnection()) is { } cause) return (null, cause);
            // A network pause broke the observation (the stream size changed under the route): continue, do not fail.
            if (IsNetworkFailure(phase, ex.Message)) return (null, new(ex.Message, true, true, NetworkOnly: true));
            throw;
        }
        finally
        {
            Progress.ItemIncomplete -= OnIncomplete;
            _guard = null;
            watching.Cancel();
            try { await watcher; } catch (OperationCanceledException) { }
            if (guard.Pauses > 0) _lastPauseEnded = Now;
            await guard.DisposeAsync();
        }
    }

    private async Task WatchAsync(TaskPauseController execution, Action<Interruption> interrupt, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(250, token);
            if (execution.IsPaused || Progress.ExitStarted) continue;
            if (_host.Simulator.TakeRealDisconnect())
            {
                interrupt(new("真实断开测试（你在面板上确认）", true, StillConnected: true, RealTest: true));
                return;
            }
            if (Disconnection() is { } cause) { interrupt(cause); return; }
        }
    }

    /// <summary>The stream ended (failure text, picture gone, page back home), unless the assistant ends it itself.</summary>
    private Interruption? Disconnection()
    {
        if (Progress.ExitStarted) return null;
        if (_host.Simulator.DisconnectReason is { } simulated) return new(simulated, true, false, Simulated: true);
        if (_host.IsExpectingStreamEnd) return null;
        if (_host.FatalReason is { } fatal) return new(fatal, _host.FatalResumable, false);
        if (_host.Status.Stage == CloudPageStage.NotInGame) return new("网页回到了首页（" + _host.Status.Description + "）", true, false);
        return null;
    }

    /// <summary>The network pauses now or a pause ended within the last 30 seconds, including one in the running attempt.</summary>
    private bool RecentPause() => _host.NetworkPaused || Now - _lastPauseEnded < NetworkFailureWindow
        || _guard?.LastReleased is { } released && Now - released < NetworkFailureWindow;

    private CloudNetworkGuard? _guard;

    private bool StillConnected() => _host.FatalReason is null && _host.Status.Stage is CloudPageStage.Streaming or CloudPageStage.Reconnecting;

    /// <summary>A route or navigation failure right after a network pause (or caused by a changed stream size).</summary>
    private bool IsNetworkFailure(Phase phase, string message)
    {
        var recent = RecentPause();
        // 仅在串流或取帧中断后从已上报的栏位接续。
        if (_kind == CloudRunKind.Feature)
            return recent || Contains("串流") || Contains("观察帧") || Contains("云游戏画面") || Contains("画面区域");
        var routeRunning = _kind == CloudRunKind.Navigation || phase.RouteKey is not null
            || Progress.Current is { } current && current.StartsWith(CloudRunProgress.RoutePrefix, StringComparison.Ordinal);
        return routeRunning && (recent || message.Contains("视口", StringComparison.Ordinal) || message.Contains("画面区域", StringComparison.Ordinal));

        bool Contains(string word) => message.Contains(word, StringComparison.Ordinal);
    }

    /// <summary>Ends the game if it is still connected, starts it again (free buttons only) and restarts the capture. Null on success.</summary>
    private async Task<string?> ReconnectAsync(TaskContext context, TaskPauseController execution, Interruption cause, CancellationToken token)
    {
        // The run's clock stands still while the game is started again: queue time does not count against the time limit.
        var owned = execution.SetFrameInterruption(true);
        _host.NetworkPaused = true;
        context.Input.ReleaseAll();
        try
        {
            await _preview.StopAsync();
            if (cause.Simulated)
            {
                await _host.Simulator.SimulateRelaunchAsync(token);
                return null;
            }
            // The confirmed real disconnect test may click (free buttons only, the usual checks); a simulation never does.
            using var realClicks = cause.RealTest ? _host.Simulator.AllowRealClicks() : null;
            if (cause.StillConnected && _host.FatalReason is null && (_host.IsStreaming || _host.Status.Stage == CloudPageStage.Reconnecting))
            {
                Log(cause.RealTest
                    ? "真实断开测试：先通过「退出游戏」正常结束本次云游戏，再重新进入"
                    : $"串流持续异常（{cause.Reason}），先通过「退出游戏」正常结束本次云游戏，再重新进入");
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromMinutes(2));
                    await _owner.Closer.EndAsync(cause.RealTest ? "真实断开测试，结束后重新进入" : "串流长时间异常，结束后重新进入", limit.Token);
                }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException || ex is OperationCanceledException && !token.IsCancellationRequested)
                { Log($"正常结束没有完成（{ex.Message}），继续重新进入"); }
            }
            _host.ClearExpectedStreamEnd();
            if (_host.Simulator.BlocksLaunch) return "网络模拟开启时不点网页按钮，无法真正重进（请关闭网络模拟后再试）";
            await _owner.Launcher.RunAsync(token);
            _owner.Closer.ForgetEnded();
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException || ex is OperationCanceledException && !token.IsCancellationRequested)
        { return ex.Message; }
        finally
        {
            _host.NetworkPaused = false;
            if (!_preview.IsRunning) _preview.Start();
            if (owned) execution.SetFrameInterruption(false);
        }
    }

    private string ResumeDescription()
    {
        if (_kind == CloudRunKind.Feature) return EnterFeatureAfterRelaunch
            ? "重新确认当前界面与上次操作结果" : "从最后一次上报的栏位继续";
        var current = Progress.Current;
        if (current is null) return Progress.Finished.Count == 0 ? "从头开始" : "接着做后面的项目";
        if (current.StartsWith(CloudRunProgress.RoutePrefix, StringComparison.Ordinal))
        {
            var route = current[CloudRunProgress.RoutePrefix.Length..];
            var heading = AbsolutePoint(current);
            var resume = ResumePoint(current);
            return resume < heading
                ? $"「{route}」在去第 {heading} 个点的路上中断，先回到第 {resume} 个点再接着走"
                : $"从「{route}」第 {resume} 个点继续";
        }
        return $"从「{current}」继续（这一项从头重做）";
    }

    /// <summary>The rest of the run: finished items skipped, the interrupted item again, a route from its interrupted point.</summary>
    private Queue<Phase> BuildResume(bool withJourney)
    {
        var current = Progress.Current;
        if (current is not null) Progress.Forget(current);
        return _kind switch
        {
            CloudRunKind.Daily => DailyResume(current, withJourney),
            CloudRunKind.Route => RouteResume(withJourney),
            CloudRunKind.Feature when withJourney && EnterFeatureAfterRelaunch =>
                new Queue<Phase>([new Phase(_createDaily(OnlyJourney(_settings))), new Phase(_createFeature?.Invoke() ?? _first)]),
            // 功能任务从自己上报的续做点重建；没有工厂时只能从头再来。
            CloudRunKind.Feature => new Queue<Phase>([new Phase(_createFeature?.Invoke() ?? _first)]),
            _ => new Queue<Phase>([new Phase(_first)])
        };
    }

    /// <summary>The 1-based point of the whole route that was reached: where the running part started plus how far it got.</summary>
    private int AbsolutePoint(string routeKey) => PhaseStart(routeKey) - 1 + (Progress.RoutePointOf(routeKey) ?? 1);

    /// <summary>The whole-route point the last part of this route that ran started with (also after a later 进入游戏 phase).</summary>
    private int PhaseStart(string routeKey) => _routeStarts.TryGetValue(routeKey, out var start) ? start : 1;

    private readonly Dictionary<string, int> _routeStarts = new();

    /// <summary>
    /// Where a broken route continues. The logged point is the one the route set off for, so the character stood short
    /// of it; going back to the last point reached keeps to the recorded path. A part still heading for its own first
    /// point continues there, so repeated interruptions do not step back further each time.
    /// </summary>
    private int ResumePoint(string routeKey)
    {
        var start = PhaseStart(routeKey);
        var reached = Progress.RoutePointOf(routeKey);
        return reached is null or <= 1 ? start : start - 1 + reached.Value - 1;
    }

    private Queue<Phase> RouteResume(bool withJourney)
    {
        var phases = new Queue<Phase>();
        if (withJourney) phases.Enqueue(new Phase(_createDaily(OnlyJourney(_settings))));
        var rest = CloudRunProgress.RemainingRoute(_route!, ResumePoint(Name), fromTeleport: false, out var start)!;
        phases.Enqueue(new Phase(_createRoute!(rest), Name, _route, start, Partial: start > 1));
        return phases;
    }

    private Queue<Phase> DailyResume(string? current, bool withJourney)
    {
        var finished = Progress.Finished;
        var settings = DailyFeatureOrder.Choices.Aggregate(_settings, (s, c) => finished.Contains(c.Name) ? c.SetSelected(s, false) : s);
        if (settings.DailyCommissions && settings.GroupCommission is { } commission)
        {
            var options = Features.Commissions.CommissionOptions.ForGroup(commission, new());
            var entries = options.DailyEntries.Select((entry, index) => finished.Contains(entry.TaskName(index))
                ? entry with { Enabled = false } : entry).ToArray();
            settings = settings with
            {
                DailyCommissions = entries.Any(entry => entry.Enabled),
                GroupCommission = System.Text.Json.JsonSerializer.SerializeToElement(options with { DailyEntries = entries })
            };
        }
        // Custom routes: the ones that finished are not run again.
        var routes = _settings.DailyRoutes.Select(choice => (Choice: choice, Definition: _owner.ReadDailyRoute(choice))).ToList();
        string Key(RouteDefinition? d, DailyRouteChoice c) => CloudRunProgress.RoutePrefix + (d?.Name ?? c.Name);
        var remaining = routes.Where(r => !finished.Contains(Key(r.Definition, r.Choice))).ToList();
        var phases = new Queue<Phase>();
        var interruptedRoute = current is not null ? remaining.FirstOrDefault(r => Key(r.Definition, r.Choice) == current) : default;
        if (interruptedRoute.Definition is { } route)
        {
            // Menu items come before the routes, so they are done: journey, the rest of this route, then the other routes.
            if (withJourney) phases.Enqueue(new Phase(_createDaily(OnlyJourney(settings))));
            var rest = CloudRunProgress.RemainingRoute(route, ResumePoint(current!), fromTeleport: false, out var start)!;
            phases.Enqueue(new Phase(_createDailyRoute!(rest), current, route, start, Partial: true));
            var after = remaining.SkipWhile(r => r.Choice != interruptedRoute.Choice).Skip(1).Select(r => r.Choice).ToList();
            var tail = Deselected(settings) with
            {
                EnterGame = false, LaunchGame = false, CustomRoutes = after.Count > 0, DailyRoutes = new DailyRouteList(after)
            };
            if (after.Count > 0 || tail.ExitGame) phases.Enqueue(new Phase(_createDaily(tail)));
            return phases;
        }
        var journeyDone = finished.Contains(CloudRunProgress.JourneyName);
        var rebuilt = settings with
        {
            EnterGame = withJourney || _settings.EnterGame && !journeyDone,
            LaunchGame = false,
            CustomRoutes = remaining.Count > 0,
            DailyRoutes = new DailyRouteList(remaining.Select(r => r.Choice))
        };
        phases.Enqueue(new Phase(_createDaily(rebuilt)));
        return phases;
    }

    private IGameTask MakeRouteTask(RouteDefinition route) => _kind == CloudRunKind.Daily ? _createDailyRoute!(route) : _createRoute!(route);

    /// <summary>Settings that run only upstream's 进入游戏.</summary>
    private static AssistantSettings OnlyJourney(AssistantSettings s) =>
        Deselected(s) with { EnterGame = true, LaunchGame = false, CustomRoutes = false, ExitGame = false, DailyRoutes = new DailyRouteList([]) };

    private static AssistantSettings Deselected(AssistantSettings s) => DailyFeatureOrder.Choices.Aggregate(s, (acc, c) => c.SetSelected(acc, false));

    private TaskResult Finish(TaskResult last)
    {
        if (Relaunches == 0 && _networkResumes == 0) return last;
        var note = Relaunches > 0 ? $"（中途自动重进 {Relaunches} 次）" : $"（串流暂停后续做 {_networkResumes} 次）";
        Log($"{Name}结束{note}：{last.Message}");
        if (_kind != CloudRunKind.Daily) return last with { Message = last.Message + note };
        var incomplete = Progress.Incomplete.Concat(_skippedPhases).Distinct().ToList();
        if (last.Success && incomplete.Count == 0) return last;
        if (last.Success)
            return new TaskResult(false, $"日常一条龙执行结束；未完成并跳过：{string.Join("、", incomplete)}；其余任务已执行完成{note}", true, last.RequestApplicationExit);
        var missing = incomplete.Where(i => !last.Message.Contains(i, StringComparison.Ordinal)).ToList();
        return last with { Message = last.Message + (missing.Count > 0 ? $"；此前未完成：{string.Join("、", missing)}" : "") + note };
    }

    private TaskResult Stop(string reason)
    {
        Notify($"{KindName}已停止", $"{Name}：{reason}", CloudNotifyKind.Critical);
        Log($"{Name}停止：{reason}");
        var incomplete = Progress.Incomplete.Concat(_skippedPhases).Distinct().ToList();
        return new TaskResult(false, $"{Name}停止：{reason}" + (incomplete.Count > 0 ? $"；未完成：{string.Join("、", incomplete)}" : ""));
    }

    private void Notify(string title, string body, CloudNotifyKind kind)
    {
        if (kind == CloudNotifyKind.Critical && title.EndsWith("已停止", StringComparison.Ordinal)) StopNotified = true;
        _host.Notify(title, body, kind);
    }

    private void Log(string message) => _log(CloudLog.Prefix + message);
}
