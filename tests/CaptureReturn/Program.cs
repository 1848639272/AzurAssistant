using AzurAssistant.Game.Navigation;
using AzurAssistant.Features.Routes;

var map = new RouteMap("101000",0,"map-pixel-v1");
MapPosition Pos(double x, double y=100) => new(map.Id,map.Floor,map.CoordinateVersion,x,y);
RoutePoint Point(double x) => new("pass",x,100,map);
RouteDefinition Path(params RoutePoint[] points) => new(6,"return",map,null,points);
static void Check(bool valid,string scenario)
{
    if (!valid) throw new Exception(scenario);
}
var route = Path(Point(0),Point(100),Point(200),Point(300));
var result = KiboRejoin.Nearest(route,1,Pos(60),Pos(20));
Check(result is {Index:1} && result.Value.Position==Pos(60),"do not backtrack past departure");
Check(KiboRejoin.Nearest(route,1,Pos(60),Pos(150),_=>false) is null,"no reachable segment");
Check(KiboRejoin.Nearest(route,1,Pos(60),Pos(150)) is {Index:2},"map back to the original waypoint");
foreach (var stop in new[] {Point(200) with {TeleportId="t"}, Point(200) with {Action=new("wait",Seconds:1)},
    Point(200) with {EscapeStep=0}, Point(200) with {Map=map with {Floor=1}}})
{
    var blocked = Path(Point(0),Point(100),stop,Point(300));
    Check(KiboRejoin.Nearest(blocked,1,Pos(60),Pos(280)) is {Index:1},"do not cross route operations");
}
var landing = Path(Point(0),Point(100) with {PreciseLanding=true},Point(200));
Check(KiboRejoin.Nearest(landing,1,Pos(60),Pos(180)) is {Index:1},"do not skip precise landing");
Check(KiboRejoin.MergeAim(landing,(Pos(100),1),Pos(125),9,_=>true)==Pos(100),"no lead past precise landing");
Console.WriteLine("CaptureReturn passed");
