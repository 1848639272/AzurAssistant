using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

/// <summary>Probes four on-foot headings using the character arrow as turn feedback.</summary>
internal sealed class RouteEnemySweep(TaskContext context, INavigationRecognizer navigation, RouteCombat combat)
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(90);
    private const double HeadingTolerance = 10;
    private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

    internal async Task RunAsync(CancellationToken token)
    {
        var generation = context.Execution.Generation;
        try
        {
            var frame = await ReadWorldAsync(Now, token);
            var pose = await SyncHeadingAsync(frame, generation, token);
            var start = pose.Heading;
            double? gain = null;
            var fights = 0;
            for (var side = 0; side < 4; side++)
            {
                var desired = (start + side * 90) % 360;
                while (true)
                {
                    (pose, gain) = await FaceAsync(pose, desired, gain, generation, token);
                    context.Log($"索敌方向 {side + 1}/4，箭头 {pose.Heading:F1}°，目标 {desired:F1}°");
                    var locked = await ProbeAsync(pose.Frame, generation, token);
                    if (locked is null) break;
                    if (++fights > 20) throw new RouteCombatException("索敌清怪持续遇敌，未能确认该点位已清空。");
                    context.Log("已确认锁定，执行路线战斗模板");
                    await combat.FightAsync(locked, token, locked: true);
                    context.Log($"已确认脱战，复查索敌方向 {side + 1}/4");
                    frame = await ReadWorldAsync(Now, token);
                    CheckFrame(locked, frame, generation);
                    pose = await SyncHeadingAsync(frame, generation, token);
                }
            }
        }
        finally { context.Input.ReleaseAll(); }
    }

    private async Task<((FrameSnapshot Frame, double Heading) Pose, double? Gain)> FaceAsync(
        (FrameSnapshot Frame, double Heading) pose, double desired, double? gain, int generation,
        CancellationToken token)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var error = CameraSteering.Difference(desired, pose.Heading);
            if (Math.Abs(error) <= HeadingTolerance)
            {
                var frame = await ReadWorldAsync(pose.Frame.SystemTimestamp, token);
                CheckFrame(pose.Frame, frame, generation);
                return ((frame, pose.Heading), gain);
            }
            var dx = gain is { } calibrated ? CameraSteering.MouseDelta(Math.Clamp(error, -100, 100), calibrated)
                : Math.Sign(error) * (attempt == 0 ? 96 : 160);
            var sent = 0;
            var current = pose.Frame;
            while (sent != dx)
            {
                var next = await ReadWorldAsync(current.SystemTimestamp, token);
                CheckFrame(pose.Frame, next, generation);
                var packet = Math.Clamp(dx - sent, -192, 192);
                await context.Input.MovePointerRelativeAsync(next, packet, 0, token);
                sent += packet;
                current = next;
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(sent == dx ? 150 : 40), token);
            }
            var measured = await SyncHeadingAsync(current, generation, token);
            var change = CameraSteering.Difference(measured.Heading, pose.Heading);
            if (Math.Abs(change) < 3)
            {
                measured = await SyncHeadingAsync(measured.Frame, generation, token);
                change = CameraSteering.Difference(measured.Heading, pose.Heading);
            }
            var response = change / dx;
            var expected = gain * dx;
            gain = CameraSteering.ReliableGain(change, response, expected)
                ? response : Math.Abs(change) < 3 ? gain : null;
            pose = measured;
        }
        throw new NavigationException("索敌转向仍未进入目标方向 ±10°，未能确认四向扫描。");
    }

    private async Task<(FrameSnapshot Frame, double Heading)> SyncHeadingAsync(
        FrameSnapshot reference, int generation, CancellationToken token)
    {
        var fresh = await ReadWorldAsync(reference.SystemTimestamp, token);
        CheckFrame(reference, fresh, generation);
        await context.Input.HoldKeyAsync(fresh, GameKey.Forward, TimeSpan.FromMilliseconds(100), token);
        var after = Now;
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2.5));
        double? previous = null;
        try
        {
            while (true)
            {
                var frame = await ReadWorldAsync(after, budget.Token);
                CheckFrame(reference, frame, generation);
                var hud = await navigation.ObserveFlightHudAsync(frame, budget.Token);
                if (hud.Page == NavigationPage.World && hud.FacingDegrees is { } heading && double.IsFinite(heading))
                {
                    if (previous is { } last && Math.Abs(CameraSteering.Difference(heading, last)) <= 6)
                        return (frame, heading);
                    previous = heading;
                }
                else previous = null;
                after = frame.SystemTimestamp;
                await context.Execution.DelayAsync(SampleInterval, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("索敌短步后未能确认小地图箭头朝向。"); }
    }

    private async Task<FrameSnapshot?> ProbeAsync(FrameSnapshot initial, int generation, CancellationToken token)
    {
        var current = initial;
        var prior = TargetLockMarker.Find(initial);
        var pressed = prior is null;
        if (pressed) await PressAsync(initial);
        var started = Now;
        var empty = 0;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            while (Now - started < TimeSpan.FromSeconds(2))
            {
                await context.Execution.DelayAsync(SampleInterval, budget.Token);
                var before = current;
                current = await ReadWorldAsync(before.SystemTimestamp, budget.Token);
                CheckFrame(initial, current, generation);
                if (current.Id <= before.Id || current.SystemTimestamp - before.SystemTimestamp > TimeSpan.FromMilliseconds(500))
                {
                    prior = null;
                    empty = 0;
                    continue;
                }
                var marker = TargetLockMarker.Find(current);
                if (marker is { } next)
                {
                    if (prior is { } previous && TargetLockMarker.Nearby(previous, next))
                        return current;
                    empty = 0;
                }
                else if (!pressed)
                {
                    await PressAsync(current);
                    pressed = true;
                    started = Now;
                }
                else if (++empty >= 3 && Now - started >= TimeSpan.FromMilliseconds(550)) return null;
                prior = marker;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        throw new NavigationException("索敌未能确认当前方向的锁定状态。");

        async Task PressAsync(FrameSnapshot frame)
        {
            CheckFrame(initial, frame, generation);
            try { await context.Input.ClickMiddleAsync(frame, token); }
            catch (NotSupportedException ex) { throw new RouteCombatException(ex.Message); }
        }
    }

    private void CheckFrame(FrameSnapshot before, FrameSnapshot after, int generation)
    {
        if (context.Execution.Generation != generation || !before.SameViewport(after))
            throw new ObservationInvalidatedException();
    }

    private async Task<FrameSnapshot> ReadWorldAsync(TimeSpan after, CancellationToken token)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadForInputCheckAsync(after, budget.Token);
                if (frame is null || frame.SystemTimestamp <= after)
                { await context.Execution.DelayAsync(SampleInterval, budget.Token); continue; }
                after = frame.SystemTimestamp;
                if (NavigationSession.Fresh(frame) && context.Execution.IsObservationCurrent(frame) && navigation.HasTravelHud(frame))
                    return frame;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("索敌等待大世界新画面超时。"); }
    }
}
