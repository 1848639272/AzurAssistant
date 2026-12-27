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

// 仅当之前两步确实靠近、当前停在降落边界附近时，允许一次复核后的短步。
internal sealed class LandingStepRecovery
{
    private MapPosition? previous, baseline;
    private bool used, edgeUsed;

    // One short probe at the edge only if the stationary map and the live HUD agree on heading.
    internal bool TryEdgeStep(MapPosition before, MapPosition observed, MapPosition verified,
        MapPosition target, double? confirmedFacing)
    {
        if (edgeUsed || confirmedFacing is not double angle || !double.IsFinite(angle) ||
            !before.SameMap(target) || !observed.SameMap(target) || !verified.SameMap(target)) return false;
        var distance = verified.DistanceTo(target);
        if (!(distance is > 55 and <= 58 &&
            before.DistanceTo(observed) <= 4 && observed.DistanceTo(verified) <= 2 &&
            distance <= before.DistanceTo(target) + .5 &&
            Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(verified, target), angle - 90)) <= 18))
            return false;
        edgeUsed = true;
        used = true;
        return true;
    }

    internal void RecordGain(MapPosition start)
    {
        baseline = previous;
        previous = start;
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
        limit.CancelAfter(TimeSpan.FromSeconds(30));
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

    private bool airMapOnly;
    private async Task<MapPosition> ConfirmAirPositionAsync(NavigationSession session,MapPosition target,CancellationToken token)
    {
        var pose = await TryLocateAsync(session,target.MapId,token,false,.8);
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
                var duration = step==0 || distance<22 ? 220 : 400;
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
                var pose=await TryLocateAsync(session,target.MapId,token,false,.85);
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
