using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Game.Navigation;

public enum NavigationStability { Page, Position, Stationary, Facing, Target, Registration, MapPlayer }

/// <summary>Fresh/stable map observations and guarded actions in the caller's existing task session.</summary>
public sealed partial class NavigationSession(TaskContext context, INavigationRecognizer recognizer,
    Action<NavigationObservation>? report = null)
{
    internal Features.Routes.CruiseAltitude? Altitude { get; set; }
    internal double? FlightAcceptancePixels { get; set; }
    internal double ArrivalRadiusFor(MapPosition target) => ArrivalRadius;
    internal Func<double>? CruiseSpeed { get; init; }
    internal async ValueTask<IDisposable?> SuspendAmbientAsync(CancellationToken token)
        => SuspendAmbientInput is { } pause ? await pause(token) : null;
    internal string? RecoveryMapId { get; set; }
    private bool _recovering;
    internal const double GroundArrivalRadius = 5;
    internal const double FlightArrivalRadius = 15;
    internal double WalkingArrivalRadius { get; init; } = GroundArrivalRadius;
    internal bool PreciseFlightLanding { get; set; }
    private const double PreciseLandingRadius = 7;
    internal double ArrivalRadius => Flying
        ? FlightAcceptancePixels ?? (PreciseFlightLanding ? PreciseLandingRadius : FlightArrivalRadius)
        : Mounted ? GroundArrivalRadius : WalkingArrivalRadius;
    internal bool Mounted { get; private set; }
    internal bool Flying { get; private set; }
    internal string? RouteStep { get; set; }
    internal FlightTurnCalibration? FlightCalibration { get; init; }
    internal Task<NavigationObservation> WorldPageReader(FrameSnapshot frame, CancellationToken token) => recognizer.ObserveWorldPageAsync(frame, token);
    internal Func<CancellationToken, ValueTask<IDisposable>>? SuspendAmbientInput { get; init; }
    internal Task<NavigationObservation> FlightHudReader(FrameSnapshot frame, CancellationToken token) => recognizer.ObserveFlightHudAsync(frame, token);
    private readonly TerrainShadow? _terrainShadow = TerrainShadow.Create(context, recognizer);
    private TerrainComparison? _terrain;
    internal MapPosition? MovementTarget
    {
        get;
        set
        {
            if (field != value) _terrain = null;
            field = value;
        }
    }

    internal Task<NavigationObservation> MinimapReader(FrameSnapshot frame, CancellationToken token) =>
        ReadMinimapAsync(frame, token, false);

    internal Task<NavigationObservation> WalkingFacingReader(FrameSnapshot frame, CancellationToken token) =>
        ReadMinimapAsync(frame, token, !Mounted && !Flying);

    private Task<NavigationObservation> ReadMinimapAsync(FrameSnapshot frame, CancellationToken token, bool confirmWalkingFacing)
    {
        if (_terrainShadow is not null)
            return _terrainShadow.ReadAsync(recognizer, frame, RouteStep, token);
        if (MovementTarget is not { } goal ||
            MovementGeneration != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame) || !Fresh(frame))
        {
            _terrain = null;
            return recognizer.ObserveMinimapAsync(frame, token);
        }
        var terrain = _terrain ??= new(recognizer.Layout.MinimapCenter, recognizer.Maps);
        return confirmWalkingFacing && goal.MapId != HomeSceneReader.MapId
            ? recognizer.ObserveWalkingFacingAsync(frame, terrain, goal, ArrivalRadius, context.Diagnostic, RouteStep, token)
            : recognizer.ObserveMovingAsync(frame, terrain, goal, ArrivalRadius, context.Diagnostic, RouteStep, token);
    }

    internal Task<NavigationObservation> ConfirmObstacleFacingAsync(Func<NavigationObservation, bool> nearObstacle,
        CancellationToken token)
    {
        bool Ready(NavigationObservation o) => nearObstacle(o) && o.FacingDegrees is not null;
        // A recovered silhouette must agree across fresh frames before the approach can start.
        return WaitAsync(Ready, "越障按键前复核坐标和朝向", token, 2, 200, NavigationStability.Facing,
            minimapOnly: true, requestFreshFrame: true, observe: WalkingFacingReader,
            acceptImmediately: o => !o.RecoveredWalkingFacing && Ready(o));
    }

    private void ResetTerrain()
    {
        _terrain = null;
        _terrainShadow?.Reset();
    }

    private void BeginLocalization(MapPosition? hint = null)
    {
        ResetTerrain();
        recognizer.BeginLocalization(hint);
    }

    internal void SetMount(bool mounted, bool flying = false) { Mounted = mounted; Flying = mounted && flying; }
    internal Action? BeforeTravel { get; set; }
    internal Action<NavigationObservation>? ObserveRouteWorld { get; set; }
    internal Action<FrameSnapshot>? ObserveDepartureMap { get; set; }
    internal Action<MapPosition>? ObserveConfirmedPosition { get; init; }
    internal Action? LocalizationInterrupted { get; init; }
    internal Action<FrameSnapshot>? ObserveFrame { get; init; }
    // A movement attempt owns its calibration and position history only within one observation generation.
    internal int? MovementGeneration { get; set; }
    internal sealed class MovementInterruptedException : Exception { }
    internal void CheckMovementGeneration()
    {
        if (MovementGeneration is { } expected && expected != context.Execution.Generation)
            throw new MovementInterruptedException();
    }

    internal void RestartMovementTracking()
    {
        LocalizationInterrupted?.Invoke();
        BeginLocalization();
        _started = true;
        _after = Now;
    }

    internal Task<LocalMapAnchor> RelocateAfterInterruptionAsync(string mapId, CancellationToken token)
    {
        // The old identity is only a viewport check. The map reader must establish the page and position anew.
        if (_identity is null) throw new NavigationException("恢复移动时未确认游戏视口，已停止定位。");
        return ReadLocalAnchorAsync(null, _identity, 0, true, token, expectedMapId: mapId);
    }
    private TimeSpan _after = Now;
    private long _lastId;
    private FrameSnapshot? _identity;
    private bool _started;
    private MovementMode _movementMode;
    private long _modeGeneration = -1;
    private TimeSpan? _modeConfirmedAt;
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    public static TimeSpan Age(FrameSnapshot frame) => Now - frame.SystemTimestamp;
    public static bool Fresh(FrameSnapshot frame) => frame.IsFreshForNavigation(Now);
    public static bool Fresh(FrameSnapshot frame, double milliseconds) => Age(frame) is var age
        && age >= TimeSpan.Zero && age < TimeSpan.FromMilliseconds(milliseconds);

    // Opt-in only for stationary Boss map reads. Never extends the lifetime of an input frame.
    internal bool VerifySlowLocalMap { get; init; }

    internal static bool SameStationaryMap(FrameSnapshot basis, FrameSnapshot latest)
    {
        if (!basis.SameViewport(latest) || latest.Id <= basis.Id || latest.SystemTimestamp <= basis.SystemTimestamp
            || basis.Width < 640 || basis.Height < 360 || basis.Pixels.Length < basis.Stride * basis.Height
            || latest.Pixels.Length < latest.Stride * latest.Height) return false;
        var before = basis.Pixels.Span;
        var after = latest.Pixels.Span;
        const int channelTolerance = 24;
        int changed = 0, total = 0;
        for (int y = 100; y < basis.Height - 100; y += 17)
            for (int x = 120; x < basis.Width - 120; x += 17)
            {
                int i = y * basis.Stride + x * 4;
                total++;
                // BGRA32: ignore alpha and count each changed sample only once.
                if (Math.Abs(before[i] - after[i]) > channelTolerance ||
                    Math.Abs(before[i + 1] - after[i + 1]) > channelTolerance ||
                    Math.Abs(before[i + 2] - after[i + 2]) > channelTolerance)
                    changed++;
            }
        return changed * 100 < total * 3;
    }

    internal bool HasTravelHud(FrameSnapshot frame) => recognizer.HasTravelHud(frame);

    public Task<NavigationObservation> WaitAsync(Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = 12, double stableMilliseconds = 300,
        NavigationStability stability = NavigationStability.Position, bool minimapOnly = false, bool teleportOnly = false,
        bool observationOnly = false, bool requestFreshFrame = false,
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? observe = null, TimeSpan? capturedAfter = null,
        Func<NavigationObservation, bool>? acceptImmediately = null, string? markerMapId = null)
        => WaitCoreAsync(null, accept, step, token, timeoutSeconds, stableMilliseconds, stability, minimapOnly,
            teleportOnly, observationOnly, requestFreshFrame, observe, capturedAfter, acceptImmediately, markerMapId);

    internal Task<NavigationObservation> WaitForLandingAsync(Func<NavigationObservation, bool> accept, TimeSpan? timeout,
        LoadingScreenWait? loading, CancellationToken token) =>
        WaitCoreAsync(loading, accept, "验证传送后地图与落点", token, timeout?.TotalSeconds ?? 60, 700,
            NavigationStability.Stationary, teleportOnly: true, observationOnly: true, observe: recognizer.ObserveLandingAsync);

    private async Task<NavigationObservation> WaitCoreAsync(LoadingScreenWait? loading,
        Func<NavigationObservation, bool> accept, string step,
        CancellationToken token, double timeoutSeconds = 12, double stableMilliseconds = 300,
        NavigationStability stability = NavigationStability.Position, bool minimapOnly = false, bool teleportOnly = false,
        bool observationOnly = false, bool requestFreshFrame = false,
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? observe = null, TimeSpan? capturedAfter = null,
        Func<NavigationObservation, bool>? acceptImmediately = null, string? markerMapId = null)
    {
        if (!_started) { BeginLocalization(); _started = true; }
        if (!minimapOnly || teleportOnly) ResetTerrain();
        using var deadline = context.Execution.CreateDeadline(token);
        loading?.ResetEvidence();
        deadline.CancelAfter(loading?.Remaining ?? TimeSpan.FromSeconds(timeoutSeconds));
        NavigationObservation? previous = null;
        var stableAt = TimeSpan.Zero;
        var generation = context.Execution.Generation;
        var diagnostic = "尚无新帧";
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                CheckMovementGeneration();
                if (generation != context.Execution.Generation)
                { LocalizationInterrupted?.Invoke(); previous = null; loading?.ResetEvidence(); _after = Now; generation = context.Execution.Generation; }
                FrameSnapshot? frame;
                using (requestFreshFrame ? null : loading?.BeginNextRead())
                {
                    frame = requestFreshFrame
                        ? await context.Frames.ReadForInputCheckAsync(capturedAfter is { } boundary && boundary < _after ? _after : capturedAfter ?? Now, deadline.Token)
                        : await context.Frames.ReadAfterAsync(_after, deadline.Token);
                }
                if (frame is null)
                { previous = null; loading?.ResetEvidence(); await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(30), deadline.Token); continue; }
                CheckMovementGeneration();
                if (!AcceptFrame(frame))
                { previous = null; loading?.ResetEvidence(); await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(30), deadline.Token); continue; }
                if (observe is not null) diagnostic = $"已收到第 {frame.Id} 帧，识别尚未完成，取帧时帧龄 {Age(frame).TotalMilliseconds:F0}ms";
                ObserveFrame?.Invoke(frame);
                var observation = observe is not null ? await observe(frame, deadline.Token)
                    : minimapOnly ? await MinimapReader(frame, deadline.Token)
                    : teleportOnly ? await recognizer.ObserveTeleportAsync(frame, deadline.Token)
                    : await recognizer.ObserveAsync(frame, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                CheckMovementGeneration();
                if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame))
                { diagnostic = "识别期间任务或视口已变化"; previous = null; loading?.ResetEvidence(); continue; }
                // Only stationary, read-only marker map observations can outlive the normal observation window.
                if (!(observationOnly ? Fresh(frame, 2000) : Fresh(frame)) &&
                    !(markerMapId is not null && observationOnly && stability == NavigationStability.MapPlayer &&
                      (observation.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail) &&
                      observation.DisplayedMapId == markerMapId && observation.Registration is not null && Fresh(frame, 3500)))
                {
                    diagnostic = $"识别后画面过期，帧龄 {Age(frame).TotalMilliseconds:F0}ms；{observation.Diagnostic}；位置{(observation.Position is null ? "未知" : "有效")}";
                    previous = null;
                    loading?.ResetEvidence();
                    continue;
                }
                if (loading is not null)
                {
                    loading.CheckDeadline();
                    if (observation.Page == NavigationPage.World) loading.SawWorld();
                    if (observation.Page == NavigationPage.Unknown && Fresh(frame, 1000))
                        loading.Observe(frame, deadline, context.Log, step);
                    else loading.ResetEvidence();
                }
                if (observation.Page == NavigationPage.World && observation.Position is not null) ObserveRouteWorld?.Invoke(observation);
                report?.Invoke(observation);
                diagnostic = $"{observation.Page}；{observation.Diagnostic}；位置{(observation.Position is null ? "未知" : "有效")}；节点{(observation.TeleportIcon is null ? "未见" : "可见")}";
                if (acceptImmediately?.Invoke(observation) == true) return Confirm(observation);
                if (!accept(observation)) { previous = null; continue; }
                if (stableMilliseconds <= 0) return Confirm(observation);
                if (previous is null || !Same(previous, observation, stability))
                { previous = observation; stableAt = frame.SystemTimestamp; }
                else if (frame.SystemTimestamp - stableAt >= TimeSpan.FromMilliseconds(stableMilliseconds)) return Confirm(observation);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ResetTerrain();
            LocalizationInterrupted?.Invoke();
            if (loading is not null)
            {
                timeoutSeconds = loading.Budget.TotalSeconds;
                context.Log($"验证传送落点超时，{loading.Timing}");
            }
            throw new NavigationWaitTimeoutException($"{step}：{timeoutSeconds:0.#} 秒内未确认（{diagnostic}）");
        }

        NavigationObservation Confirm(NavigationObservation observation)
        {
            if (observation.Position is { } position && observation.Page is NavigationPage.World or NavigationPage.LocalMap)
                ObserveConfirmedPosition?.Invoke(position);
            return observation;
        }
    }

    private bool AcceptFrame(FrameSnapshot frame)
    {
        if (frame.Id <= _lastId || frame.SystemTimestamp <= _after || !Fresh(frame, 850)
            || !context.Execution.IsObservationCurrent(frame)) return false;
        _identity ??= frame;
        if (!_identity.SameViewport(frame)) throw new NavigationViewportChangedException(_identity, frame);
        _after = frame.SystemTimestamp; _lastId = frame.Id;
        return true;
    }

    internal async Task BindTeleportViewportAsync(NavigationViewportChangedException change, CancellationToken token)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = budget.Token;
        var original = change.Original;
        var after = Now;
        var id = change.Observed.Id;
        var generation = context.Execution.Generation;
        FrameSnapshot? previous = null;
        void CheckWindow(FrameSnapshot f)
        {
            if (original.ProcessId <= 0 || original.WindowHandle == 0 ||
                original.ProcessId != f.ProcessId || original.WindowHandle != f.WindowHandle)
                throw new TeleportRecoveryException("传送期间游戏进程或窗口已更换，已停止路线。");
        }
        CheckWindow(change.Observed);
        try
        {
            while (true)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), ct);
                await context.Execution.WaitAsync(ct);
                var frame = await context.Frames.ReadForInputCheckAsync(after, ct);
                await context.Execution.WaitAsync(ct);
                if (generation != context.Execution.Generation)
                {
                    generation = context.Execution.Generation;
                    previous = null;
                    after = Now;
                    continue;
                }
                if (frame is null) { previous = null; continue; }
                CheckWindow(frame);
                if (frame.Id <= id || frame.SystemTimestamp <= after || !Fresh(frame) ||
                    frame.ContentWidth <= 0 || frame.ContentHeight <= 0 || frame.Width <= 0 || frame.Height <= 0 ||
                    !context.Execution.IsObservationCurrent(frame) || context.Input.HasObservationFocus(frame) != true ||
                    frame.DeferIfObscured(0, 0, frame.Width, frame.Height))
                {
                    previous = null;
                    continue;
                }
                after = frame.SystemTimestamp;
                id = frame.Id;
                if (previous is not null && previous.SameViewport(frame) &&
                    context.Execution.IsObservationCurrent(previous) && frame.SystemTimestamp - previous.SystemTimestamp >= TimeSpan.FromMilliseconds(80))
                {
                    ct.ThrowIfCancellationRequested();
                    _identity = frame;
                    _lastId = frame.Id;
                    RestartMovementTracking();
                    context.Log($"已确认原窗口前台及连续稳定视口 v{frame.ViewportVersion}，{frame.ContentWidth}×{frame.ContentHeight}，重新观察传送状态");
                    return;
                }
                previous = frame;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && ct.IsCancellationRequested)
        { throw new TeleportRecoveryException("传送期间原窗口未在 5 秒内恢复前台及稳定视口，已停止路线。"); }
    }

    public async Task ActAsync(NavigationObservation source, Func<NavigationObservation, bool> accept,
        Func<NavigationObservation, CancellationToken, Task> action, string step, CancellationToken token,
        NavigationStability stability = NavigationStability.Target, bool teleportOnly = false, double stableMilliseconds = 300,
        Func<FrameSnapshot, CancellationToken, Task<NavigationObservation>>? observeForInput = null)
    {
        await context.Execution.WaitAsync(token);
        if (!Fresh(source.Frame) || !context.Execution.IsObservationCurrent(source.Frame))
            source = await WaitAsync(accept, step + "：重新确认", token, stableMilliseconds: stableMilliseconds,
                stability: stability, teleportOnly: teleportOnly, requestFreshFrame: true, observe: observeForInput);
        if (!accept(source)) throw new NavigationException(step + "：观察条件已变化");
        try { await action(source, token); }
        catch (ObservationInvalidatedException)
        {
            source = await WaitAsync(accept, step + "：暂停后重新确认", token, stableMilliseconds: stableMilliseconds,
                stability: stability, teleportOnly: teleportOnly, requestFreshFrame: true, observe: observeForInput);
            await action(source, token);
        }
        // The next decision must come from a frame captured after this action has released its input.
        _after = Now;
    }

    public async Task<NavigationObservation> EnsureWorldAsync(CancellationToken token)
    {
        var current = await WaitAsync(o => o.Page != NavigationPage.Unknown && (o.Page != NavigationPage.World || o.Position is not null),
            "确认导航起点及世界坐标", token, observationOnly: true);
        if (current.Page == NavigationPage.World && current.Position is not null) return current;
        if (current.Page == NavigationPage.MainMenu || current.Page == NavigationPage.LocalMap && current.Position is not null)
        {
            await ActAsync(current, o => o.Page == current.Page && (o.Page == NavigationPage.MainMenu || o.Position is not null),
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "返回大世界", token);
            return await WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null, "确认世界坐标", token, observationOnly: true);
        }
        throw new NavigationException("请让角色处于已支持地图的世界画面，或打开当前角色所在的本地地图。");
    }

    public async Task<NavigationObservation> LocateMinimapAsync(string step, CancellationToken token, double stableMilliseconds = 0,
        bool observationOnly = false, bool requestFreshFrame = false)
    {
        var sawUsableFrame = false;
        try
        {
            return await WaitAsync(o => { sawUsableFrame = true; return o.Position is not null; }, step, token, 5, stableMilliseconds, NavigationStability.Stationary,
                minimapOnly: true, observationOnly: observationOnly, requestFreshFrame: requestFreshFrame);
        }
        // When an input check expires, even a stream of slow matches can leave the
        // predicate uncalled. Recovery obtains its own fresh HUD before opening the map.
        catch (NavigationWaitTimeoutException ex) when (sawUsableFrame || requestFreshFrame)
        { throw new MinimapUnavailableException(ex.Message); }
    }

    public static double TravelRecoveryRadius(NavigationObservation last, double speed)
    {
        var speedLimit = Math.Clamp(speed * 2.5, 35, 180);
        return Math.Clamp(6 + speedLimit * (.15 + Age(last.Frame).TotalSeconds), 12, 90);
    }

    public async Task<NavigationObservation> RecoverTravelFixAsync(NavigationObservation last, double speed, bool pendingPosition,
        CancellationToken token, double? releaseRadius = null, MapPosition? flightTarget = null)
    {
        LocalizationInterrupted?.Invoke();
        var origin = last.Position!;
        _after = Now;
        var radius = releaseRadius ?? TravelRecoveryRadius(last, speed);
        if (!double.IsFinite(radius) || radius is <= 0 or > 90) throw new NavigationException("行进重定位的可达范围无效。");
        var sawUsableFrame = false;
        var passage = Flying && flightTarget is not null ? new FlightRecoveryPassage(last, flightTarget) : null;
        NavigationObservation? overrun = null;
        var epoch = context.Execution.Generation;
        bool Recovered(NavigationObservation sample)
        {
            if (passage is null || epoch != context.Execution.Generation || !context.Execution.IsObservationCurrent(last.Frame)) return false;
            if (passage.Observe(sample)) return true;
            if (passage.Collecting || sample.Position is { } inside && inside.SameMap(origin) && inside.DistanceTo(origin) <= radius)
            {
                overrun = null;
                return false;
            }
            if (sample.Position is null && overrun is null) return false;
            if (!IsFlightOverrun(last, sample, flightTarget!, speed))
                throw new FlightRecoveryRadiusException();
            if (overrun is null) { overrun = sample; return false; }
            var dt = (sample.Frame.SystemTimestamp - overrun.Frame.SystemTimestamp).TotalSeconds;
            var first = overrun.Position!;
            var next = sample.Position!;
            var travel = first.DistanceTo(origin);
            var moved = first.DistanceTo(next);
            var along = ((next.X - first.X) * (first.X - origin.X) + (next.Y - first.Y) * (first.Y - origin.Y)) / travel;
            if (sample.Frame.Id <= overrun.Frame.Id || dt is <= 0 or > .9 || moved > 5 + 1.4 * speed * dt
                || along < -4 || moved > 6 && along < .5 * moved)
                throw new FlightRecoveryRadiusException();
            context.Log($"飞行越过点位，两帧已确认位置，距目标 {next.DistanceTo(flightTarget!):F1}，重新调整方向");
            return true;
        }
        bool Nearby(NavigationObservation o)
        {
            sawUsableFrame = true;
            if (o.Position is not { } p || passage?.Collecting == true || overrun is not null) return false;
            if (Flying && p.SameMap(origin) && p.DistanceTo(origin) > radius)
                throw new FlightRecoveryRadiusException();
            if (!p.SameMap(origin) || p.DistanceTo(origin) > radius)
                throw new NavigationException("原地核对发现地图或坐标已超出可达范围，停止本段导航。");
            return true;
        }
        if (pendingPosition && context.Execution.IsObservationCurrent(last.Frame))
        {
            // W has been released. Keep the recognizer's first weak match long enough for an independent frame to corroborate it.
            try
            {
                return await WaitAsync(Nearby, "原地复核行进中的小地图候选", token, 1.5, 250,
                    NavigationStability.Position, minimapOnly: true, observationOnly: true, acceptImmediately: Recovered);
            }
            catch (NavigationWaitTimeoutException) { context.Log("原地未确认连续候选，按最后可信坐标重新搜索"); }
        }
        BeginLocalization(origin);
        sawUsableFrame = false;
        try
        {
            return await WaitAsync(Nearby, "松开W后原地核对同图邻近坐标", token, 5, 350,
                NavigationStability.Position, minimapOnly: true, observationOnly: true, acceptImmediately: Recovered);
        }
        catch (NavigationWaitTimeoutException ex) when (sawUsableFrame) { throw new MinimapUnavailableException(ex.Message); }
        finally { recognizer.FinishLanding(); }
    }

    private static bool IsFlightOverrun(NavigationObservation last, NavigationObservation sample, MapPosition target, double speed)
    {
        if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || sample.HasPendingPosition
            || !Fresh(sample.Frame) || !sample.Frame.SameViewport(last.Frame) || sample.Frame.Id <= last.Frame.Id
            || last.Position is not { } start || sample.Position is not { } fix || !fix.SameMap(start) || !fix.SameMap(target)
            || !double.IsFinite(speed) || speed is < 4 or > 180) return false;
        var elapsed = (sample.Frame.SystemTimestamp - last.Frame.SystemTimestamp).TotalSeconds;
        if (elapsed is <= 0 or > 4 || fix.DistanceTo(start) > 8 + 1.4 * speed * elapsed
            || fix.DistanceTo(target) > FlightArrivalRadius + .9 * speed) return false;
        var dx = target.X - start.X;
        var dy = target.Y - start.Y;
        var leg = start.DistanceTo(target);
        if (leg <= FlightArrivalRadius) return false;
        var x = fix.X - target.X;
        var y = fix.Y - target.Y;
        return x * dx + y * dy >= 0 && Math.Abs(x * dy - y * dx) / leg <= FlightArrivalRadius + 8;
    }

    public async Task<NavigationObservation> PrepareRouteAsync(CancellationToken token, string? expectedMapId = null,
        Action<LocalMapAnchor>? onFlightAnchor = null, bool recoveringStep = false)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await context.Execution.WaitAsync(token);
                var generation = context.Execution.Generation;
                NavigationObservation current;
                if (recoveringStep && expectedMapId is not null)
                {
                    context.Input.ReleaseAll();
                    BeginLocalization();
                    var page = await RecoveryPageAsync("重新确认导航页面", 5, 0, token);
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    if (page.Page is NavigationPage.LocalMap or NavigationPage.MapFilter or NavigationPage.TeleportDetail)
                    {
                        var anchor = await ReadLocalAnchorAsync(null, page.Frame, 0, true, token, expectedMapId);
                        return await ConfirmRecoveredStartAsync(anchor, generation, onFlightAnchor, token);
                    }
                }
                try
                {
                    current = recoveringStep && expectedMapId is not null
                        ? await WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null &&
                            !o.IsAnchorRelative && !o.HasPendingPosition, "恢复后复核大世界当前位置", token,
                            minimapOnly: true, observationOnly: true, requestFreshFrame: true)
                        : await EnsureWorldAsync(token);
                }
                catch (NavigationWaitTimeoutException) when (expectedMapId is not null)
                {
                    // A known route map permits an independent read of the player's arrow, even after dismounting.
                    // Require a fresh world HUD before opening M. A task menu or loading screen cannot authorize it.
                    var hud = await WaitAsync(o => o.Page == NavigationPage.World, "起点失锁后确认大世界", token,
                        3, 150, NavigationStability.Page, observationOnly: true, observe: recognizer.ObserveWorldPageAsync);
                    context.Log("起点小地图未能确认坐标，停步使用地区地图定位");
                    var anchor = await ReadLocalAnchorAsync(null, hud.Frame, 0, false, token, expectedMapId);
                    if (recoveringStep) return await ConfirmRecoveredStartAsync(anchor, generation, onFlightAnchor, token);
                    if (Flying && onFlightAnchor is not null && anchor.HasConfirmedHeading && generation == context.Execution.Generation)
                    {
                        onFlightAnchor(anchor);
                        return anchor.World with { Position = anchor.Position, FacingDegrees = anchor.FacingDegrees };
                    }
                    BeginLocalization(anchor.Position);
                    try
                    {
                        current = await WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p
                            && p.SameMap(anchor.Position) && p.DistanceTo(anchor.Position) <= 8,
                            "地区地图定位后复核起点", token, 1.5, 150, minimapOnly: true, observationOnly: true);
                    }
                    catch (NavigationWaitTimeoutException)
                    {
                        current = anchor.World with { Position = anchor.Position, FacingDegrees = anchor.FacingDegrees,
                            Diagnostic = "地区地图已确认路线起点" };
                    }
                    finally { recognizer.FinishLanding(); }
                }
                if (expectedMapId is not null && current.Position!.MapId != expectedMapId)
                    throw new NavigationException("角色当前不在路线或目标坐标所属地图，请先传送到对应地图。");
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                return current;
            }
            catch (ObservationInvalidatedException) { context.Input.ReleaseAll(); }
        }
        throw new NavigationException("路线准备连续被暂停恢复打断，请重新开始。");
    }

    private async Task<NavigationObservation> ConfirmRecoveredStartAsync(LocalMapAnchor anchor, int generation,
        Action<LocalMapAnchor>? onFlightAnchor, CancellationToken token)
    {
        CheckMapEpoch(anchor.MapFrame, generation);
        if (!Flying || onFlightAnchor is null || !anchor.HasConfirmedHeading)
            return await LocateNearAnchorAsync(anchor, token);

        // A contradictory fix vetoes the map segment. Missing terrain still requires an independent, matching HUD.
        BeginLocalization(anchor.Position);
        NavigationObservation world;
        try
        {
            world = await WaitAsync(o => o.Page == NavigationPage.World ||
                o.Page == NavigationPage.Unknown && !o.HasPendingPosition, "恢复关图后复核当前坐标", token,
                3, 0, minimapOnly: true, observationOnly: true, requestFreshFrame: true);
        }
        finally { recognizer.FinishLanding(); }
        CheckMapEpoch(anchor.MapFrame, generation, world.Frame);
        if (world.Position is { } p && (!p.SameMap(anchor.Position) ||
            p.DistanceTo(anchor.Position) > (Flying ? FlightArrivalRadius : 8)))
            throw new NavigationException("恢复关图后小地图与地区地图位置不符，已停止移动。");
        var hud = await WorldForInputAsync(world.Frame, token);
        CheckMapEpoch(anchor.MapFrame, generation, hud.Frame);
        anchor = anchor with { World = hud };
        if (!anchor.HasConfirmedHeading) throw new NavigationException("恢复时朝向已变化，需重新定位。");
        onFlightAnchor(anchor);
        return hud with { Position = anchor.Position, FacingDegrees = anchor.FacingDegrees };
    }

    private TimeSpan _earliestCtrl;

    internal TimeSpan LandingDelay => _earliestCtrl - context.Execution.Elapsed;
    public async Task JumpAsync(IContinuousKeyHold hold, FrameSnapshot frame, CancellationToken token, bool doubleJump = false)
    {
        // A partial double tap can also leave the character airborne.
        try { await hold.JumpAsync(frame, token, doubleJump); }
        finally { _earliestCtrl = context.Execution.Elapsed + TimeSpan.FromSeconds(2); }
    }

    public async Task<NavigationObservation> SetMovementModeAsync(MovementMode desired, CancellationToken token)
    {
        if (Mounted) return await LocateMinimapAsync("骑乘移动前定位", token, observationOnly: true);
        if (desired == MovementMode.Unknown) throw new ArgumentOutOfRangeException(nameof(desired));
        var generation = context.Execution.Generation;
        if (_modeGeneration != generation) { _movementMode = MovementMode.Unknown; _modeGeneration = generation; _modeConfirmedAt = null; }
        var current = await LocateMinimapAsync("切换移动状态前定位", token, observationOnly: true);
        if (_movementMode == desired) return current;
        if (_movementMode == MovementMode.Unknown)
        {
            _movementMode = await recognizer.ReadMovementModeAsync(current.Frame, token);
            if (_movementMode != MovementMode.Unknown) _modeConfirmedAt = context.Execution.Elapsed;
        }
        var resynchronized = false;
        for (var attempt = 0; _movementMode != desired && attempt < 3; attempt++)
        {
            if (_modeConfirmedAt is { } confirmed)
            {
                var remaining = TimeSpan.FromSeconds(1) - (context.Execution.Elapsed - confirmed);
                if (remaining > TimeSpan.Zero) await context.Execution.DelayAsync(remaining, token);
            }
            var landing = _earliestCtrl - context.Execution.Elapsed;
            if (landing > TimeSpan.Zero) await context.Execution.DelayAsync(landing, token);
            _after = Now;
            current = await LocateMinimapAsync("按Ctrl前重新确认位置", token, requestFreshFrame: true);
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var before = _movementMode;
            context.Log("发送Ctrl切换移动状态，等待新文字结果");
            await context.Input.PressKeyAsync(current.Frame, GameKey.MovementMode, token);
            _movementMode = MovementMode.Unknown;
            _after = Now;
            using var deadline = context.Execution.CreateDeadline(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                while (true)
                {
                    await context.Execution.WaitAsync(deadline.Token);
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    // Stationary toast confirmation needs a fresh text frame, not another expensive map registration.
                    var frame = await context.Frames.ReadForInputCheckAsync(_after, deadline.Token);
                    if (frame is null || !AcceptFrame(frame))
                    { await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(30), deadline.Token); continue; }
                    var observed = await recognizer.ReadMovementModeAsync(frame, deadline.Token);
                    if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                    // The toast is evidence from a post-input frame. OCR latency does not change its capture time.
                    if (!context.Execution.IsObservationCurrent(frame) || observed == MovementMode.Unknown || observed == before) continue;
                    _movementMode = observed;
                    _modeConfirmedAt = context.Execution.Elapsed;
                    context.Log($"Ctrl提示确认：{(observed == MovementMode.Walk ? "步行" : "奔跑")}");
                    break;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (resynchronized || attempt == 2) throw new MovementModeUnavailableException("再次切换后仍未读到移动状态，已停步。");
                resynchronized = true;
                context.Log("未读到 Ctrl 提示，停步重新定位并核对移动状态");
                current = await LocateMinimapAsync("重新同步移动状态", token, requestFreshFrame: true);
                if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
                _movementMode = await recognizer.ReadMovementModeAsync(current.Frame, token);
                if (_movementMode != MovementMode.Unknown) _modeConfirmedAt = context.Execution.Elapsed;
            }
        }
        if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
        if (_movementMode != desired) throw new NavigationException("未确认所需移动状态，已停止。");
        context.Log(desired == MovementMode.Walk ? "文字确认步行状态，用于转向及近点校准" : "文字确认奔跑状态，开始持续前进");
        _after = Now;
        return await LocateMinimapAsync("移动状态确认后获取新定位", token, observationOnly: true);
    }

    public async Task ConfirmArrivalAsync(MapPosition target, CancellationToken token)
    {
        var confirmed = await WaitAsync(o => o.Page == NavigationPage.World && o.Position is { } p && p.SameMap(target) && p.DistanceTo(target) <= ArrivalRadius,
            "路线结束：确认世界画面和到达坐标", token, 5, 650, NavigationStability.Stationary, observationOnly: true);
        context.Log($"已到达 ({confirmed.Position!.X:F1}, {confirmed.Position.Y:F1})；目标 ({target.X:F1}, {target.Y:F1})");
    }

    public IReadOnlyList<NavigationMap> Maps => recognizer.Maps;
    public Task TeleportAsync(CancellationToken token) => TeleportAsync(recognizer.Layout.MapId, recognizer.Layout.Teleport.Id, token);
    public Task TeleportAsync(string mapId, string teleportId, CancellationToken token, bool previouslyIssued = false, Action? issued = null)
        => TeleportAsync(mapId, teleportId, token, new TeleportAttempt(previouslyIssued, issued));

    internal Task TeleportAsync(string mapId, string teleportId, CancellationToken token, TeleportAttempt attempt)
    {
        _movementMode = MovementMode.Unknown;
        _modeConfirmedAt = null;
        return new MapTeleporter(context, recognizer, this).RunAsync(mapId, teleportId, token, attempt);
    }

    private static bool Same(NavigationObservation a, NavigationObservation b, NavigationStability stability) => a.Page == b.Page && a.DisplayedMapId == b.DisplayedMapId && (stability switch
    {
        NavigationStability.Page => true,
        NavigationStability.Registration => a.Registration is not null && b.Registration is not null && SameViewport(a, b),
        NavigationStability.MapPlayer => a.Position is { } first && b.Position is { } second && first.SameMap(second)
            && first.DistanceTo(second) < 2.5 && a.Registration is not null && b.Registration is not null && SameViewport(a, b),
        NavigationStability.Target => a.SelectedName == b.SelectedName && Near(a.TeleportIcon, b.TeleportIcon)
            && Near(a.TeleportButton, b.TeleportButton) && Near(a.OverlapChoice, b.OverlapChoice)
            && Near(a.WorldRegion, b.WorldRegion) && Near(a.WorldMapButton, b.WorldMapButton) && SameViewport(a, b),
        NavigationStability.Stationary => a.Position is not null && b.Position is not null && a.Position.SameMap(b.Position) && a.Position.DistanceTo(b.Position) < .65,
        NavigationStability.Facing => a.Position is not null && b.Position is not null && a.Position.SameMap(b.Position) && a.Position.DistanceTo(b.Position) < .65
            && a.FacingDegrees is { } x && b.FacingDegrees is { } y && Math.Abs(CameraSteering.Difference(x, y)) <= 6,
        _ => (a.Position is null && b.Position is null) || (a.Position is not null && b.Position is not null && a.Position.SameMap(b.Position) && a.Position.DistanceTo(b.Position) < 2.5)
    });
    private static bool SameViewport(NavigationObservation a, NavigationObservation b)
    {
        if (a.Registration is null || b.Registration is null) return a.Registration is null && b.Registration is null;
        // Three separated client points detect zoom/rotation about a stationary center as well as panning.
        foreach (var point in new[] { new ClientPoint(160, 180), new ClientPoint(1250, 180), new ClientPoint(760, 850) })
        {
            var reference = a.Registration.Project(point.X, point.Y);
            var screen = b.Registration.Unproject(reference.X, reference.Y);
            if (Math.Abs(screen.X - point.X) >= 2 || Math.Abs(screen.Y - point.Y) >= 2) return false;
        }
        return true;
    }
    private static bool Near(ClientPoint? a, ClientPoint? b) => (a is null && b is null) || (a is { } x && b is { } y
        && Math.Abs(x.X - y.X) <= 3 && Math.Abs(x.Y - y.Y) <= 3);
}

public class NavigationException(string message) : Exception(message);
internal sealed class NavigationViewportChangedException(FrameSnapshot original, FrameSnapshot observed)
    : InputUnavailableException("导航期间窗口或视口改变，请重新开始定位。")
{
    internal FrameSnapshot Original => original;
    internal FrameSnapshot Observed => observed;
}
internal sealed class NavigationWaitTimeoutException(string message) : NavigationException(message);
internal sealed class MovementModeUnavailableException(string message) : NavigationException(message);
public class MinimapUnavailableException(string message) : NavigationException(message);
// During a glide, several distinct fixes inside the waypoint circle can be valid without ever being stationary.
internal sealed class FlightRecoveryPassage(NavigationObservation origin, MapPosition target)
{
    private NavigationObservation? _previous;
    private int _count;
    public bool Collecting => _count > 0;

    public bool Observe(NavigationObservation sample)
    {
        var elapsed = (sample.Frame.SystemTimestamp - origin.Frame.SystemTimestamp).TotalSeconds;
        if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || !NavigationSession.Fresh(sample.Frame)
            || !sample.Frame.SameViewport(origin.Frame) || sample.Position is not { } p || origin.Position is not { } start
            || !p.SameMap(target) || !p.SameMap(start) || p.DistanceTo(target) > NavigationSession.FlightArrivalRadius
            || !CoordinateMover.FlightDisplacementPlausible(p.DistanceTo(start), elapsed))
        {
            _previous = null;
            _count = 0;
            return false;
        }
        var dt = _previous is null ? 0 : (sample.Frame.SystemTimestamp - _previous.Frame.SystemTimestamp).TotalSeconds;
        var consecutive = _previous is not null && sample.Frame.Id > _previous.Frame.Id && dt is > 0 and <= .6
            && CoordinateMover.FlightDisplacementPlausible(p.DistanceTo(_previous.Position!), dt);
        _count = consecutive ? _count + 1 : 1;
        _previous = sample;
        return _count >= 3;
    }
}

internal sealed class FlightRecoveryRadiusException() : MinimapUnavailableException("飞行复核坐标超出估算半径，改用地区地图确认。");
