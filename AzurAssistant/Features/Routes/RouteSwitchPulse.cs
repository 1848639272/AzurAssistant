using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteSwitchPulse(TaskContext context, TimeSpan interval, RouteSwitchGate gate,
    Func<FrameSnapshot, bool> hasWorldHud)
{
    private int _slot = 1;

    public async Task RunAsync(CancellationToken token)
    {
        var next = gate.ActiveElapsed + interval;
        while (true)
        {
            await context.Execution.WaitAsync(token);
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
                if (gate.CanSwitch && NavigationSession.Fresh(frame) && hasWorldHud(frame)
                    && await gate.TrySwitchAsync(() => context.Input.TapSlotKeyAsync(frame, _slot, observationBudget.Token), observationBudget.Token))
                {
                    context.Log($"定时切换角色：切换到 {_slot}（间隔 {interval.TotalSeconds:g} 秒）");
                    _slot = _slot % 3 + 1;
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
