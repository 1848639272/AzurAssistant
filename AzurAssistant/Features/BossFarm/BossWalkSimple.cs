using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 走位：**先用小地图上的朝向亮光平滑对准目标，对准之后才按住 W 走直线**。
/// <list type="number">
/// <item>对准阶段：读箭头朝向（<c>FacingDegrees</c> 就是小地图上那束亮光），和目标方位比较，
///       差多少就用鼠标**分成小包平滑地**转过去（每包 ≤80 像素、间隔 25ms，镜头是滑过去的，不是猛甩），
///       然后短按一下 W 让角色真的转过去，反复几次直到偏差 ≤6°；</item>
/// <item>前行阶段：**按住 W 不松**，每轮定位前后各续期一次长按（避开 800ms 续期上限），全程几乎不停；</item>
/// <item>只有「最近 3 秒几乎没有靠近」才算真卡住，而且一次只偏转约 45°（以前动辄 500~2000 像素，
///       方向甩得太狠，于是"明明在靠近却被判卡住"，然后开始乱窜）；</item>
/// <item>离目标 ≤25 算到达；接近到 60 以内却 18 秒没进展就按到达处理（水里落差、窄岸够不到的情况）。</item>
/// </list>
/// </summary>
public sealed class BossWalkSimple(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>离目标多近算到了。</summary>
    public const double ArrivalRadius = 25;
    /// <summary>接近到这么近仍过不去时，允许"按到达处理"。</summary>
    public const double CloseEnoughRadius = 60;
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 6;
    /// <summary>鼠标灵敏度（度/像素）：实测约 480 像素 ≈ 44°。</summary>
    private double _gain = .09;
    /// <summary>判定"真卡住"的观察窗口。</summary>
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(3);
    /// <summary>卡住时单次偏转角度（度），左右交替。</summary>
    private const int EscapeDegrees = 45;
    /// <summary>让角色转身用的短按 W 时长。</summary>
    private static readonly TimeSpan ProbeTap = TimeSpan.FromMilliseconds(220);
    /// <summary>平滑旋转：单个鼠标包的最大像素与包间隔。</summary>
    private const int SmoothPacket = 80;
    private static readonly TimeSpan SmoothGap = TimeSpan.FromMilliseconds(25);

    public async Task WalkToAsync(string mapId, MapPosition target, CancellationToken token) =>
        await WalkRouteAsync(mapId, [target], token);

    /// <summary>按顺序走过一串点位（中转点 → Boss）。每一站都是"先平滑对准，再按住 W 走直线"。</summary>
    public async Task WalkRouteAsync(string mapId, IReadOnlyList<MapPosition> targets, CancellationToken token)
    {
        if (targets.Count == 0) return;
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始走位。");
        context.Log(targets.Count > 1
            ? $"走位开始（{targets.Count} 站，含 {targets.Count - 1} 个中转点）：从 ({start.X:0}, {start.Y:0}) 到 ({targets[^1].X:0}, {targets[^1].Y:0})，直线 {start.DistanceTo(targets[^1]):0}"
            : $"走位开始：从 ({start.X:0}, {start.Y:0}) 到 ({targets[0].X:0}, {targets[0].Y:0})，直线 {start.DistanceTo(targets[0]):0}");
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            var last = index == targets.Count - 1;
            if (targets.Count > 1)
                context.Log(last ? "走向最后一段：Boss 所在位置" : $"走向第 {index + 1}/{targets.Count} 站中转点 ({target.X:0}, {target.Y:0})");
            var aligned = await AlignAsync(session, mapId, target, token);
            context.Log(aligned ? "已对准目标方向，开始按住 W 走直线" : "没能完全对准（读不到亮光朝向），边走边纠正");
            await WalkStraightAsync(session, mapId, target, token, keepCorrecting: !aligned, finalStation: last);
        }
    }

    // ───────────────────────── 对准：亮光朝向 vs 目标方位 ─────────────────────────

    private async Task<bool> AlignAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        for (var attempt = 1; attempt <= 14; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var world = await LocateAsync(session, mapId, token);
            if (world.Position is not { } position) continue;
            if (position.DistanceTo(target) <= ArrivalRadius) return true;
            var wanted = CameraSteering.Bearing(position, target);
            if (world.FacingDegrees is not { } arrow)
            {
                await TapForwardAsync(session, world.Frame, token);
                continue;
            }
            var heading = CameraSteering.Difference(arrow - 90, 0);
            var error = CameraSteering.Difference(wanted, heading);
            if (Math.Abs(error) <= AlignTolerance)
            {
                context.Log($"已对准：朝向 {heading:F0}°，目标方位 {wanted:F0}°");
                return true;
            }
            var dx = Math.Clamp((int)Math.Round(error / _gain), -480, 480);
            context.Log($"对准第 {attempt} 次：朝向 {heading:F0}°，目标 {wanted:F0}°，偏差 {error:F0}°，鼠标共 {dx} 像素（分 {Math.Max(1, Math.Abs(dx) / SmoothPacket)} 包平滑转）");
            await RotateAsync(session, world.Frame, dx, token);
            // 站着转镜头角色不会转身，必须动一下才真正生效。
            var probe = await LocateAsync(session, mapId, token, quiet: true);
            await TapForwardAsync(session, probe.Frame, token);
        }
        return false;
    }

    private async Task TapForwardAsync(NavigationSession session, FrameSnapshot basis, CancellationToken token)
    {
        await context.Input.HoldKeyAsync((await session.WorldForInputAsync(basis, token)).Frame,
            GameKey.Forward, ProbeTap, token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
    }

    // ───────────────────────── 直线前行：W 全程按住 ─────────────────────────

    private async Task WalkStraightAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token,
        bool keepCorrecting, bool finalStation = true)
    {
        var clock = Stopwatch.StartNew();
        var world = await LocateAsync(session, mapId, token);
        if (world.Position is not { } begin) throw new NavigationException("没能读出当前位置。");
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
        var renewed = frame;
        // 长按要求 800ms 内必须有新帧续期，所以每次定位前后各续一次。
        async Task RenewAsync()
        {
            var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
            if (next is null || next.Id <= renewed.Id || !renewed.SameViewport(next)) return;
            await hold.RefreshAsync(next, token);
            renewed = next;
        }
        var history = new Queue<(TimeSpan At, double Distance)>();
        var position = begin;
        var best = begin.DistanceTo(target);
        var lastProgressAt = clock.Elapsed;
        var escapes = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed > TimeSpan.FromMinutes(6))
                    throw new NavigationException($"走位 6 分钟仍未到达（最后 ({position.X:0}, {position.Y:0})，剩 {best:F0}）。");
                await RenewAsync();
                var now = await LocateAsync(session, mapId, token, quiet: true);
                await RenewAsync();
                // 血条一亮就说明 Boss 已经进战斗了：立刻停止赶路，交给战斗逻辑。
                if (finalStation && await BossVisibleAsync(token))
                {
                    context.Log("Boss 血条已亮 → 停止赶路，进入战斗");
                    return;
                }
                if (now.Position is not { } moved) continue;
                var distance = moved.DistanceTo(target);
                position = moved;
                history.Enqueue((clock.Elapsed, distance));
                while (history.Count > 0 && clock.Elapsed - history.Peek().At > StallWindow) history.Dequeue();
                if (distance <= ArrivalRadius)
                {
                    context.Log($"到达目标（剩 {distance:F1}）");
                    return;
                }
                if (distance < best - 1.5)
                {
                    best = distance;
                    lastProgressAt = clock.Elapsed;
                    escapes = 0;
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 5 == 0)
                        context.Log($"前行中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
                }
                if (distance <= CloseEnoughRadius && clock.Elapsed - lastProgressAt >= TimeSpan.FromSeconds(18))
                {
                    context.Log($"距目标只剩 {distance:F0} 但 {clock.Elapsed - lastProgressAt:F0} 秒没进展，按到达处理（Boss 就在旁边）");
                    return;
                }
                // 真卡住：**先松开 W，重新用亮光对准，再继续走**。
                // 以前是盲转 45° 就走，结果越走越远（左右交替还会互相抵消）。
                if (history.Count >= 2 && clock.Elapsed - lastProgressAt >= StallWindow)
                {
                    escapes++;
                    context.Log($"3 秒内几乎没靠近（剩 {distance:F0}），停下重新对准（第 {escapes} 次）");
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    var realigned = await AlignAsync(session, mapId, target, token);
                    if (!realigned) context.Log("这次没对准（读不到亮光），按当前朝向继续");
                    if (escapes >= 3 && distance <= CloseEnoughRadius)
                    {
                        context.Log($"已经重新对准 {escapes} 次仍停在 {distance:F0} 附近，按到达处理（Boss 就在旁边）");
                        return;
                    }
                    if (escapes >= 6) throw new NavigationException($"反复对准 {escapes} 次仍无法靠近（剩 {distance:F0}），放弃这个点位。");
                    var reframe = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
                    hold = await context.Input.BeginKeyHoldAsync(reframe, GameKey.Forward, token);
                    renewed = reframe;
                    lastProgressAt = clock.Elapsed;
                    continue;
                }
                if (keepCorrecting && now.FacingDegrees is { } facing)
                {
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target),
                        CameraSteering.Difference(facing - 90, 0));
                    if (Math.Abs(error) > 25)
                    {
                        try { await RotateAsync(session, renewed, Math.Clamp((int)Math.Round(error / _gain * .5), -160, 160), token); }
                        catch (ObservationInvalidatedException) { }
                    }
                }
            }
        }
        finally
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        }
    }

    // ───────────────────────── 小工具 ─────────────────────────

    /// <summary>Boss 血条是否已经亮起（亮起 = 已进入战斗，必须停止赶路）。</summary>
    private async Task<bool> BossVisibleAsync(CancellationToken token)
    {
        try
        {
            var frame = await context.Frames.ReadForInputCheckAsync(
                Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(500), token);
            return frame is not null && EnemyHealthBars.Visible(frame);
        }
        catch (ObservationInvalidatedException) { return false; }
    }

    /// <summary>平滑旋转：拆成 ≤80 像素的小包、包间 25ms，镜头是滑过去的。</summary>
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
            quiet ? "走位定位" : "走位开始前定位", token, 3, 0, NavigationStability.Position,
            minimapOnly: true, requestFreshFrame: true);
}
