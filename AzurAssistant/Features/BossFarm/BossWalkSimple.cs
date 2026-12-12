using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 走位：**短步循环 + 逃生绕障**，不用长按（长按要求每 800ms 内续期，而定位一次就要 600ms，很容易被判超时松键）。
/// <list type="number">
/// <item>每步按住 W 400ms（这是 <c>CoordinateMover</c> 用的同一个已验证原语），然后定位一次；</item>
/// <item>有靠近就继续朝原方向走；</item>
/// <item>连续 1.2 秒没靠近 → 依次偏转 500/1000/1500/2000 像素（左右交替）再走一步，
///       哪个方向有进展就用哪个——不猜角度，只用"有没有靠近"这一个判据；</item>
/// <item>离目标 ≤12 就停。</item>
/// </list>
/// </summary>
public sealed class BossWalkSimple(TaskContext context, INavigationRecognizer recognizer)
{
    /// <summary>一步按住 W 多久。</summary>
    private static readonly TimeSpan StepHold = TimeSpan.FromMilliseconds(400);
    /// <summary>多久没靠近算卡住。</summary>
    private static readonly TimeSpan StuckWindow = TimeSpan.FromMilliseconds(1200);
    /// <summary>卡住后偏转尝试的鼠标量（像素），左右交替。</summary>
    private static readonly int[] Escapes = [500, 1000, 1500, 2000];
    /// <summary>离目标多近算到了。</summary>
    public const double ArrivalRadius = 25;
    /// <summary>已经很接近（这个距离内）但连续几次都过不去时，也按到达处理——Boss 就在旁边，直接开打。</summary>
    public const double CloseEnoughRadius = 55;
    /// <summary>连续几次逃生都没进展就算"过不去"。</summary>
    private const int GiveUpEscapes = 4;

    public async Task WalkToAsync(string mapId, MapPosition target, CancellationToken token)
    {
        var session = new NavigationSession(context, recognizer);
        var world = await session.PrepareRouteAsync(token, mapId);
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始走位。");
        context.Log($"走位开始：从 ({start.X:0}, {start.Y:0}) 到 ({target.X:0}, {target.Y:0})，直线 {start.DistanceTo(target):0}");

        var position = start;
        var best = position.DistanceTo(target);
        var clock = Stopwatch.StartNew();
        var lastGainAt = clock.Elapsed;
        var escapeIndex = 0;
        var escapeSign = 1;
        var stuckSteps = 0;
        for (var step = 1; ; step++)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed > TimeSpan.FromMinutes(6))
                throw new NavigationException($"走位 6 分钟仍未到达（最后 ({position.X:0}, {position.Y:0})，剩 {best:F0}），已停止。");
            // 卡住时先偏转方向，再走这一步。
            if (stuckSteps >= 1 && clock.Elapsed - lastGainAt >= StuckWindow)
            {
                var turn = Escapes[escapeIndex % Escapes.Length] * escapeSign;
                escapeSign = -escapeSign;
                escapeIndex++;
                context.Log($"卡住了（剩 {best:F0}，位置没怎么变），偏转鼠标 {turn} 像素再试");
                var frame = (await session.WorldForInputAsync((await LocateAsync(session, mapId, token)).Frame, token)).Frame;
                var sent = 0;
                while (sent != turn)
                {
                    var packet = Math.Clamp(turn - sent, -240, 240);
                    try { await context.Input.MovePointerRelativeAsync(frame, packet, 0, token); }
                    catch (ObservationInvalidatedException) { break; }
                    sent += packet;
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(20), token);
                }
                lastGainAt = clock.Elapsed;
            }
            var before = (await LocateAsync(session, mapId, token)).Frame;
            await context.Input.HoldKeyAsync((await session.WorldForInputAsync(before, token)).Frame, GameKey.Forward, StepHold, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            var after = await LocateAsync(session, mapId, token, quiet: true);
            if (after.Position is not { } moved) continue;
            var travelled = position.DistanceTo(moved);
            var distance = moved.DistanceTo(target);
            position = moved;
            if (distance <= ArrivalRadius)
            {
                context.Log($"到达目标（剩 {distance:F1}），共 {step} 步");
                return;
            }
            // 已经很近了却怎么都过不去（水里落差、窄岸、Boss 在深水/台子上）：按到达处理，直接开打。
            // 判据用"一段时间内没有实际进展"，而不是逃生次数——慢慢挪动会把次数清零，拖很久。
            if (distance <= CloseEnoughRadius
                && (escapeIndex >= GiveUpEscapes || clock.Elapsed - lastGainAt >= TimeSpan.FromSeconds(18)))
            {
                context.Log($"距目标只剩 {distance:F0} 但已经 {clock.Elapsed - lastGainAt:F0} 秒没有进展，按到达处理（Boss 就在旁边）");
                return;
            }
            if (distance < best - .8)
            {
                best = distance;
                lastGainAt = clock.Elapsed;
                escapeIndex = 0;
                escapeSign = 1;
                stuckSteps = 0;
                if (step % 5 == 0) context.Log($"第 {step} 步：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
            }
            else
            {
                stuckSteps++;
                if (travelled < .5) context.Log($"第 {step} 步几乎没动（{travelled:F2}），剩 {distance:F0}");
            }
        }
    }

    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token, bool quiet = false) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            quiet ? "走位定位" : "走位开始前定位", token, 3, 0, NavigationStability.Position,
            minimapOnly: true, requestFreshFrame: true);
}
