using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位，**完全按用户给的时序**：
/// <list type="number">
/// <item>短按 T 上坐骑 → 等 2 秒 → 按一次空格 → 0.6 秒后再按一次空格（起飞）；</item>
/// <item>随后**优先修正方向**：只转镜头、不前进，直到朝向箭头对准目标方位；</item>
/// <item>对准后朝目标坐标移动，**每 6.5 秒补按一次 Shift**（离目标 30 以内不再按）；</item>
/// <item>遇到阻碍不动了：长按空格 1 秒抬升再继续，还不动就再抬 1 秒；</item>
/// <item>离目标 ≤10 时松开 W，短按一次 T 降落。</item>
/// </list>
/// 全程按住 W 不松，鼠标只用来转视角。
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>离目标多近算到了（用户指定：≤10 就松 W 降落）。</summary>
    public const double ArrivalRadius = 10;
    /// <summary>离目标多近开始不按 Shift。</summary>
    public const double BoostStopDistance = 30;
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 8;
    /// <summary>鼠标灵敏度（度/像素）：实测约 480 像素 ≈ 44°。</summary>
    private double _gain = .09;

    private static readonly TimeSpan MountSettle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TakeOffGap = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    private static readonly TimeSpan BoostHold = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    private const int SmoothPacket = 80;
    private static readonly TimeSpan SmoothGap = TimeSpan.FromMilliseconds(25);

    private readonly MountHud _hud = new();

    /// <summary>按顺序飞过一串点位（中转点 → Boss），全程骑乘，最后统一降落。</summary>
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
            await AlignAsync(session, mapId, target, token);
            await CruiseAsync(session, mapId, target, token);
        }
        await DismountAsync(session, mapId, token);
    }

    // ───────────── 上坐骑：短按 T → 2 秒 → 空格 → 0.6 秒 → 空格 ─────────────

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
            context.Log("已经是飞行状态，跳过两次空格");
            return;
        }
        context.Log("按一次空格");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(now.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TakeOffGap, token);
        context.Log("0.6 秒后再按一次空格起飞");
        await context.Input.PressKeyAsync((await session.WorldForInputAsync(now.Frame, token)).Frame, GameKey.Jump, token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1200), token);
        var flying = await LocateAsync(session, mapId, token);
        session.SetMount(true, _hud.IsFlying(flying.Frame));
        context.Log(_hud.IsFlying(flying.Frame) ? "已进入飞行状态" : "没读到飞行状态，仍按飞行方式走");
    }

    // ───────────── 先修正方向：只转镜头，不前进 ─────────────

    private async Task AlignAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= 12; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var world = await LocateAsync(session, mapId, token);
            if (world.Position is not { } position) continue;
            if (position.DistanceTo(target) <= ArrivalRadius) return;
            var wanted = CameraSteering.Bearing(position, target);
            if (world.FacingDegrees is not { } arrow)
            {
                context.Log($"对准第 {attempt} 次：读不到朝向箭头，稍等再试");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
                continue;
            }
            var heading = CameraSteering.Difference(arrow - 90, 0);
            var error = CameraSteering.Difference(wanted, heading);
            if (Math.Abs(error) <= AlignTolerance)
            {
                context.Log($"已对准：朝向 {heading:F0}°，目标方位 {wanted:F0}°");
                return;
            }
            var dx = Math.Clamp((int)Math.Round(error / _gain), -240, 240);
            context.Log($"对准第 {attempt} 次：朝向 {heading:F0}°，目标 {wanted:F0}°，偏差 {error:F0}°，鼠标 {dx} 像素");
            await RotateAsync(session, world.Frame, dx, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
        }
        context.Log("对准次数用完，按当前朝向先飞，途中继续修");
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
        var best = world.Position is { } startPosition ? startPosition.DistanceTo(target) : double.MaxValue;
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
                if (now.Position is not { } position) continue;
                var distance = position.DistanceTo(target);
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
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 5 == 0)
                        context.Log($"飞行中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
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
                // 途中偏得多就小修一次（不松 W）。
                if (clock.Elapsed - lastCorrection >= TimeSpan.FromSeconds(1) && now.FacingDegrees is { } facing)
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target),
                        CameraSteering.Difference(facing - 90, 0));
                    if (Math.Abs(error) > 20)
                    {
                        lastCorrection = clock.Elapsed;
                        try { await RotateAsync(session, renewed, Math.Clamp((int)Math.Round(error / _gain * .5), -120, 120), token); }
                        catch (ObservationInvalidatedException) { }
                    }
                }
                // 卡住不动：长按空格 1 秒抬升，还不动就再抬 1 秒。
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

    // ───────────── 降落：短按 T ─────────────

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
