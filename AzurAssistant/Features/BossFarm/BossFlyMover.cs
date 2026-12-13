using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位，按用户给的时序：
/// <list type="number">
/// <item>短按 T → <b>2.5 秒</b> → 空格 → <b>0.4 秒</b> → 空格 → <b>长按空格 3 秒</b>（爬升）；</item>
/// <item><b>一定要先对准</b>：转视角 + 飞一小步，用**两次坐标差算出的真实前进方向**和目标方位比，
///       差多少转多少，反复直到偏差 ≤8°。**不以小地图箭头为准**——悬停时转镜头角色不转身，
///       箭头数值不变，用它当基准会永远收敛不了（这就是之前"怎么都对不准"的根因）；</item>
/// <item>对准后按住 W 前进，**每 6.5 秒补按一次 Shift**（离目标 30 以内不按）；
///       途中仍用实测位移方向做小幅修正；</item>
/// <item>连续 3 秒没靠近 → 长按空格 1 秒抬升，继续；</item>
/// <item>距目标 ≤10 → 松开 W → 短按 T 降落。</item>
/// </list>
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>离目标多近算到了。</summary>
    public const double ArrivalRadius = 10;
    /// <summary>离目标多近不再按 Shift。</summary>
    public const double BoostStopDistance = 30;
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 8;
    /// <summary>鼠标灵敏度（度/像素）：实测约 480 像素 ≈ 44°，对准循环会自己纠正。</summary>
    private double _gain = .09;

    private static readonly TimeSpan MountSettle = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SpaceGap = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ClimbAfterTakeOff = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProbeStep = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    private static readonly TimeSpan BoostHold = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    private const int SmoothPacket = 80;
    private static readonly TimeSpan SmoothGap = TimeSpan.FromMilliseconds(25);

    private readonly MountHud _hud = new();

    public async Task FlyRouteAsync(string mapId, IReadOnlyList<MapPosition> targets, CancellationToken token)
    {
        if (targets.Count == 0) return;
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行。");
        context.Log(targets.Count > 1
            ? $"飞行开始（{targets.Count} 站，含 {targets.Count - 1} 个中转点）：从 ({start.X:0}, {start.Y:0}) 到 ({targets[^1].X:0}, {targets[^1].Y:0})，直线 {start.DistanceTo(targets[^1]):0}"
            : $"飞行开始：从 ({start.X:0}, {start.Y:0}) 到 ({targets[0].X:0}, {targets[0].Y:0})，直线 {start.DistanceTo(targets[0]):0}");

        await MountAndTakeOffAsync(session, mapId, token);
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            if (targets.Count > 1)
                context.Log(index == targets.Count - 1
                    ? "飞向最后一段：Boss 所在位置"
                    : $"飞向第 {index + 1}/{targets.Count} 站中转点 ({target.X:0}, {target.Y:0})");
            await AlignByMotionAsync(session, mapId, target, token);
            await CruiseAsync(session, mapId, target, token);
        }
        await DismountAsync(session, mapId, token);
    }

    // ───────────── 起飞：短按 T → 2.5s → 空格 → 0.4s → 空格 → 长按空格 3s ─────────────

    private async Task MountAndTakeOffAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (_hud.IsRiding(world.Frame))
        {
            context.Log("已经在骑乘状态，跳过上坐骑");
            session.SetMount(true, _hud.IsFlying(world.Frame));
        }
        else
        {
            context.Log("短按一次 T 上坐骑");
            await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
            await context.Execution.DelayAsync(MountSettle, token);
            var after = await LocateAsync(session, mapId, token);
            session.SetMount(_hud.IsRiding(after.Frame), _hud.IsFlying(after.Frame));
            context.Log(_hud.IsRiding(after.Frame) ? "已确认骑乘状态" : "没确认到骑乘状态，仍然继续起飞流程");
        }
        var now = await LocateAsync(session, mapId, token);
        if (_hud.IsFlying(now.Frame))
        {
            context.Log("已经是飞行状态，跳过起飞按键");
            return;
        }
        context.Log("按一次空格");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(now.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(SpaceGap, token);
        context.Log("0.4 秒后再按一次空格");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(now.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(600), token);
        // 两次空格之后可能已经在飞了；已经在飞就别再长按空格，否则会把飞行状态切掉（"飞起来又落下来"就是这么来的）。
        var check = await LocateAsync(session, mapId, token);
        if (_hud.IsFlying(check.Frame))
        {
            context.Log("两次空格后已进入飞行状态");
            session.SetMount(true, true);
            return;
        }
        context.Log("还没起飞：长按空格 3 秒爬升");
        await HoldKeyAsync(session, mapId, GameKey.Jump, ClimbAfterTakeOff, token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), token);
        var flying = await LocateAsync(session, mapId, token);
        session.SetMount(true, _hud.IsFlying(flying.Frame));
        context.Log(_hud.IsFlying(flying.Frame) ? "已进入飞行状态" : "没读到飞行状态，仍按飞行方式走");
    }

    // ───────────── 对准：以实测位移方向为准（关键） ─────────────

    private async Task AlignByMotionAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            if (from.DistanceTo(target) <= ArrivalRadius) return;

            // 按住 W 飞 1.2 秒再量：这样位移有几十像素，方向才不是噪声。
            await HoldKeyAsync(session, mapId, GameKey.Forward, ProbeStep, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            var moved = from.DistanceTo(to);
            if (moved < 3)
            {
                context.Log($"对准第 {attempt} 次：飞了 1.2 秒只移动 {moved:F1} 像素（可能被地形挡住），长按空格 1 秒抬升");
                await HoldKeyAsync(session, mapId, GameKey.Jump, ClimbHold, token);
                continue;
            }
            var actualHeading = CameraSteering.Bearing(from, to);
            var wanted = CameraSteering.Bearing(to, target);
            var error = CameraSteering.Difference(wanted, actualHeading);
            context.Log($"对准第 {attempt} 次：位移 {moved:F1}px，实测前进方向 {actualHeading:F0}°，目标方位 {wanted:F0}°，偏差 {error:F0}°");
            if (Math.Abs(error) <= AlignTolerance)
            {
                context.Log($"已对准（偏差 {error:F0}° ≤ {AlignTolerance:F0}°），开始直线飞行");
                return;
            }
            var dx = Math.Clamp((int)Math.Round(error / _gain), -240 * 4, 240 * 4);
            context.Log($"  转视角：鼠标 {dx} 像素");
            await RotateAsync(session, after.Frame, dx, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
        }
        throw new NavigationException("对准 10 次仍未把前进方向修到目标方位，放弃这个点位（不带着错误方向乱飞）。");
    }

    // ───────────── 前进：按住 W + 每 6.5 秒 Shift + 卡住抬升 ─────────────

    private async Task CruiseAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var world = await LocateAsync(session, mapId, token);
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        var renewed = frame;
        async Task RenewAsync()
        {
            var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
            if (next is null || next.Id <= renewed.Id || !renewed.SameViewport(next)) return;
            await hold.RefreshAsync(next, token);
            renewed = next;
        }
        var position = world.Position ?? target;
        var motionHeading = double.NaN;
        var best = position.DistanceTo(target);
        var lastBoost = TimeSpan.Zero;
        var lastGainAt = clock.Elapsed;
        var climbs = 0;
        var lastCorrection = TimeSpan.Zero;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeSpan.FromMinutes(5))
                    throw new NavigationException($"飞行 5 分钟仍未到达（剩 {best:F0}），已停止。");
                await RenewAsync();
                var now = await LocateAsync(session, mapId, token, quiet: true);
                await RenewAsync();
                if (now.Position is not { } moved) continue;
                var travelled = position.DistanceTo(moved);
                var distance = moved.DistanceTo(target);
                if (travelled >= 1.2) motionHeading = CameraSteering.Bearing(position, moved);
                position = moved;
                if (distance <= ArrivalRadius)
                {
                    context.Log($"到达目标（剩 {distance:F1}），松开 W");
                    return;
                }
                if (distance < best - 1.5)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                    climbs = 0;
                }
                // 每 6.5 秒补按一次 Shift；离目标 30 以内不按。
                if (distance > BoostStopDistance && clock.Elapsed - lastBoost >= BoostInterval)
                {
                    lastBoost = clock.Elapsed;
                    try
                    {
                        await hold.TapAsync(renewed, GameKey.Sprint, token, BoostHold);
                        context.Log($"按一次 Shift 加速（距目标 {distance:F0}）");
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                    {
                        context.Log("这次 Shift 没按下去：" + ex.Message);
                    }
                }
                // 途中偏了：还是用实测位移方向算偏差，小幅修。
                if (!double.IsNaN(motionHeading) && clock.Elapsed - lastCorrection >= TimeSpan.FromSeconds(1))
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target), motionHeading);
                    if (Math.Abs(error) > 15)
                    {
                        lastCorrection = clock.Elapsed;
                        var dx = Math.Clamp((int)Math.Round(error / _gain * .6), -120, 120);
                        context.Log($"飞行中修正方向：偏差 {error:F0}°，鼠标 {dx} 像素（W 保持按住）");
                        try { await RotateAsync(session, renewed, dx, token); }
                        catch (ObservationInvalidatedException) { }
                        motionHeading = double.NaN;
                    }
                }
                // 连续 3 秒没靠近：长按空格 1 秒抬升。
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    climbs++;
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近（剩 {distance:F0}），长按空格 {ClimbHold.TotalSeconds:0} 秒抬升（第 {climbs} 次）");
                    try { await hold.TapAsync(renewed, GameKey.Jump, token, ClimbHold); }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                    {
                        context.Log("抬升没按出去：" + ex.Message);
                    }
                    lastGainAt = clock.Elapsed;
                }
            }
        }
        finally
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        }
    }

    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token);
        if (!_hud.IsRiding(world.Frame))
        {
            context.Log("当前不在骑乘状态，跳过降落");
            session.SetMount(false);
            return;
        }
        context.Log("短按一次 T 降落");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        session.SetMount(false);
    }

    // ───────────── 小工具 ─────────────

    /// <summary>按住某个键一段时间（前后续期，避开 800ms 无新帧的限制）。</summary>
    private async Task HoldKeyAsync(NavigationSession session, string mapId, GameKey key, TimeSpan duration, CancellationToken token)
    {
        var world = await LocateAsync(session, mapId, token, quiet: true);
        using var hold = await context.Input.BeginKeyHoldAsync(
            (await session.WorldForInputAsync(world.Frame, token)).Frame, key, token);
        var clock = Stopwatch.StartNew();
        var last = world.Frame;
        while (clock.Elapsed < duration)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(80), token);
            var sample = await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp, token);
            if (sample is null || sample.Id <= last.Id || !last.SameViewport(sample)) continue;
            await hold.RefreshAsync(sample, token);
            last = sample;
        }
    }

    private async Task RotateAsync(NavigationSession session, FrameSnapshot basis, int dx, CancellationToken token)
    {
        if (dx == 0) return;
        var frame = (await session.WorldForInputAsync(basis, token)).Frame;
        var sent = 0;
        while (sent != dx)
        {
            var packet = Math.Clamp(dx - sent, -SmoothPacket, SmoothPacket);
            try { await context.Input.MovePointerRelativeAsync(frame, packet, 0, token); }
            catch (ObservationInvalidatedException) { break; }
            sent += packet;
            await context.Execution.DelayAsync(SmoothGap, token);
        }
    }

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token, bool quiet = false) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            quiet ? "飞行中定位" : "飞行前定位", token, 3, 0, NavigationStability.Position,
            minimapOnly: true, requestFreshFrame: true);
}
