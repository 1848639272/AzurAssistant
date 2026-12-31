using AzurAssistant.Game.Navigation;
using static AzurAssistant.Features.Routes.KiboDetour;

namespace AzurAssistant.Features.Routes;

// Use measured displacement even when the icon is hidden. The goal can move, so
// reaching the planned brake point releases W but does not authorize a throw.
internal sealed class CaptureRun(MapPosition start,MapPosition goal,double planned,double speed,TimeSpan stamp)
{
    private double best=Meters(start,goal);
    private TimeSpan lastSeen=stamp;
    internal MapPosition? Latest { get; private set; }
    internal TimeSpan LastFix { get; private set; }=stamp;
    internal string? Stop { get; private set; }
    internal bool Reversed { get; private set; }
    internal bool Observe(MapPosition point,TimeSpan time)
    {
        if(Stop!=null || !start.SameMap(point) || time<=LastFix) return false;
        var dt=(time-LastFix).TotalSeconds;
        var delta=Meters(Latest ?? start,point);
        if(!double.IsFinite(delta) || delta>4+Math.Max(24,speed*2)*dt) return false;
        Latest=point;
        LastFix=time;
        var remaining=Meters(point,goal);
        var distance=Meters(start,goal);
        var moved=Meters(start,point);
        if(distance<=0 || !double.IsFinite(remaining)) return false;
        var along=(distance*distance+moved*moved-remaining*remaining)/(2*distance);
        var lead=Math.Clamp(speed*.2,1,4);
        if(along>=distance || remaining>best+4)
        {
            Reversed=true;
            Stop="已越过目标或正在远离";
        }
        else if(along>=Math.Max(planned*.8,planned-lead)) Stop="到达预计制动位置";
        else if(moved>planned+2) Stop="达到净空检查边界";
        best=Math.Min(best,remaining);
        return true;
    }
    internal bool Continue(TimeSpan now,bool visible)
    {
        if(visible) lastSeen=now;
        if(now-lastSeen>TimeSpan.FromMilliseconds(350) && now-LastFix>TimeSpan.FromMilliseconds(450))
            Stop??="紫标与坐标同时失效";
        if(now-LastFix>TimeSpan.FromSeconds(1.5)) Stop??="移动定位超时";
        return Stop==null;
    }
}
