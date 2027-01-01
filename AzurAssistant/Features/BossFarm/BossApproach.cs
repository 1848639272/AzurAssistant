using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

internal static class BossApproach
{
    internal static TimeSpan MapInterval(double distance, double speed) =>
        TimeSpan.FromSeconds(Math.Clamp((distance - 65) / Math.Max(45, speed), 2, 5));

    internal static TimeSpan PollInterval(double distance) =>
        TimeSpan.FromMilliseconds(distance < 160 ? 180 : distance < 350 ? 350 : 1000);

    internal static double Brake(double speed) => Math.Clamp(speed * 2.1, 70, 115);
    internal static TimeSpan AirStep(double distance) =>
        TimeSpan.FromMilliseconds(Math.Clamp((distance - 30) * 6, 120, 360));

    // 地区地图已确认进入原有降落范围。小地图估算、移动中断或位置跳变不能提前结束靠近。
    internal static bool CanLandAfterStep(double distance, double remaining, double moved,
        bool mapVerified, bool interrupted) =>
        mapVerified && !interrupted && remaining is >= 0 and <= 55 &&
        moved is >= 0 and <= 48 && (remaining < distance - 1 ||
            // 两次定位都在降落范围且原地微移时，大图已完成停滞分支所需的复核。
            distance is >= 0 and <= 55 && moved <= 2.5 && remaining <= distance);

    // 只在上一段实测沿目标方向接近时，减少边界附近难以分辨的微小位移。
    internal static TimeSpan NextAirStep(double distance, int gains, bool mapOnly, bool corrected,
        bool retrying, double lastError)
    {
        if (retrying) return TimeSpan.FromMilliseconds(220);
        var duration = AirStep(distance);
        if (corrected) return duration;
        if (mapOnly && gains >= 2 && distance >= 65)
            return TimeSpan.FromMilliseconds(Math.Min(400, duration.TotalMilliseconds + 90));
        if (gains >= (mapOnly ? 1 : 2) && distance is > 55 and < 65 && Math.Abs(lastError) <= 12)
            return TimeSpan.FromMilliseconds(300);
        return duration;
    }

    internal static int WalkMilliseconds(int step, double distance, GameKey key, double relative,
        bool headingConfirmed)
    {
        if (step != 0) return distance < 22 ? 220 : 400;
        // 首步仅当地图和当前视野的朝向一致且正对目标时，使用常规步行时长。
        return headingConfirmed && key == GameKey.Forward && distance is >= 38 and <= 55 &&
            Math.Abs(relative) <= 18 ? 400 : 220;
    }

    // 第十步起只在连续靠近时延长，计时包含取帧、开图和转向。
    internal const int OriginalStepLimit = 9;
    internal const int AirStepLimit = 15;
    internal static bool AllowStep(int step, int gains, double distance, TimeSpan extraTime = default) =>
        step < 6 || (distance > 55 && gains >= 2 && step < AirStepLimit &&
            (step < OriginalStepLimit || extraTime < TimeSpan.FromSeconds(45)));

    internal static GameKey Toward(double relativeAngle) =>
        (((int)Math.Round(relativeAngle / 90) % 4 + 4) % 4) switch
        {
            0 => GameKey.Forward, 1 => GameKey.Right, 2 => GameKey.Backward, _ => GameKey.Left
        };

    internal static int Offset(GameKey key) => key switch
    {
        GameKey.Right => 90, GameKey.Left => -90, GameKey.Backward => 180, _ => 0
    };
}

// 首步和连续靠近共用一次补步机会。补步后必须在大地图复核。
internal sealed class LandingStepRecovery
{
    private MapPosition? previous, baseline;
    private bool used;

    internal void RecordGain(MapPosition start)
    {
        baseline = previous;
        previous = start;
    }

    // 首步位移太短，不据此推算转角。仅在大小地图都略有靠近且稳定箭头仍指向目标时直行。
    internal bool TryFirstStep(MapPosition before, MapPosition observed, LocalMapAnchor verified, MapPosition target)
    {
        var position = verified.Position;
        if (used || previous is not null || !before.SameMap(target) || !observed.SameMap(target) ||
            !position.SameMap(target) || verified.FacingDegrees is not double heading) return false;

        var start = before.DistanceTo(target);
        var distance = position.DistanceTo(target);
        if (!(distance is > 55 and <= 58 && start <= 59 && start - distance >= .25 &&
              start - observed.DistanceTo(target) is >= .25 and <= 1 &&
              before.DistanceTo(observed) <= 3 && before.DistanceTo(position) <= 3 &&
              observed.DistanceTo(position) <= 2.5)) return false;

        var bearing = CameraSteering.Bearing(position, target);
        bool Aligned(double angle) => angle is >= 0 and <= 360 &&
            Math.Abs(CameraSteering.Difference(bearing, angle - 90)) <= 30;
        if (!Aligned(heading) || verified.World.FacingDegrees is double hud &&
            (!verified.HasConfirmedHeading || !Aligned(hud))) return false;

        used = true;
        return true;
    }

    // 短步方向容易被惯性和量化误差放大。独立复核位置和稳定朝向后，仍只共用一次补步。
    internal double? TryVerifiedStep(MapPosition before, MapPosition observed, LocalMapAnchor verified,
        MapPosition target, int gains, bool mapOnly)
    {
        var position = verified.Position;
        if (used || previous is null || !previous.SameMap(target) || !before.SameMap(target) ||
            !observed.SameMap(target) || !position.SameMap(target) ||
            verified.FacingDegrees is not double heading) return null;

        var start = before.DistanceTo(target);
        var distance = position.DistanceTo(target);
        if (!(distance is > 55 and <= 65 && previous.DistanceTo(target) - start > 1 &&
              before.DistanceTo(observed) <= 3 && before.DistanceTo(position) <= 3 &&
              observed.DistanceTo(position) <= 1.5)) return null;

        var bearing = CameraSteering.Bearing(position, target);
        double Error(double angle) => CameraSteering.Difference(bearing, angle - 90);
        if (mapOnly)
        {
            // 两次独立开图必须相符。连续靠近后允许边界内小幅回摆。
            var measured = observed.DistanceTo(target);
            if (!(observed.DistanceTo(position) <= 1 && before.DistanceTo(position) <= 2 &&
                  before.DistanceTo(observed) <= 2)) return null;
            if (gains == 1 && baseline is null)
            {
                // 第二步虽短，但两次地图结果均证实继续靠近。须同时确认大图和当前视野朝向。
                if (!(start <= BossFlyMover.DismountDistance && start - measured is >= .25 and <= 1 &&
                      start - distance is >= .25 and <= 1 && previous.DistanceTo(target) - Math.Max(measured, distance) >= 3 &&
                      verified.HasConfirmedHeading && verified.World.FacingDegrees is double current &&
                      Math.Abs(Error(heading)) <= 20 && Math.Abs(Error(current)) <= 20)) return null;
            }
            else if (!(gains >= 2 && baseline is not null && baseline.SameMap(target) &&
                       baseline.DistanceTo(position) >= 3 && distance <= 58 && distance <= start + 1 &&
                       measured <= start + 1)) return null;
        }
        else if (!(gains == 1 && baseline is null && previous.DistanceTo(position) >= 3 &&
                   start - observed.DistanceTo(target) is >= .25 and <= 1 && start - distance > 1))
            return null;

        bool Aligned(double angle) => angle is >= 0 and <= 360 && Math.Abs(Error(angle)) <= (mapOnly ? 35 : 30);
        if (!Aligned(heading) || verified.World.FacingDegrees is double hud &&
            (!verified.HasConfirmedHeading || !Aligned(hud))) return null;

        used = true;
        return mapOnly ? Error(heading) : 0;
    }

    internal double? TryDirection(MapPosition before, MapPosition observed, MapPosition verified,
        MapPosition target, int gains)
    {
        if (used || gains < 2 || baseline is null || !baseline.SameMap(target) ||
            !before.SameMap(target) || !observed.SameMap(target) || !verified.SameMap(target)) return null;
        var distance = verified.DistanceTo(target);
        if (distance is not (> 55 and <= 65) ||
            !(before.DistanceTo(observed) <= 6 && observed.DistanceTo(verified) <= 4 &&
              distance <= before.DistanceTo(target) + 1 && baseline.DistanceTo(verified) >= 3)) return null;
        var error = CameraSteering.Difference(CameraSteering.Bearing(verified,target),
            CameraSteering.Bearing(baseline,verified));
        if (!double.IsFinite(error) || Math.Abs(error) > 35) return null;
        used = true;
        return error;
    }
}

internal sealed class DistanceGuard
{
    private double previous = double.PositiveInfinity;
    private int increases;
    internal void Reset() { previous = double.PositiveInfinity; increases = 0; }
    internal bool Receding(double distance)
    {
        increases = distance > previous + 1 ? increases + 1 : 0;
        previous = distance;
        return increases >= 2;
    }
}

// 纯跑图切点时，前一只 Boss 的血条可能延续到传送前。每次重新传送都要重新确认。
internal sealed class BossArrivalGate(bool walkOnly)
{
    internal bool CanUseBar { get; private set; } = !walkOnly;
    internal void BeginAttempt() => CanUseBar = !walkOnly;
    internal void ConfirmStart(bool barVisible)
    {
        if (walkOnly && barVisible)
            throw new NavigationException("起点仍有 Boss 血条，未能确认归属，不计为到达");
        CanUseBar = true;
    }
}

public sealed partial class BossFlyMover
{
    internal BossArrivalGate? ArrivalGate { get; init; }
    private sealed class BarReachedException : Exception;
    private sealed class LostApproachException(string message) : Exception(message);
    private TimeSpan? mapClosedAt;
    private readonly BossStepRecovery stepRecovery = new();

    private async Task<bool> InterruptedStepAsync(FrameSnapshot frame, GameKey key, TimeSpan duration,
        CancellationToken token)
    {
        if (_epoch != context.Execution.Generation) throw new LostApproachException("暂停后丢弃旧位置");
        var outcome = await stepRecovery.MoveAsync(context, frame, key, duration, token);
        if (outcome == BossStepResult.BossVisible)
        {
            _barSeen = true;
            throw new BarReachedException();
        }
        return outcome == BossStepResult.Relocate;
    }

    private NavigationSession MonitoredSession() => new(context, recognizer) { ObserveFrame = CheckBar, VerifySlowLocalMap = true };

    private void CheckBar(FrameSnapshot frame)
    {
        if (_epoch != context.Execution.Generation) throw new LostApproachException("暂停后丢弃旧位置");
        if (!context.Execution.IsObservationCurrent(frame)) return;
        if (ArrivalGate is { CanUseBar: false }) return;
        if (!_barSeen && !EnemyHealthBars.BossFrameOnly(frame)) return;
        _barSeen = true;
        throw new BarReachedException();
    }

    private bool MapReady(double distance, double speed) => mapClosedAt is not { } closed ||
        context.Execution.Elapsed - closed >= BossApproach.MapInterval(distance,speed);

    private async Task<LocalMapAnchor> MapFixAsync(NavigationSession session, MapPosition target,
        double distance, CancellationToken token, double speed=0)
    {
        context.Input.ReleaseAll();
        using var limit = context.Execution.CreateDeadline(token);
        var started = context.Execution.Elapsed;
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        try
        {
            while (!MapReady(distance,speed))
            {
                CheckBar(await RawFrameAsync(ct));
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150),ct);
            }
            var fresh = await RawFrameAsync(ct);
            CheckBar(fresh);
            LocalMapAnchor anchor;
            for (int retry = 0; ; retry++)
            {
                ct.ThrowIfCancellationRequested();
                if (_epoch != context.Execution.Generation) throw new LostApproachException("暂停后丢弃旧位置");
                try
                {
                    // 只保留原画面的视口用于核对。恢复时先辨认当前页面，地图已开就直接重读箭头。
                    anchor = await session.LocateOnLocalMapAsync(target.MapId, fresh, ct, confirmCurrentPage: retry > 0);
                    break;
                }
                catch (ExpiredInputFrameException) when (retry < 2 && _epoch == context.Execution.Generation)
                {
                    context.Input.ReleaseAll();
                    ct.ThrowIfCancellationRequested();
                    var remaining = TimeSpan.FromSeconds(35) - (context.Execution.Elapsed - started);
                    if (remaining <= TimeSpan.Zero) throw;
                    limit.CancelAfter(remaining);
                    context.Log($"大地图定位画面过期，已松键，重新确认页面和位置（{retry + 1}/2）");
                }
            }
            CheckBar(anchor.World.Frame);
            if (anchor.Generation != _epoch || !anchor.Position.SameMap(target)
                || !double.IsFinite(anchor.Position.DistanceTo(target)))
                throw new LostApproachException("地区地图坐标不可信");
            mapClosedAt = context.Execution.Elapsed;
            context.Log($"已关图，角色 ({anchor.Position.X:F1}, {anchor.Position.Y:F1})，距目标 {anchor.Position.DistanceTo(target):F1}");
            return anchor;
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is NavigationException or InputUnavailableException or OperationCanceledException)
        {
            throw new LostApproachException($"未能确认大地图位置或返回大世界，停止移动。{ex.Message}");
        }
    }

    // 接近阶段已松键。只有可信的近距候选可以获得一次限时的第二帧复核。
    private async Task<NavigationObservation?> ReadApproachAsync(NavigationSession session, MapPosition target,
        MapPosition? start, bool walking, CancellationToken token, bool pairedOnly = false)
    {
        var stage = walking ? "落地步行" : "降落前";
        var limit = walking ? 24 : 48;
        var canVerify = start is not null && start.SameMap(target) && start.DistanceTo(target) <= 145;
        var generation = context.Execution.Generation;
        NavigationObservation? candidate = null;
        NavigationObservation? pending = null;
        FrameSnapshot? missed = null;
        bool confirmed = false, verifying = false, preferMasked = pairedOnly;
        int localMisses = 0;
        bool primaryExpired = false, retriedPrimary = false;
        var started = context.Execution.Elapsed;
        // 允许使用识别上一帧期间已到达的新帧，导航会话仍要求帧号和时间严格递增。
        var boundary = Stopwatch.GetElapsedTime(0);
        bool Accept(NavigationObservation sample)
        {
            // 只有会话已核对视口、时效和任务状态的帧才可作为下一次复核的依据。
            if (ReferenceEquals(sample, pending))
            {
                candidate = sample;
                // Unknown 只作为复核起点，不能作为最终位置。
                return !verifying;
            }
            return sample.Page == NavigationPage.World && sample.Position is not null && !sample.HasPendingPosition;
        }

        async Task<NavigationObservation> ReadNormal(FrameSnapshot frame, CancellationToken ct)
        {
            // 首帧给遮挡复核留出预算。若已被截断且下一张新画面仍无遮挡候选，
            // 只给一次较长的常规搜索机会，仍受整步截止时间限制。
            var retry = primaryExpired && !retriedPrimary && preferMasked && !pairedOnly && !verifying &&
                context.Execution.Elapsed - started < TimeSpan.FromMilliseconds(420);
            retriedPrimary |= retry;
            using var primary = CancellationTokenSource.CreateLinkedTokenSource(ct);
            primary.CancelAfter(TimeSpan.FromMilliseconds(retry ? 360 : 170));
            try { return await session.MinimapReader(frame, primary.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && primary.IsCancellationRequested)
            {
                primaryExpired = true;
                context.Diagnostic?.Invoke($"{stage}常规定位 #{frame.Id} 超出单帧预算，等待新画面");
                return new(frame, NavigationPage.Unknown, Diagnostic: "常规定位超出短步预算");
            }
        }

        async Task<NavigationObservation> Read(FrameSnapshot frame, CancellationToken ct)
        {
            context.Diagnostic?.Invoke($"{stage}定位帧 #{frame.Id} 帧龄 {NavigationSession.Age(frame).TotalMilliseconds:F0}ms，已用 {(context.Execution.Elapsed - started).TotalMilliseconds:F0}ms，优先遮挡={preferMasked}");
            pending = null;
            confirmed = false;
            // 串流冻结时相同画面仍可能有新帧号和时间戳。保留原候选，不刷新时间或重复计算失败帧。
            var priorFrame = missed ?? candidate?.Frame;
            if (!frame.Pixels.IsEmpty &&
                (priorFrame is not null && priorFrame.SameViewport(frame) && priorFrame.Pixels.Span.SequenceEqual(frame.Pixels.Span) ||
                 missed is not null && candidate is { } saved && saved.Frame.SameViewport(frame) && saved.Frame.Pixels.Span.SequenceEqual(frame.Pixels.Span)))
            {
                ct.ThrowIfCancellationRequested();
                return new(frame, NavigationPage.Unknown, Diagnostic: "小地图等待不同画面");
            }
            missed = null;
            NavigationObservation? normal = null;
            if (candidate is null && !preferMasked)
            {
                if (!canVerify) return await session.MinimapReader(frame, ct);
                normal = await ReadNormal(frame, ct);
                if (!canVerify || normal.Page != NavigationPage.Unknown || normal.HasPendingPosition)
                    return normal;
                // 同一步常规定位已无候选，下一帧优先检查遮挡，避免重复全图识别挤占复核时间。
                preferMasked = true;
            }
            var previous = candidate;
            candidate = null;
            var point = start is null ? null : recognizer.MatchObscuredMinimap(frame, start, limit, ct);
            if (point is null || start is null || !point.SameMap(start) || !(point.DistanceTo(start) <= limit))
            {
                context.Diagnostic?.Invoke($"{stage}遮挡复核 #{frame.Id} 未确认可达范围内的唯一地形，已用 {(context.Execution.Elapsed-started).TotalMilliseconds:F0}ms");
                // A transient overlay can blank one sample. Before spending the rest of the
                // deadline on a full search, allow a new frame to confirm the original peak.
                if (canVerify && (previous is not null || pairedOnly) && ++localMisses <= 2 &&
                    context.Execution.Elapsed - started < TimeSpan.FromMilliseconds(420))
                {
                    if (previous is not null && frame.SystemTimestamp - previous.Frame.SystemTimestamp <= TimeSpan.FromMilliseconds(650))
                        candidate = previous;
                    missed = frame;
                    return new(frame, NavigationPage.Unknown, Diagnostic: "近距地形不足，等待新帧复核");
                }
                if (pairedOnly)
                {
                    missed = frame;
                    return new(frame, NavigationPage.Unknown, Diagnostic: "松键后双帧未确认");
                }
                normal ??= !walking && canVerify
                    ? await ReadNormal(frame, ct)
                    : await session.MinimapReader(frame, ct);
                preferMasked = normal.Page == NavigationPage.Unknown && !normal.HasPendingPosition;
                if (preferMasked) missed = frame;
                return normal;
            }

            if (previous?.Position is { } prior && previous.Frame.SameViewport(frame) &&
                frame.Id > previous.Frame.Id && frame.SystemTimestamp > previous.Frame.SystemTimestamp &&
                frame.SystemTimestamp - previous.Frame.SystemTimestamp <= TimeSpan.FromMilliseconds(650) &&
                point.SameMap(prior) && point.DistanceTo(prior) <= 2.5 &&
                generation == context.Execution.Generation && context.Execution.IsObservationCurrent(previous.Frame))
            {
                confirmed = true;
                return new(frame, NavigationPage.World, point, Diagnostic: "连续两帧遮挡地形复核一致");
            }
            pending = new(frame, NavigationPage.Unknown, point, HasPendingPosition: true, Diagnostic: "遮挡地形等待下一帧复核");
            return pending;
        }

        try
        {
            Task<NavigationObservation> WaitAsync(double seconds) => session.WaitAsync(Accept,
                stage + "定位", token, seconds, 0, NavigationStability.Position,
                minimapOnly: true, observationOnly: true, requestFreshFrame: true, observe: Read, capturedAfter: boundary);
            var pose = await WaitAsync(walking ? .85 : .8);
            if (ReferenceEquals(pose, candidate))
            {
                if (generation != context.Execution.Generation) throw new LostApproachException("暂停后丢弃短步候选");
                verifying = true;
                var elapsed = (context.Execution.Elapsed - started).TotalSeconds;
                // 复核最多增加 300ms，候选变化不重新计时，双帧间隔仍以真实采集时间核对。
                var initial = walking ? .85 : .8;
                var remaining = Math.Min(initial + .30 - elapsed, Math.Max(initial - elapsed, .60));
                if (remaining <= 0) throw new NavigationWaitTimeoutException(stage + "双帧复核已超时");
                pose = await WaitAsync(remaining);
            }
            if (generation != context.Execution.Generation) throw new LostApproachException("暂停后丢弃短步定位");
            if (confirmed && pose.Position is { } p)
                context.Log($"{stage}小地图遮挡复核通过 ({p.X:F1}, {p.Y:F1})");
            return pose;
        }
        catch (NavigationWaitTimeoutException ex)
        {
            ReportIssue?.Invoke(stage + "定位超时");
            context.Log(stage + "定位超时：" + ex.Message);
            return null;
        }
        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
        {
            context.Log(stage + "定位画面失效：" + ex.Message);
            return null;
        }
    }

    private bool airMapOnly;
    private async Task<MapPosition> ConfirmAirPositionAsync(NavigationSession session, MapPosition target,
        MapPosition? start, CancellationToken token)
    {
        var pose = await ReadApproachAsync(session, target, start, false, token);
        if (pose is { Position: { } p, HasPendingPosition:false } && p.SameMap(target) &&
            double.IsFinite(p.DistanceTo(target)))
        {
            airMapOnly=false;
            return p;
        }
        airMapOnly=true;
        return (await MapFixAsync(session,target,0,token)).Position;
    }

    private async Task TurnStoppedAsync(NavigationSession session,double error,CancellationToken token)
    {
        for (var i=0; i<8 && Math.Abs(error)>8; i++)
        {
            var dx=Math.Clamp((int)Math.Round(error/_gain),-CorrectionMaxPixels,CorrectionMaxPixels);
            var frame=await FreshFrameAsync(session,token);
            CheckBar(frame);
            if (!await RotateAsync(session,frame,dx,token, stopped: true))
                throw new LostApproachException("停步转向未完成，禁止沿旧方向继续飞行");
            error -= dx*_gain;
        }
    }

    internal async Task<FlyOutcome> FinishLandingAsync(MapPosition target,CancellationToken token)
    {
        var session = MonitoredSession();
        try
        {
            CheckBar(await RawFrameAsync(token));
            var anchor = await MapFixAsync(session,target,0,token);
            var here = anchor.Position;
            double? heading = anchor.World.FacingDegrees ?? anchor.FacingDegrees;
            double? forward = heading - 90;
            var guard = new DistanceGuard();
            guard.Receding(here.DistanceTo(target));
            var started = context.Execution.Elapsed;
            int stalled=0, detours=0, resets=0;
            for (int step=0; step<FinalApproachRounds && context.Execution.Elapsed-started<FinalApproachLimit; step++)
            {
                var distance = here.DistanceTo(target);
                if (distance<=FinalRadius) return new(false,false);
                if (step%5==4) await RequireStateAsync(session,token,MountState.OnFoot,MountState.Mounted);
                if (forward is not double angle || !double.IsFinite(angle))
                    throw new LostApproachException("落地后朝向不明");
                var relative = CameraSteering.Difference(CameraSteering.Bearing(here,target),angle);
                var key = BossApproach.Toward(relative);
                if (stalled>=2)
                {
                    if (++detours>MaxBlockDetours) break;
                    if (distance>JumpWalkRadius && await JumpAllowedAsync(session,here,target,token))
                        await PressForAsync(session,target.MapId,GameKey.Jump,FootJump,token);
                    key=BossApproach.Toward(relative+(detours%2==0 ? 90 : -90));
                    stalled=0;
                }
                var frame=await FreshFrameAsync(session,token);
                CheckBar(frame);
                var duration = BossApproach.WalkMilliseconds(step, distance, key, relative,
                    step == 0 && anchor.HasConfirmedHeading);
                context.Log($"落地步行 {step+1}，距离 {distance:F1}，{key} {duration}ms");
                if (await InterruptedStepAsync(frame, key, TimeSpan.FromMilliseconds(duration), token))
                {
                    anchor = await MapFixAsync(session, target, distance, token);
                    here = anchor.Position;
                    forward = (anchor.World.FacingDegrees ?? anchor.FacingDegrees) - 90;
                    stalled = 0;
                    guard.Reset();
                    guard.Receding(here.DistanceTo(target));
                    continue;
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320),token);
                var pose = await ReadApproachAsync(session, target, here, true, token);
                var next=pose?.Position;
                bool trusted=next!=null && next.SameMap(target) && !pose!.HasPendingPosition &&
                    double.IsFinite(next.DistanceTo(target)) && next.DistanceTo(here)<=24;
                bool drift=trusted && guard.Receding(next!.DistanceTo(target));
                if (!trusted || drift)
                {
                    context.Input.ReleaseAll();
                    context.Log(drift ? "连续远离目标，停步开图复核" : "小地图位置不可信，停步开图复核");
                    var fix=await MapFixAsync(session,target,distance,token);
                    next=fix.Position;
                    if (drift && ++resets>1) throw new LostApproachException("重新定位后仍连续远离目标");
                    guard.Reset();
                    guard.Receding(next.DistanceTo(target));
                    if (here.DistanceTo(next)>24) throw new LostApproachException("大地图复核后坐标跳变过大");
                }
                var moved=here.DistanceTo(next!);
                if (moved>=1.5)
                {
                    forward=CameraSteering.Bearing(here,next!)-BossApproach.Offset(key);
                    stalled=0;
                }
                else stalled++;
                here=next!;
            }
            throw new LostApproachException("落地走位达到时间、步数或绕行上限");
        }
        catch (BarReachedException)
        {
            context.Log("已见 Boss 血条，取消开图和剩余走位");
            return new(true,false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is LostApproachException or NavigationException or InputUnavailableException)
        {
            context.Log($"落地定位未完成，已停止移动。{ex.Message}");
            return new(false,true);
        }
        finally { context.Input.ReleaseAll(); }
    }
}
