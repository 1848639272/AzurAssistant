using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位（按用户定的时序）：
/// 短按 T 上坐骑 → 空格 → 0.6 秒 → 空格起飞 → 先对准再前进 → 每 6.5 秒 Shift 加速
/// → 接近时减速 → 离目标 ≤10 松开 W → 短按 T 下坐骑。
/// <para>
/// 关键设计：**方向一律以"实际位移方向"为准，不信画面上的朝向箭头**。
/// 上一次就是拿箭头当方向，箭头和实际前进方向差了 180°，结果一起飞就朝反方向跑。
/// 现在每一步都先按一小段 W、量出真实位移方向，再算偏差、再修镜头，所以符号错了也能自己纠回来。
/// </para>
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>短按 T 之后等多久再补空格。</summary>
    private static readonly TimeSpan MountSettle = TimeSpan.FromSeconds(2);
    /// <summary>两次空格之间的间隔（起飞）。</summary>
    private static readonly TimeSpan TakeOffGap = TimeSpan.FromMilliseconds(600);
    /// <summary>多久补按一次 Shift 加速。</summary>
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    /// <summary>离目标多近就不再加速。</summary>
    private const double BoostStopDistance = 30;
    /// <summary>到多近算到了：≤10 就松 W 落地。</summary>
    public const double ArrivalRadius = 10;
    /// <summary>进入这个距离开始减速接近（不再长按 W，改成一小段一小段点按）。</summary>
    private const double BrakeDistance = 70;
    /// <summary>位移方向与目标方位差多少度算对准了。</summary>
    private const double AlignTolerance = 15;
    /// <summary>对准阶段最多试几次。</summary>
    private const int AlignAttempts = 12;
    /// <summary>探测方向用的短步时长。</summary>
    private static readonly TimeSpan ProbeHold = TimeSpan.FromMilliseconds(260);
    /// <summary>连续多久没靠近就算卡住。</summary>
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    /// <summary>卡住时抬升多久。</summary>
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);

    private readonly MountHud _hud = new();
    /// <summary>鼠标灵敏度（度/像素，绝对值）。</summary>
    private double _gain = .07;
    /// <summary>鼠标方向符号：实测正 dx 让朝向角度变大就是 +1，反之 -1。</summary>
    private double _steerSign = 1;

    public async Task FlyToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行走位。");
        context.Log($"飞行走位：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {start.DistanceTo(target):0}");

        await MountAsync(session, mapId, pos: world, token);
        await AlignByMotionAsync(session, mapId, target, token);
        await CruiseAsync(session, mapId, target, token);
        await DismountAsync(session, mapId, token);
    }

    // ───────────────────────── 上坐骑 / 起飞 / 下坐骑 ─────────────────────────

    private async Task MountAsync(NavigationSession session, string mapId, NavigationObservation pos, CancellationToken token)
    {
        var frame = (await session.WorldForInputAsync(pos.Frame, token)).Frame;
        context.Log("短按一次 T 上坐骑（不按住）");
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(MountSettle, token);
        var afterMount = await LocateAsync(session, mapId, token);
        if (!_hud.IsRiding(afterMount.Frame)) context.Log("没确认到骑乘状态，仍然继续按流程起飞");
        session.SetMount(true, _hud.IsFlying(afterMount.Frame));
        if (_hud.IsFlying(afterMount.Frame))
        {
            context.Log("按 T 后已经直接进入飞行状态，跳过两次空格");
            return;
        }
        context.Log("按一次空格起跳");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(afterMount.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TakeOffGap, token);
        context.Log("0.6 秒后再按一次空格起飞");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(afterMount.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.2), token);
        var flying = await LocateAsync(session, mapId, token);
        session.SetMount(true, _hud.IsFlying(flying.Frame));
        context.Log(_hud.IsFlying(flying.Frame) ? "已进入飞行状态" : "没读到飞行状态，仍按飞行方式走");
    }

    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (!_hud.IsRiding(world.Frame))
        {
            context.Log("当前不在骑乘状态，跳过下坐骑");
            session.SetMount(false);
            return;
        }
        context.Log("短按一次 T 下坐骑");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        session.SetMount(false);
    }

    // ───────────────────────── 对准：靠位移判方向 ─────────────────────────

    /// <summary>
    /// 先按一小段 W 量出真实前进方向，再按偏差修镜头，直到"实际前进方向"指向目标。
    /// 不使用画面上的朝向箭头——骑乘飞行时它和真实前进方向可能相差 180°。
    /// </summary>
    private async Task AlignByMotionAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= AlignAttempts; attempt++)
        {
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            var distance = from.DistanceTo(target);
            if (distance <= ArrivalRadius) return;
            var probe = Math.Min(ProbeHold.TotalMilliseconds, Math.Max(120, distance / Math.Max(.02, _gain) * 4));
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before.Frame, token)).Frame,
                GameKey.Forward, TimeSpan.FromMilliseconds(probe), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(160), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            var moved = to.DistanceTo(from);
            if (moved < .6)
            {
                context.Log($"对准第 {attempt} 次：这一小步几乎没动（{moved:F2}），先抬升一下");
                await ClimbAsync(session, mapId, token);
                continue;
            }
            var actual = CameraSteering.Bearing(from, to);
            var wanted = CameraSteering.Bearing(to, target);
            var error = CameraSteering.Difference(wanted, actual);
            context.Log($"对准第 {attempt} 次：实测前进方向 {actual:F1}°，目标方位 {wanted:F1}°，偏差 {error:F1}°");
            if (Math.Abs(error) <= AlignTolerance) return;
            var dx = SteerDx(error);
            if (dx == 0) return;
            var frame = (await session.WorldForInputAsync(after.Frame, token)).Frame;
            await context.Input.MovePointerRelativeAsync(frame, dx, 0, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
            // 用"转之后下一小步"的位移来标定鼠标灵敏度与方向符号。
            var verify0 = await LocateAsync(session, mapId, token);
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(verify0.Frame, token)).Frame,
                GameKey.Forward, ProbeHold, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(160), token);
            var verify1 = await LocateAsync(session, mapId, token);
            if (verify0.Position is { } a && verify1.Position is { } b && a.DistanceTo(b) >= .6)
            {
                var nextActual = CameraSteering.Bearing(a, b);
                MeasureSteering(dx, CameraSteering.Difference(nextActual, actual));
            }
        }
        context.Log("对准尝试次数用完，按当前方向继续（巡航中还会继续修）");
    }

    // ───────────────────────── 巡航 + 减速接近 ─────────────────────────

    private async Task CruiseAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var lastBoost = TimeSpan.Zero;
        var best = double.MaxValue;
        var lastGainAt = clock.Elapsed;
        var climbs = 0;
        var world = await LocateAsync(session, mapId, token);
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        var renewed = frame;
        var braking = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(160), token);
                var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (next is not null && next.Id > renewed.Id && next.SameViewport(renewed))
                {
                    await hold.RefreshAsync(next, token);
                    renewed = next;
                }
                var now = await LocateAsync(session, mapId, token);
                if (now.Position is not { } position)
                {
                    if (clock.Elapsed > TimeSpan.FromMinutes(4)) throw new NavigationException("飞行走位超过 4 分钟仍未到达，已停止。");
                    continue;
                }
                var distance = position.DistanceTo(target);
                if (distance <= ArrivalRadius)
                {
                    context.Log($"已到达目标（剩 {distance:F1}），松开 W 准备落地");
                    return;
                }
                if (distance < best - 1.2)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                }
                if (distance > best + 12 && best < BrakeDistance)
                {
                    context.Log($"已经飞过目标（最近 {best:F1}，现在 {distance:F1}），重新对准再来一次");
                    hold.Dispose();
                    await AlignByMotionAsync(session, mapId, target, token);
                    frame = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
                    hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                    renewed = frame;
                    best = double.MaxValue;
                    lastGainAt = clock.Elapsed;
                    continue;
                }
                // 接近目标：先松开 W，改成一小段一小段点按，避免冲过头。
                if (!braking && distance <= BrakeDistance)
                {
                    braking = true;
                    context.Log($"距目标 {distance:F0}，松开 W 改为减速接近");
                    hold.Dispose();
                    await ApproachAsync(session, mapId, target, token);
                    return;
                }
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
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    climbs++;
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近目标，第 {climbs} 次长按空格 {ClimbHold.TotalSeconds:0} 秒抬升");
                    await ClimbAsync(session, mapId, token);
                    lastGainAt = clock.Elapsed;
                }
                if (clock.Elapsed > TimeSpan.FromMinutes(4))
                    throw new NavigationException("飞行走位超过 4 分钟仍未到达，已停止。");
            }
        }
        finally { try { hold.Dispose(); } catch (InvalidOperationException) { } }
    }

    /// <summary>减速接近：一小段一小段点按 W，每次量完再决定，避免高速冲过目标。</summary>
    private async Task ApproachAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var step = 0; step < 40; step++)
        {
            token.ThrowIfCancellationRequested();
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            var distance = from.DistanceTo(target);
            if (distance <= ArrivalRadius)
            {
                context.Log($"已到达目标（剩 {distance:F1}）");
                return;
            }
            // 方向：先按一小段量出真实前进方向，偏了就修镜头。
            var probe = (int)Math.Clamp(distance * 12, 120, 400);
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before.Frame, token)).Frame,
                GameKey.Forward, TimeSpan.FromMilliseconds(probe), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            var nowDistance = to.DistanceTo(target);
            if (nowDistance <= ArrivalRadius)
            {
                context.Log($"已到达目标（剩 {nowDistance:F1}）");
                return;
            }
            if (to.DistanceTo(from) < .5)
            {
                context.Log("减速接近时没动，抬升一下再试");
                await ClimbAsync(session, mapId, token);
                continue;
            }
            var wanted = CameraSteering.Bearing(to, target);
            var actual = CameraSteering.Bearing(from, to);
            var error = CameraSteering.Difference(wanted, actual);
            if (Math.Abs(error) > AlignTolerance)
            {
                var dx = SteerDx(error);
                if (dx != 0)
                {
                    context.Log($"减速接近：偏差 {error:F1}°，鼠标 dx={dx}");
                    await context.Input.MovePointerRelativeAsync((await session.WorldForInputAsync(after.Frame, token)).Frame, dx, 0, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                }
            }
        }
        context.Log("减速接近步数用完，按当前状态结束");
    }

    /// <summary>长按空格 1 秒抬升。</summary>
    private async Task ClimbAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        try
        {
            var world = await LocateAsync(session, mapId, token);
            using var lift = await context.Input.BeginKeyHoldAsync(
                (await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Jump, token);
            var clock = Stopwatch.StartNew();
            var last = world.Frame;
            while (clock.Elapsed < ClimbHold)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
                var sample = await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp, token);
                if (sample is null || sample.Id <= last.Id || !sample.SameViewport(last)) continue;
                await lift.RefreshAsync(sample, token);
                last = sample;
            }
        }
        catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException)
        {
            context.Log("抬升时输入失效：" + ex.Message);
        }
    }

    // ───────────────────────── 小工具 ─────────────────────────

    private int SteerDx(double errorDegrees) =>
        Math.Clamp((int)Math.Round(errorDegrees / Math.Max(.02, _gain) * .7 * _steerSign), -240, 240);

    /// <summary>按实测转向结果修正灵敏度与方向符号。</summary>
    private void MeasureSteering(int dx, double turned)
    {
        if (dx == 0 || Math.Abs(turned) < 2) return;
        var measured = turned / dx;
        if (Math.Abs(measured) is < .01 or > .6) return;
        _gain = _gain * .5 + Math.Abs(measured) * .5;
        _steerSign = Math.Sign(measured);
        context.Log($"镜头标定更新：灵敏度 {_gain:F3}°/px，鼠标方向 {(_steerSign > 0 ? "正值增大角度" : "正值减小角度")}");
    }

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            "飞行中定位", token, 3, 0, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
}
