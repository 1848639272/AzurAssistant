using System.IO;
using System.Reflection;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Features.Routes;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

static void Check(bool ok,string label){if(!ok)throw new Exception(label); Console.WriteLine(label+" PASS");}
File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"AzurAssistant.sln"),string.Empty);
var frame=new FrameSnapshot(1,TimeSpan.Zero,DateTimeOffset.Now,1,1,0,0,new byte[4]);
var p=new MapPosition("100000",0,"v",4000,4000);
foreach(var mode in new[]{"lost","pause","interrupt"}){
 using var pause=new TaskPauseController();
 var ctx=new TaskContext(null!,null!,_=>{},ExecutionControl:pause);
 using var alt=new CruiseAltitude(new RouteDefinition(1,"test",null!,null,[]){TerrainFlight=new()},ctx,new(false),default);
 void Publish()=>typeof(CruiseAltitude).GetMethod("PublishCoverage",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(alt,[p,60d,frame]);
 bool Radius(double? expected)=>WorldMapFlightCoverage.TryGetRadius(p.MapId,out var r)&&r==expected;
 Publish(); Check(Radius(60),"publish");
 if(mode=="lost")new NavigationSession(ctx,new Stub()){LocalizationInterrupted=alt.ClearCoverage}.RestartMovementTracking();
 else if(mode=="pause")await pause.ToggleAsync(()=>{},_=>Task.CompletedTask,default);
 else pause.SetFrameInterruption(true);
 alt.RecordScan(); Check(Radius(null),mode);
 if(mode!="lost"){ Publish(); Check(Radius(null),"stale"); }
}
var wall=Path.Combine(AssistantPaths.Current.UserDirectory,"data","air-walls.json");
if(!wall.StartsWith(AppContext.BaseDirectory)||File.Exists(wall))throw new Exception(wall);
Directory.CreateDirectory(Path.GetDirectoryName(wall)!);
var goal=p with {X=4170};
FlightBypass? Choose()=>FlightBypass.Choose(new(frame,NavigationPage.World,p,FacingDegrees:90),p with {X=4040},goal,1,1,null,false);
Check(Choose()!=null,"open");
try{
 File.WriteAllText(wall,"""{"zones":[{"mapId":"100000","polygon":[[4070,3800],[4080,3800],[4080,4200],[4070,4200]]}]}""");
 Check(Choose()==null&&!AirWallZones.IsClearPath([(4000,4000),(4170,4000)],p.MapId),"wall");
}finally{File.Delete(wall);}
class Stub:INavigationRecognizer{public NavigationLayout Layout=>null!; public Task<NavigationObservation> ObserveAsync(FrameSnapshot frame,CancellationToken token)=>throw new NotImplementedException();}
