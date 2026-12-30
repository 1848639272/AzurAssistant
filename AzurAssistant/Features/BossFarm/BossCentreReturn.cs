using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

internal enum CentreResult { Arrived, BossVisible, Hold }
internal readonly record struct CentreStep(GameKey Key, int Milliseconds);

internal sealed class CentrePlan(MapPosition target, double radius, int stepLimitMs = CentrePlan.LocalLimitMs, GameKey? blocked = null)
{
    internal const int LocalLimitMs = 500;
    internal const int CloudLimitMs = 850;
    private MapPosition? last;
    private double forward, offset;
    private double speed = .03;
    private int stalled, steps, duration, gains;
    internal GameKey? InitialDirection { get; private set; }
    internal bool Blocked => stalled >= 2 && steps == 2;
    internal bool Closing => gains >= 2;
    internal int MapLimit => Closing ? 16 : 5;
    private int minimapMisses;
    internal double MinimapSeconds => minimapMisses >= 2 ? .65 : 2.5;
    internal void RecordMinimap(bool located) => minimapMisses = located ? 0 : minimapMisses + 1;
    internal static readonly TimeSpan InitialDeadline = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan MaximumDeadline = TimeSpan.FromSeconds(100);

    // 只为下一次定位预留时间，超时后不能靠重复开图重新取得移动资格。
    internal TimeSpan ExtendDeadline(TimeSpan elapsed, TimeSpan current) =>
        Closing && elapsed < current
            ? TimeSpan.FromSeconds(Math.Min(MaximumDeadline.TotalSeconds,
                Math.Max(current.TotalSeconds, elapsed.TotalSeconds + 24)))
            : current;
    private double best = double.PositiveInfinity;

    public (CentreStep? Step, CentreResult Result, string Reason) Next(MapPosition? here,
        double? facing, bool bar, TimeSpan elapsed)
    {
        if (bar) return (null, CentreResult.BossVisible, "已出现 Boss 血条");
        if (here is null || !here.SameMap(target) || !double.IsFinite(here.DistanceTo(target)))
            return (null, CentreResult.Hold, "没有可信的同区域坐标");
        var distance = here.DistanceTo(target);
        if (distance <= radius) return (null, CentreResult.Arrived, $"已在中心范围，距离 {distance:F1}");
        if (elapsed >= MaximumDeadline || steps >= 24)
            return (null, CentreResult.Hold, "已到回中心时间或步数上限");
        if (last is null)
        {
            // 角色朝向只用于估计第一小步。战斗锁定时角色和镜头可能朝向不同。
            if (facing is not { } angle || !double.IsFinite(angle))
                return (null, CentreResult.Hold, "没有初始朝向");
            forward = angle - 90;
        }
        else
        {
            var moved = last.DistanceTo(here);
            if (moved > duration * .055 + 4 || distance > best + 10)
                return (null, CentreResult.Hold, "坐标突变或偏离过大");
            if (moved < 1 || distance >= last.DistanceTo(target) - .5) stalled++;
            else stalled = 0;
            gains = stalled == 0 ? gains + 1 : 0;
            if (stalled >= 2) return (null, CentreResult.Hold, "连续两步未靠近");
            if (moved >= 1)
            {
                forward = CameraSteering.Bearing(last, here) - offset;
                speed = Math.Clamp(moved / duration, .012, .04);
            }
        }
        if (elapsed >= TimeSpan.FromSeconds(36) && !Closing)
            return (null, CentreResult.Hold, "已满 36 秒且未连续靠近");
        best = Math.Min(best, distance);
        var desired = CameraSteering.Bearing(here, target);
        var quadrant = ((int)Math.Round((desired - forward) / 90) % 4 + 4) % 4;
        var key = quadrant switch
        {
            0 => GameKey.Forward, 1 => GameKey.Right, 2 => GameKey.Backward, _ => GameKey.Left
        };
        if (steps == 0)
        {
            // Only change axis when the first two attempts stalled and the map still agrees.
            if (blocked == key && distance >= 20)
            {
                var side = CameraSteering.Difference(desired,forward + quadrant * 90) >= 0 ? 1 : -1;
                quadrant = (quadrant + side + 4) % 4;
                key = BossApproach.Toward(quadrant * 90);
            }
            InitialDirection = key;
        }
        offset = quadrant == 3 ? -90 : quadrant * 90;
        var cap = steps == 0 || stalled > 0 ? 180 : 450;
        // 反复需要大地图定位时，连续两步靠近才放宽远距离步长。按移动轴投影限幅，避免斜向越过中心。
        if (Closing && minimapMisses >= 2 && distance > 15)
        {
            var along = distance * Math.Cos((desired - forward - offset) * Math.PI / 180);
            cap = Math.Clamp((int)((along - radius * .5) / Math.Max(.025, speed)), 450, CloudLimitMs);
        }
        // 先按输入环境限幅，保留实际计划时长供下一帧估速。剩余距离重新定位后再规划。
        duration = (int)Math.Clamp((distance - radius * .55) * .82 / speed, 85, Math.Min(cap, stepLimitMs));
        last = here;
        steps++;
        return (new(key, duration), default, $"第 {steps} 步，距离 {distance:F1}，{key} {duration}ms");
    }
}

// The respawn clock and outer task cancellation continue while the movement deadline is suspended.
internal sealed class CentreClock(TaskExecution execution)
{
    private readonly TimeSpan start = execution.Elapsed;
    private TimeSpan excluded;
    public TimeSpan Elapsed => execution.Elapsed - start - excluded;

    internal async Task<CounterResult> CounterAsync(TaskExecutionDeadline deadline, TimeSpan limit,
        Func<CancellationToken,Task<CounterResult>> run)
    {
        var before = execution.Elapsed;
        deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            return await run(deadline.Token);
        }
        finally
        {
            excluded += execution.Elapsed - before;
            var left = limit - Elapsed;
            deadline.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }
    }
}

internal static class BossCentreReturn
{
    private sealed class RespawnedException : Exception;

    internal static bool CanRetryLocation(Exception failure, int attempt) => failure switch
    {
        NavigationWaitTimeoutException => attempt == 1,
        InputUnavailableException => attempt <= 2,
        _ => false
    };
    public static async Task<CentreResult> RunAsync(TaskContext fight, INavigationRecognizer recognizer,
        MapPosition target, double radius, int stepLimitMs, CancellationToken token, BossMobCounter? counter = null)
    {
        var session = new NavigationSession(fight, recognizer)
        {
            VerifySlowLocalMap = true,
            ObserveFrame = frame =>
            {
                if (fight.Execution.IsObservationCurrent(frame) && EnemyHealthBars.BossFrameOnly(frame))
                    throw new RespawnedException();
            }
        };
        var generation = fight.Execution.Generation;
        var clock = new CentreClock(fight.Execution);
        using var deadline = fight.Execution.CreateDeadline(token);
        var expires = CentrePlan.InitialDeadline;
        deadline.CancelAfter(expires);
        var ct = deadline.Token;
        void Guard()
        {
            ct.ThrowIfCancellationRequested();
            if (generation != fight.Execution.Generation) throw new ObservationInvalidatedException();
        }

        double Distance(NavigationObservation pose) =>
            !pose.HasPendingPosition && pose.Position is { } p && p.SameMap(target)
                ? p.DistanceTo(target) : double.PositiveInfinity;

        async Task<bool> InterruptedAsync(FrameSnapshot frame, double distance)
        {
            Guard();
            if (EnemyHealthBars.BossFrameOnly(frame)) throw new RespawnedException();
            if (counter is null || !counter.DuringReturn(frame, distance)) return false;
            var before = fight.Execution.Elapsed;
            var result = await clock.CounterAsync(deadline, expires, t => counter.RunAsync(frame, t));
            fight.Log($"反击复核用时 {(fight.Execution.Elapsed-before).TotalSeconds:F1} 秒，回位计时 {clock.Elapsed.TotalSeconds:F1} 秒，刷新计时保持不变");
            Guard();
            if (result == CounterResult.BossVisible) throw new RespawnedException();
            if (result == CounterResult.Hold) throw new NavigationException("反击后未确认可继续移动的画面");
            return true;
        }

        async Task<LocalMapAnchor> LocateAsync()
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    while (true)
                    {
                        var anchor = await ReadMapAsync();
                        if (!await InterruptedAsync(anchor.World.Frame,anchor.Position.DistanceTo(target))) return anchor;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && fight.Execution.Generation == generation && CanRetryLocation(ex, attempt))
                {
                    Guard();
                    fight.Input.ReleaseAll();
                    fight.Log(ex is NavigationWaitTimeoutException
                        ? "战后地图确认超时，停步核对页面和血条，重新定位一次"
                        : $"战后定位画面已过期，停步重新确认页面和坐标（{attempt}/2）");
                    var world = await BossBattleGate.ReturnToWorldAsync(fight,recognizer,ct);
                    Guard();
                    if (EnemyHealthBars.BossFrameOnly(world)) throw new RespawnedException();
                }
            }
        }

        async Task<LocalMapAnchor> ReadMapAsync()
        {
            Guard();
            fight.Input.ReleaseAll();
            FrameSnapshot fresh;
            do
            {
                fresh = await fight.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),ct)
                    ?? throw new NavigationException("开图前未取得游戏画面");
            } while (await InterruptedAsync(fresh,double.PositiveInfinity));
            var anchor = await session.LocateOnLocalMapAsync(target.MapId, fresh, ct);
            Guard();
            if (anchor.Generation != generation || !target.SameMap(anchor.Position)
                || !double.IsFinite(anchor.Position.DistanceTo(target)))
                throw new NavigationException("地区地图未确认同图角色位置");
            fight.Log($"战后大地图：本人 ({anchor.Position.X:F1}, {anchor.Position.Y:F1})，中心 ({target.X:F1}, {target.Y:F1})，距离 {anchor.Position.DistanceTo(target):F2}");
            return anchor;
        }

        try
        {
            var anchor = await LocateAsync();
            var recovery = new BossStepRecovery();
            int mapSteps=0, totalSteps=0;
            GameKey? blocked = null;
            for (int pass=0; pass<2; pass++)
            {
                if (EnemyHealthBars.BossFrameOnly(anchor.World.Frame)) return CentreResult.BossVisible;
                if (anchor.Position.DistanceTo(target)<=radius) return CentreResult.Arrived;
                var plan = new CentrePlan(target, radius, stepLimitMs, blocked);
                var pose = anchor.World with { Position=anchor.Position,
                    FacingDegrees=anchor.World.FacingDegrees ?? anchor.FacingDegrees };
                while (true)
                {
                    Guard();
                    var (step,result,reason) = plan.Next(pose.Position,pose.FacingDegrees,
                        EnemyHealthBars.BossFrameOnly(pose.Frame),clock.Elapsed);
                    fight.Log($"战后回中心：{reason}");
                    if (result==CentreResult.BossVisible) return result;
                    if (step is not { } move) break;
                    var elapsed = clock.Elapsed;
                    if (elapsed >= expires || totalSteps >= 24) return CentreResult.Hold;
                    var extended = plan.ExtendDeadline(elapsed, expires);
                    if (extended > expires)
                    {
                        expires = extended;
                        deadline.CancelAfter(expires - elapsed);
                        fight.Log($"战后连续靠近，回中心总时限延至 {expires.TotalSeconds:F1} 秒");
                    }
                    totalSteps++;
                    if (!NavigationSession.Fresh(pose.Frame) || !fight.Execution.IsObservationCurrent(pose.Frame))
                        throw new ObservationInvalidatedException();
                    var outcome = await recovery.MoveAsync(fight, pose.Frame, move.Key,
                        TimeSpan.FromMilliseconds(move.Milliseconds), ct);
                    if (outcome == BossStepResult.BossVisible) return CentreResult.BossVisible;
                    if (outcome == BossStepResult.Relocate)
                    {
                        // The actual step duration is unknown. Discard the speed and bearing estimate too.
                        anchor = await LocateAsync();
                        plan = new CentrePlan(target, radius, stepLimitMs);
                        pose = anchor.World with { Position = anchor.Position,
                            FacingDegrees = anchor.World.FacingDegrees ?? anchor.FacingDegrees };
                        continue;
                    }
                    await fight.Execution.DelayAsync(TimeSpan.FromMilliseconds(plan.Closing && plan.MinimapSeconds < 1 ? 180 : 350),ct);
                    try
                    {
                        pose = await session.WaitAsync(o => o.Page==NavigationPage.World && o.Position!=null && !o.HasPendingPosition,
                            "战后步行定位",ct,plan.MinimapSeconds,120,NavigationStability.Position,minimapOnly:true,requestFreshFrame:true,
                            capturedAfter:Stopwatch.GetElapsedTime(0),
                            acceptImmediately:o=>o.Page==NavigationPage.World &&
                                (EnemyHealthBars.BossFrameOnly(o.Frame) || counter?.DuringReturn(o.Frame, Distance(o)) == true));
                        if (await InterruptedAsync(pose.Frame, Distance(pose)))
                        {
                            // 清怪可能改变位置与朝向，保留总步数、开图次数与时限，丢弃旧步长和位置。
                            anchor = await LocateAsync();
                            plan = new CentrePlan(target, radius, stepLimitMs);
                            pose = anchor.World with { Position = anchor.Position,
                                FacingDegrees = anchor.World.FacingDegrees ?? anchor.FacingDegrees };
                            continue;
                        }
                        plan.RecordMinimap(true);
                    }
                    catch (NavigationWaitTimeoutException) when (mapSteps < plan.MapLimit)
                    {
                        Guard();
                        plan.RecordMinimap(false);
                        fight.Log($"小地图失效，停止移动并开大地图复核（{++mapSteps}/{plan.MapLimit}）");
                        anchor=await LocateAsync();
                        if (anchor.Position.DistanceTo(target)<=radius) return CentreResult.Arrived;
                        pose=anchor.World with { Position=anchor.Position,
                            FacingDegrees=anchor.World.FacingDegrees ?? anchor.FacingDegrees };
                    }
                }
                Guard();
                var previous = anchor.Position;
                anchor=await LocateAsync();
                if (pass == 0 && plan.Blocked && previous.DistanceTo(anchor.Position) <= 5 &&
                    anchor.Position.DistanceTo(target) >= 20 && anchor.HasConfirmedHeading)
                {
                    blocked = plan.InitialDirection;
                    fight.Log($"回中心起步受阻，复核位置和朝向后避开原起步方向 {blocked}");
                }
            }
            if (EnemyHealthBars.BossFrameOnly(anchor.World.Frame)) return CentreResult.BossVisible;
            return anchor.Position.DistanceTo(target)<=radius ? CentreResult.Arrived : CentreResult.Hold;
        }
        catch (RespawnedException) { return CentreResult.BossVisible; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && ct.IsCancellationRequested)
        {
            fight.Log("战后回中心超时，已停止移动");
            return CentreResult.Hold;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is NavigationException or InputUnavailableException)
        {
            fight.Log($"战后回中心未确认：{ex.Message}");
            return CentreResult.Hold;
        }
        finally { fight.Input.ReleaseAll(); }
    }
}
