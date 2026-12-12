using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 最简走位（草履虫版，刻意保持笨）：
/// 上坐骑 → **一直按住 W 不放** → 每 300ms 看一眼坐标 →
/// 有在靠近就什么也不做；连续 3 秒没靠近就长按空格 1 秒抬升 →
/// 到了就松开 W、短按 T 下坐骑。
/// <para>
/// 方向修正只用一种手段：按**实测位移方向**算偏差，发一个很小的鼠标增量（上限 120 像素），
/// 灵敏度用实测的 0.37°/像素（日志里 240 像素 ≈ 88°）。
/// 如果连续两次修正后"实际运动方向"没变化，就判定鼠标转向在当前状态下无效，
/// 之后**不再发任何鼠标**，只按 W 直线走——宁可走歪也不乱甩。
/// </para>
/// </summary>
public sealed class BossWalkSimple(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>读坐标的间隔。</summary>
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(300);
    /// <summary>连续多久没靠近算卡住。</summary>
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    /// <summary>抬升时长。</summary>
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(1);
    /// <summary>两次方向修正的最小间隔。</summary>
    private static readonly TimeSpan SteerInterval = TimeSpan.FromMilliseconds(700);
    /// <summary>实测灵敏度：240 像素 ≈ 88°。</summary>
    private double _gain = .37;
    /// <summary>鼠标方向符号，按实测结果翻转。</summary>
    private int _sign = 1;
    /// <summary>鼠标转向在当前状态下是否有效（连续两次修正都没反应就关掉）。</summary>
    private bool _steeringUseful = true;
    private int _steerMisses;

    private readonly MountHud _hud = new();

    public async Task WalkToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始走位。");
        context.Log($"走位开始：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {start.DistanceTo(target):0}");
        await TryMountAsync(session, mapId, token);

        var clock = Stopwatch.StartNew();
        var position = start;
        var best = position.DistanceTo(target);
        var lastGainAt = clock.Elapsed;
        var lastSteer = TimeSpan.Zero;
        var speed = 0d;
        var motionHeading = double.NaN;
        (int Dx, double Heading)? pendingSteer = null;
        var frame = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        var renewed = frame;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await context.Execution.DelayAsync(SampleInterval, token);
                var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (next is not null && next.Id > renewed.Id && next.SameViewport(renewed))
                {
                    await hold.RefreshAsync(next, token);
                    renewed = next;
                }
                var world2 = await LocateAsync(session, mapId, token, quiet: true);
                if (world2.Position is not { } moved) continue;
                var travelled = position.DistanceTo(moved);
                var distance = moved.DistanceTo(target);
                if (travelled >= .8)
                {
                    var nowHeading = CameraSteering.Bearing(position, moved);
                    speed = travelled / Math.Max(.05, SampleInterval.TotalSeconds + .1);
                    // 上一次转向到底有没有用：运动方向变了才算有用。
                    if (pendingSteer is { } steer)
                    {
                        var change = Math.Abs(CameraSteering.Difference(nowHeading, steer.Heading));
                        if (change >= 5)
                        {
                            _steerMisses = 0;
                            pendingSteer = null;
                        }
                        else if (++_steerMisses >= 2 && _steeringUseful)
                        {
                            _steeringUseful = false;
                            pendingSteer = null;
                            context.Log("连续两次修正鼠标后实际运动方向没变化 → 判定鼠标转向无效，接下来只按 W 直线走，不再发鼠标");
                        }
                    }
                    motionHeading = nowHeading;
                }
                position = moved;
                if (distance <= Math.Max(12, speed * .6))
                {
                    context.Log($"到达目标（剩 {distance:F1}），松开 W 落地");
                    break;
                }
                if (distance > best + 10 && best < Math.Max(80, speed * 2))
                {
                    context.Log($"已经走过目标（最近 {best:F1}，现在 {distance:F1}），按到达处理");
                    break;
                }
                if (distance < best - .8)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 3 == 0)
                        context.Log($"前进中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
                }
                // 方向修正：只有"实测运动方向"能算出来、并且鼠标还有效时才发。
                if (_steeringUseful && !double.IsNaN(motionHeading) && clock.Elapsed - lastSteer >= SteerInterval)
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target), motionHeading);
                    if (Math.Abs(error) > 15)
                    {
                        var dx = Math.Clamp((int)Math.Round(error / Math.Max(.05, _gain) * .7) * _sign, -120, 120);
                        if (dx != 0)
                        {
                            try
                            {
                                await context.Input.MovePointerRelativeAsync(renewed, dx, 0, token);
                                context.Log($"修正方向：偏差 {error:F0}°，鼠标 dx={dx}（灵敏度 {_gain:F2}°/px）");
                                lastSteer = clock.Elapsed;
                                pendingSteer = (dx, motionHeading);
                            }
                            catch (ObservationInvalidatedException) { }
                        }
                    }
                }
                // 卡住：3 秒没靠近就抬升一次。
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近目标（在 {position.X:0}, {position.Y:0}），长按空格 {ClimbHold.TotalSeconds:0} 秒抬升");
                    try
                    {
                        await hold.RefreshAsync(renewed, token);
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException) { }
                    await ClimbAsync(session, mapId, token);
                    lastGainAt = clock.Elapsed;
                }
                if (clock.Elapsed > TimeSpan.FromMinutes(4))
                    throw new NavigationException("走位超过 4 分钟仍未到达，已停止。");
            }
        }
        finally
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        }
        await DismountAsync(session, mapId, token);
    }

    private async Task TryMountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        try
        {
            var world = await LocateAsync(session, mapId, token);
            if (_hud.IsRiding(world.Frame))
            {
                context.Log("已在骑乘状态，直接走");
                return;
            }
            context.Log("短按一次 T 上坐骑（上不去也照样走）");
            await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
            await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
            var after = await LocateAsync(session, mapId, token);
            if (_hud.IsRiding(after.Frame)) context.Log("已确认骑乘状态");
            else context.Log("没确认到骑乘状态，按步行速度走");
        }
        catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException or InputUnavailableException)
        {
            context.Log("上坐骑没成功（不影响走位）：" + ex.Message);
        }
    }

    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        try
        {
            var world = await LocateAsync(session, mapId, token);
            if (!_hud.IsRiding(world.Frame)) return;
            context.Log("短按一次 T 下坐骑");
            await context.Input.PressKeyAsync((await session.WorldForInputAsync(world.Frame, token)).Frame, GameKey.Mount, token);
            await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
        }
        catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException or InputUnavailableException)
        {
            context.Log("下坐骑没成功：" + ex.Message);
        }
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
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(90), token);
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

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token, bool quiet = false) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            quiet ? "走位定位" : "走位开始前定位", token, 3, 0, NavigationStability.Position,
            minimapOnly: true, requestFreshFrame: true);
}
