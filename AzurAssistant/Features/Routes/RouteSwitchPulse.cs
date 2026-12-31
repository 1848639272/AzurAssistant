using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

/// <summary>定时切换角色脉冲：用户口径（2026-12-22）只在自动巡航期间切换（间隔 3 秒，触发扫描），
/// 普通逐点移动不切——切角色会打断移动造成走走停停。cruiseActive 由路线任务在巡航段置位/复位。</summary>
internal sealed class RouteSwitchPulse(TaskContext context, TimeSpan interval, RouteSwitchGate gate,
    Func<FrameSnapshot, bool> hasWorldHud, Func<bool>? cruiseActive = null, Action? onScan = null)
{
    private int _slot = 1;

    // Both callers own the same switch gate while sending the tap.
    internal async Task<int> TapNextAsync(FrameSnapshot frame, CancellationToken token)
    {
        var slot = _slot;
        await context.Input.TapSlotKeyAsync(frame, slot, token);
        _slot = slot % 3 + 1;
        return slot;
    }

    public async Task RunAsync(CancellationToken token)
    {
        var next = gate.ActiveElapsed + interval;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            // 仅巡航期间切换：非巡航时保持轮询（200ms）等待进入巡航，进入后剩余间隔已过会立即切一次（= 进入巡航即切换）。
            if (cruiseActive is not null && !cruiseActive())
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                continue;
            }
            var remaining = next - gate.ActiveElapsed;
            if (remaining > TimeSpan.Zero || !gate.CanSwitch)
            {
                await context.Execution.DelayAsync(remaining > TimeSpan.Zero
                    ? remaining : TimeSpan.FromMilliseconds(200), token);
                continue;
            }

            try
            {
                using var observationBudget = context.Execution.CreateDeadline(token);
                observationBudget.CancelAfter(TimeSpan.FromSeconds(1));
                var frame = await context.Frames.ReadAfterAsync(Stopwatch.GetElapsedTime(0), observationBudget.Token);
                var slot = 0;
                if (gate.CanSwitch && NavigationSession.Fresh(frame) && hasWorldHud(frame)
                    && await gate.TrySwitchAsync(async () =>
                    {
                        if (cruiseActive?.Invoke() != false) slot = await TapNextAsync(frame, observationBudget.Token);
                    }, observationBudget.Token) && slot != 0)
                {
                    context.Log($"定时切换角色（自动巡航中）：切换到 {slot}（间隔 {interval.TotalSeconds:g} 秒）");
                    onScan?.Invoke();
                    next = gate.ActiveElapsed + interval;
                    continue;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (InputUnavailableException) { }

            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
        }
    }
}
