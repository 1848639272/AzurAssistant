using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.BossFarm;

// 每段航线独立记账，输入重试不重置纠偏次数。
internal sealed class FlightCourse
{
    internal const int LocalProbeMs = 500;
    internal const int CloudProbeMs = 600;
    private bool recovered;
    internal bool TryRecover()
    {
        if (recovered) return false;
        recovered = true;
        return true;
    }

    // 保留惯性距离和取帧时间。只用于松 W，不能用估算值判定到达。
    internal static TimeSpan ReadBudget(double distance, double speed, TimeSpan age)
    {
        var rate = Math.Max(50, speed);
        var remaining = Math.Max(.45, (distance - BossApproach.Brake(rate) - 15) / rate) - age.TotalSeconds;
        var cap = distance <= 320 ? .45 : 3.5;
        return TimeSpan.FromSeconds(Math.Clamp(remaining, 0, cap));
    }

    // 定位可能卡在单帧识别里。到时先松键，再等识别任务退出，超时结果一律丢弃。
    internal static async Task<NavigationObservation?> ReadMovingAsync(TimeSpan budget,
        IContinuousKeyHold hold, Func<CancellationToken, Task<NavigationObservation?>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (budget <= TimeSpan.Zero)
        {
            hold.Dispose();
            return null;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var release = limit.Token.Register(() =>
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        });
        limit.CancelAfter(budget);
        NavigationObservation? observed;
        try { observed = await read(limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        { return null; }
        release.Dispose();
        token.ThrowIfCancellationRequested();
        return limit.IsCancellationRequested ? null : observed;
    }

    internal static bool CanProbeAfterTurn(double previousError, double residual) =>
        double.IsFinite(residual) && Math.Abs(residual) <= 45 &&
        Math.Abs(residual) < Math.Abs(previousError) - 15;

    internal static async Task<MapPosition?> VerifyAsync(MapPosition start, MapPosition target,
        double radius, Func<int, Task<MapPosition>> probe, Func<double, Task> turn, Action<string> log,
        int extendedProbeMs = LocalProbeMs)
    {
        // 最多一次转向。若第一次位移太小，只加长一次探测，禁止凭噪声转向。
        var from = start;
        bool turned = false, longer = false;
        for (var i = 0; i < 3; i++)
        {
            var distance = from.DistanceTo(target);
            if (!from.SameMap(target) || !double.IsFinite(distance)) return null;
            if (distance <= radius) return from;
            var duration = longer ? extendedProbeMs : 400;
            var to = await probe(duration);
            if (!to.SameMap(target)) return null;
            var moved = from.DistanceTo(to);
            log($"航向复核第 {i + 1} 步，试飞 {duration} 毫秒，复测位移 {moved:F2}");
            var remaining = to.DistanceTo(target);
            if (!double.IsFinite(remaining) || !double.IsFinite(moved) || moved > 85) return null;
            if (remaining <= radius) return to;
            if (moved < 6)
            {
                if (longer || turned) return null;
                longer = true;
                from = to;
                continue;
            }
            var error = CameraSteering.Difference(CameraSteering.Bearing(to, target),
                CameraSteering.Bearing(from, to));
            log($"航向试飞 {i+1}，距离 {distance:F1} → {remaining:F1}，偏差 {error:F0}°");
            if (Math.Abs(error) <= 18 && remaining < distance - 2) return to;
            if (turned || i == 2) return null;
            await turn(error);
            turned = true;
            longer = false;
            from = to;
        }
        return null;
    }
}

public sealed partial class BossFlyMover
{
    internal int ExtendedProbeMs { get; init; } = FlightCourse.LocalProbeMs;

    private async Task<MapPosition> VerifyCourseAsync(NavigationSession session, MapPosition target,
        MapPosition start, CancellationToken token)
    {
        context.Input.ReleaseAll();
        var from = start;
        async Task<MapPosition> ProbeAsync(int milliseconds)
        {
            await RequireStateAsync(session, token, MountState.Flying);
            var frame = await FreshFrameAsync(session, token);
            CheckBar(frame);
            // Even a partial probe is followed by a mandatory stationary map fix below.
            await InterruptedStepAsync(frame, GameKey.Forward, TimeSpan.FromMilliseconds(milliseconds), token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(850), token);
            var anchor = await MapFixAsync(session, target, from.DistanceTo(target), token);
            return from = anchor.Position;
        }
        async Task CorrectAsync(double error)
        {
            await TurnStoppedAsync(session, error, token);
            if (Math.Abs(error) < 100) return;
            // A large turn can be clipped by cloud input. Never probe blindly in reverse.
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(600), token);
            var fix = await MapFixAsync(session, target, from.DistanceTo(target), token);
            if (!fix.HasConfirmedHeading || from.DistanceTo(fix.Position) > 5)
                throw new LostApproachException("反向纠偏后位置或朝向不稳定，停止试飞");
            var residual = CameraSteering.Difference(CameraSteering.Bearing(fix.Position,target),
                fix.FacingDegrees!.Value - 90);
            context.Log($"反向纠偏后实测剩余偏差 {residual:F1}°");
            if (!FlightCourse.CanProbeAfterTurn(error,residual))
                throw new LostApproachException("反向纠偏后仍偏离，停止试飞");
            if (Math.Abs(residual)>12) await TurnStoppedAsync(session,residual,token);
        }
        try
        {
            var verified = await FlightCourse.VerifyAsync(start, target, DismountDistance,
                ProbeAsync, CorrectAsync, context.Log, ExtendedProbeMs);
            if (verified is null) throw new LostApproachException("大地图试飞未确认航向，停止移动");
            context.Log($"大地图试飞复核完成，距目标 {verified.DistanceTo(target):F1}");
            return verified;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is NavigationException or InputUnavailableException)
        {
            throw new LostApproachException($"航向复核中断，停止移动。{ex.Message}");
        }
        finally { context.Input.ReleaseAll(); }
    }
}
