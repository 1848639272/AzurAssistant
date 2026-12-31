using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using static AzurAssistant.Features.Routes.KiboDetour;

namespace AzurAssistant.Features.Routes;

internal static class CaptureTerrain
{
    internal const double Tolerance = 5;

    // 内圈图标可用小地图比例还原水平位置。边缘图标可能被钳在边框，只保留方位。
    internal static MapPosition? InnerProjection(MapPosition here, MapPosition source, int x, int y, double? range)
    {
        var dx=x-144;
        var dy=y-124;
        if (dx*dx+dy*dy is < 144 or > 4489 || range is not (> CaptureTurn.EntryMeters and <= 115)) return null;
        var goal=here with { X=here.X+dx*Vision.TerrainDetailMatcher.Scale, Y=here.Y+dy*Vision.TerrainDetailMatcher.Scale };
        return Valid(here,goal) && Meters(here,goal)<=range.Value+3 && Meters(source,goal)<=50 ? goal : null;
    }

    internal static bool InResetBand(double distance) => distance is >=10 and <=50;
    internal static bool CanSettle(KiboTravel.Surface map, MapPosition here, MapPosition goal) =>
        here.SameMap(goal) && InResetBand(Meters(here,goal)) && map.SafeStationaryLanding(here)
        && KiboSightline.Ground(map,here) is {} ground && KiboSightline.Ground(map,goal) is {} end
        && Math.Abs(ground-end)<=Tolerance
        && KiboSightline.Check(map,here,goal,ground+5)==KiboSightline.Sight.Clear;

    internal static MapPosition? Landing(KiboTravel.Surface map,MapPosition here,MapPosition goal)
    {
        var distance=Meters(here,goal);
        if(!double.IsFinite(distance) || distance<10) return null;
        var facing=Bearing(here,goal);
        // Prefer the capture band, then try the rest of the approach corridor.
        foreach(var remaining in Enumerable.Range(10,41).OrderBy(d=>Math.Abs(d-(CaptureTurn.EntryMeters-2))))
        {
            if(remaining>distance) continue;
            var p=CaptureTurn.AimAt(here,facing,distance-remaining);
            if(CanSettle(map,p,goal)) return p;
        }
        return null;
    }

    internal static double? FlightLevel(KiboTravel.Surface map,MapPosition here,MapPosition goal,double height,double run)
    {
        if(!double.IsFinite(height) || KiboSightline.Ground(map,goal) is not {} end) return null;
        var facing=Bearing(here,goal);
        var level=height;
        // Probe the whole ascent before touching the controls. Never fly through an overhang.
        for(int i=0;i<=48;i++)
        {
            if(level>=end+5 && (run<=0 || CaptureTurn.ClearRun(map,here,facing,level,run)>=run-.01)) return level;
            if(!KiboSightline.ClearVertical(map,here,level,2.5))
            {
                var (x,y)=map.Region.ToCanvas(here.X,here.Y);
                var radius=4/map.Region.MetersPerPixel;
                var body=1/map.Region.MetersPerPixel;
                // Only the body column moves up. Keep the full overhead and forward sweeps.
                if(KiboSightline.Ground(map,here) is not {} ground || ground>=level-1
                    || map.Buildings.MaxTop(x-body,y-body,x+body,y+body,double.NegativeInfinity)>=level-4
                    || map.Buildings.IntersectsOverhead(x-radius,y-radius,x+radius,y+radius,level-4,level+6.5)) return null;
            }
            level+=2.5;
        }
        return null;
    }

    internal static double? AimLevel(KiboTravel.Surface map,MapPosition here,MapPosition goal,double height,double range)
    {
        if(!here.SameMap(goal) || !double.IsFinite(height) || range is not (>CaptureTurn.EntryMeters and <=115)
            || KiboSightline.Ground(map,here) is not {} start || KiboSightline.Ground(map,goal) is not {} end
            || Math.Abs(start-end)>Tolerance || height-end<=12) return null;
        var aim=Math.Max(start+6,end+8);
        var run=Math.Max(0,Meters(here,goal)-(CaptureTurn.EntryMeters-2));
        double? best=null;
        for(var z=height;z>aim && z>height-36;)
        {
            var next=Math.Max(aim,z-2.5);
            if(!KiboSightline.ClearVertical(map,here,z,next-z)) break;
            if(run>0 && CaptureTurn.ClearRun(map,here,Bearing(here,goal),next,run)<run-.01) break;
            best=next;
            z=next;
        }
        return best;
    }

    internal static double? Relief(KiboTravel.Surface map, MapPosition here, MapPosition goal)
    {
        if (!here.SameMap(goal) || KiboSightline.Ground(map,here) is not { } start ||
            KiboSightline.Ground(map,goal) is not { } end) return null;
        var max = Math.Abs(start-end);
        var scale=map.Region.MetersPerPixel;
        // Cover a disk, not the corners of a 100 m square. Ignore missing edge samples.
        for(int x=-50;x<=50;x+=5)
        for(int y=-50;y<=50;y+=5)
        {
            if(x*x+y*y>2500) continue;
            var p=goal with {X=goal.X+x/scale,Y=goal.Y+y/scale};
            if(KiboSightline.Ground(map,p) is {} z) max=Math.Max(max,Math.Abs(start-z));
        }
        return max;
    }
}

internal sealed partial class KiboCaptureModule
{
    private bool? _terrainApproach;
    private bool _terrainResetDone;
    private MapPosition? _landingTarget;

    private Task LiftForCliffAsync(NavigationObservation at,double level,CancellationToken token) =>
        AdjustCaptureLevelAsync(at,level,token);

    private async Task AdjustCaptureLevelAsync(NavigationObservation at,double level,CancellationToken token)
    {
        var flight=air.Height!.Value;
        var ascending=level>flight.Height;
        var speed=Math.Clamp(flight.Speed.VerticalMetersPerSecond,2,12);
        if(!double.IsFinite(speed)) throw new CaptureResourceException("爬升速度无效");
        var frame=(await session.WorldForInputAsync(at.Frame,token)).Frame;
        bool ValidLift(FrameSnapshot f) => flight.Generation==context.Execution.Generation && at.Frame.SameViewport(f)
            && context.Execution.IsObservationCurrent(f) && NavigationSession.Fresh(f,300) && session.HasTravelHud(f) && mount.Flying(f);
        if(!ValidLift(frame)) throw new ObservationInvalidatedException();
        var duration=TimeSpan.FromSeconds(Math.Abs(level-flight.Height)/speed);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
        using var hold=await context.Input.BeginKeyHoldAsync(frame,ascending ? GameKey.Jump : GameKey.MovementMode,token);
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        budget.CancelAfter(duration);
        try
        {
            while(System.Diagnostics.Stopwatch.GetElapsedTime(start)<duration)
            {
                var next=await context.Frames.ReadForInputCheckAsync(frame.SystemTimestamp,budget.Token);
                if(next is null || next.Id<=frame.Id || next.SystemTimestamp<=frame.SystemTimestamp || !ValidLift(next))
                    throw new ObservationInvalidatedException();
                await hold.RefreshAsync(next,budget.Token);
                frame=next;
            }
        }
        catch(OperationCanceledException) when(budget.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            var distance=System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds*speed;
            var updated=ascending ? Math.Min(level,flight.Height+distance+.01) : Math.Max(level,flight.Height-distance-.01);
            air.Height=flight with {Height=updated, Stamp=context.Execution.Elapsed};
        }
        token.ThrowIfCancellationRequested();
    }

    private async Task<NavigationObservation> FaceBeforeMoveAsync(NavigationObservation at, AzurAssistant.Vision.KiboHuntVision vision, CancellationToken token)
    {
        var generation=context.Execution.Generation;
        var follow=new KiboFollow();
        var start=context.Execution.Elapsed;
        while(context.Execution.Elapsed-start < TimeSpan.FromSeconds(8))
        {
            token.ThrowIfCancellationRequested();
            var observation=await session.WorldForInputAsync(at.Frame,token);
            var frame=observation.Frame;
            if(generation!=context.Execution.Generation || !frame.SameViewport(at.Frame) || !mount.Flying(frame))
                throw new ObservationInvalidatedException();
            var icons=vision.ReadMarkers(frame,token).World;
            var projected=Meters(KiboTravel.Fix(at,target),target);
            if(icons is [var distant] && projected>CaptureTurn.EntryMeters+20 && !CaptureTurn.OnCourse(distant.Center.X-960))
            {
                var turn=follow.TrackRoute(distant.Center.X,distant.Center.Y,frame.SystemTimestamp,false,true).X;
                if(turn!=0 && NavigationSession.Fresh(frame,350) && context.Execution.IsObservationCurrent(frame))
                    await context.Input.MovePointerRelativeAsync(frame,turn,0,token);
                continue;
            }
            _encounter=await CheckEncounterAsync(vision,frame,token,projected,icons);
            if(_encounter.HasValue) return at with {Frame=frame};
            if(!NavigationSession.Fresh(frame,350))
            {
                observation=await session.WorldForInputAsync(frame,token);
                frame=observation.Frame;
                if(generation!=context.Execution.Generation || !frame.SameViewport(at.Frame) || !mount.Flying(frame))
                    throw new ObservationInvalidatedException();
                icons=vision.ReadMarkers(frame,token).World;
            }
            if(!context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame,350)) continue;
            if(icons is not [var icon])
            {
                var pose=observation.FacingDegrees is {} angle && double.IsFinite(angle)
                    ? at with {Frame=frame,FacingDegrees=angle} : await ObservePositionAsync(token);
                if(pose.FacingDegrees is {} facing && Math.Abs(Math.IEEERemainder(Bearing(pose.Position!,target)-facing,360))<=12)
                    return pose;
                if(icons.Length==0 && pose.FacingDegrees is {} yaw && double.IsFinite(yaw))
                    await context.Input.MovePointerRelativeAsync(pose.Frame,Math.Sign(Math.IEEERemainder(Bearing(pose.Position!,target)-yaw,360))*28,0,token);
                continue;
            }
            var error=icon.Center.X-960;
            if(CaptureTurn.OnCourse(error)) return at with {Frame=frame};
            var dx=follow.TrackRoute(icon.Center.X,icon.Center.Y,frame.SystemTimestamp,false,true).X;
            if(dx!=0) await context.Input.MovePointerRelativeAsync(frame,dx,0,token);
        }
        throw new CaptureInterruptedException("原地复核目标方向，尚未前进");
    }

    private async Task<MapPosition?> ConfirmInnerAsync(NavigationObservation at, Vision.KiboHuntVision vision,
        Vision.SpecialKiboReading first, double? range, CancellationToken ct)
    {
        if (first.World is not [var mark] || at.Position is not { } here) return null;
        var frame=at.Frame;
        MapPosition? prior=null;
        for (var i=0;i<=6;i++)
        {
            if (i>0)
            {
                var next=(await session.WorldForInputAsync(frame,ct)).Frame;
                if(!at.Frame.SameViewport(next) || next.Id<=frame.Id || next.SystemTimestamp<=frame.SystemTimestamp
                    || next.SystemTimestamp-at.Frame.SystemTimestamp>TimeSpan.FromSeconds(1) || !mount.Flying(next)
                    || !context.Execution.IsObservationCurrent(next)) return null;
                frame=next;
            }
            var view=i==0 ? first : vision.ReadMarkers(frame,ct);
            if(view.World is not [var icon] || icon.Center.DistanceTo(mark.Center)>45) return null;
            if(view.Minimap is not {} hit) continue;
            if(range is null)
                range=await KiboHover.ReadRangeAsync(vision.Ocr,frame,icon.Center.X,icon.Center.Y,ct);
            if(CaptureTerrain.InnerProjection(here,target,hit.Center.X,hit.Center.Y,range) is not { } current) continue;
            if(prior is not null && Meters(prior,current)<=3)
            {
                if(BossCaptureZone.Exclude(current,_allowCaptureNearBoss,context.Log)) return null;
                return current;
            }
            prior=current;
        }
        return null;
    }

    private async Task<NavigationObservation> PrepareCaptureTerrainAsync(NavigationObservation at, AzurAssistant.Vision.KiboHuntVision vision, CancellationToken ct)
    {
        if (!flying || _terrainResetDone || _terrainApproach==false) return at;
        var surface=travel.Map(target.MapId) ?? throw new CaptureResourceException("缺少目标区域的地形数据");
        var here=KiboTravel.Fix(at,target);
        if (_terrainApproach is null)
        {
            var relief=CaptureTerrain.Relief(surface,here,target);
            _terrainApproach=relief is null || relief>CaptureTerrain.Tolerance;
            context.Log($"捕捉分流 目标周围50米地形落差 {relief?.ToString("F1") ?? "未知"}，"+
                (_terrainApproach.Value ? "按地图水平距离接近" : "按画面距离快速接近"));
        }
        if (_terrainApproach!=true) return at;
        // The annulus is checked on independent map fixes. Screen range is a slant distance.
        _encounter=null;
        if(!_approach.Aligned)
        {
            at=await FaceBeforeMoveAsync(at,vision,ct);
            if(_encounter.HasValue) return at;
            _approach.Confirm();
            context.Log("首次方向已确认，后续移动中纠偏");
        }
        var follow=new KiboFollow();
        MapPosition? refined=null;
        var checks=0;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            var fresh=(await session.WorldForInputAsync(at.Frame,ct)).Frame;
            if(!fresh.SameViewport(at.Frame) || !mount.Flying(fresh)) throw new ObservationInvalidatedException();
            at=at with {Frame=fresh};
            var markers=vision.ReadMarkers(fresh,ct);
            var sight=await ReadEncounterAsync(vision,fresh,markers.World,ct,Meters(KiboTravel.Fix(at,this.target),_landingTarget ?? this.target));
            _encounter=sight.Enter ? new Encounter(fresh,sight.Range) : null;
            if(_encounter.HasValue) return at;
            here=KiboTravel.Fix(at,this.target);
            var target=refined ?? this.target;
            var horizontal=Meters(here,target);
            if(markers.World is [var off] && CaptureApproachState.OffCourse(off.Center.X-960,sight.Range))
            {
                if(!NavigationSession.Fresh(fresh,350))
                {
                    fresh=(await session.WorldForInputAsync(fresh,ct)).Frame;
                    if(!mount.Flying(fresh) || !fresh.SameViewport(at.Frame)) throw new ObservationInvalidatedException();
                    if(vision.ReadMarkers(fresh,ct).World is not [var updated] || !CaptureApproachState.OffCourse(updated.Center.X-960,sight.Range)) continue;
                    off=updated;
                }
                if(NavigationSession.Fresh(fresh,350) && context.Execution.IsObservationCurrent(fresh))
                {
                    var correction=CaptureTurn.Steer(follow,off.Center.X,off.Center.Y,fresh.SystemTimestamp);
                    if(correction!=0) await context.Input.MovePointerRelativeAsync(fresh,correction,0,ct);
                }
                continue;
            }
            if(horizontal<=70 && await ConfirmInnerAsync(at,vision,markers,sight.Range,ct) is { } inner)
            {
                refined=target=inner;
                horizontal=Meters(here,target);
                context.Log($"小地图内圈两帧复核，水平 {horizontal:F1} 米，画面斜距 {sight.Range:F1} 米");
            }
            else if(refined is null && markers.World.Length==1 && markers.Minimap is {} mini)
            {
                var x=mini.Center.X-144;
                var y=mini.Center.Y-124;
                var azimuth=Math.Atan2(x,-y)*180/Math.PI;
                if(x*x+y*y>=144 && Math.Abs(Math.IEEERemainder(azimuth-Bearing(here,target),360))<=45)
                {
                    var estimate=CaptureTurn.AimAt(here,azimuth,horizontal);
                    if(Valid(here,estimate)) target=estimate;
                }
            }
            _landingTarget=target;
            var landing=CaptureTerrain.Landing(surface,here,target);
            var travelMeters=landing is {} pad ? Meters(here,pad) : Math.Max(0,horizontal-(CaptureTurn.EntryMeters-2));
            if(landing!=null) context.Log($"目标估位 ({target.X:F1},{target.Y:F1})，同层落点 ({landing.X:F1},{landing.Y:F1})，还需前进 {travelMeters:F1} 米");
            if((horizontal<=CaptureTurn.EntryMeters || travelMeters<=2) && CaptureTerrain.CanSettle(surface,here,target))
            {
                // 高度场包含水底，四周没有高障碍不代表可以下骑。保留坐骑和离航高度。
                if (air.Height is not {} hover || hover.Generation != context.Execution.Generation
                    || !double.IsFinite(hover.Height) || KiboSightline.Ground(surface,here) is not {} ground
                    || KiboSightline.Ground(surface,target) is not {} end)
                    throw new CaptureResourceException("无法核对悬停高度，保留坐骑和断点");
                var levelGoal = Math.Max(ground,end) + 10;
                for (var segment = 0; segment < 4 && hover.Height > levelGoal + 1; segment++)
                {
                    var lower = Math.Max(levelGoal,hover.Height - 7.5);
                    if (!travel.CanLower(here,hover.Height,hover.Height-lower)) break;
                    var clear = true;
                    for(var z=hover.Height;z>lower;z-=2.5)
                        if(!KiboSightline.ClearVertical(surface,here,z,Math.Max(-2.5,lower-z))) { clear=false; break; }
                    if (!clear) break;
                    context.Log($"捕捉保持骑乘，水平 {horizontal:F1} 米，估计海拔 {hover.Height:F1} → {lower:F1} 米");
                    await AdjustCaptureLevelAsync(at,lower,ct);
                    at=await ObservePositionAsync(ct);
                    var checkedAt=KiboTravel.Fix(at,this.target);
                    if (!mount.Flying(at.Frame) || !session.Flying || Meters(here,checkedAt)>4 ||
                        air.Height is not {} next || next.Generation!=context.Execution.Generation)
                        throw new CaptureInterruptedException("悬停位置或姿态改变，重新确认");
                    here=checkedAt;
                    air.Height=hover=next with { Position=here, Stamp=context.Execution.Elapsed };
                    if(!CaptureTerrain.CanSettle(surface,here,target)) break;
                }
                _terrainResetDone=true;
                return at;
            }
            if (air.Height is not {} flight || !double.IsFinite(flight.Height) || flight.Generation!=context.Execution.Generation)
                throw new CaptureInterruptedException("水平接近前需要复核飞行高度");
            var speed=Math.Clamp(flight.Speed.HorizontalMetersPerSecond,4,24);
            if(!double.IsFinite(speed)) throw new CaptureResourceException("飞行速度无效");
            // 高空投影的斜距常大于水平距离，松键后也会滑行。每段在自动巡航前结束。
            var step=Math.Min(travelMeters,Math.Min(22,speed*2.4));
            if(++checks>14) throw new CaptureInterruptedException("接近分段未确认，重新定位");
            var facing=Bearing(here,target);
            var level=CaptureTerrain.FlightLevel(surface,here,target,flight.Height,step);
            if(level is {} needed && needed>flight.Height)
            {
                context.Log($"跨崖前爬升，水平 {horizontal:F1} 米，当前海拔 {flight.Height:F1}，预计通行海拔 {needed:F1}");
                await LiftForCliffAsync(at,needed,ct);
                at=await ObservePositionAsync(ct);
                continue;
            }
            if(step<.5) break;
            if(level is null) step=CaptureTurn.ClearRun(surface,here,facing,flight.Height,step);
            if(!NavigationSession.Fresh(at.Frame,300) || horizontal<=70 || refined is not null)
            {
                var hud=await session.WorldForInputAsync(at.Frame,ct);
                at=at with {Frame=hud.Frame,FacingDegrees=hud.FacingDegrees ?? at.FacingDegrees};
            }
            if(!mount.Flying(at.Frame) || !context.Execution.IsObservationCurrent(at.Frame)) throw new ObservationInvalidatedException();
            if(step<.5)
            {
                var side=KiboSightline.Side(surface,here,target,flight.Height);
                if(side==0) throw new CaptureInterruptedException("水平接近受阻，复核侧路");
                await context.Input.HoldKeyAsync(at.Frame,side>0?GameKey.Right:GameKey.Left,TimeSpan.FromSeconds(Math.Min(.3,2/speed)),ct);
            }
            else
            {
                context.Log($"方向已确认，地图水平距离 {horizontal:F1} 米，沿目标方向前进");
                var move=await ApproachHeldAsync(vision,at.Frame,here,target,step,speed,(frame,icons)=>
                {
                    if(!mount.Flying(frame) || !session.HasTravelHud(frame)) return null;
                    if(icons.Length==0) return 0;
                    if(icons is not [var hit] || !CaptureTurn.CanAdvance(hit.Center.X-960)) return null;
                    return CaptureTurn.Steer(follow,hit.Center.X,hit.Center.Y,frame.SystemTimestamp);
                },ct);
                if(move.Enter)
                {
                    var next=(await session.WorldForInputAsync(at.Frame,ct)).Frame;
                    if(!next.SameViewport(at.Frame) || !mount.Flying(next) || flight.Generation!=context.Execution.Generation)
                        throw new ObservationInvalidatedException();
                    var position=move.Position ?? CaptureTurn.AimAt(here,facing,Math.Min(step,move.Elapsed.TotalSeconds*speed));
                    air.Height=flight with {Position=position,Stamp=context.Execution.Elapsed};
                    _encounter=new Encounter(next,move.Range);
                    return at with {Frame=next,Position=position};
                }
            }
            at=await ObservePositionAsync(ct);
            at=await ConfirmDepartureAsync(ct,KiboTravel.Fix(at,this.target));
            if(!session.Flying || context.Execution.Generation!=flight.Generation) throw new ObservationInvalidatedException();
            air.Height=air.Height!.Value with {Position=at.Position!,Stamp=context.Execution.Elapsed};
        }
        if (Meters(KiboTravel.Fix(at,target),target)>50)
            throw new CaptureInterruptedException("尚未进入目标水平范围，重新核对地图位置");
        context.Log("已在近处或未找到安全落点，保留当前飞行高度");
        _terrainApproach=false;
        return at;
    }
}
