using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Game.Navigation;

/// <summary>Handles the selected collectible while stationary at a verified waypoint.</summary>
public sealed class NavigationPickup(TaskContext context, NavigationSession session, IPickupRecognizer recognizer)
{
    private static readonly TimeSpan ToolActionWait = TimeSpan.FromSeconds(10);

    public async Task<MapPosition?> ConfirmBlockedArrivalAsync(MapPosition target, CancellationToken token)
    {
        // A trunk or ore can prevent standing on the recorded coordinate even though its F row is already selected.
        // This check runs only after the forward key is released at a confirmed obstruction.
        string? previous = null;
        MapPosition? anchor = null;
        var generation = context.Execution.Generation;
        while (true)
        {
            var current = await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                "近点受阻：松开W后确认可采集交互", token, 4, 200, NavigationStability.Stationary, observationOnly: true);
            if (generation != context.Execution.Generation)
            {
                generation = context.Execution.Generation;
                anchor = null;
                previous = null;
            }
            var position = current.Position!;
            if (!position.SameMap(target) || position.DistanceTo(target) > 8
                || anchor is not null && position.DistanceTo(anchor) > 1.5) return null;
            var observed = await recognizer.ReadAsync(current.Frame, token, verifyAbsence: true);
            if (!context.Execution.IsObservationCurrent(current.Frame)) { anchor = null; previous = null; continue; }
            if (!NavigationSession.Fresh(current.Frame, 2000) || observed.Candidate is not { } selected || observed.Blocked) return null;
            if (previous is not null)
            {
                if (selected.Key != previous) return null;
                context.Log($"距录制点 {position.DistanceTo(target):F1}px 受阻，已连续确认同一可采集目标，原地执行拾取");
                return position;
            }
            previous = selected.Key;
            anchor = position;
        }
    }

    public async Task CollectAsync(MapPosition target, CancellationToken token)
    {
        string? previous = null, pending = null;
        var previousCheckClear = false;
        var gatherInterval = TimeSpan.FromMilliseconds(250);
        var nextCheck = context.Execution.Elapsed;
        var arrivalAt = nextCheck;
        var confirmedAt = TimeSpan.Zero;
        var diagnostic = "尚未识别交互区";
        var excludedTwice = false;
        var generation = context.Execution.Generation;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                var remaining = nextCheck - context.Execution.Elapsed;
                if (remaining > TimeSpan.Zero) await context.Execution.DelayAsync(remaining, deadline.Token);
                nextCheck = context.Execution.Elapsed + gatherInterval;
                var observeAfter = Stopwatch.GetElapsedTime(0);
                var current = await session.WaitAsync(o => o.Frame.SystemTimestamp > observeAfter, "到点采集观察", deadline.Token,
                    timeoutSeconds: 30, stableMilliseconds: 0, minimapOnly: true, observationOnly: true);
                if (generation != context.Execution.Generation)
                {
                    generation = context.Execution.Generation;
                    previous = null;
                    previousCheckClear = false;
                    excludedTwice = false;
                    arrivalAt = context.Execution.Elapsed;
                }
                var at = current.Frame.SystemTimestamp;
                if (current.Position is not { } position)
                {
                    diagnostic = "当前位置未确认";
                    previous = null;
                    previousCheckClear = false;
                    excludedTwice = false;
                    continue;
                }
                if (!position.SameMap(target) || position.DistanceTo(target) > 4)
                    throw new NavigationException("已离开路线采集点，停止本次采集。");
                var observed = await recognizer.ReadAsync(current.Frame, deadline.Token, verifyAbsence: true);
                if (!context.Execution.IsObservationCurrent(current.Frame))
                {
                    previous = null;
                    previousCheckClear = excludedTwice = false;
                    continue;
                }
                if (observed.Blocked || !NavigationSession.Fresh(current.Frame, 2000))
                {
                    var excluded = observed.BlockReason == PickupBlockReason.Excluded && NavigationSession.Fresh(current.Frame, 2000);
                    if (excluded && excludedTwice && context.Execution.Elapsed - arrivalAt >= TimeSpan.FromSeconds(1.2))
                    {
                        context.Log("到点仅有未启用或非采集交互，已结束本点拾取");
                        return;
                    }
                    excludedTwice = excluded;
                    diagnostic = excluded ? "选中的是未启用或非采集交互" : $"交互未确认（{observed.BlockReason}，帧龄 {NavigationSession.Age(current.Frame).TotalMilliseconds:F0}ms）";
                    previous = null;
                    previousCheckClear = false;
                    continue;
                }
                excludedTwice = false;
                if (observed.Candidate is not { } item)
                {
                    previous = null;
                    diagnostic = "当前操作提示可见，未发现F和交互行";
                    if (previousCheckClear && (pending is not null || context.Execution.Elapsed - arrivalAt >= TimeSpan.FromSeconds(1.2)))
                    {
                        context.Log(pending is null
                            ? $"到点等待后连续确认无F和交互行，距录制坐标 {position.DistanceTo(target):F1}px"
                            : "到点采集结束：连续两次检查均确认大世界操作提示可见，F 和交互行已消失");
                        return;
                    }
                    previousCheckClear = true;
                    continue;
                }
                previousCheckClear = false;
                diagnostic = $"仍可见「{item.Name}」";
                if (pending == item.Key) { previous = null; continue; }
                if (previous != item.Key) { previous = item.Key; confirmedAt = at; continue; }
                if (at - confirmedAt < TimeSpan.FromMilliseconds(150)) continue;
                var actionFrame = current.Frame;
                if (!NavigationSession.Fresh(actionFrame))
                {
                    var fresh = await session.LocateMinimapAsync("F按键前重新确认点位", deadline.Token, requestFreshFrame: true);
                    if (!fresh.Position!.SameMap(target) || fresh.Position.DistanceTo(target) > 4
                        || !recognizer.ReconfirmsSelection(actionFrame, fresh.Frame, item)
                        || !NavigationSession.Fresh(fresh.Frame) || !context.Execution.IsObservationCurrent(fresh.Frame))
                    {
                        previous = null;
                        diagnostic = "慢速OCR后新帧未确认同一交互和文字";
                        continue;
                    }
                    actionFrame = fresh.Frame;
                }
                if (!recognizer.AllowsPickup(item.Name)) { previous = null; continue; }
                try { await context.Input.PressKeyAsync(actionFrame, GameKey.Interact, deadline.Token); }
                catch (ObservationInvalidatedException)
                {
                    previous = null;
                    continue;
                }
                if (item.Kind is PickupKind.Logging or PickupKind.Mining)
                {
                    var action = item.Kind == PickupKind.Logging ? "砍树" : "挖矿";
                    context.Log($"到点{action}：已对「{item.Name}」发送 F，原地等待 {ToolActionWait.TotalSeconds} 秒");
                    // The prompt disappears when the animation starts. Only the route token bounds this wait.
                    await context.Execution.DelayAsync(ToolActionWait, token);
                    context.Log($"到点{action}：已等满 {ToolActionWait.TotalSeconds} 秒，继续路线");
                    return;
                }
                pending = item.Key;
                previous = null;
                context.Log($"到点拾取：已对「{item.Name}」发送 F，每 250 毫秒检查一次交互界面");
                nextCheck = context.Execution.Elapsed + gatherInterval;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException((pending is null ? "到点采集未能确认交互状态" : "到点采集后未能确认 F 提示消失") + $"，路线已停止。最后观察：{diagnostic}");
        }
    }
}
