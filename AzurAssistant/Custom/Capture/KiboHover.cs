using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal static class KiboHover
{
    internal const int NearBoundary = 10, HoldRange = 20, MaxAdjustments = 12;
    internal static double BrakeMeters(double? speed) => 19.6 + Math.Clamp((speed is > 0 and < 30 ? speed.Value : 9) * .03, .1, .4);
    internal static bool InRange(double range) => range is >= NearBoundary and <= HoldRange;

    internal const int ObserveMeters = 50;

    // Slant range bounds horizontal distance. This temporary aim point never replaces the recorded spawn.
    internal static MapPosition? Focus(MapPosition here, MapPosition target, double? measured)
    {
        if (!here.SameMap(target)) return null;
        var projected = KiboDetour.Meters(here, target);
        if (!(projected is >= 0 and <= ObserveMeters + 3)) return null;
        if (measured is null) return projected <= HoldRange ? target : null;
        if (measured is not (> 0 and <= HoldRange)) return null;
        return KiboDetour.Approach(target, here, Math.Min(measured.Value, HoldRange - .1));
    }

    internal static double VerticalStep(double? measured, double horizontal, double height, double ground, bool below)
    {
        if (measured is not (> HoldRange and <= 100) || horizontal is not (> 0 and <= ObserveMeters + 3)
            || !double.IsFinite(height) || !double.IsFinite(ground)) return 0;
        var dz = height - (ground + 1.2);
        var expected = Math.Sqrt(horizontal * horizontal + dz * dz);
        // Bearing/range errors and a wrong terrain layer must not rebase the flight estimate.
        if (Math.Abs(expected - measured.Value) > 8) return 0;
        if (dz < -3) return 2.5;
        return below && dz > 12 && measured.Value > horizontal + 3 ? -Math.Min(2.5, dz - 10) : 0;
    }

    // A map projection is only a brake reference. Confirm progress with a new range after each pulse.
    internal sealed class ApproachProgress
    {
        private double? _before;
        private int _stalled;
        internal int Steps { get; private set; }
        internal double Plan(double range, double projected)
        {
            if (Steps >= MaxAdjustments || range is not (> HoldRange and <= 60) || !double.IsFinite(projected)) return 0;
            if (_before is { } old)
            {
                if (range > old + 2) return 0;
                _stalled = range >= old - .5 ? _stalled+1 : 0;
                if (_stalled >= 2) return 0;
            }
            // One short test for a large discrepancy. Keep moving only if the scene range shrinks.
            var limit = _stalled != 0 || _before is null && range > projected+6 ? 2.5 : 4;
            _before = range;
            Steps++;
            return Math.Min(limit,range-16);
        }
    }
    internal enum Action { Wait, Ready, Forward, Lower, Turn }
    internal static (int X, int Y) Correction(int x, int y)
    {
        static int Axis(int delta, int tolerance) => Math.Abs(delta) <= tolerance ? 0
            : Math.Sign(delta) * Math.Clamp((Math.Abs(delta) + 4) / 9, 1, 30);
        return (Axis(x - 960, 32), Axis(y - 540, 30));
    }

    internal static Action Decide(bool plate, int x, int y, double? range, double horizontal, bool canLower)
    {
        if (plate) return Action.Ready;
        if (range is not (> NearBoundary and <= 60)) return Action.Wait;
        if (range > HoldRange && canLower && y >= 615 && range > horizontal + 3 && Math.Abs(x - 960) <= 130)
            return Action.Lower;
        if (range > HoldRange && !canLower && (range > horizontal + 6 || horizontal <= 13)) return Action.Wait;
        if (Correction(x,y) != default) return Action.Turn;
        if (range <= HoldRange) return Action.Ready;
        if (range > horizontal + 6 || horizontal <= 13) return Action.Wait;
        return Action.Forward;
    }

    internal static async Task<double?> ReadRangeAsync(PpOcrReader ocr, FrameSnapshot frame, int x, int y, CancellationToken token)
    {
        double? singleDigit = null;
        var wide = CaptureRouteMarkers.RangeWindow(frame.Width, frame.Height, x-55, y+12, 130, 52, 1, 1);
        foreach (var (window, mode) in new[] {
            // 先读紫标下方的完整数字行，避免周围的亮色背景使十位丢失。
            (CaptureRouteMarkers.RangeWindow(frame.Width, frame.Height, x-25, y+19, 50, 22, 1, 1), OcrPreprocessing.Original),
            (CaptureRouteMarkers.RangeWindow(frame.Width, frame.Height, x-33, y+18, 66, 29, 1, 1), OcrPreprocessing.Original),
            (wide, OcrPreprocessing.Original), (wide, OcrPreprocessing.WhiteText) })
        {
            if (window is not { } roi) continue;
            var lines = await ocr.ReadAsync(frame, token, roi, 3, mode).ConfigureAwait(false);
            var row = lines.Where(t => Math.Abs(t.Y + t.Height / 2.0 - y - 37) <= 8
                && Math.Abs(t.X + t.Width / 2.0 - x) <= 19).ToArray();
            if (CaptureRouteMarkers.DistanceText(row,(x,y),[(x,y)],[],1,1) is not double meters || meters is not (> 0 and <= 100)) continue;
            if (meters >= 10) return meters;
            // 单个数字也可能是漏读了十位。保留近距候选，优先使用完整距离。
            if (singleDigit is null) singleDigit = meters;
            else if (singleDigit != meters) singleDigit = 0;
        }
        if (singleDigit is not > 0) return null;
        var retry = await CaptureRouteMarkers.RetryKiboRangeAsync(ocr, frame, (x,y), [(x,y)], [], 1, 1, singleDigit.Value, token).ConfigureAwait(false);
        return retry > 100 ? null : retry ?? singleDigit;
    }

    // The mount may hide the icon. Validate either the measured focus or the original fallback against a real fix.
    internal static async Task<bool> PrepareAsync(TaskContext context, NavigationSession session, CaptureRouteMount mount,
        KiboTravel travel, KiboTravel.AirLeg air, MapPosition target, CancellationToken token, NavigationObservation? arrival = null)
    {
        var pose = arrival is not null && NavigationSession.Fresh(arrival.Frame,450) ? arrival :
            await session.LocateMinimapAsync("星结停靠位置",token,requestFreshFrame:true);
        var here = KiboTravel.Fix(pose,target);
        token.ThrowIfCancellationRequested();
        if (!context.Execution.IsObservationCurrent(pose.Frame) || !session.HasTravelHud(pose.Frame)
            || !MountHud.CanRead(pose.Frame) || !(session.Flying ? mount.Flying(pose.Frame) : mount.OnFoot(pose.Frame)))
            throw new ObservationInvalidatedException();
        var scale = CaptureCoordinateMover.MetersPerPixel(here);
        var distance = here.DistanceTo(target)*scale;
        if (distance > HoldRange)
        {
            context.Log($"星结停靠坐标偏差过大，距估算目标 {distance:0.#} 米");
            return false;
        }
        if (session.Flying && air.Height is { } h && h.Generation == context.Execution.Generation
            && h.Position.SameMap(here) && here.DistanceTo(h.Position)*scale <= 6
            && context.Execution.Elapsed >= h.Stamp && context.Execution.Elapsed-h.Stamp <= TimeSpan.FromSeconds(10))
            air.Height = h with { Position=here, Stamp=context.Execution.Elapsed };
        context.Log($"星结停靠 ({here.X:0.#},{here.Y:0.#})，距估算目标 {distance:0.#} 米，直接按 G");
        return true;
    }

    internal static async Task<bool> ChaseAsync(TaskContext context, KiboCapture.AimState state,
        FrameSnapshot frame, double range, CancellationToken token)
    {
        if (state.Height is not { } flight || state.Origin is not { } here || state.Target is not { } target
            || flight.Generation != context.Execution.Generation || !flight.Position.SameMap(here)
            || KiboTravel.For(context).Map(here.MapId) is not { } surface) return false;
        var scale = surface.Region.MetersPerPixel;
        var projected = here.DistanceTo(target)*scale;
        var speed = Math.Clamp(flight.Speed.HorizontalMetersPerSecond,5,30);
        if (!double.IsFinite(speed) || state.TravelMeters >= 18) return false;
        var facing = KiboDetour.Bearing(here,target);
        var side = state.Blocked;
        if (InRange(range) && !side) return false;
        if (range < 14 || projected <= 12) return false;
        var key = GameKey.Forward;
        var step = Math.Min(1.8, Math.Min(.18*speed,18-state.TravelMeters));
        if (side)
        {
            if (state.Sidestepped) return false;
            var direction = KiboSightline.Side(surface,here,target,flight.Height);
            if (direction == 0) return false;
            key = direction < 0 ? GameKey.Left : GameKey.Right;
            facing += direction*90;
        }
        else
        {
            step = Math.Min(step, Math.Min(state.Progress.Plan(range,projected),projected-10));
            if (step<=0.05) return false;
        }
        if (!KiboSightline.ClearAdvance(surface,here,facing,flight.Height,step)
            || !context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame,180)) return false;
        var duration = TimeSpan.FromSeconds(step/speed);
        if (duration < TimeSpan.FromMilliseconds(40) || duration > TimeSpan.FromMilliseconds(500)) return false;
        await context.Input.HoldKeyAsync(frame,key,duration,token);
        state.TravelMeters += step;
        state.Sidestepped |= side;
        // When G hides the minimap, this is only a short-range clearance estimate. Return uses a new fix.
        var radians=(facing-90)*Math.PI/180;
        state.Origin = here with { X=here.X+Math.Cos(radians)*step/scale, Y=here.Y+Math.Sin(radians)*step/scale };
        state.Blocked = KiboSightline.Check(surface,state.Origin,target,flight.Height) != KiboSightline.Sight.Clear;
        context.Log($"星结内追近，画面 {range:0.#} 米，{key} 短按约 {step:0.#} 米，等待新读数");
        return true;
    }
}
