using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;

namespace AzurAssistant.Game.Navigation;

/// <summary>Observes the selected interaction while the route owns input. Movement is released before sending F.</summary>
public sealed class NavigationPickup(TaskContext context, NavigationSession session, IPickupRecognizer recognizer)
{
    private TimeSpan _nextProbe;
    public bool ShouldStop(FrameSnapshot frame) => context.Execution.Elapsed >= _nextProbe && recognizer.IsPromptVisible(frame);

    public MovingProbe ObserveWhileMoving(CancellationToken token) => new(this, recognizer, token);

    // Only the navigation loop owns input. OCR can finish without suspending position checks or the W hold.
    public sealed class MovingProbe(NavigationPickup owner, IPickupRecognizer reader, CancellationToken token) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        private Task<PickupObservation>? _pending;
        private FrameSnapshot? _source;

        public (FrameSnapshot Frame, PickupObservation Selection)? Observe(FrameSnapshot current)
        {
            if (_pending is { IsCompleted: false }) return null;
            var source = _source;
            var result = _pending?.GetAwaiter().GetResult();
            _pending = null;
            _source = null;
            if (!owner.ShouldStop(current)) return null;
            if (result is { Blocked: false, Candidate: { } item } && source is not null
                && current.SameViewport(source) && current.SystemTimestamp - source.SystemTimestamp <= TimeSpan.FromSeconds(1)
                && (item.Kind != PickupKind.Gather || reader.AllowsPickup(item.Name)))
                return (source, result);
            _source = current;
            _pending = Task.Run(() => reader.ReadAsync(current, _lifetime.Token), _lifetime.Token);
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _lifetime.Cancel();
                if (_pending is not null) await _pending;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            finally { _lifetime.Dispose(); }
        }
    }

    // Route position is checked before and after harvesting, independently of the interaction HUD.
    public async Task<PickupKind?> InteractAsync(FrameSnapshot observed, CancellationToken token, PickupObservation? result = null)
    {
        var selected = result ?? await recognizer.ReadAsync(observed, token);
        if (!context.Execution.IsObservationCurrent(observed) || selected.Blocked || selected.Candidate is not { } item)
        {
            _nextProbe = context.Execution.Elapsed + TimeSpan.FromMilliseconds(650);
            return null;
        }
        var fresh = await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0), token);
        if (fresh is null || fresh.Id <= observed.Id || !observed.SameViewport(fresh)
            || !context.Execution.IsObservationCurrent(observed) || !context.Execution.IsObservationCurrent(fresh) || !NavigationSession.Fresh(fresh)
            || !await recognizer.ConfirmSelectionAsync(observed, fresh, item, token)
            || !NavigationSession.Fresh(fresh) || !context.Execution.IsObservationCurrent(fresh)
            || item.Kind == PickupKind.Gather && !recognizer.AllowsPickup(item.Name))
        {
            _nextProbe = context.Execution.Elapsed + TimeSpan.FromMilliseconds(100);
            return null;
        }
        try { await context.Input.PressKeyAsync(fresh, GameKey.Interact, token); }
        catch (ObservationInvalidatedException) { return null; }
        context.Log(item.Kind == PickupKind.Gather ? $"拾取：{item.Name}" : item.Name);
        if (item.IsMysteryEgg)
            await EggPickupReward.DismissAsync(context, fresh, recognizer, token);
        else if (item.Kind != PickupKind.Gather)
        {
            if (!await ToolActivity.WaitAsync(context, fresh, item.Kind, recognizer.IsToolActive, token))
            {
                throw new NavigationException("按 F 后未观察到工具效率标记，采集结果待确认，已停步。");
            }
            context.Log("采集动作已结束");
        }
        _nextProbe = context.Execution.Elapsed + TimeSpan.FromMilliseconds(200);
        return item.Kind;
    }

    public async Task<MapPosition?> ConfirmBlockedArrivalAsync(MapPosition target, CancellationToken token)
    {
        var near = await session.LocateMinimapAsync("核对近点位置", token, observationOnly: true);
        if (near.Position is not { } position || !position.SameMap(target) || position.DistanceTo(target) > 8) return null;
        var kind = await InteractAsync(near.Frame, token);
        if (kind is not (PickupKind.Logging or PickupKind.Mining)) return null;
        var after = await session.LocateMinimapAsync("工具采集后重新定位", token, 200, observationOnly: true);
        return after.Position is { } landed && landed.SameMap(target) && landed.DistanceTo(target) <= 10 ? landed : null;
    }

    public async Task<bool> CollectAsync(CancellationToken token)
    {
        var start = context.Execution.Elapsed;
        var last = Stopwatch.GetElapsedTime(0);
        var clear = 0;
        var attempted = false;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                var frame = await context.Frames.ReadAfterAsync(last, deadline.Token);
                last = frame.SystemTimestamp;
                if (!context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame)) continue;
                var check = await recognizer.ReadAsync(frame, deadline.Token, verifyAbsence: true);
                if (!context.Execution.IsObservationCurrent(frame)) { clear = 0; continue; }
                if (check.BlockReason == PickupBlockReason.Excluded) return false;
                if (check.Candidate is not null && !check.Blocked)
                {
                    clear = 0;
                    var kind = await InteractAsync(frame, deadline.Token, check);
                    if (kind is PickupKind.Logging or PickupKind.Mining) return true;
                    attempted |= kind == PickupKind.Gather;
                }
                else
                {
                    clear = !check.Blocked ? clear + 1 : 0;
                    if (clear >= 2 && (attempted || context.Execution.Elapsed - start >= TimeSpan.FromMilliseconds(650))) return false;
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NavigationException("未能确认采集点的交互状态，已停止。");
        }
    }
}
