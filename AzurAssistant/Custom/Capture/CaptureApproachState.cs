using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal sealed class CaptureApproachState
{
    internal bool Aligned { get; private set; }
    internal void Confirm() => Aligned=true;
    internal void Reset() => Aligned=false;
    internal bool NeedsTurn(int error)
    {
        if(CaptureTurn.OnCourse(error)) Confirm();
        return !Aligned;
    }

    internal static bool OffCourse(int error,double? range) => range is >CaptureTurn.EntryMeters && !CaptureTurn.CanAdvance(error);

    internal static bool RangeConflict(double? range,double projected) => range is >0 and <= CaptureTurn.EntryMeters
        && double.IsFinite(projected)
        // 斜距不应显著小于水平估距。单个数字在远处更易漏掉十位。
        && projected-range.Value > (range < 10 ? KiboHover.NearBoundary : CaptureTurn.EntryMeters);

    internal static bool Ready(double? range,int count,bool specialPlate) => count<=1 &&
        (range is >0 and <=CaptureTurn.EntryMeters || range is null && specialPlate);
}

internal sealed partial class KiboCaptureModule
{
    private readonly CaptureApproachState _approach=new();
    private readonly record struct Encounter(FrameSnapshot Frame,double? Range);
    private Encounter? _encounter;

    private static async Task<Encounter?> CheckEncounterAsync(KiboHuntVision vision, FrameSnapshot frame, CancellationToken ct, double projected, MarkerHit[]? marks=null)
    {
        var sight=await ReadEncounterAsync(vision,frame,marks ?? vision.ReadMarkers(frame,ct).World,ct,projected);
        return sight.Enter ? new Encounter(frame,sight.Range) : null;
    }

    private static async Task<(bool Enter,double? Range)> ReadEncounterAsync(KiboHuntVision vision,FrameSnapshot frame,MarkerHit[] icons,CancellationToken ct,double projected)
    {
        if(icons.Length>1) return (false,null);
        double? range=null;
        if(icons is [var icon])
            range=await KiboHover.ReadRangeAsync(vision.Ocr,frame,icon.Center.X,icon.Center.Y,ct);
        ct.ThrowIfCancellationRequested();
        if(CaptureApproachState.RangeConflict(range,projected)) range=null;
        var plate=range is null && vision.LocateSpecial(frame,null) is [{Confidence: >=.67}];
        return (CaptureApproachState.Ready(range,icons.Length,plate),range);
    }

    // Never block hold refresh on OCR. Drain the single outstanding read after releasing W.
    internal static async Task<(TimeSpan Elapsed,double? Range,bool Enter)> ApproachHeldAsync(TaskContext context,
        FrameSnapshot start,TimeSpan duration,Func<FrameSnapshot,CancellationToken,int?> steer,
        Func<FrameSnapshot,CancellationToken,Task<(bool Enter,double? Range)>> observe,CancellationToken token,bool flight=false)
    {
        using var work=CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<(bool Enter,double? Range)>? pending=null;
        FrameSnapshot source=start;
        var generation=context.Execution.Generation;
        (bool Enter,double? Range) hit=default;
        async Task Collect()
        {
            if(pending is null) return;
            var result=await pending;
            pending=null;
            if(result.Enter && NavigationSession.Fresh(source,450) && context.Execution.IsObservationCurrent(source)
                && generation==context.Execution.Generation) hit=result;
        }
        try
        {
            var elapsed=await FollowForwardAsync(context,start,duration,(f,t)=>
            {
                if(pending?.IsCompleted==true) Collect().GetAwaiter().GetResult();
                if(hit.Enter) return null;
                if(pending is null)
                {
                    source=f;
                    pending=observe(f,work.Token);
                }
                return steer(f,t);
            },token,flight);
            await Collect();
            token.ThrowIfCancellationRequested();
            return (elapsed,hit.Range,hit.Enter);
        }
        finally
        {
            work.Cancel();
            if(pending!=null) try {await pending;} catch(OperationCanceledException) when(work.IsCancellationRequested) { }
        }
    }

    private async Task<(TimeSpan Elapsed,double? Range,bool Enter,MapPosition? Position)> ApproachHeldAsync(KiboHuntVision vision,FrameSnapshot start,
        MapPosition origin,MapPosition goal,double step,double speed,Func<FrameSnapshot,MarkerHit[],int?> steer,CancellationToken token)
    {
        var duration=TimeSpan.FromSeconds(step/speed);
        var run=new CaptureRun(origin,goal,step,speed,start.SystemTimestamp);
        using var tracking=CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<NavigationObservation>? fix=null;
        var nextFix=start.SystemTimestamp;
        var generation=context.Execution.Generation;
        int? Guide(FrameSnapshot f,CancellationToken t)
        {
            var icons=ReadOnce(f,t);
            if(fix?.IsCompleted==true)
            {
                var sample=fix.GetAwaiter().GetResult();
                fix=null;
                if(sample is {Page:NavigationPage.World,Position:{} p,HasPendingPosition:false,IsAnchorRelative:false}
                    && sample.Frame.SameViewport(f) && context.Execution.IsObservationCurrent(sample.Frame)
                    && NavigationSession.Fresh(sample.Frame,450)) run.Observe(p,sample.Frame.SystemTimestamp);
            }
            if(!run.Continue(f.SystemTimestamp,icons.Length==1)) return null;
            if(fix==null && f.SystemTimestamp>=nextFix)
            {
                nextFix=f.SystemTimestamp+TimeSpan.FromMilliseconds(180);
                fix=Task.Run(()=>session.MinimapReader(f,tracking.Token),tracking.Token);
            }
            return steer(f,icons);
        }
        long id=-1;
        MarkerHit[] marks=[];
        MarkerHit[] ReadOnce(FrameSnapshot f,CancellationToken t)
        {
            if(id!=f.Id)
            {
                marks=vision.ReadMarkers(f,t).World;
                id=f.Id;
            }
            return marks;
        }
        try
        {
            var move=await ApproachHeldAsync(context,start,duration,Guide,(frame,t)=>
            {
                var snapshot=ReadOnce(frame,t);
                var projected=KiboDetour.Meters(run.Latest ?? origin,goal);
                return Task.Run(async ()=>
                {
                    var seen=await CheckEncounterAsync(vision,frame,t,projected,snapshot);
                    return (seen.HasValue,seen?.Range);
                },t);
            },token,flying);
            if(generation!=context.Execution.Generation) throw new ObservationInvalidatedException();
            var latest=run.Latest;
            var location=latest is null ? "无有效定位" : $"({latest.X:F1},{latest.Y:F1}) 距估位 {KiboDetour.Meters(latest,goal):F1} 米";
            var reason=move.Enter ? "近距进入星结" : run.Stop ?? "走完本段或视觉中断";
            context.Log($"捕捉松键 {move.Elapsed.TotalSeconds:F2} 秒，{location}，{reason}");
            if(!move.Enter && (run.Reversed || run.Stop=="移动定位超时" || run.Stop=="紫标与坐标同时失效"))
            {
                if(run.Reversed) _approach.Reset();
                throw new CaptureInterruptedException(reason);
            }
            return (move.Elapsed,move.Range,move.Enter,latest);
        }
        finally
        {
            tracking.Cancel();
            if(fix!=null) try { await fix; } catch(OperationCanceledException) when(tracking.IsCancellationRequested) { }
        }
    }
}
