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

    // 保留原来的前六步。只有连续靠近才追加，最多三步。
    internal static bool AllowStep(int step,int gains,double distance) =>
        step < 6 || (step < 9 && distance>55 && gains>=2);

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

public sealed partial class BossFlyMover
{
    private sealed class BarReachedException : Exception;
    private sealed class LostApproachException(string message) : Exception(message);
    private TimeSpan? mapClosedAt;

    private NavigationSession MonitoredSession() => new(context, recognizer) { ObserveFrame = CheckBar };

    private void CheckBar(FrameSnapshot frame)
    {
        if (_epoch != context.Execution.Generation) throw new LostApproachException("暂停后丢弃旧位置");
        if (!context.Execution.IsObservationCurrent(frame)) return;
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
            var anchor = await session.LocateOnLocalMapAsync(target.MapId,fresh,ct);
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
            await RotateAsync(session,frame,dx,token);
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
                await CurrentInput.HoldKeyAsync(frame,key,TimeSpan.FromMilliseconds(duration),token);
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
