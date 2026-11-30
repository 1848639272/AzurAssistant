using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Interaction;

internal static class ToolActivity
{
    // The F row disappears at the start of the animation. Only the efficiency badge confirms work.
    internal static async Task<bool> WaitAsync(TaskContext context, FrameSnapshot input, PickupKind kind,
        Func<FrameSnapshot, PickupKind, bool> active, CancellationToken token)
    {
        var after = input.SystemTimestamp;
        var started = false;
        TimeSpan? absentSince = null;
        var begin = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                var frame = await context.Frames.ReadForInputCheckAsync(after, deadline.Token);
                if (frame is null) { absentSince = null; await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(70), deadline.Token); continue; }
                if (frame.SystemTimestamp <= after) continue;
                if (frame.SystemTimestamp - after > TimeSpan.FromMilliseconds(400)) absentSince = null;
                after = frame.SystemTimestamp;
                if (frame.Id <= input.Id || !context.Execution.IsObservationCurrent(frame)
                    || Stopwatch.GetElapsedTime(0) - after > TimeSpan.FromMilliseconds(700)) continue;
                if (frame.WindowHandle != input.WindowHandle || frame.ProcessId != input.ProcessId)
                    throw new InputUnavailableException("采集期间游戏窗口已变化。");
                if (generation != context.Execution.Generation)
                {
                    absentSince = null;
                    generation = context.Execution.Generation;
                }
                if (active(frame, kind)) { started = true; absentSince = null; }
                else if (started)
                {
                    absentSince ??= after;
                    if (after - absentSince >= TimeSpan.FromMilliseconds(500)) return true;
                }
                else if (context.Execution.Elapsed - begin >= TimeSpan.FromSeconds(2)) return false;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(70), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("采集效率标记未能确认结束，已停止操作。");
        }
    }
}
