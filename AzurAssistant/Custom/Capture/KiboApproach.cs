using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;
using static AzurAssistant.Features.Routes.KiboDetour;

namespace AzurAssistant.Features.Routes;

internal sealed partial class KiboCaptureModule
{
    private async Task<NavigationObservation> ObservePositionAsync(CancellationToken ct)
    {
        NavigationObservation at;
        if(_departureFrame is {} reference)
        {
            try
            {
                at=await session.WaitAsync(o=>o is {Page:NavigationPage.World,Position:not null,HasPendingPosition:false,IsAnchorRelative:false}
                    && o.Position.SameMap(target) && NavigationSession.Fresh(o.Frame) && session.HasTravelHud(o.Frame),
                    "捕捉移动后复核",ct,1.5,0,minimapOnly:true,requestFreshFrame:true);
            }
            catch(NavigationWaitTimeoutException)
            {
                return await CaptureMapPoseAsync(reference,ct);
            }
        }
        else at=await session.LocateMinimapAsync("星结接近复核", ct, requestFreshFrame: true);
        KiboTravel.Fix(at, target);
        var frame = at.Frame;
        if (!context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame)
            || !session.HasTravelHud(frame) || !MountHud.CanRead(frame) || frame.IsJapaneseClient)
            throw new ObservationInvalidatedException();
        session.SetMount(mount.Riding(frame), mount.Flying(frame));
        return at;
    }

    private async Task<(NavigationObservation At, double? Range, bool Below)> ObserveRangeAsync(
        NavigationObservation at, KiboHuntVision vision, CancellationToken ct)
    {
        var icons = vision.ReadMarkers(at.Frame, ct).World;
        if (icons is not [var icon]) return (at, null, false);
        var p = icon.Center;
        var first = await KiboHover.ReadRangeAsync(vision.Ocr, at.Frame, p.X, p.Y, ct);
        var next = await ObservePositionAsync(ct);
        if (!context.Execution.IsObservationCurrent(at.Frame) || !next.Frame.SameViewport(at.Frame)
            || next.Frame.Id <= at.Frame.Id || next.Frame.SystemTimestamp <= at.Frame.SystemTimestamp
            || Meters(next.Position!, at.Position!) > 2) throw new ObservationInvalidatedException();
        if (vision.ReadMarkers(next.Frame, ct).World is not [var match] || match.Center.DistanceTo(p) > 45)
            return (next, null, false);
        var q = match.Center;
        var range = await KiboHover.ReadRangeAsync(vision.Ocr, next.Frame, q.X, q.Y, ct);
        if (!context.Execution.IsObservationCurrent(next.Frame) || !NavigationSession.Fresh(next.Frame, 450))
            throw new ObservationInvalidatedException();
        if (first is null && range is null) return (next, null, false);
        if (range is null || first is null || Math.Abs(range.Value-first.Value) > 2
            || next.Frame.SystemTimestamp-at.Frame.SystemTimestamp > TimeSpan.FromSeconds(2))
            throw new ObservationInvalidatedException();
        return (next, range, p.Y >= 615 && q.Y >= 615);
    }

    private async Task<(NavigationObservation At, MapPosition Focus)?> ApproachAsync(
        NavigationObservation departure, KiboHuntVision vision, CancellationToken token)
    {
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(160));
        var ct = budget.Token;
        var resetChecked = false;
        CruiseAltitude.AirborneFix? interruptedReset = null;
        var recovered = 0;
        var sidestepped = false;
        var progress = new KiboHover.ApproachProgress();
        var reference = departure.Frame;
        try
        {
            for (int attempt = 0; attempt < 22; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var at = await ObservePositionAsync(ct);
                    if (!at.Frame.SameViewport(reference)) throw new ObservationInvalidatedException();
                    var horizontal = Meters(at.Position!, target);
                    if (horizontal > KiboHover.ObserveMeters + 3)
                    {
                        context.Log($"特殊奇波估算 {horizontal:0.#} 米，先接近至约 50 米观察");
                        await MoveToAsync(at, Approach(at.Position!, target, KiboHover.ObserveMeters), KiboHover.ObserveMeters, ct);
                        continue;
                    }
                    var look = await ObserveRangeAsync(at, vision, ct);
                    at = look.At;
                    var here = KiboTravel.Fix(at, target);
                    horizontal = Meters(here, target);
                    var range = look.Range;
                    var flyingNow = session.Flying;
                    if (!flyingNow && !mount.OnFoot(at.Frame) && (interruptedReset is null
                        || new MountHud().Read(at.Frame) != MountHud.State.Ground)) throw new ObservationInvalidatedException();
                    if (!flyingNow || air.Height is not { } h || h.Generation != context.Execution.Generation
                        || !h.Position.SameMap(here) || Meters(h.Position, here) > 25 || !double.IsFinite(h.Height)
                        || h.Stamp > context.Execution.Elapsed || context.Execution.Elapsed-h.Stamp > TimeSpan.FromSeconds(10))
                        air.Height = null;
                    else air.Height = h with { Position = here, Stamp = context.Execution.Elapsed };
                    context.Log($"星结观察，水平估算 {horizontal:0.#} 米，紫标 {range?.ToString("0.#") ?? "未读到"} 米");
                    if (KiboHover.Focus(here, target, range) is { } focus)
                    {
                        if (await KiboHover.PrepareAsync(context, session, mount, travel, air, focus, ct, at)) return (at, focus);
                        continue;
                    }
                    if (interruptedReset is { } prior)
                    {
                        interruptedReset = null;
                        if (prior.Generation != context.Execution.Generation || !prior.Position.SameMap(here)
                            || Meters(prior.Position, here) > 4 || travel.Map(here.MapId) is not { } retrySurface
                            || !KiboSightline.CanReset(retrySurface, here, target, prior.Height)) break;
                        await ResetHeightForCaptureAsync(here, retrySurface, ct);
                        continue;
                    }
                    var surface = flyingNow ? travel.Map(here.MapId) : null;
                    if (surface is not null && air.Height is { } flight)
                    {
                        if (!resetChecked)
                        {
                            resetChecked = true;
                            if (KiboSightline.CanReset(surface, here, target, flight.Height))
                            {
                                interruptedReset = flight;
                                await ResetHeightForCaptureAsync(here, surface, ct);
                                interruptedReset = null;
                                continue;
                            }
                            context.Log("落差、净空或通视未满足重置条件，保留飞行高度分段接近");
                        }
                        var sight = KiboSightline.Check(surface, here, target, flight.Height);
                        if (sight == KiboSightline.Sight.Blocked && !sidestepped
                            && KiboSightline.Side(surface, here, target, flight.Height) is var side && side != 0)
                        {
                            sidestepped = true;
                            var factor = side * 4 / horizontal;
                            var lateral = here with { X = here.X - (target.Y-here.Y)*factor, Y = here.Y + (target.X-here.X)*factor };
                            await MoveToAsync(at, lateral, 0, ct);
                            continue;
                        }
                        if (KiboSightline.Ground(surface, target) is { } ground)
                        {
                            var dz = KiboHover.VerticalStep(range, horizontal, flight.Height, ground, look.Below);
                            if (sight == KiboSightline.Sight.Blocked && range > KiboHover.HoldRange
                                && KiboSightline.Check(surface, here, target, flight.Height + 2.5) == KiboSightline.Sight.Clear) dz = 2.5;
                            if (dz != 0 && (dz > 0 || sight == KiboSightline.Sight.Clear && travel.CanLower(here, flight.Height, -dz)
                                && KiboSightline.Check(surface, here, target, flight.Height + dz) == KiboSightline.Sight.Clear)
                                && KiboSightline.ClearVertical(surface, here, flight.Height, dz))
                            {
                                await AdjustHeightAsync(at, flight, dz, ct);
                                continue;
                            }
                        }
                    }
                    var stop = flyingNow ? 18d : 17d;
                    if (range is { } meters)
                    {
                        var step = horizontal > 28 ? Math.Min(12, meters - 17) : progress.Plan(meters, horizontal);
                        if (step <= 0 || horizontal <= 12) break;
                        stop = Math.Max(10, horizontal - step);
                    }
                    else if (horizontal > 32) stop = 30;
                    if (horizontal - stop < 2) break;
                    await MoveToAsync(at, Approach(here, target, stop), stop, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && recovered < 3 && ex is
                    (ObservationInvalidatedException or MovementFrameTimeoutException or NavigationException or TimeoutException))
                {
                    recovered++;
                    context.Input.ReleaseAll();
                    context.Log($"星结移动中断，重新定位观察（{recovered}/3）：{ex.Message}");
                }
            }
            context.Log("星结接近未确认进展，停止移动");
            return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new NavigationException("星结前导航超时，保留当前进度"); }
    }

    private async Task MoveToAsync(NavigationObservation at, MapPosition goal, double stop, CancellationToken ct)
    {
        air.StopMeters = stop;
        await travel.MoveAsync(session, mount, at, goal, session.Flying, ct, air: air);
        context.Input.ReleaseAll();
    }

    private async Task AdjustHeightAsync(NavigationObservation at, CruiseAltitude.AirborneFix flight, double dz, CancellationToken ct)
    {
        var frame = (await session.WorldForInputAsync(at.Frame, ct)).Frame;
        if (!frame.SameViewport(at.Frame) || !mount.Flying(frame) || !NavigationSession.Fresh(frame)
            || !context.Execution.IsObservationCurrent(frame) || flight.Generation != context.Execution.Generation)
            throw new ObservationInvalidatedException();
        var speed = Math.Clamp(flight.Speed.VerticalMetersPerSecond, 2, 12);
        var pulse = await VerticalPulseAsync(context,frame,dz,speed,.45,ct);
        air.Height = flight with { Height = flight.Height + pulse, Stamp = context.Execution.Elapsed };
        context.Log($"星结按地形调整高度 {pulse:+0.#;-0.#} 米，重新测距");
    }
}
