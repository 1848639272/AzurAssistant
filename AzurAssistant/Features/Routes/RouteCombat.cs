using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Combat;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteEncounter(FrameSnapshot frame) : Exception
{
    public FrameSnapshot Frame { get; } = frame;
}

internal sealed class RouteCombatException(string reason) : Exception(reason);

/// <summary>Interrupts the current travel operation without starting another runner or issuing input from a frame callback.</summary>
internal sealed class RouteCombat(TaskContext owner, CombatTemplate template, Func<FrameSnapshot, bool> worldHud) : IFrameFeed
{
    private readonly Lazy<TemplateCatalog> _signals = new(() =>
        new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", "preview-actions")));
    public bool Watching { get; set; }
    public async Task<FrameSnapshot> ReadAfterAsync(TimeSpan after, CancellationToken token)
    {
        var frame = await owner.Frames.ReadAfterAsync(after, token);
        Inspect(frame, after);
        return frame;
    }
    public async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan after, CancellationToken token)
    {
        var frame = await owner.Frames.ReadForInputCheckAsync(after, token);
        Inspect(frame, after);
        return frame;
    }

    private void Inspect(FrameSnapshot? frame, TimeSpan after)
    {
        if (Watching && frame is not null && frame.SystemTimestamp > after && NavigationSession.Fresh(frame) &&
            owner.Execution.IsObservationCurrent(frame) && worldHud(frame) && (EnemyHealthBars.Visible(frame) || CombatHud.BreakPrompt(frame)))
            throw new RouteEncounter(frame);
    }

    public async Task CheckBoundaryAsync(CancellationToken token)
    {
        Watching = true;
        try { await ReadForInputCheckAsync(System.Diagnostics.Stopwatch.GetElapsedTime(0), token); }
        finally { Watching = false; }
    }

    public async Task FightAsync(FrameSnapshot initial, CancellationToken token, bool locked = false)
    {
        // This rotation belongs to one confirmed encounter, including its HUD-less skill animations.
        var rotation = new FieldCombat(template, worldHud, resetAfterGap: false, followLock: locked);
        var clear = new FieldClearConfirmation();
        var previous = initial;
        var generation = owner.Execution.Generation;
        using var budget = owner.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            while (true)
            {
                var ct = budget.Token;
                await owner.Execution.WaitAsync(ct);
                var frame = await owner.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, ct);
                if (generation != owner.Execution.Generation)
                {
                    generation = owner.Execution.Generation;
                    clear.Reset();
                }
                if (frame is not null && !initial.SameViewport(frame))
                    throw new RouteCombatException("战斗中游戏视口已改变，路线已停止。");
                if (frame is null || frame.Id <= previous.Id || frame.SystemTimestamp <= previous.SystemTimestamp ||
                    !NavigationSession.Fresh(frame) || !owner.Execution.IsObservationCurrent(frame))
                    clear.Reset();
                else
                {
                    previous = frame;
                    var world = worldHud(frame);
                    if (!world) rotation.SuspendStrategy();
                    var fighting = world && await rotation.ObserveAsync(frame, owner, ct);
                    var pending = world && rotation.ConfirmingTarget;
                    var clearWorld = world && (!fighting || pending) && _signals.Value.Match(frame, "combat-combo") is null;
                    if (clear.Observe(frame.SystemTimestamp, clearWorld, pending)) return;
                    if (clearWorld && !pending && !locked) await rotation.SearchViewAsync(frame, owner, ct);
                }
                await owner.Execution.DelayAsync(TimeSpan.FromMilliseconds(70), ct);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new RouteCombatException("五分钟内未能确认脱战，路线已停止。"); }
        finally { owner.Input.ReleaseAll(); }
    }
}

internal sealed class FieldClearConfirmation
{
    private TimeSpan? _first, _last;
    private int _count;
    public void Reset() { _first = _last = null; _count = 0; }
    public bool Observe(TimeSpan stamp, bool clear, bool pending = false)
    {
        if (_last is { } previous && (stamp <= previous || stamp - previous > TimeSpan.FromMilliseconds(800))) Reset();
        if (!clear) { Reset(); return false; }
        // A single unconfirmed flash neither cancels the observed quiet interval nor completes it.
        if (pending) return false;
        _first ??= stamp;
        _last = stamp;
        return ++_count >= 3 && stamp - _first.Value >= TimeSpan.FromSeconds(3);
    }
}
