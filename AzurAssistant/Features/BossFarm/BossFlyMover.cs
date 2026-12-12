using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位（按用户定的时序实现，不再用地面那套速度/受阻启发式）：
/// <list type="number">
/// <item>按 T（2 秒）上坐骑 → 按一次空格 → 0.6 秒后再按一次空格起飞；</item>
/// <item>先只对准方向（这一步转镜头、不推进），对准了再按 W 前进；</item>
/// <item>前进期间每 6.5 秒补按一次 Shift 加速，离目标 30 以内就不再加速；</item>
/// <item>卡住不动 → 长按空格 1 秒抬升再走，仍不动就再抬一次；</item>
/// <item>到达后松开 W，再按一次 T 下坐骑。</item>
/// </list>
/// 方向修正一律用鼠标，且只在"对准阶段"或"偏得不多"时进行，全程不为了转向松开 W。
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>按 T 之后等多久上坐骑。</summary>
    private static readonly TimeSpan MountHold = TimeSpan.FromSeconds(2);
    /// <summary>两次空格之间的间隔（起飞）。</summary>
    private static readonly TimeSpan TakeOffGap = TimeSpan.FromMilliseconds(600);
    /// <summary>多久补按一次 Shift 加速。</summary>
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    /// <summary>离目标多近就不再加速。</summary>
    private const double BoostStopDistance = 30;
    /// <summary>算"对准了"的角度容差。</summary>
    private const double AlignTolerance = 8;
    /// <summary>对准阶段最多转几次。</summary>
    private const int AlignAttempts = 14;
    /// <summary>到多近算到了。</summary>
    public const double ArrivalRadius = 25;
    /// <summary>连续多久没靠近就算卡住。</summary>
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    /// <summary>卡住时抬升多久。</summary>
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);
    /// <summary>鼠标灵敏度（度/像素）的初值，之后按实测自动修正。</summary>
    private double _gain = .07;

    private readonly MountHud _hud = new();

    public async Task FlyToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行走位。");
        context.Log($"飞行走位：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {start.DistanceTo(target):0}");

        await MountAsync(session, world, token);
        world = await LocateAsync(session, mapId, token);
        // 先对准方向：这一步只转镜头，不推进。
        await AlignAsync(session, world, target, token);
        await FlyForwardAsync(session, mapId, target, token);
        await DismountAsync(session, token);
    }

    /// <summary>上飞行坐骑：按住 T 两秒，之后两次空格起飞。</summary>
    private async Task MountAsync(NavigationSession session, NavigationObservation world, CancellationToken token)
    {
        if (_hud.IsRiding(world.Frame) && _hud.IsFlying(world.Frame))
        {
            context.Log("已经是飞行坐骑状态，跳过上坐骑");
            session.SetMount(true, true);
            return;
        }
        if (_hud.IsRiding(world.Frame))
        {
            context.Log("已经在骑乘（非飞行），先下坐骑再重新上飞行坐骑");
            await DismountAsync(session, token);
            world = await LocateAsync(session, world.Position?.MapId ?? recognizer.Layout.MapId, token);
        }
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        context.Log($"按 T 上坐骑：按住 {MountHold.TotalSeconds:0} 秒");
        using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Mount, token))
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < MountHold)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                frame = await RenewAsync(hold, frame, token);
            }
        }
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1), token);
        var afterMount = await LocateAsync(session, world.Position?.MapId ?? recognizer.Layout.MapId, token);
        if (!_hud.IsRiding(afterMount.Frame)) context.Log("没确认到骑乘状态（可能坐骑轮盘还在），继续按流程起飞");
        else session.SetMount(true, _hud.IsFlying(afterMount.Frame));
        // 起飞：一次空格，0.6 秒后再一次。
        var liftFrame = (await session.WorldForInputAsync(afterMount.Frame, token)).Frame;
        context.Log("按一次空格起跳");
        await context.Input.PressKeyAsync(liftFrame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TakeOffGap, token);
        var second = (await session.WorldForInputAsync(afterMount.Frame, token)).Frame;
        context.Log("0.6 秒后再按一次空格起飞");
        await context.Input.PressKeyAsync(second, GameKey.Jump, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.2), token);
        var flying = await LocateAsync(session, world.Position?.MapId ?? recognizer.Layout.MapId, token);
        session.SetMount(true, _hud.IsFlying(flying.Frame));
        context.Log(_hud.IsFlying(flying.Frame) ? "已进入飞行状态" : "没读到飞行状态，仍然按飞行方式走（按 W 前进 + Shift 加速）");
    }

    /// <summary>对准阶段：只转镜头，直到朝向箭头指向目标。</summary>
    private async Task AlignAsync(NavigationSession session, NavigationObservation world, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= AlignAttempts; attempt++)
        {
            if (world.Position is not { } position) throw new NavigationException("飞行对准时位置无效。");
            if (world.FacingDegrees is not { } facing)
            {
                context.Log("还没读到朝向箭头，等一下再对准");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
                world = await LocateAsync(session, target.MapId, token);
                continue;
            }
            var desired = CameraSteering.Bearing(position, target);
            var error = CameraSteering.Difference(desired, CameraSteering.Difference(facing - 90, 0));
            if (Math.Abs(error) <= AlignTolerance)
            {
                context.Log($"已对准目标方向（剩余偏差 {error:F1}°）");
                return;
            }
            var before = CameraSteering.Difference(facing - 90, 0);
            var dx = Math.Clamp((int)Math.Round(error / Math.Max(.02, _gain)), -240, 240);
            if (dx == 0) dx = Math.Sign(error) * 24;
            context.Log($"对准第 {attempt} 次：偏差 {error:F1}°，鼠标 dx={dx}");
            var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
            await context.Input.MovePointerRelativeAsync(frame, dx, 0, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token);
            world = await LocateAsync(session, target.MapId, token);
            if (world.FacingDegrees is { } after)
            {
                var turned = CameraSteering.Difference(CameraSteering.Difference(after - 90, 0), before);
                MeasureGain(dx, turned);
            }
        }
        context.Log("对准尝试次数用完，按当前方向先飞一段再修");
    }

    /// <summary>前进：按住 W，每 6.5 秒补按一次 Shift，偏了就小幅修，卡住就抬升。</summary>
    private async Task FlyForwardAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        var clock = Stopwatch.StartNew();
        var lastBoost = TimeSpan.Zero;
        var bestVerified = world.Position is { } p0 ? p0.DistanceTo(target) : double.MaxValue;
        var lastGainAt = clock.Elapsed;
        var climbs = 0;
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        var renewed = frame;
        async Task<FrameSnapshot> RenewAsync2(FrameSnapshot sample, CancellationToken ct)
        {
            if (sample.Id == renewed.Id) return renewed;
            await hold.RefreshAsync(sample, ct);
            renewed = sample;
            return renewed;
        }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
                var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (next is not null && next.Id > renewed.Id && next.SameViewport(renewed))
                    await RenewAsync2(next, token);
                world = await LocateAsync(session, mapId, token);
                if (world.Position is not { } position) continue;
                var distance = position.DistanceTo(target);
                if (distance <= ArrivalRadius)
                {
                    context.Log($"飞到目标附近（剩 {distance:F1}），松开 W 准备落地");
                    return;
                }
                if (distance < bestVerified - 1.2)
                {
                    bestVerified = distance;
                    lastGainAt = clock.Elapsed;
                }
                // 方向：偏得多就停下来对准一次，偏得少就边走边小幅修。
                if (world.FacingDegrees is { } facing)
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target),
                        CameraSteering.Difference(facing - 90, 0));
                    if (Math.Abs(error) > 45)
                    {
                        context.Log($"飞行方向偏了 {error:F1}°，先对准再继续");
                        hold.Dispose();
                        await AlignAsync(session, world, target, token);
                        world = await LocateAsync(session, mapId, token);
                        frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
                        hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                        renewed = frame;
                        continue;
                    }
                    if (Math.Abs(error) > AlignTolerance && clock.Elapsed - lastBoost > TimeSpan.FromMilliseconds(400))
                    {
                        var before = CameraSteering.Difference(facing - 90, 0);
                        var dx = Math.Clamp((int)Math.Round(error / Math.Max(.02, _gain) * .6), -120, 120);
                        if (dx != 0)
                        {
                            try
                            {
                                await context.Input.MovePointerRelativeAsync(renewed, dx, 0, token);
                                context.Log($"飞行中小幅修方向：鼠标 dx={dx}（偏差 {error:F1}°）");
                                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                                var after = await LocateAsync(session, mapId, token);
                                if (after.FacingDegrees is { } now)
                                    MeasureGain(dx, CameraSteering.Difference(CameraSteering.Difference(now - 90, 0), before));
                            }
                            catch (ObservationInvalidatedException) { }
                        }
                    }
                }
                // Shift 加速：离目标 30 以内不再加速。
                if (distance > BoostStopDistance && clock.Elapsed - lastBoost >= BoostInterval)
                {
                    lastBoost = clock.Elapsed;
                    try
                    {
                        await hold.TapAsync(renewed, GameKey.Sprint, token);
                        context.Log($"按一次 Shift 加速（距目标 {distance:F0}）");
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException)
                    {
                        context.Log("这次 Shift 没按下去：" + ex.Message);
                    }
                }
                // 卡住：连续 3 秒没靠近 → 长按空格 1 秒抬升。
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    climbs++;
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近目标，第 {climbs} 次长按空格 {ClimbHold.TotalSeconds:0} 秒抬升");
                    try
                    {
                        using var lift = await context.Input.BeginKeyHoldAsync(renewed, GameKey.Jump, token);
                        var until = clock.Elapsed + ClimbHold;
                        while (clock.Elapsed < until)
                        {
                            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(100), token);
                            var sample = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                            if (sample is not null && sample.Id > renewed.Id && sample.SameViewport(renewed)) await lift.RefreshAsync(sample, token);
                        }
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException)
                    {
                        context.Log("抬升时输入失效：" + ex.Message);
                    }
                    lastGainAt = clock.Elapsed;
                    if (climbs % 4 == 0)
                        context.Log($"已经抬升 {climbs} 次仍然没有靠近，改用直接对准一次再试");
                }
                if (clock.Elapsed > TimeSpan.FromMinutes(4))
                    throw new NavigationException("飞行走位超过 4 分钟仍未到达，已停止。");
            }
        }
        finally { try { hold.Dispose(); } catch (InvalidOperationException) { } }
    }

    /// <summary>下坐骑：按一次 T。</summary>
    private async Task DismountAsync(NavigationSession session, CancellationToken token)
    {
        var world = await LocateAsync(session, recognizer.Layout.MapId, token);
        if (!_hud.IsRiding(world.Frame))
        {
            context.Log("当前不在骑乘状态，跳过下坐骑");
            session.SetMount(false);
            return;
        }
        context.Log("按一次 T 下坐骑");
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        session.SetMount(false);
    }

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            "飞行中定位", token, 3, 0, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);

    private async Task<FrameSnapshot> RenewAsync(IContinuousKeyHold hold, FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        await hold.RefreshAsync(next, token);
        return next;
    }

    /// <summary>按实测结果修正鼠标灵敏度（度/像素）。</summary>
    private void MeasureGain(int dx, double turned)
    {
        if (dx == 0 || Math.Abs(turned) < 1.5) return;
        var measured = Math.Abs(turned / dx);
        if (measured is < .01 or > .6) return;
        _gain = _gain * .5 + measured * .5;
    }
}
