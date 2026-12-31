using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Ui;

/// <summary>Handle an unambiguous defeat before running an action. Never replay a partially executed action.</summary>
internal sealed class WorldRecoveryTask(IGameTask task, Func<FrameSnapshot, bool> inWorld, bool watch = true) : IGameTask
{
    public string Id => task.Id;
    public string Name => task.Name;
    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);
    private static bool Current(TaskContext context, FrameSnapshot frame) =>
        frame.Width == 1920 && frame.Height == 1080 && context.Execution.IsObservationCurrent(frame) &&
        Now - frame.SystemTimestamp is var age && age >= TimeSpan.Zero && age <= TimeSpan.FromMilliseconds(500);

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var first = await context.Frames.ReadAfterAsync(Now, token);
        var revived = ChallengeSignals.Revive(first) is not null;
        if (revived && !await RecoverAsync(context, first, token))
            return Halt("复苏或返回大世界未确认，已停止，不重复点击");
        if (!watch) return await task.ExecuteAsync(context, token);

        var frames = new GuardedFrames(context);
        try
        {
            var result = await task.ExecuteAsync(context with { Frames = frames }, token);
            if (frames.Detected is null) return result;
        }
        catch (DefeatObserved) { }
        token.ThrowIfCancellationRequested();
        // Wait until the previous operation and its input scopes have unwound before using the lease.
        if (revived) return Halt("再次战败，已停止，未重复复苏");
        var fresh = await context.Frames.ReadAfterAsync(Now, token);
        if (ChallengeSignals.Revive(fresh) is null || !await RecoverAsync(context, fresh, token))
            return Halt("任务中遇到战败，页面变化未确认，已停止");
        return Halt("已复苏并返回大世界，先前位置已失效，请重新开始任务");
    }

    private static TaskResult Halt(string reason) => new(false, reason) { Stopped = true, AllowPageRecovery = false };

    private async Task<bool> RecoverAsync(TaskContext context, FrameSnapshot first, CancellationToken token)
    {
        context.Input.ReleaseAll();
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        int generation = context.Execution.Generation;
        bool Valid(FrameSnapshot frame) => generation == context.Execution.Generation && first.SameViewport(frame)
            && Current(context, frame);
        try
        {
            if (!Valid(first) || ChallengeSignals.Revive(first) is not { } origin) return false;
            var second = await context.Frames.ReadForInputCheckAsync(first.SystemTimestamp + TimeSpan.FromMilliseconds(120), ct);
            if (second is null || second.Id <= first.Id || second.SystemTimestamp <= first.SystemTimestamp ||
                !Valid(second) || ChallengeSignals.Revive(second) is not { } button ||
                Math.Abs(button.X - origin.X) > 4 || Math.Abs(button.Y - origin.Y) > 4) return false;
            ct.ThrowIfCancellationRequested();
            context.Log("已连续确认挑战失败和复苏按钮，点击复苏一次");
            await context.Input.ClickAsync(second, button, ct);
            var after = Now;
            long id = second.Id;
            FrameSnapshot? world = null;
            while (true)
            {
                var next = await context.Frames.ReadAfterAsync(after, ct);
                if (generation != context.Execution.Generation || !first.SameViewport(next)) return false;
                if (next.Id <= id || next.SystemTimestamp <= after) { world = null; continue; }
                id = next.Id;
                after = next.SystemTimestamp;
                if (!Valid(next) || ChallengeSignals.Revive(next) is not null || !inWorld(next))
                { world = null; continue; }
                world ??= next;
                if (next.SystemTimestamp - world.SystemTimestamp >= TimeSpan.FromMilliseconds(400))
                {
                    context.Log("复苏后已确认返回大世界，重新观察当前位置");
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private sealed class DefeatObserved : Exception;
    private sealed class GuardedFrames(TaskContext owner) : IFrameFeed
    {
        private FrameSnapshot? _detected;
        private long _nextCheck;
        public FrameSnapshot? Detected => Volatile.Read(ref _detected);
        private FrameSnapshot Check(FrameSnapshot frame)
        {
            if (Detected is not null) throw new DefeatObserved();
            if (!Current(owner, frame) || frame.SystemTimestamp.Ticks < Interlocked.Read(ref _nextCheck)) return frame;
            Interlocked.Exchange(ref _nextCheck, (frame.SystemTimestamp + TimeSpan.FromMilliseconds(180)).Ticks);
            if (ChallengeSignals.Revive(frame) is null) return frame;
            Interlocked.CompareExchange(ref _detected, frame, null);
            throw new DefeatObserved();
        }
        public async Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token) =>
            Check(await owner.Frames.ReadAfterAsync(timestamp, token));
        public async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan timestamp, CancellationToken token) =>
            await owner.Frames.ReadForInputCheckAsync(timestamp, token) is { } frame ? Check(frame) : null;
    }
}
