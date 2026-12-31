using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal enum RoutePhase { Resume, Movement, Flight, Capture, WorldExit, Rejoin, Combat, Teleport, Action }
internal enum RouteDecision { Retry, AwaitConfirmation, StopObstacle, Propagate }

// A caller may only retry a stage that starts from a fresh observation.
internal static class RouteRecovery
{
    internal static RouteDecision Decide(RoutePhase phase, Exception error, CancellationToken token)
    {
        if (token.IsCancellationRequested || error is UserContentionException or ElevationRequiredException)
            return RouteDecision.Propagate;
        if (error is CaptureWallStuckException) return RouteDecision.StopObstacle;
        if (error is CaptureCruiseStopUnconfirmedException or CoveredTeleportException or TeleportRecoveryException or CaptureHomeTurnRecoveryException)
            return RouteDecision.AwaitConfirmation;
        if (error is CaptureResourceException) return RouteDecision.Propagate;
        if (phase == RoutePhase.Capture && error is NavigationException) return RouteDecision.Retry;
        if (error is NavigationException and not (NavigationWaitTimeoutException or MinimapUnavailableException
            or TerrainObservationException)) return RouteDecision.AwaitConfirmation;
        if (error is not (NavigationException or ObservationInvalidatedException or MovementFrameTimeoutException
            or ExpiredInputFrameException or ForegroundLostException or TimeoutException or OperationCanceledException))
            return RouteDecision.Propagate;
        return phase switch
        {
            RoutePhase.Capture => RouteDecision.Retry,
            RoutePhase.Teleport or RoutePhase.Action or RoutePhase.Combat => RouteDecision.AwaitConfirmation,
            _ => RouteDecision.Retry
        };
    }

    internal static bool CanRecoverStep(Exception error, bool sentTeleport, bool movement, int failures,
        CancellationToken token)
    {
        if (token.IsCancellationRequested || error is UserContentionException or CaptureWallStuckException
            or CaptureCruiseStopUnconfirmedException or CaptureHomeTurnRecoveryException) return false;
        // An issued teleport retains its attempt. MapTeleporter will verify arrival only.
        if (sentTeleport && error is (NavigationException or NavigationViewportChangedException)) return true;
        if (error is TeleportRecoveryException or CoveredTeleportException) return false;
        if (movement && Decide(RoutePhase.Movement,error,token) == RouteDecision.Retry) return true;
        return failures < 3 && error is (NavigationException or InputUnavailableException or InterruptedDragException or OperationCanceledException);
    }

    internal static async Task BackoffAsync(TaskContext context, RoutePhase phase, int failures, Exception error, CancellationToken token)
    {
        context.Input.ReleaseAll();
        token.ThrowIfCancellationRequested();
        if (failures <= 3 || failures % 10 == 0)
            context.Log($"路线恢复 [{phase}] 第 {failures} 次，{error.GetType().Name}，{error.Message}");
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(250 << Math.Clamp(failures-1,0,4)),token);
        await context.Execution.WaitAsync(token);
    }

    internal static async Task<T> RunStageAsync<T>(TaskContext context, Func<Task<T>> run,
        Action invalidate, Func<string> instruction, CancellationToken token, Func<bool>? requiresConfirmation = null)
    {
        var failures = 0;
        requiresConfirmation ??= () => false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return await run(); }
            catch (Exception error) when (context.Execution is AzurAssistant.Runtime.TaskPauseController &&
                !token.IsCancellationRequested &&
                error is not (CaptureWallStuckException or CaptureLandingAlignmentException or UserContentionException or CaptureResourceException) &&
                error is NavigationException or RouteCombatException or InputUnavailableException or TimeoutException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (error is not (CaptureCruiseStopUnconfirmedException or CoveredTeleportException or TeleportRecoveryException or CaptureHomeTurnRecoveryException)
                    && !requiresConfirmation())
                {
                    await BackoffAsync(context,RoutePhase.Movement,++failures,error,token);
                    invalidate();
                    continue;
                }
                var pause = (AzurAssistant.Runtime.TaskPauseController)context.Execution;
                if (await pause.PauseOnlyAsync(context.Input.ReleaseAll,token) == PauseToggleResult.None) throw;
                context.Log($"路线已暂停 [{error.GetType().Name}] {error.Message}。{instruction()}");
                await pause.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                invalidate();
            }
        }
    }

    internal static async Task<T> ReobserveAsync<T>(TaskContext context, RoutePhase phase,
        Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        for (var failures = 0; ; )
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var value = await operation(token);
                token.ThrowIfCancellationRequested();
                return value;
            }
            catch (Exception ex) when (Decide(phase,ex,token) == RouteDecision.Retry)
            {
                if (phase == RoutePhase.Rejoin && failures >= 2) throw new CaptureResourceException($"返航三次未确认，停止并保留断点。{ex.Message}");
                await BackoffAsync(context,phase,++failures,ex,token);
            }
        }
    }
}
