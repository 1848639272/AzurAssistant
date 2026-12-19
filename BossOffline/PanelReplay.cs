using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

internal sealed class PanelReplay : TaskExecution
{
    private int epoch;
    public override int Generation=>epoch;
    public async Task Run(string folder,PpOcrReader reader,string scenario)
    {
        var frames = new Dictionary<int,byte[]>();
        bool retry=scenario=="retry";
        bool late=scenario=="late-map"; int timeouts=0;
        bool heal=scenario=="heal";
        bool drift=scenario=="drift", changed=false;
        bool confirm=scenario=="confirm" || retry || heal;
        bool yellow=confirm || scenario=="no-dialog";
        int page=heal?5:scenario=="revive"?26:yellow?18:11;
        int seq=0, clicks=0, escapes=0;
        bool resumed=false;
        bool noDialog=scenario=="no-dialog";
        bool pause=scenario=="pause";
        bool direct=scenario=="direct";
        byte[] Pixels(int n)
        {
            if(!frames.ContainsKey(n))
            {
                var bmp=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(Path.Combine(folder,n+".png"))),PixelFormats.Bgra32,null,0);
                var bytes=new byte[1920*1080*4];
                bmp.CopyPixels(bytes,7680,0);
                frames.Add(n,bytes);
            }
            return frames[n];
        }
        async Task<FrameSnapshot> Read(string method)
        {
            await Task.Delay(45);
            var data=Pixels(page);
            if (drift && page==10 && method=="ReadForInputCheckAsync" && !changed)
            {
                data=new byte[data.Length];
                changed=true;
            }
            return new(++seq,Stopwatch.GetElapsedTime(0),DateTimeOffset.Now,1920,1080,1,1,data);
        }
        var feed=MockDevice.Make<IFrameFeed>((n,args)=>Read(n));
        var input=MockDevice.Make<IGameInput>((n,a)=>{
            if(late && n=="ReleaseAll") return null;
            if(heal && n=="PressKeyAsync" && (GameKey)a[1]! == GameKey.Map && page==5)
            {
                page=18;
                return Task.CompletedTask;
            }
            if(n=="PressKeyAsync" && (GameKey)a[1]! ==GameKey.Escape && page==0)
            {
                escapes++;
                page=10;
                return Task.CompletedTask;
            }
            if(n!="ClickAsync") throw new Exception("意外按键 "+n);
            var point=(ClientPoint)a[1]!;
            clicks++;
            switch(page)
            {
                case 11 when point.X==1775:page=direct?10:7;break;
                case 7 when point.X==910:page=10;break;
                case 10 when point.X==(resumed||changed?850:900):page=0;break;
                case 18 when point.X==900:page=25;break;
                case 25 when point.X>1600:page=retry && clicks==2?25:confirm?6:5;break;
                case 6 when Math.Abs(point.X-1240)<12 && Math.Abs(point.Y-662)<12:page=10;break;
                case 26 when Math.Abs(point.X-960)<10 && Math.Abs(point.Y-807)<15:page=10;break;
                default:throw new Exception($"错误点击 {page} {point}");
            }
            return Task.CompletedTask;
        });
        var map=new NavigationMap("100000","山谷",0,"unit",8000,8000,"","",1,1,"",[]);
        var nav=new ReplayNavigation((name,args)=>{
            if(name=="get_Maps")return new[]{map};
            if(name=="BeginLocalization")return null;
            if(!name.StartsWith("Observe"))throw new Exception(name);
            var f=(FrameSnapshot)args[0]!;
            if(late && page==10 && timeouts==0) throw new NavigationWaitTimeoutException("模拟补跑地图迟到");
            if(heal && page is 5 or 10) return Task.FromResult(new NavigationObservation(f, NavigationPage.World));
            var id=page==11?"101000":map.Id;
            var offset=resumed||changed?50:0;
            if(page==10 && pause && !resumed){epoch++;resumed=true;}
            return Task.FromResult(page==7?new NavigationObservation(f,NavigationPage.WorldMap,WorldRegion:new(910,360)):
                new NavigationObservation(f,NavigationPage.LocalMap,Registration:new MapImageMatch(1,0,offset,0,20,22,1,1),
                 DisplayedMapId:id, WorldMapButton:new(1775,1025)));
        });
        bool located=false;
        var ctx=new TaskContext(feed,input,msg=>{ Console.WriteLine(msg); located |= msg.Contains("丢弃旧坐标"); },ExecutionControl:this);
        var assets=new BossFarmAssets(BossFarmPoints.DirectoryPath);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        if(page==26)
        {
            await BossFarmTask.RecoverFromDefeatAsync(ctx,limit.Token);
            if(clicks!=1)throw new Exception("复苏");
        }
        else
        {
            var panel=new BossPanelStep(ctx,nav,assets,reader);
            try
            {
                if(heal)
                {
                    await panel.RecoverTeamAsync([new("other","错区","101000","",700,500),
                        new("red","红色",map.Id,"",750,500,"red"), new("first","首黄",map.Id,"",900,500),
                        new("second","次黄",map.Id,"",800,500)],limit.Token);
                    if(page!=10 || clicks!=3 || escapes!=0) throw new Exception("回血多点或未传送");
                    Console.WriteLine("PASS 同区首黄回血只追踪和确认一次，回到大世界");
                    return;
                }
                var count=await panel.OpenAndTravelAsync(new("test","用例",map.Id,"",900,500,yellow?"yellow":"red"),limit.Token,!yellow,makeup:late,
                    issue:message=>{ if(message=="补跑开图超时") timeouts++; });
                if(late && timeouts!=1) throw new Exception("超时后未重新观察");
                if(confirm)
                {
                    if(count!=null || page!=10 || clicks!=(retry?4:3) || escapes!=0) throw new Exception("传送确认异常");
                }
                else if(noDialog || count!=0 || escapes!=1 || clicks!=(direct?2:3) || (pause && !resumed))throw new Exception("面板状态异常");
            }
            catch(BossConfirmationBlocked) when(noDialog && clicks==2 && page==5){}
        }
        if(drift && (!located || !changed)) throw new Exception("没有覆盖地图变化后的重新定位");
        Console.WriteLine($"PASS 交互 {scenario} 点击 {clicks} 关闭 {escapes}");
    }
}
