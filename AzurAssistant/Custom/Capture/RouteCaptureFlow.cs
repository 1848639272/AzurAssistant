using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal enum VisitOutcome { Captured, RecordedExitRecovered, NoGold, CardUnverified, TargetUnverified }
internal sealed class TargetUnverifiedException : Exception;
internal sealed class CardExitException(bool missing) : Exception
{
    internal bool Missing => missing;
}
internal sealed class CaptureInterruptedException(string reason) : NavigationException(reason);
internal sealed class CaptureResourceException(string reason) : NavigationException(reason);

// Recovery retains the original target. A recorded settlement is the commit point.
internal static class RouteCaptureFlow
{
    internal static async Task<VisitOutcome> RunAsync(TaskContext context,
        Func<CancellationToken,Task<bool>> visit, Func<bool> recorded,
        Func<CancellationToken,Task> confirmWorld, Func<CancellationToken,Task> rejoin, CancellationToken token,
        Func<CancellationToken,Task>? reacquire = null, Func<bool>? entered = null, Action? disableCapture = null)
    {
        var outcome = VisitOutcome.Captured;
        for (var failures = 0; ; )
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (failures > 0)
                {
                    if (recorded() || entered?.Invoke() == true) await confirmWorld(token);
                    token.ThrowIfCancellationRequested();
                    if (recorded()) { outcome = VisitOutcome.RecordedExitRecovered; break; }
                    if (reacquire is not null) await reacquire(token);
                    token.ThrowIfCancellationRequested();
                }
                var caught = await visit(token);
                token.ThrowIfCancellationRequested();
                if (caught) break;
                throw new CaptureInterruptedException("捕捉阶段未完成");
            }
            catch (TargetUnverifiedException) when (!recorded() && !token.IsCancellationRequested)
            {
                outcome = VisitOutcome.TargetUnverified;
                context.Log("特殊目标未确认，已退出星结，本次未投卡，跳过并返航");
                break;
            }
            catch (CardExitException exit) when (!recorded() && !token.IsCancellationRequested)
            {
                outcome = exit.Missing ? VisitOutcome.NoGold : VisitOutcome.CardUnverified;
                if (exit.Missing) disableCapture?.Invoke();
                context.Log(exit.Missing ? "没有金色星结卡，本航线停止自动捕捉，返回常规巡航" : "金卡选择未确认，跳过本次捕捉，接回路线");
                break;
            }
            catch (Exception ex) when (RouteRecovery.Decide(RoutePhase.Capture,ex,token) == RouteDecision.Retry)
            {
                if (failures >= 2) throw new CaptureResourceException($"捕捉连续三次未恢复，停止并保留断点。{ex.Message}");
                var phase = recorded() ? RoutePhase.WorldExit : RoutePhase.Capture;
                await RouteRecovery.BackoffAsync(context,phase,++failures,ex,token);
            }
            finally { context.Input.ReleaseAll(); }
        }
        await RouteRecovery.ReobserveAsync(context, RoutePhase.Rejoin, async ct =>
        {
            using var deadline = context.Execution.CreateDeadline(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            try { await rejoin(deadline.Token); }
            finally { context.Input.ReleaseAll(); }
            return true;
        },token);
        return outcome;
    }
}
