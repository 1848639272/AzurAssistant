using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteSwitchPulse(TaskContext context, TimeSpan interval, RouteSwitchGate gate,
    Func<CancellationToken, Task<NavigationObservation?>> observe)
{
    private int _slot = 1;

    public async Task RunAsync(CancellationToken token)
    {
        var next = context.Execution.Elapsed + interval;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            var now = context.Execution.Elapsed;
            if (now < next)
            {
                await context.Execution.DelayAsync(next - now, token);
                continue;
            }
            next = context.Execution.Elapsed + interval;
            if (!gate.CanSwitch) continue;

            NavigationObservation? observation;
            try { observation = await observe(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                context.Log("定时切换角色观察失败：" + ex.Message);
                continue;
            }
            if (observation is not { Page: NavigationPage.World } || !NavigationSession.Fresh(observation.Frame)) continue;
            if (!gate.CanSwitch) continue;

            try
            {
                await context.Input.TapSlotKeyAsync(observation.Frame, _slot, token);
                context.Log($"定时切换角色：切换到 {_slot}（间隔 {interval.TotalSeconds:g} 秒）");
                _slot = _slot % 3 + 1;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { context.Log("定时切换角色已跳过：" + ex.Message); }
        }
    }
}
