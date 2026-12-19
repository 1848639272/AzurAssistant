using System.Diagnostics;
using System.Reflection;
using System.IO;
using AzurAssistant.Vision;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Game.Navigation;

public class MockDevice : DispatchProxy
{
    public Func<string, object?[], object?> Handler = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!.Name,args!);
    public static T Make<T>(Func<string,object?[],object?> handler) where T:class
    {
        var result=Create<T,MockDevice>();
        ((MockDevice)(object)result).Handler=handler;
        return result;
    }
}

internal static class Playback
{
    public static async Task Run(MapPosition target, int width, bool respawn, bool wrongMap=false, bool drift=false, string? landing=null,bool noMini=false)
    {
        var pixels=new byte[width*1080*4];
        var mapPixels=new byte[pixels.Length];
        Array.Fill(mapPixels,(byte)255);
        bool capturing=false;
        bool open=false;
        int opened=0,closed=0;
        var map=new NavigationMap(target.MapId,"测试",target.Floor,target.CoordinateVersion,8000,8000,"","",1,1,"",[]);
        var steps=0;
        long seq=0;
        var pos=target with { X=target.X+15 };
        async Task<FrameSnapshot> Read()
        {
            await Task.Delay(70);
            if(respawn && steps>0 || landing=="bar" || landing=="after-map" && closed>0)
            {
                for(var x=640;x<1270;x++)
                {
                    foreach(int y in new[]{89,106}) pixels[(width*y+x)*4+1]=210;
                    foreach(int y in new[]{97,99}) pixels[(width*y+x)*4+2]=210;
                }
            }
            return new(++seq,Stopwatch.GetElapsedTime(0),DateTimeOffset.Now,width,1080,1,1,open?mapPixels:pixels);
        }
        var feed=MockDevice.Make<IFrameFeed>((name,args)=>Read());
        var keys=MockDevice.Make<IGameInput>((name,args)=>{
            if(name=="ReleaseAll") return null;
            if(name=="PressKeyAsync")
            {
                if((GameKey)args[1]! ==GameKey.Map && !open) { open=true; opened++; }
                else if((GameKey)args[1]! ==GameKey.Escape && open) { open=false; closed++; }
                else throw new Exception("地图按键顺序错误");
                return Task.CompletedTask;
            }
            if(open || opened==0 || name!="HoldKeyAsync" || (landing!="drift" && (GameKey)args[1]! != GameKey.Backward) || ++steps>6)
                throw new Exception("不应执行 "+name);
            pos=pos with{X=pos.X+(landing=="drift"?4:-((TimeSpan)args[2]!).TotalMilliseconds*.025)};
            return Task.CompletedTask;
        });
        var nav=new ReplayNavigation((name,args)=>{
            if(name=="BeginLocalization")return null;
            if(name=="get_Maps")return new[]{map};
            if(!name.StartsWith("Observe"))throw new Exception(name);
            var f=(FrameSnapshot)args[0]!;
            if(capturing) return Task.FromResult(new NavigationObservation(f,open ? NavigationPage.LocalMap : NavigationPage.World));
            if (noMini && name=="ObserveMinimapAsync")
                return Task.FromResult(new NavigationObservation(f,NavigationPage.World));
            var minimap=drift && steps==1 && opened==1 ? target : pos;
            if(landing=="missing" && opened>1 && open)
                return Task.FromResult(new NavigationObservation(f,NavigationPage.LocalMap,DisplayedMapId:target.MapId));
            if(landing=="missing" && steps>0 && !open)
                return Task.FromResult(new NavigationObservation(f,NavigationPage.World));
            return Task.FromResult(open ? new NavigationObservation(f,NavigationPage.LocalMap,pos,
                Registration:new MapImageMatch(1,0,0,0,90,95,.2,.8),FacingDegrees:90,
                DisplayedMapId:wrongMap || landing=="drift" && opened>1 ?"wrong":target.MapId)
                : new NavigationObservation(f,NavigationPage.World,minimap,FacingDegrees:90));
        });
        var dir=Path.Combine(AppContext.BaseDirectory,"logs","replay",Guid.NewGuid().ToString("N"));
        var frames=new BossDiagnostics(feed,dir);
        frames.Begin("音霸蛙");
        var ctx=new TaskContext(frames,keys,Console.WriteLine);
        if(landing!=null)
        {
            var outcome=await new BossFlyMover(ctx,nav).FinishLandingAsync(target,CancellationToken.None);
            bool ok=landing switch
            {
                "bar"=> outcome.BarSeen && opened==0 && steps==0,
                "after-map"=> outcome.BarSeen && opened==1 && steps==0,
                "walk-bar"=> outcome.BarSeen && opened==1 && steps==1,
                "wrong"=>outcome.Blocked && opened==1 && steps==0,
                "drift"=>outcome.Blocked && opened==2 && steps==2,
                "missing"=>outcome.Blocked && opened==2 && steps==1,
                "back"=>!outcome.BarSeen && !outcome.Blocked && opened==1 && closed==1 && steps==1,
                _=>false
            };
            if(!ok) throw new Exception($"落地 {landing} 失败 {outcome} 开图 {opened} 步数 {steps}");
            Console.WriteLine($"PASS 落地 {landing} 开图 {opened} 步数 {steps} 血条 {outcome.BarSeen} 停止重跑 {outcome.Blocked}");
            return;
        }
        var result=await BossCentreReturn.RunAsync(ctx,nav,target,5,CancellationToken.None);
        if(wrongMap)
        {
            if(result!=CentreResult.Hold || steps!=0 || opened!=1)throw new Exception("地图不符仍移动");
            BossDiagnostics.Save(ctx,"地图异常");
            if(Directory.GetFiles(dir,"*音霸蛙*现场*.png").Length!=1)throw new Exception("缺异常截图");
            Console.WriteLine("PASS 错区中止并保存现场截图");
            return;
        }
        if(open || opened!=closed || (respawn ? result!=CentreResult.BossVisible || steps!=1 :
            result!=CentreResult.Arrived || steps<2 || opened<(drift?3:2) || pos.DistanceTo(target)>5))
            throw new Exception($"回放失败 {result} 地图 {opened}/{closed} 步数 {steps}");
        if(noMini)
        {
            if(opened<3)throw new Exception("小地图失效未切换大地图");
            Console.WriteLine("PASS 战后小地图全程无坐标，大地图短步复核到达中心");
        }
        if(!respawn)
        {
            if(Directory.Exists(dir))throw new Exception("正常移动生成了异常截图");
            capturing=true;
            var previous=opened;
            if (drift) { open=true; opened++; }
            await frames.BeforeRetryAsync(ctx,nav,"模拟等待超时",CancellationToken.None);
            if(open || opened!=previous+1 || closed!=opened)throw new Exception("截图没有正确切换页面");
            var files=Directory.GetFiles(dir,"*音霸蛙*.png");
            if(files.Length!=2 || !files.Any(f=>f.Contains("大地图")) || !files.Any(f=>f.Contains("大世界")) ||
                files.Select(f=>Path.GetFileName(f).Split("音霸蛙-")[1][..8]).Distinct().Count()!=1 ||
                File.ReadAllBytes(files[0]).SequenceEqual(File.ReadAllBytes(files[1])))
                throw new Exception("重跑前缺少同组的两种页面");
            foreach(var file in files)
                if(!File.ReadAllBytes(file).Take(8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
                    throw new Exception("截图格式错误");
            Console.WriteLine($"PASS 无坐标时从{(drift?"大地图":"大世界")}开始，现拍大世界和大地图各一张并返回");
            opened--; closed--;
        }
        Console.WriteLine($"PASS {width}x1080 回放 {result} {steps} 步，开关地图 {opened} 次，模拟小地图偏差 {drift}");
    }
}

internal sealed class ReplayNavigation(Func<string,object?[],object?> read) : INavigationRecognizer
{
    public NavigationLayout Layout => throw new NotSupportedException();
    public IReadOnlyList<NavigationMap> Maps => (IReadOnlyList<NavigationMap>)read("get_Maps",[])!;
    private Task<NavigationObservation> Page(FrameSnapshot f, CancellationToken t,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "") =>
        (Task<NavigationObservation>)read(name,[f,t])!;
    public Task<NavigationObservation> ObserveAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
    public Task<NavigationObservation> ObserveMapAnchorAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
    public Task<NavigationObservation> ObserveTeleportAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
    public Task<NavigationObservation> ObserveWorldPageAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
    public Task<NavigationObservation> ObserveFlightHudAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
    public Task<NavigationObservation> ObserveMinimapAsync(FrameSnapshot f, CancellationToken t) => Page(f,t);
}
