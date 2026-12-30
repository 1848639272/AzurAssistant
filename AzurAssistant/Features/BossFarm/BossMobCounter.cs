using AzurAssistant.Contracts;
using AzurAssistant.Game.Combat;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

internal enum CounterResult { Resume, BossVisible, Hold }

/// <summary>仅在一次确认击杀后的刷新窗口内有效，不持有点位进度、统计或 Boss 战斗实例。</summary>
internal sealed class BossMobCounter
{
    private sealed class HoldInterrupted : Exception;

    // 与 Boss 共用一个输入租约。重击期间只读新帧，先撤销并等待原手势释放，再交回主流程。
    private sealed class CounterInput(TaskContext owner, Func<FrameSnapshot, bool> canContinue) : IGameInput
    {
        public Task ActivateAsync(CancellationToken token) => owner.Input.ActivateAsync(token);
        public Task ClickAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token) =>
            owner.Input.ClickAsync(frame, point, token);
        public Task PressKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token) =>
            owner.Input.PressKeyAsync(frame, key, token);
        public void ReleaseAll() => owner.Input.ReleaseAll();

        public async Task HoldCurrentMouseAsync(FrameSnapshot frame, TimeSpan duration, CancellationToken token)
        {
            if (duration <= TimeSpan.FromMilliseconds(150))
            {
                await owner.Input.HoldCurrentMouseAsync(frame, duration, token);
                return;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var hold = owner.Input.HoldCurrentMouseAsync(frame, duration, stop.Token);
            try
            {
                while (!hold.IsCompleted)
                {
                    await Task.WhenAny(hold, Task.Delay(90, token));
                    token.ThrowIfCancellationRequested();
                    if (hold.IsCompleted) break;
                    var fresh = await owner.Frames.ReadForInputCheckAsync(frame.SystemTimestamp, token);
                    if (fresh == null || fresh.Id <= frame.Id || fresh.SystemTimestamp <= frame.SystemTimestamp ||
                        !canContinue(fresh) || !EnemyHealthBars.Visible(fresh) ||
                        fresh.Pixels.Span.SequenceEqual(frame.Pixels.Span)) throw new HoldInterrupted();
                    frame = fresh;
                }
            }
            finally
            {
                if (!hold.IsCompleted) stop.Cancel();
                try { await hold; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
        }
    }

    private readonly TaskContext fight;
    private readonly Func<FrameSnapshot, bool> world;
    private readonly CombatTemplate template;
    private readonly TimeSpan expires;
    private readonly SwitchMonitor switches = new();

    private BossMobCounter(TaskContext fight, Func<FrameSnapshot, bool> world, CombatTemplate template, TimeSpan expires)
    {
        this.fight = fight;
        this.world = world;
        this.template = template;
        this.expires = expires;
    }

    internal static BossMobCounter? Create(bool enabled, BossPointProgress progress, TaskContext fight,
        Func<FrameSnapshot, bool> world, CombatTemplate template) =>
        enabled && progress.NeedsCentreReturn && progress.RespawnDeadline is { } end && fight.Execution.Elapsed < end
            ? new(fight, world, template, end) : null;

    private bool Current(FrameSnapshot frame) =>
        NavigationSession.Fresh(frame) && fight.Execution.IsObservationCurrent(frame);

    // Route decisions require a measured position. In the final ten seconds a real
    // nearby threat takes priority even when movement is still in progress.
    internal static bool PrioritizeCounter(double distance, TimeSpan remaining) =>
        remaining > TimeSpan.Zero && (remaining <= TimeSpan.FromSeconds(10) ||
            double.IsFinite(distance) && distance <= 25);

    internal bool DuringReturn(FrameSnapshot frame, double distance) =>
        PrioritizeCounter(distance, expires - fight.Execution.Elapsed) && CanStart(frame);

    internal bool Engaged { get; private set; }

    internal bool CanStart(FrameSnapshot frame) =>
        fight.Execution.Elapsed < expires && Current(frame) && !EnemyHealthBars.BossGauge(frame)
        && EnemyHealthBars.Visible(frame) && world(frame);

    internal async Task<CounterResult> RunAsync(FrameSnapshot first, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Engaged = false;
        var clock = fight.Execution;
        var generation = clock.Generation;
        var remaining = expires - clock.Elapsed;
        if (remaining <= TimeSpan.Zero || !Current(first)) return CounterResult.Hold;
        using var deadline = clock.CreateDeadline(token);
        deadline.CancelAfter(remaining);
        var ct = deadline.Token;
        var previous = first;
        var lastValid = clock.Elapsed;
        TimeSpan? quiet = null;
        FieldCombat? rotation = null;
        bool bossSeen = false;

        // 旧版连点模板会在一次普攻内部另取新帧。此处也要截断，避免连点越过刷新边界。
        bool CanContinue(FrameSnapshot frame)
        {
            if (generation != clock.Generation || !first.SameViewport(frame)) throw new ObservationInvalidatedException();
            if (!Current(frame) || clock.Elapsed >= expires) return false;
            if (EnemyHealthBars.BossGauge(frame))
            {
                bossSeen = EnemyHealthBars.BossFrameOnly(frame);
                return false;
            }
            return world(frame);
        }

        CounterResult YieldToBoss()
        {
            fight.Log("反击期间发现 Boss 刷新，停止清怪并重新确认 Boss 血条");
            return CounterResult.BossVisible;
        }

        var combatContext = fight with { Input = new CounterInput(fight, CanContinue) };
        fight.Input.ReleaseAll();
        try
        {
            while (clock.Elapsed < expires)
            {
                await clock.DelayAsync(TimeSpan.FromMilliseconds(90), ct);
                await clock.WaitAsync(ct);
                var frame = await fight.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, ct);
                ct.ThrowIfCancellationRequested();
                if (generation != clock.Generation) throw new ObservationInvalidatedException();
                if (frame is null || frame.Id <= previous.Id || frame.SystemTimestamp <= previous.SystemTimestamp ||
                    !Current(frame))
                {
                    if (rotation is null) return CounterResult.Resume;
                    rotation.SuspendStrategy();
                    quiet = null;
                    if (clock.Elapsed - lastValid >= TimeSpan.FromSeconds(2)) return CounterResult.Hold;
                    continue;
                }
                if (!first.SameViewport(frame)) throw new ObservationInvalidatedException();
                if (BossSignals.Revive(frame) != null) throw new BossStepRetry("反击期间战败", frame);
                var bars = EnemyHealthBars.Read(frame);
                if (bars.Boss) return YieldToBoss();
                var gap = frame.SystemTimestamp - previous.SystemTimestamp;
                bool frozen = frame.Pixels.Span.SequenceEqual(previous.Pixels.Span);
                previous = frame;
                if (gap > TimeSpan.FromMilliseconds(800))
                {
                    if (rotation is null) return CounterResult.Resume;
                    quiet = null;
                    rotation.SuspendStrategy();
                }
                if (bars.Gauge || frozen || !world(frame))
                {
                    // 空槽、重复画面和遮挡都不能确认目标或清场。
                    if (rotation is null) return CounterResult.Resume;
                    quiet = null;
                    rotation.SuspendStrategy();
                    if (clock.Elapsed - lastValid >= TimeSpan.FromSeconds(3)) return CounterResult.Hold;
                    continue;
                }
                lastValid = clock.Elapsed;
                if (!bars.Floating)
                {
                    if (rotation is null) return CounterResult.Resume;
                    rotation.SuspendStrategy();
                    quiet ??= frame.SystemTimestamp;
                    if (frame.SystemTimestamp - quiet.Value >= TimeSpan.FromSeconds(2))
                    {
                        fight.Log("小怪血条持续消失，结束反击，重新确认战位或等待刷新");
                        return CounterResult.Resume;
                    }
                    continue;
                }
                if (rotation is null)
                {
                    fight.Log("战后连续确认小怪血条，使用当前战斗模板反击，不计入 Boss 击杀");
                    Engaged = true;
                    rotation = new FieldCombat(template, CanContinue, resetAfterGap: false, switches: switches);
                }
                quiet = null;
                if (!Current(frame) || clock.Elapsed >= expires) continue;
                await rotation.ObserveAsync(frame, combatContext, ct);
                if (bossSeen) return YieldToBoss();
            }
        }
        catch (HoldInterrupted)
        {
            token.ThrowIfCancellationRequested();
            return bossSeen ? YieldToBoss() : CounterResult.Hold;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && ct.IsCancellationRequested)
        {
            // 只消耗击杀时已经开始的刷新窗口，不以反击时间续期。
        }
        finally
        {
            fight.Input.ReleaseAll();
            rotation?.SuspendStrategy();
            switches.Interrupt();
        }
        token.ThrowIfCancellationRequested();
        fight.Log("刷新等待时间已到，结束反击并复核 Boss");
        return CounterResult.Resume;
    }
}
