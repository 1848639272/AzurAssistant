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

    private static double BudgetSpeed(double speed) => Math.Max(50, speed);

    // 松键后重新定位，若已明显靠近且进入读帧预算预留的制动区，交给短步继续核实。
    // 这里只结束连续长按，不确认到达或直接降落。
    internal static double RecheckRadius(double speed, double previous, double distance, bool drifting) =>
        BossApproach.Brake(!drifting && distance < previous - 5 ? BudgetSpeed(speed) : speed);

    // 保留惯性距离和取帧时间。只用于松 W，不能用估算值判定到达。
    internal static TimeSpan ReadBudget(double distance, double speed, TimeSpan age)
    {
        var rate = BudgetSpeed(speed);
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
        try
        {
            var verified = await FlightCourse.VerifyAsync(start, target, DismountDistance,
                ProbeAsync, error => TurnStoppedAsync(session, error, token), context.Log, ExtendedProbeMs);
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
