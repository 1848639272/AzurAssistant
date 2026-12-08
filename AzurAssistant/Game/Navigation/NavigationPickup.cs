using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Game.Navigation;

/// <summary>Observes the selected interaction while the route owns input. Movement is released before sending F.</summary>
public sealed class NavigationPickup(TaskContext context, IPickupRecognizer recognizer)
{
    // Route position is checked before and after harvesting, independently of the interaction HUD.
    private async Task<PickupKind?> InteractAsync(FrameSnapshot observed, PickupObservation selected, CancellationToken token)
    {
        if (!context.Execution.IsObservationCurrent(observed) || selected.Blocked || selected.Candidate is not { } item)
        {
            return null;
        }
        var isTool = item.Kind is PickupKind.Logging or PickupKind.Mining;
        var hadAlternatives = isTool && recognizer.ReadRows(observed) is { Alternatives.Length: > 0 };
        var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
        if (fresh is null || fresh.Id <= observed.Id || !observed.SameViewport(fresh)
            || !context.Execution.IsObservationCurrent(observed) || !context.Execution.IsObservationCurrent(fresh) || !NavigationSession.Fresh(fresh)
            || !await recognizer.ConfirmSelectionAsync(observed, fresh, item, token)
            || !NavigationSession.Fresh(fresh) || !context.Execution.IsObservationCurrent(fresh)
            || item.Kind == PickupKind.Gather && !recognizer.AllowsPickup(item.Name))
        {
            return null;
        }
        try { await context.Input.PressKeyAsync(fresh, GameKey.Interact, token); }
        catch (ObservationInvalidatedException) { return null; }
        context.Log(item.Kind == PickupKind.Gather ? $"拾取：{item.Name}" : item.Name);
        if (item.IsMysteryEgg)
            await EggPickupReward.DismissAsync(context, fresh, recognizer, token);
        else if (isTool)
        {
            if (!await ToolActivity.WaitAsync(context, fresh, item.Kind, recognizer.IsToolActive, token))
            {
                throw new NavigationException("按 F 后未观察到工具效率标记，采集结果待确认，已停步。");
            }
            context.Log("采集动作已结束");
            await WaitForInteractionListAsync(hadAlternatives, token);
        }
        return item.Kind;
    }

    private async Task WaitForInteractionListAsync(bool hadAlternatives, CancellationToken token)
    {
        // Tool animations hide F. A row observed before the animation can return later
        // than the efficiency badge; require a sustained, visibly empty world HUD to leave.
        var quietPeriod = TimeSpan.FromMilliseconds(hadAlternatives ? 2500 : 750);
        var started = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        var after = Stopwatch.GetElapsedTime(0);
        TimeSpan? emptySince = null;
        while (context.Execution.Elapsed - started < TimeSpan.FromSeconds(7))
        {
            var frame = await ReadAtWaypointAsync(after, token);
            after = frame.SystemTimestamp;
            var seen = await recognizer.ReadAsync(frame, token, verifyAbsence: true);
            if (context.Execution.Generation != generation || !context.Execution.IsObservationCurrent(frame))
                throw new ObservationInvalidatedException();
            var rows = recognizer.ReadRows(frame);
            if (seen.Candidate is not null || rows is { Alternatives.Length: > 0 }) return;
            // A lone excluded row also constitutes a cleared list once it has settled.
            var cleared = seen.BlockReason == PickupBlockReason.Excluded
                || (seen.BlockReason == PickupBlockReason.None && rows is null);
            if (cleared)
            {
                emptySince ??= after;
                if (after - emptySince >= quietPeriod) return;
            }
            else emptySince = null;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
        }
        throw new NavigationException("工具动作后交互列表仍未稳定，已停步。");
    }

    private async Task<FrameSnapshot> ReadAtWaypointAsync(TimeSpan after, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(after, deadline.Token);
                if (frame.SystemTimestamp > after && context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame)) return frame;
                after = frame.SystemTimestamp > after ? frame.SystemTimestamp : after;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(30), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("到点后未取得新的有效画面，已停步。"); }
    }

    public async Task<bool> CollectAsync(CancellationToken token)
    {
        var last = Stopwatch.GetElapsedTime(0);
        var visited = new HashSet<int>();
        var toolUsed = false;
        var confirmGatherCleared = false;
        var misses = 0;
        var unreadable = 0;
        var scrollRetries = 0;
        var unstableListFrames = 0;
        var generation = context.Execution.Generation;
        int? scrollFrom = null;
        string? previousKey = null;
        var repeats = 0;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var frame = await ReadAtWaypointAsync(last, token);
            last = frame.SystemTimestamp;
            if (generation != context.Execution.Generation)
            {
                // The character might have moved during a pause. Reconfirm the waypoint before any collection.
                throw new ObservationInvalidatedException();
            }
            var check = await recognizer.ReadAsync(frame, token);
            if (!context.Execution.IsObservationCurrent(frame)) continue;
            if (check.Candidate is { } item && !check.Blocked)
            {
                misses = 0;
                if (previousKey == item.Key && repeats >= 12)
                    throw new NavigationException("同一点位连续交互后目标仍相同，已停步。");
                var kind = await InteractAsync(frame, check, token);
                if (kind is null)
                {
                    if (++unreadable >= 4) throw new NavigationException("点位采集选中行持续变化，未能确认输入。");
                }
                else
                {
                    if (item.Key != previousKey) repeats = 0;
                    previousKey = item.Key;
                    repeats++;
                    toolUsed |= kind != PickupKind.Gather;
                    confirmGatherCleared = kind == PickupKind.Gather && !item.IsMysteryEgg;
                    unreadable = 0;
                    visited.Clear();
                    scrollFrom = null;
                    if (!confirmGatherCleared)
                    {
                        previousKey = null;
                        repeats = 0;
                        continue;
                    }
                }
            }
            else if (recognizer.ReadRows(frame) is { } rows)
            {
                previousKey = null;
                repeats = 0;
                misses = 0;
                if (check.BlockReason == PickupBlockReason.Unrecognized && recognizer.IsPromptVisible(frame) && ++unreadable < 3)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
                    continue;
                }
                visited.Add(rows.Selected);
                var other = rows.Alternatives.Where(index => !visited.Contains(index))
                    .OrderBy(index => Math.Abs(index - rows.Selected)).Cast<int?>().FirstOrDefault();
                if (other is null) return toolUsed;
                var nextScrollRetries = scrollFrom == rows.Selected ? scrollRetries + 1 : 0;
                if (nextScrollRetries >= 3) throw new NavigationException("滚轮操作后 F 选中行仍未切换，已停步。");
                // OCR may have taken time; verify the list again before scrolling.
                var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
                if (fresh is null || fresh.Id <= frame.Id || !frame.SameViewport(fresh) || !context.Execution.IsObservationCurrent(frame)
                    || !context.Execution.IsObservationCurrent(fresh) || !NavigationSession.Fresh(fresh, 1000)
                    || recognizer.ReadRows(fresh) is not { } proof || proof.Selected != rows.Selected
                    || !proof.Alternatives.Contains(other.Value) || !NavigationSession.Fresh(fresh, 1000))
                {
                    if (++unstableListFrames >= 4) throw new NavigationException("点位交互列表持续变化，未能确认滚轮目标。");
                    continue;
                }
                try { await context.Input.ScrollAsync(fresh, Math.Sign(rows.Selected - other.Value), token); }
                catch (ObservationInvalidatedException)
                {
                    if (++unstableListFrames >= 4) throw new NavigationException("滚轮操作前持续未取得可用画面，已停步。");
                    continue;
                }
                unstableListFrames = 0;
                scrollRetries = nextScrollRetries;
                scrollFrom = rows.Selected;
            }
            else if (check.BlockReason != PickupBlockReason.Unrecognized || ++unreadable >= 3)
            {
                previousKey = null;
                repeats = 0;
                if (!confirmGatherCleared || ++misses >= 2) return toolUsed;
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), token);
        }
    }
}
