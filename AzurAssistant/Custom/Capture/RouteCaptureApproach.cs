using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;
using static AzurAssistant.Features.Routes.KiboDetour;

namespace AzurAssistant.Features.Routes;

internal static class CaptureTurn
{
    internal const double EntryMeters = KiboHover.HoldRange;
    internal static bool NearEntry(double meters) => meters is >=0 and <= EntryMeters;
    internal static bool Stable(double? first, double? second, int dy, TimeSpan age) =>
        first is >0 and <=115 && second is >0 and <=115 && Math.Abs(first.Value-second.Value)<=2
        && Math.Abs(dy)<=35 && age>TimeSpan.Zero && age<=TimeSpan.FromSeconds(2);
    // 接近后投影点可能已在身后。只有同一近景紫标连续两帧的方位和距离吻合，才用新方向纠偏。
    internal readonly record struct BearingSample(double Degrees, double Range, int X, int Y, TimeSpan Stamp)
    {
        internal bool Confirms(BearingSample prior) =>
            Range is > EntryMeters and <= 50 && prior.Range is > EntryMeters and <= 50
            && Stable(prior.Range, Range, Y - prior.Y, Stamp - prior.Stamp)
            && Stamp - prior.Stamp <= TimeSpan.FromSeconds(1) && Math.Abs(X - prior.X) <= 120
            && Math.Abs(Math.IEEERemainder(Degrees - prior.Degrees, 360)) <= 15;
    }

    internal static int Search(int count, int direction) => count switch
    {
        0 => Math.Sign(direction)*10,
        1 => -Math.Sign(direction)*10,
        _ => 0
    };
    internal static MapPosition AimAt(MapPosition here, double bearing, double range)
    {
        var radians=(bearing-90)*Math.PI/180;
        var pixels=range/CaptureCoordinateMover.MetersPerPixel(here);
        return here with {X=here.X+pixels*Math.Cos(radians),Y=here.Y+pixels*Math.Sin(radians)};
    }
    internal static bool OnCourse(int error) => Math.Abs(error) <= 120;
    internal static bool CanAdvance(int error) => Math.Abs(error) <= 240;
    internal static int Steer(KiboFollow follow,int x,int y,TimeSpan time) =>
        follow.TrackRoute(x,y,time,Math.Abs(x-960)<=32,true).X;
    internal static double Advance(double range, double speed) => !double.IsFinite(speed) || speed<=0 || range is not (>EntryMeters and <=115)
        ? 0 : range-(EntryMeters-2);

    internal static double ClearRun(KiboTravel.Surface map, MapPosition from, double bearing, double height, double meters)
    {
        if (!double.IsFinite(meters) || meters<=0) return 0;
        var clear=0d;
        while (clear<meters)
        {
            var segment=Math.Min(12,meters-clear);
            var start=clear==0 ? from : AimAt(from,bearing,clear);
            if (!KiboSightline.ClearAdvance(map,start,bearing,height,segment)) break;
            clear+=segment;
        }
        return clear;
    }
}

internal sealed class CaptureWallProgress
{
    private bool pending;
    internal int Failures { get; private set; }
    internal void Sent() => pending=true;
    internal void Observe(double displacement)
    {
        if(!pending) return;
        pending=false;
        if(!double.IsFinite(displacement) || displacement<0) return;
        Failures=displacement<.5 ? Failures+1 : 0;
        if(Failures>=3)
        {
            Failures=0;
            throw new CaptureInterruptedException("短步未确认位移，重读目标和当前位置");
        }
    }
}

internal sealed partial class KiboCaptureModule
{
    internal static async Task<double> VerticalPulseAsync(TaskContext context, FrameSnapshot frame,
        double meters, double speed, double maxSeconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(meters) || !double.IsFinite(speed) || speed <= 0 || maxSeconds is not (>0 and <=.45))
            throw new TerrainObservationException("升降参数无效，重新获取飞行状态");
        if (meters == 0) return 0;
        var generation = context.Execution.Generation;
        if (!context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame,300))
            throw new ObservationInvalidatedException();
        var key = meters>0 ? GameKey.Jump : GameKey.MovementMode;
        var duration = TimeSpan.FromSeconds(Math.Min(Math.Abs(meters)/speed,maxSeconds));
        TimeSpan elapsed;
        using (var hold = await context.Input.BeginKeyHoldAsync(frame,key,token))
        {
            var start = Stopwatch.GetTimestamp();
            await Task.Delay(duration,token);
            elapsed = Stopwatch.GetElapsedTime(start);
        }
        token.ThrowIfCancellationRequested();
        if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(frame))
            throw new ObservationInvalidatedException();
        return Math.CopySign(speed*elapsed.TotalSeconds,meters);
    }

    private Action<string>? _timing;
    private readonly CaptureWallProgress captureWall=new();
    internal static async Task<TimeSpan> FollowForwardAsync(TaskContext context, FrameSnapshot start,
        TimeSpan duration, Func<FrameSnapshot,CancellationToken,int?> follow, CancellationToken token, bool flying=false)
    {
        token.ThrowIfCancellationRequested();
        var generation=context.Execution.Generation;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
        var hold=await context.Input.BeginKeyHoldAsync(start,GameKey.Forward,token);
        var begin=Stopwatch.GetTimestamp();
        var last=start;
        TimeSpan held;
        try
        {
            budget.CancelAfter(duration);
            while (Stopwatch.GetElapsedTime(begin)<duration)
            {
                var frame=await context.Frames.ReadForInputCheckAsync(last.SystemTimestamp,budget.Token);
                if(frame is null || frame.Id<=last.Id || frame.SystemTimestamp<=last.SystemTimestamp
                    || !start.SameViewport(frame) || generation!=context.Execution.Generation
                    || !context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame,350)) break;
                var dx=follow(frame,budget.Token);
                if(dx is null || !NavigationSession.Fresh(frame,350) || generation!=context.Execution.Generation) break;
                await hold.RefreshAsync(frame,budget.Token);
                if(dx.Value!=0) await context.Input.MovePointerRelativeAsync(frame,dx.Value,0,budget.Token);
                last=frame;
            }
        }
        catch(OperationCanceledException) when(budget.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            hold.Dispose();
            held=Stopwatch.GetElapsedTime(begin);
            if(flying && CaptureCoordinateMover.NeedsCruiseBrake(held) && generation==context.Execution.Generation)
            {
                var sent=await CaptureCoordinateMover.CancelFlightCruiseAsync(context,last,token);
                context.Log($"捕捉前进已松键，持续 {held.TotalSeconds:F2} 秒，主动制动={sent}");
                if(!sent && !token.IsCancellationRequested) throw new ObservationInvalidatedException();
            }
        }
        token.ThrowIfCancellationRequested();
        return held;
    }
    private async Task<bool> RouteCaptureAsync(NavigationObservation departure, KiboHuntVision vision, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(110));
        var ct = deadline.Token;
        var generation = context.Execution.Generation;
        var reference = departure.Frame;
        var here = departure.Position!;
        var target = _landingTarget ?? this.target;
        var headingEstimate = Bearing(here,target);
        CaptureTurn.BearingSample? previousBearing = null;
        var follow = new KiboFollow();
        var surface = travel.Map(here.MapId);
        var height = air.Height;
        var speed = flying ? Math.Clamp(height?.Speed.HorizontalMetersPerSecond ?? 9, 4, 24) : 4;
        var measured = (double?)null;
        var measuredAt=TimeSpan.Zero;
        var measuredY=0;
        var badRange=0;
        var direction=0;
        var turns=0;
        var blocked=0;
        MapPosition? beforeStep=null;
        var afterStep = (double?)null;
        var lost = 0;
        var search = 0;
        var moves = 0;
        var vertical = 0;
        var last = reference.SystemTimestamp;
        var hud = new MountHud();
        var lastId=reference.Id;
        if(!flying || height is {} initial && (!double.IsFinite(initial.Height) || initial.Stamp>context.Execution.Elapsed
            || initial.Generation!=generation || !initial.Position.SameMap(here)
            || Meters(initial.Position,here)>25 || context.Execution.Elapsed-initial.Stamp>TimeSpan.FromSeconds(10))) height=null;
        bool Stop(string reason)
        {
            token.ThrowIfCancellationRequested();
            air.Height=height;
            throw new CaptureInterruptedException(reason);
        }
        bool ValidFrame(FrameSnapshot f) => !ct.IsCancellationRequested && generation==context.Execution.Generation && reference.SameViewport(f)
            && context.Execution.IsObservationCurrent(f) && NavigationSession.Fresh(f,450) && !f.IsJapaneseClient
            && MountHud.CanRead(f) && session.HasTravelHud(f) && KiboCapture.CanEnter(flying,hud.Read(f));
        async Task<FrameSnapshot> Read()
        {
            await context.Execution.WaitAsync(ct);
            var f=await context.Frames.ReadForInputCheckAsync(Stopwatch.GetElapsedTime(0),ct);
            ct.ThrowIfCancellationRequested();
            if(f is null || f.Id<=lastId || f.SystemTimestamp<=last || !ValidFrame(f)) throw new ObservationInvalidatedException();
            lastId=f.Id;
            last=f.SystemTimestamp;
            return f;
        }
        if(_encounter is {} encounter)
        {
            _encounter=null;
            if(reference.SameViewport(encounter.Frame) && context.Execution.IsObservationCurrent(encounter.Frame)
                && NavigationSession.Fresh(encounter.Frame,450))
                return await Enter(ValidFrame(reference) ? reference : await Read(),encounter.Range);
        }
        context.Log("独立捕捉接管，连续接近，暂停航线控制");
        for(int i=0;i<160;i++)
        {
            ct.ThrowIfCancellationRequested();
            var f=await Read();
            var reading=vision.ReadMarkers(f,ct);
            var icons=reading.World;
            var projected=Meters(here,target);
            double? alternateBearing=null;
            if (icons.Length==1 && reading.Minimap is {} mini)
            {
                var mx=mini.Center.X-144;
                var my=mini.Center.Y-124;
                if(mx*mx+my*my>=144)
                {
                    var bearing=Math.Atan2(mx,-my)*180/Math.PI;
                    if(Math.Abs(Math.IEEERemainder(bearing-headingEstimate,360))<=45) headingEstimate=bearing;
                    else if(flying && projected<=50) alternateBearing=bearing;
                }
            }
            if(icons.Length!=1)
            {
                previousBearing=null;
                follow.Lost();
                measured=null;
                if(icons.Length==0 && vision.LocateSpecial(f,null) is [{Confidence: >=.67}])
                    return await Enter(ValidFrame(f) ? f : await Read(),null);
                if(++lost>8) return Stop(icons.Length==0 ? "暂未识别目标，重读位置" : "多个紫标未分离，重定位确认目标");
                if(!_approach.Aligned && icons.Length==0 && lost is 3 or 6 && ValidFrame(f) && NavigationSession.Fresh(f,350))
                {
                    if(direction==0 && moves==0 && turns==0 && departure.FacingDegrees is {} heading && double.IsFinite(heading))
                    {
                        var angle=Math.IEEERemainder(Bearing(here,target)-heading,360);
                        if(Math.Abs(angle)>10) direction=Math.Sign(angle);
                    }
                    var scan=CaptureTurn.Search(search,direction);
                    if(scan!=0)
                    {
                        await context.Input.MovePointerRelativeAsync(f,scan,0,ct);
                        search++;
                    }
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(140),ct);
                continue;
            }
            var icon=icons[0].Center;
            if (!ValidFrame(f) || !NavigationSession.Fresh(f,350)) continue;
            lost=0;
            direction=Math.Sign(icon.X-960);
            if(projected>CaptureTurn.EntryMeters+20 && _approach.NeedsTurn(icon.X-960))
            {
                var turn=follow.TrackRoute(icon.X,icon.Y,f.SystemTimestamp,false,true).X;
                if(turn!=0) await context.Input.MovePointerRelativeAsync(f,turn,0,ct);
                turns++;
                continue;
            }
            var range=await KiboHover.ReadRangeAsync(vision.Ocr,f,icon.X,icon.Y,ct);
            ct.ThrowIfCancellationRequested();
            var conflict=CaptureApproachState.RangeConflict(range,projected);
            if(CaptureApproachState.Ready(range,icons.Length,false) && !conflict)
                return await Enter(ValidFrame(f) ? f : await Read(),range);
            if((range is null || conflict) && vision.LocateSpecial(f,null) is [{Confidence: >=.67}])
                return await Enter(ValidFrame(f) ? f : await Read(),null);
            if(conflict)
            {
                if(++badRange==1) context.Log($"紫标读数 {range:F0} 米与估距 {projected:F1} 米冲突，保留原目标复读");
                if(badRange>=6) return Stop("近距读数持续冲突，复核原目标位置");
                continue;
            }
            if (!ValidFrame(f))
            {
                f=await Read();
                if(vision.ReadMarkers(f,ct).World is not [var live] || !ValidFrame(f)) continue;
                icon=live.Center;
            }
            var needsTurn=_approach.NeedsTurn(icon.X-960) || CaptureApproachState.OffCourse(icon.X-960,range);
            var dx=follow.TrackRoute(icon.X,icon.Y,f.SystemTimestamp,!needsTurn,approach:true).X;
            if(needsTurn)
            {
                if(dx!=0)
                {
                    await context.Input.MovePointerRelativeAsync(f,dx,0,ct);
                    turns++;
                }
                continue;
            }
            if(range is not (>0 and <=115) || (Math.Abs(range.Value-projected)>15
                && !CaptureTurn.Stable(measured,range,icon.Y-measuredY,f.SystemTimestamp-measuredAt)))
            {
                measured=range;
                measuredY=icon.Y;
                measuredAt=f.SystemTimestamp;
                if(++badRange>=6) return Stop("紫标距离缺失或跳变，重定位后复测");
                continue;
            }
            var r=range.Value;
            if (alternateBearing is { } angleNow && r<=50)
            {
                var candidate=new CaptureTurn.BearingSample(angleNow,r,icon.X,icon.Y,f.SystemTimestamp);
                var prior=previousBearing;
                previousBearing=candidate;
                if (prior is null || !candidate.Confirms(prior.Value)) continue;
                var estimate=CaptureTurn.AimAt(here,angleNow,r);
                if (!Valid(here,estimate) || Meters(this.target,estimate)>50
                    || BossCaptureZone.Exclude(estimate,_allowCaptureNearBoss,context.Log))
                    return Stop("近距方位修正超出原候选范围或落入首领保护区");
                context.Log($"近距紫标方位已复核，追踪方向 {headingEstimate:F0}° → {angleNow:F0}°，距离 {r:F0} 米");
                headingEstimate=angleNow;
                target=estimate;
            }
            else if (previousBearing is { } pending && f.SystemTimestamp-pending.Stamp<=TimeSpan.FromSeconds(1)
                && Math.Abs(Math.IEEERemainder(pending.Degrees-headingEstimate,360))>45) continue;
            var fresh=NavigationSession.Fresh(f,110) && dx==0 ? f : await Read();
            measured=null;
            if(vision.ReadMarkers(fresh,ct).World is not [var current] || current.Center.DistanceTo(icon)>155
                || !CaptureTurn.CanAdvance(current.Center.X-960) || fresh.SystemTimestamp-f.SystemTimestamp>TimeSpan.FromSeconds(1)
                || !ValidFrame(fresh)) continue;
            badRange=0;
            if(afterStep is { } old && beforeStep is {} previous)
            {
                afterStep=null;
                if(r>=old-.5 && r>20)
                {
                    var fix=await ObservePositionAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    if(fix.Frame.Id<=lastId || fix.Frame.SystemTimestamp<=last || !ValidFrame(fix.Frame))
                        throw new ObservationInvalidatedException();
                    lastId=fix.Frame.Id;
                    last=fix.Frame.SystemTimestamp;
                    here=fix.Position!;
                    var delta=Meters(previous,here);
                    captureWall.Observe(delta);
                    if(delta>=.5)
                    {
                        if(height is {} moving) air.Height=height=moving with {Position=here,Stamp=context.Execution.Elapsed};
                        context.Log($"目标仍在移动，实测前进 {delta:F1} 米，持续追踪");
                        continue;
                    }
                    context.Log($"短步无位移 {captureWall.Failures}/3，重新锁定并缩短步长");
                    continue;
                }
                captureWall.Observe(Meters(previous,here));
            }
            context.Log($"独立捕捉：紫标 {r:0.#} 米，水平偏差 {current.Center.X-960}px");
            if(flying && (surface is null || height is not {} usable || !double.IsFinite(speed)
                || usable.Generation!=generation || !double.IsFinite(usable.Height))) return Stop("缺少可用的离航高度或净空数据");
            if(blocked==0 && _terrainApproach==false && surface is not null && height is {} high
                && CaptureTerrain.AimLevel(surface,here,target,high.Height,r) is {} lower)
            {
                context.Log($"平原调整瞄准高度，海拔 {high.Height:F1} → {lower:F1} 米");
                air.Height=high;
                await AdjustCaptureLevelAsync(departure with {Frame=fresh,Position=here},lower,ct);
                height=air.Height;
                continue;
            }
            var horizontal = r;
            if (height is {} currentHeight && surface is not null && KiboSightline.Ground(surface,target) is {} floor)
            {
                var dz = currentHeight.Height - floor - 1.2;
                if (Math.Abs(dz)<r) horizontal=Math.Sqrt(r*r-dz*dz);
            }
            var chase = CaptureTurn.AimAt(here, headingEstimate, horizontal);
            if (Valid(here,chase)) { target=chase; projected=horizontal; }
            if(surface is not null && height is { } h && vertical<5 && KiboSightline.Ground(surface,chase) is { } ground)
            {
                var dz=KiboHover.VerticalStep(r,projected,h.Height,ground,current.Center.Y>=615);
                if(dz!=0 && (dz>0 || (_terrainApproach!=false && blocked==0)) && KiboSightline.ClearVertical(surface,here,h.Height,dz))
                {
                    var vz=Math.Clamp(h.Speed.VerticalMetersPerSecond,2,12);
                    if(!double.IsFinite(vz)) return Stop("垂直速度异常，重读高度");
                    if(!ValidFrame(fresh)) continue;
                    var change=await VerticalPulseAsync(context,fresh,dz,vz,.35,ct);
                    air.Height=height=h with {Height=h.Height+change, Stamp=context.Execution.Elapsed};
                    vertical++;
                    continue;
                }
            }
            var step=CaptureTurn.Advance(r,speed);
            if(step<=0 || projected<10 || moves>=45) return Stop("超出接近距离或次数限制");
            var facing=Bearing(here,target);
            if(captureWall.Failures>0 || blocked>0) step=Math.Min(step,1.5);
            step=Math.Min(step,projected);
            var clear=flying ? CaptureTurn.ClearRun(surface!,here,facing,height!.Value.Height,step) : step;
            var nextPoint=CaptureTurn.AimAt(here,facing,clear>0 ? clear : Math.Min(12,step));
            var wall=!AzurAssistant.Features.WorldMap.AirWallZones.IsClearPath([(here.X,here.Y),(nextPoint.X,nextPoint.Y)],here.MapId);
            if(wall || clear<=0)
            {
                var reason=wall ? "前方有空气墙" : "前方净空不足";
                if(!wall && surface is not null && height is {} climb && blocked<2
                    && CaptureTerrain.FlightLevel(surface,here,target,climb.Height,step) is {} level && level>climb.Height)
                {
                    context.Log($"捕捉前方受阻，爬升至海拔 {level:F1} 米后复核");
                    air.Height=climb;
                    await AdjustCaptureLevelAsync(departure with {Frame=fresh,Position=here},level,ct);
                    height=air.Height;
                    blocked++;
                    continue;
                }
                if(++blocked==1) continue;
                if(flying && surface is not null && height is {} flight
                    && KiboSightline.Side(surface,here,target,flight.Height) is var side && side!=0)
                {
                    if(!ValidFrame(fresh)) continue;
                    await context.Input.HoldKeyAsync(fresh,side>0?GameKey.Right:GameKey.Left,
                        TimeSpan.FromSeconds(Math.Min(.3,2/speed)),ct);
                    return Stop($"{reason}，已短侧移，重读位置和高度");
                }
                return Stop($"{reason}且无可确认侧路，重新定位");
            }
            if(!ValidFrame(fresh)) continue;
            step=clear;
            var lastError=current.Center.X-960;
            var lastSeen=fresh.SystemTimestamp;
            var move = await ApproachHeldAsync(vision,fresh,here,target,step,speed,
                (frame,marks) =>
                {
                    if(!ValidFrame(frame) || frame.Id<=lastId || frame.SystemTimestamp<=last) return null;
                    lastId=frame.Id;
                    last=frame.SystemTimestamp;
                    if(marks.Length==0) return CaptureTurn.OnCourse(lastError)
                        && frame.SystemTimestamp-lastSeen<=TimeSpan.FromMilliseconds(350) ? 0 : null;
                    if(marks is not [var hit]) return null;
                    lastSeen=frame.SystemTimestamp;
                    lastError=hit.Center.X-960;
                    if(!CaptureTurn.CanAdvance(lastError)) return null;
                    return CaptureTurn.Steer(follow,hit.Center.X,hit.Center.Y,frame.SystemTimestamp);
                },ct);
            var advance=move.Elapsed;
            var reached=move.Position ?? CaptureTurn.AimAt(here,facing,Math.Min(step,advance.TotalSeconds*speed));
            if(move.Enter)
            {
                here=reached;
                if(height is {} held) height=held with {Position=here,Stamp=context.Execution.Elapsed};
                return await Enter(await Read(),move.Range);
            }
            if (advance.TotalMilliseconds < 30) continue;
            captureWall.Sent();
            beforeStep=here;
            blocked=0;
            moves++;
            afterStep=r;
            here=reached;
            if(height is {} kept) air.Height=height=kept with {Position=here,Stamp=context.Execution.Elapsed};
        }
        return Stop("接近超出观察次数");

        async Task<bool> Enter(FrameSnapshot frame,double? range)
        {
            ct.ThrowIfCancellationRequested();
            if(!ValidFrame(frame)) return Stop("进入捕捉前画面失效，重新获取目标");
            context.Log(range.HasValue ? $"画面距离 {range:F1} 米，直接按 G" : "识别到唯一特殊名牌，直接按 G");
            var focus=range is {} distance ? CaptureTurn.AimAt(here,headingEstimate,distance) : here;
            var pose=departure with {Frame=frame,Position=here};
            air.Height=height;
            var state=new KiboCapture.AimState(height){Arrival=pose,RouteVisit=true,Follow=follow,OnEnter=()=>_entered=true,
                OnEntered=()=>_timing?.Invoke("按 G"), OnFirstThrow=()=>_timing?.Invoke("首次投卡")};
            try {return await KiboCapture.TryAsync(context,session,focus,token,vision,state,save);}
            finally {chaseTravel=state.TravelMeters;}
        }
    }
}
