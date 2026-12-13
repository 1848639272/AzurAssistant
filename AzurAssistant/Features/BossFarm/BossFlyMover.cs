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
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer, double takeOffSeconds = 6)
{
    /// <summary>离目标多近算到了。</summary>
    public const double ArrivalRadius = 10;
    /// <summary>
    /// 预测刹车余量（秒）：按实测飞行速度乘以这个时间提前松手，
    /// 让惯性正好停在目标附近——不然采样间隔 1.2 秒、速度又快，就会直接冲过去。
    /// </summary>
    private const double BrakeLeadSeconds = 1.2;
    /// <summary>离目标多近不再按 Shift。</summary>
    public const double BoostStopDistance = 30;
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 8;
    /// <summary>鼠标灵敏度（度/像素）：实测约 480 像素 ≈ 44°，对准循环会自己纠正。</summary>
    private double _gain = .09;

    private static readonly TimeSpan MountSettle = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SpaceGap = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ClimbAfterTakeOff = TimeSpan.FromSeconds(6); // 默认值，实际用 takeOffSeconds
    /// <summary>找方向用的探测步：短按，快。</summary>
    private static readonly TimeSpan ProbeStep = TimeSpan.FromMilliseconds(400);
    /// <summary>短按探测位移太小、测不准时的兜底探测时长。</summary>
    private static readonly TimeSpan ProbeStepLong = TimeSpan.FromMilliseconds(900);
    /// <summary>巡航时每段前进时长：700ms（仍低于长按 800ms 上限，但比 400ms 少 40% 的抓帧/识别次数）。</summary>
    private static readonly TimeSpan ForwardSegment = TimeSpan.FromMilliseconds(780);
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    private static readonly TimeSpan BoostHold = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(3);
    /// <summary>连抬 3 次没进展时的后退时长（按住 S）。</summary>
    private static readonly TimeSpan RetreatHold = TimeSpan.FromSeconds(5);
    /// <summary>降落时按住 T 的时长（短按容易读不到）。</summary>
    private static readonly TimeSpan MountPressHold = TimeSpan.FromMilliseconds(300);
    /// <summary>降落时按 S 抵消前进的时长。</summary>
    private static readonly TimeSpan ReverseTap = TimeSpan.FromMilliseconds(500);
    /// <summary>后退后再爬升的时长。</summary>
    private static readonly TimeSpan RetreatClimb = TimeSpan.FromSeconds(3);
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
        await PressForAsync(session, mapId, GameKey.Jump, TimeSpan.FromSeconds(takeOffSeconds), token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), token);
        var flying = await LocateAsync(session, mapId, token);
        session.SetMount(true, _hud.IsFlying(flying.Frame));
        context.Log(_hud.IsFlying(flying.Frame) ? "已进入飞行状态" : "没读到飞行状态，仍按飞行方式走");
    }

    // ───────────── 对准：以实测位移方向为准（关键） ─────────────

    /// <summary>
    /// 找方向：**短按探测**（400ms）量实测前进方向，修完再量一次确认；
    /// **连续两次偏差都在容差内才算对准**，避免被一次噪声骗过去。
    /// </summary>
    private async Task AlignByMotionAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        double? lastError = null;
        for (var attempt = 1; attempt <= 12; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = await LocateAsync(session, mapId, token);
            if (before.Position is not { } from) continue;
            if (from.DistanceTo(target) <= ArrivalRadius) return;

            // 先短按探测；位移太小（可能被地形挡住）就用长一点的探测再量一次。
            await PressForAsync(session, mapId, GameKey.Forward, ProbeStep, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
            var after = await LocateAsync(session, mapId, token);
            if (after.Position is not { } to) continue;
            var moved = from.DistanceTo(to);
            if (moved < 3)
            {
                context.Log($"对准第 {attempt} 次：短按只移动 {moved:F1}px，用长一点的探测再量");
                await PressForAsync(session, mapId, GameKey.Forward, ProbeStepLong, token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                var after2 = await LocateAsync(session, mapId, token);
                if (after2.Position is not { } to2) continue;
                moved = to.DistanceTo(to2);
                if (moved < 3)
                {
                    context.Log($"对准第 {attempt} 次：还是只移动 {moved:F1}px（被挡住？），按空格抬升 {ClimbHold.TotalSeconds:0} 秒");
                    await PressForAsync(session, mapId, GameKey.Jump, ClimbHold, token);
                    continue;
                }
                from = to;
                to = to2;
                after = after2;
            }
            var actualHeading = CameraSteering.Bearing(from, to);
            var wanted = CameraSteering.Bearing(to, target);
            var error = CameraSteering.Difference(wanted, actualHeading);
            context.Log($"对准第 {attempt} 次：位移 {moved:F1}px，实测前进方向 {actualHeading:F0}°，目标方位 {wanted:F0}°，偏差 {error:F0}°");
            if (Math.Abs(error) <= AlignTolerance)
            {
                // 二次确认：连续两次都在容差内才算真的对准。
                if (lastError is { } previous && Math.Abs(previous) <= AlignTolerance)
                {
                    context.Log($"已对准并二次确认（上一次 {previous:F0}°，这次 {error:F0}°），开始长按飞行");
                    return;
                }
                lastError = error;
                context.Log("  这一轮已在容差内，再量一次确认");
                continue;
            }
            lastError = error;
            var dx = Math.Clamp((int)Math.Round(error / _gain), -240 * 4, 240 * 4);
            context.Log($"  转视角：鼠标 {dx} 像素");
            await RotateAsync(session, after.Frame, dx, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
        }
        throw new NavigationException("对准 12 次仍未把前进方向修到目标方位，放弃这个点位（不带着错误方向乱飞）。");
    }

    // ───────────── 前进：按住 W + 每 6.5 秒 Shift + 卡住抬升 ─────────────

    /// <summary>
    /// 巡航：**按住 W 不再松手**（真正连续飞行）。
    /// 续期用"廉价帧"（不触发识别，每 150ms 一次），完整定位降到 1.2 秒一次；
    /// 续期失败就用最新帧重建长按——这样既连续又不会被 800ms 续期规则踢掉。
    /// </summary>
    private async Task CruiseAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var world = await LocateAsync(session, mapId, token);
        var position = world.Position ?? target;
        var motionHeading = double.NaN;
        var best = position.DistanceTo(target);
        var lastBoost = TimeSpan.Zero;
        var lastGainAt = clock.Elapsed;
        var climbs = 0;
        var lastCorrection = TimeSpan.Zero;
        var lastLocate = clock.Elapsed;
        var lastSpeedAt = TimeSpan.Zero;
        var speed = 0d;
        var blind = 0;
        double? pendingError = null;
        var stallAnchor = position;
        var renewed = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(renewed, GameKey.Forward, token);
        context.Log("开始按住 W 连续飞行");
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeSpan.FromMinutes(5))
                    throw new NavigationException($"飞行 5 分钟仍未到达（剩 {best:F0}），已停止。");
                // ① 廉价续期：只读画面，不做识别。
                var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (next is not null && next.Id > renewed.Id && renewed.SameViewport(next))
                {
                    try { await hold.RefreshAsync(next, token); renewed = next; }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
                    {
                        // 续不上就重建长按，保持"一直按住 W"。
                        try { hold.Dispose(); } catch (InvalidOperationException) { }
                        var fresh = (await session.WorldForInputAsync(next, token)).Frame;
                        hold = await context.Input.BeginKeyHoldAsync(fresh, GameKey.Forward, token);
                        renewed = fresh;
                    }
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
                // ② 完整定位：远距离 1.2 秒一次；进入 250 以内加密到 350ms，才刹得住。
                var locateInterval = best < 250 ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(1.2);
                if (clock.Elapsed - lastLocate < locateInterval) continue;
                lastLocate = clock.Elapsed;
                var now = await LocateAsync(session, mapId, token, quiet: true);
                if (now.Position is not { } moved)
                {
                    // 读不到坐标时绝不能继续盲飞：连着几次读不到就先松手，避免"一直飞不停"。
                    blind++;
                    context.Log($"飞行中读不到坐标（第 {blind} 次）：{now.Diagnostic}");
                    if (blind >= 3) throw new NavigationException("连续 3 次读不到飞行坐标，已停下（不会盲飞）。");
                    continue;
                }
                blind = 0;
                var travelled = position.DistanceTo(moved);
                var distance = moved.DistanceTo(target);
                var dt = Math.Max(.15, (clock.Elapsed - (lastSpeedAt == TimeSpan.Zero ? TimeSpan.Zero : lastSpeedAt)).TotalSeconds);
                if (travelled >= 1.2)
                {
                    motionHeading = CameraSteering.Bearing(position, moved);
                    speed = Math.Max(speed, travelled / dt);   // 取较快的估计，宁可早刹
                }
                lastSpeedAt = clock.Elapsed;
                position = moved;
                // 预测刹车：按速度留出 BrakeLeadSeconds 的余量，提前松手让惯性收住。
                var brake = Math.Max(ArrivalRadius, speed * BrakeLeadSeconds);
                if (distance <= brake)
                {
                    context.Log($"到达目标（剩 {distance:F1}，速度 {speed:F0}px/s，提前 {brake:F0} 松手）");
                    return;
                }
                // 冲过头兜底：最近进过 150 以内、现在反而更远 → 就地降落，别再往前飞。
                if (best < 220 && distance > best + 15)
                {
                    context.Log($"已经飞过目标（最近 {best:F0}，现在 {distance:F0}），就地降落，不继续往前冲");
                    return;
                }
                if (distance < best - 1.5)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                    climbs = 0;
                    if (distance < 120) continue; // 接近时不再加速，专心降落
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 5 == 0)
                        context.Log($"飞行中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
                }
                // 每 6.5 秒按一次 Shift 加速；离目标 30 以内不按。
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
                // 途中偏了：用实测位移方向算偏差。**连续两次同号才修**，单次噪声会让镜头来回甩。
                if (!double.IsNaN(motionHeading) && clock.Elapsed - lastCorrection >= TimeSpan.FromSeconds(1))
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target), motionHeading);
                    var consistent = pendingError is { } previous && Math.Sign(previous) == Math.Sign(error);
                    pendingError = error;
                    if (Math.Abs(error) > 15 && consistent)
                    {
                        lastCorrection = clock.Elapsed;
                        pendingError = null;
                        var dx = Math.Clamp((int)Math.Round(error / _gain * .6), -120, 120);
                        context.Log($"飞行中修正方向：偏差 {error:F0}°，鼠标 {dx} 像素");
                        try { await RotateAsync(session, renewed, dx, token); }
                        catch (ObservationInvalidatedException) { }
                        motionHeading = double.NaN;
                    }
                }
                // 连续 3 秒没靠近：先抬升；**抬升 3 次坐标还是没变** → 按 S 后退 5 秒、空格 3 秒，再继续飞。
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    climbs++;
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    if (climbs >= 3 && position.DistanceTo(stallAnchor) < 5)
                    {
                        context.Log($"抬升 {climbs} 次坐标几乎没变（卡在房顶/头顶障碍），按 S 后退 5 秒 + 空格 3 秒，然后继续飞");
                        await PressForAsync(session, mapId, GameKey.Backward, RetreatHold, token);
                        await PressForAsync(session, mapId, GameKey.Jump, RetreatClimb, token);
                        climbs = 0;
                        stallAnchor = (await LocateAsync(session, mapId, token, quiet: true)).Position ?? position;
                    }
                    else
                    {
                        if (climbs == 1 || climbs % 3 == 0) stallAnchor = position;
                        context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近（剩 {distance:F0}），抬升 {ClimbHold.TotalSeconds:0} 秒（第 {climbs} 次）");
                        await PressForAsync(session, mapId, GameKey.Jump, ClimbHold, token);
                    }
                    var again = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token, quiet: true)).Frame, token)).Frame;
                    hold = await context.Input.BeginKeyHoldAsync(again, GameKey.Forward, token);
                    renewed = again;
                    lastGainAt = clock.Elapsed;
                }
            }
        }
        finally
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        }
    }

    /// <summary>
    /// 降落。按用户实测经验处理两件事：
    /// <list type="number">
    /// <item>短按 T 系统常常读不到 → **按住 T 0.3 秒**再松；</item>
    /// <item>松手后游戏可能还在"前进状态" → 按完 T 等 0.5 秒再**按 S 0.5 秒**把前进抵消掉；</item>
    /// <item>每次都读一遍骑乘状态，最多试 3 轮。</item>
    /// </list>
    /// </summary>
    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        context.Input.ReleaseAll();
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var world = await LocateAsync(session, mapId, token, quiet: attempt > 1);
            var riding = _hud.IsRiding(world.Frame) || _hud.IsFlying(world.Frame);
            if (!riding)
            {
                context.Log("已不在骑乘状态，降落完成");
                session.SetMount(false);
                return;
            }
            context.Log($"按住 T 0.3 秒降落（第 {attempt} 次）");
            await PressForAsync(session, mapId, GameKey.Mount, MountPressHold, token);
            // T 之后等 0.5 秒，再按 0.5 秒 S：把可能残留的"前进状态"抵消掉，人不会继续往前飘。
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(500), token);
            context.Log("按 0.5 秒 S 抵消前进");
            await PressForAsync(session, mapId, GameKey.Backward, ReverseTap, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1000), token);
            var after = await LocateAsync(session, mapId, token, quiet: true);
            if (!_hud.IsRiding(after.Frame) && !_hud.IsFlying(after.Frame))
            {
                context.Log("降落完成（已确认不在骑乘/飞行状态）");
                session.SetMount(false);
                return;
            }
            context.Log("还在骑乘/飞行，再来一轮");
        }
        context.Log("按了 3 轮 T 仍显示在骑乘状态，继续后面的流程（可能是识别误判）");
        session.SetMount(false);
    }

    // ───────────── 小工具 ─────────────

    /// <summary>
    /// 按住某个键总共 <paramref name="duration"/>，但**拆成 ≤400ms 的短段**执行。
    /// 为什么不用一次长按：长按要求 800ms 内必须有"同一视口的新定位帧"续期，云游戏下经常续不上，
    /// 直接被判超时强制松键（日志「持续移动未收到新定位 / 必须由同一视口的新定位帧续期」），
    /// 于是角色一步都没走就抛错。每段 400ms 不需要续期，天然避开这个坑。
    /// </summary>
    private async Task PressForAsync(NavigationSession session, string mapId, GameKey key, TimeSpan duration, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            token.ThrowIfCancellationRequested();
            var slice = TimeSpan.FromMilliseconds(Math.Clamp((duration - clock.Elapsed).TotalMilliseconds, 120, 400));
            var world = await LocateAsync(session, mapId, token, quiet: true);
            var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
            // WASD 一律走已验证的短步原语（自带新鲜帧校验与释放）；空格 / T 这类用短长按。
            if (key is GameKey.Forward or GameKey.Backward or GameKey.Left or GameKey.Right)
            {
                await context.Input.HoldKeyAsync(frame, key, slice, token);
            }
            else
            {
                using var hold = await context.Input.BeginKeyHoldAsync(frame, key, token);
                await context.Execution.DelayAsync(slice, token);
            }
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

    /// <summary>
    /// 定位。安静模式（巡航中的采样）**不强制抓新帧**，直接用最新画面，
    /// 省掉一次抓帧 + 识别——这是降低游戏卡顿最直接的一环。
    /// </summary>
    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token, bool quiet = false) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            quiet ? "飞行中定位" : "飞行前定位", token, quiet ? 1.5 : 3, 0, NavigationStability.Position,
            minimapOnly: true, requestFreshFrame: !quiet);
}
