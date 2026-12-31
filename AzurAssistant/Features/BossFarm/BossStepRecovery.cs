using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

internal enum BossStepResult { Completed, Relocate, BossVisible }
internal sealed class BossStepRetry(string message, FrameSnapshot? defeat = null) : Exception(message)
{
    public FrameSnapshot? Defeat { get; } = defeat;
}

// An interrupted step has unknown displacement. Only a new observation can authorize further movement.
internal sealed class BossStepRecovery
{
    private int consecutive;
    internal async Task<BossStepResult> MoveAsync(TaskContext context, FrameSnapshot basis, GameKey key,
        TimeSpan duration, CancellationToken token)
    {
        var execution = context.Execution;
        var generation = execution.Generation;
        try
        {
            await context.Input.HoldKeyAsync(basis, key, duration, token);
            consecutive = 0;
            return BossStepResult.Completed;
        }
        catch (MovementFrameExpiredException ex)
        {
            context.Input.ReleaseAll();
            var after = Stopwatch.GetElapsedTime(0);
            context.Log($"{ex.Message} 按键 {key}，计划 {duration.TotalMilliseconds:F0}ms，重新确认战败、血条和位置");
            for (int i = 0; i < 5; i++)
            {
                token.ThrowIfCancellationRequested();
                if (generation != execution.Generation) throw new ObservationInvalidatedException();
                var frame = await context.Frames.ReadForInputCheckAsync(after, token);
                token.ThrowIfCancellationRequested();
                if (generation != execution.Generation) throw new ObservationInvalidatedException();
                if (frame != null && frame.SystemTimestamp > after && NavigationSession.Fresh(frame)
                    && execution.IsObservationCurrent(frame))
                {
                    if (!frame.SameViewport(basis)) throw new ObservationInvalidatedException();
                    if (BossSignals.Revive(frame) != null) throw new BossStepRetry("移动中战败", frame);
                    if (EnemyHealthBars.BossFrameOnly(frame)) return BossStepResult.BossVisible;
                    if (++consecutive > 2) throw new BossStepRetry("连续三次移动画面过期");
                    context.Log($"移动中断，丢弃原坐标并重新定位（{consecutive}/2）");
                    return BossStepResult.Relocate;
                }
                await execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
            }
            throw new BossStepRetry("松键后未取得有效新画面");
        }
    }
}
