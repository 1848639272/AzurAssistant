using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位：短按 T 上坐骑 → 空格 → 0.6 秒 → 空格起飞 → 对准 → 直飞（每 6.5 秒 Shift）
/// → 接近目标时减速 → 到达后短按 T 下坐骑。
/// <para>
/// 所有"猜"的部分都去掉了，改成吃 <see cref="BossWalkProfile"/> 的实测常量：
/// 鼠标灵敏度与符号、箭头与运动方向的偏移、飞行速度换算出的减速距离和到达半径。
/// 方向判定以**实测位移**为准（按一小段 W，用两次坐标差算方向），不依赖小地图箭头——
/// 飞行时箭头和真实前进方向可能差 180°，之前反向飞就是栽在这。
/// </para>
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer, BossWalkProfile? profile = null)
{
    private static readonly TimeSpan MountSettle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TakeOffGap = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    private const double BoostStopDistance = 30;
    private const double AlignTolerance = 15;
    private const int AlignAttempts = 10;
    private static readonly TimeSpan ProbeHold = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);

    private readonly BossWalkProfile _profile = profile ?? BossWalkProfile.Load();
    private readonly MountHud _hud = new();

    public BossWalkProfile Profile => _profile;

    public async Task FlyToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行走位。");
        var total = start.DistanceTo(target);
        context.Log($"飞行走位：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {total:0}");
        if (!_profile.IsCalibrated)
            context.Log("提示：还没做过走位标定，用的是默认常量（建议先在卡片上点一次「走位标定」）");

        await MountAndTakeOffAsync(session, mapId, token);
        await AlignAsync(session, mapId, target, token);
        await CruiseAsync(session, mapId, target, token);
        await DismountAsync(session, mapId, token);
    }

    // ───────────────────────── 供标定任务单独调用的四段 ─────────────────────────

    /// <summary>短按 T 上坐骑，返回是否确认到骑乘。</summary>
    public async Task<bool> MountForCalibrationAsync(NavigationSession session, string mapId, CancellationToken token) =>
        await MountAsync(session, mapId, token);

    /// <summary>两次空格起飞，返回是否确认到飞行。</summary>
    public async Task<bool> TakeOffForCalibrationAsync(NavigationSession session, string mapId, CancellationToken token) =>
        await TakeOffAsync(session, mapId, token);

    /// <summary>按一次 Shift，返回是否能按下去（能否确认加速效果无法在短时间内判定）。</summary>
    public async Task<bool> BoostForCalibrationAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        try
        {
            var world = await LocateAsync(session, mapId, token);
            var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
            await context.Input.PressKeyAsync(frame, GameKey.Sprint, token);
            context.Log("标定：已发送一次 Shift 加速");
            return true;
        }
        catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException or InvalidOperationException)
        {
            context.Log("标定：Shift 没发出去：" + ex.Message);
            return false;
        }
    }

    public Task DismountForCalibrationAsync(NavigationSession session, string mapId, CancellationToken token) =>
        DismountAsync(session, mapId, token);

    // ───────────────────────── 上坐骑 / 起飞 / 下坐骑 ─────────────────────────

    private async Task MountAndTakeOffAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        if (!await MountAsync(session, mapId, token)) context.Log("没确认到骑乘状态，仍按飞行方式继续");
        if (!await TakeOffAsync(session, mapId, token)) context.Log("没读到飞行状态，仍按飞行方式继续");
    }

    private async Task<bool> MountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (_hud.IsRiding(world.Frame))
        {
            context.Log("已经在骑乘状态，跳过上坐骑");
            session.SetMount(true, _hud.IsFlying(world.Frame));
            return _hud.IsFlying(world.Frame);
        }
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        context.Log("短按一次 T 上坐骑");
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(MountSettle, token);
        var afterMount = await LocateAsync(session, mapId, token);
        var riding = _hud.IsRiding(afterMount.Frame);
        session.SetMount(true, _hud.IsFlying(afterMount.Frame));
        context.Log(riding ? "已确认骑乘状态" : "没确认到骑乘状态");
        return riding;
    }

    private async Task<bool> TakeOffAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (_hud.IsFlying(world.Frame))
        {
            context.Log("已经是飞行状态，跳过两次空格");
            session.SetMount(true, true);
            return true;
        }
        context.Log("按一次空格起跳");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TakeOffGap, token);
        context.Log("0.6 秒后再按一次空格起飞");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(1.2), token);
        var flying = await LocateAsync(session, mapId, token);
        var isFlying = _hud.IsFlying(flying.Frame);
        session.SetMount(true, isFlying);
        context.Log(isFlying ? "已进入飞行状态" : "没读到飞行状态（继续按飞行方式走，按 W 前进）");
        return isFlying;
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

    // ───────────────────────── 对准（按实测位移） ─────────────────────────

    private async Task AlignAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= AlignAttempts; attempt++)
        {
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            if (from.DistanceTo(target) <= _profile.ArrivalRadius) return;
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before.Frame, token)).Frame,
                GameKey.Forward, ProbeHold, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            if (from.DistanceTo(to) < .6)
            {
                context.Log($"对准第 {attempt} 次：这一小步几乎没动，抬升一下");
                await ClimbAsync(session, mapId, token);
                continue;
            }
            var actual = CameraSteering.Bearing(from, to);
            var error = CameraSteering.Difference(CameraSteering.Bearing(to, target), actual);
            context.Log($"对准第 {attempt} 次：实测前进方向 {actual:F1}°，目标方位 {CameraSteering.Bearing(to, target):F1}°，偏差 {error:F1}°");
            if (Math.Abs(error) <= AlignTolerance) return;
            var dx = _profile.SteerDelta(error);
            if (dx == 0) return;
            await context.Input.MovePointerRelativeAsync((await session.WorldForInputAsync(after.Frame, token)).Frame, dx, 0, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(220), token);
        }
        context.Log("对准次数用完，先按当前方向飞，巡航中继续修");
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
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (next is not null && next.Id > renewed.Id && next.SameViewport(renewed))
                {
                    await hold.RefreshAsync(next, token);
                    renewed = next;
                }
                var now = await LocateAsync(session, mapId, token);
                if (now.Position is not { } position)
                {
                    if (clock.Elapsed > TimeSpan.FromMinutes(4)) throw new NavigationException("飞行超过 4 分钟没到达，已停止。");
                    continue;
                }
                var distance = position.DistanceTo(target);
                if (distance <= _profile.ArrivalRadius)
                {
                    context.Log($"已到达目标（剩 {distance:F1}），松开 W 落地");
                    return;
                }
                if (distance < best - 1.2)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                }
                // 飞过去了（先近后远）：重新对准再来一次。
                if (distance > best + 12 && best < _profile.BrakeDistance)
                {
                    context.Log($"已经飞过目标（最近 {best:F1}，现在 {distance:F1}），重新对准再来");
                    hold.Dispose();
                    await AlignAsync(session, mapId, target, token);
                    frame = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
                    hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                    renewed = frame;
                    best = double.MaxValue;
                    lastGainAt = clock.Elapsed;
                    continue;
                }
                if (distance <= _profile.BrakeDistance)
                {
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
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近，第 {climbs} 次长按空格 {ClimbHold.TotalSeconds:0} 秒抬升");
                    await ClimbAsync(session, mapId, token);
                    lastGainAt = clock.Elapsed;
                }
                if (clock.Elapsed > TimeSpan.FromMinutes(4))
                    throw new NavigationException("飞行超过 4 分钟没到达，已停止。");
            }
        }
        finally { try { hold.Dispose(); } catch (InvalidOperationException) { } }
    }

    /// <summary>减速接近：一小段一小段点按 W，每次量完再决定，避免冲过头。</summary>
    private async Task ApproachAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var step = 0; step < 40; step++)
        {
            token.ThrowIfCancellationRequested();
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            var distance = from.DistanceTo(target);
            if (distance <= _profile.ArrivalRadius)
            {
                context.Log($"已到达目标（剩 {distance:F1}）");
                return;
            }
            var probe = (int)Math.Clamp(distance * 10, 120, 400);
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before.Frame, token)).Frame,
                GameKey.Forward, TimeSpan.FromMilliseconds(probe), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            if (to.DistanceTo(target) <= _profile.ArrivalRadius)
            {
                context.Log($"已到达目标（剩 {to.DistanceTo(target):F1}）");
                return;
            }
            if (to.DistanceTo(from) < .5)
            {
                context.Log("减速接近时没动，抬升一下再试");
                await ClimbAsync(session, mapId, token);
                continue;
            }
            var error = CameraSteering.Difference(CameraSteering.Bearing(to, target), CameraSteering.Bearing(from, to));
            if (Math.Abs(error) > AlignTolerance)
            {
                var dx = _profile.SteerDelta(error);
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

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            "飞行中定位", token, 3, 0, NavigationStability.Position, minimapOnly: true, requestFreshFrame: true);
}
