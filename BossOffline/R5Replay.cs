using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Game.Combat;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

internal static class R5Replay
{
    private sealed class Reconnect : TaskExecution
    {
        internal int Epoch;
        public override int Generation => Epoch;
    }
    public static async Task RunAsync(string source)
    {
        long id=0;
        FrameSnapshot Read(string code)
        {
            var path=Directory.GetFiles(source,"*"+code+"*大世界*.png").Single();
            var bmp=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(path)),PixelFormats.Bgra32,null,0);
            byte[] data=new byte[bmp.PixelWidth*bmp.PixelHeight*4];
            bmp.CopyPixels(data,bmp.PixelWidth*4,0);
            return new FrameSnapshot(++id,Stopwatch.GetElapsedTime(0),DateTimeOffset.Now,bmp.PixelWidth,bmp.PixelHeight,1,1,data);
        }
        var low=Read("c6b249a1");
        var live=Read("6b012e9e");
        var mob=Read("44fadc85");
        if(!EnemyHealthBars.BossGauge(low) || EnemyHealthBars.BossFrameOnly(low)
            || !EnemyHealthBars.BossFrameOnly(live) || EnemyHealthBars.BossGauge(mob))
            throw new Exception("现场图分类不符合预期");
        int attacks=0,closes=0;
        bool open=false;
        FrameSnapshot New(FrameSnapshot frame)=>frame with {Id=++id,SystemTimestamp=Stopwatch.GetElapsedTime(0)};
        async Task<FrameSnapshot> Feed()
        {
            await Task.Delay(60);
            return New(open ? mob : live);
        }
        var feed=MockDevice.Make<IFrameFeed>((n,a)=>Feed());
        var input=MockDevice.Make<IGameInput>((n,a)=>{
            if (n=="ReleaseAll") return null;
            if (n=="PressKeyAsync" && (GameKey)a[1]! == GameKey.E) attacks++;
            else if(n=="PressKeyAsync" && open && (GameKey)a[1]! == GameKey.Escape){closes++;open=false;}
            else throw new Exception("非法按键 "+n);
            return Task.CompletedTask;
        });
        var nav=new ReplayNavigation((n,a)=>{
            if(n=="BeginLocalization")return null;
            if(!n.StartsWith("Observe"))throw new Exception(n);
            return Task.FromResult(new NavigationObservation((FrameSnapshot)a[0]!,open ? NavigationPage.LocalMap : NavigationPage.World));
        });
        var dir=Path.Combine(AppContext.BaseDirectory,"logs","replay",Guid.NewGuid().ToString("N"));
        var frames=new BossDiagnostics(feed,dir);
        frames.Begin("暗夜守望者");
        var ctx=new TaskContext(frames,input,Console.WriteLine);
        var ct=CancellationToken.None;
        var rotation=new FieldCombat(new CombatTemplate("test",[new CombatMove(CombatAction.E,100)]),_=>true,
            resetAfterGap:false,confirmedBoss:true);
        await rotation.ObserveAsync(New(live),ctx,ct);
        await rotation.ObserveAsync(New(low),ctx,ct);
        if (attacks!=1 || rotation.LastAttackAt==null) throw new Exception("残血未攻击");
        await rotation.ObserveAsync(New(mob),ctx,ct);
        if (attacks!=1) throw new Exception("浮动血条误打");
        Console.WriteLine("PASS 暗夜守望者残血实图继续攻击，蓝晶刺精英浮动条拒绝");
        var samples=new FightDiagnostics(TimeSpan.Zero);
        foreach(var t in new[]{59,60,61,74,75,89,90})
            samples.Sample(ctx,TimeSpan.FromSeconds(t),low,false,true,rotation.LastAttackAt);
        if (Directory.GetFiles(dir,"*.png").Length!=3) throw new Exception("诊断截图间隔不正确");
        Console.WriteLine("PASS 60/75/90 秒恰好三张诊断图");
        if(await BossBattleGate.ProbeAsync(ctx,ct)==null)throw new Exception("未发现当前 Boss");
        if(!await frames.BeforeRetryAsync(ctx,nav,"重传",ct))throw new Exception("重传未取消");
        open=true;
        var world=await BossBattleGate.ReturnToWorldAsync(ctx,nav,ct);
        if(!EnemyHealthBars.BossFrameOnly(world) || open || closes!=1)throw new Exception("未关图接管");
        open=true;
        if(!await frames.BeforeRetryAsync(ctx,nav,"关图见血条",ct) || open || closes!=2)
            throw new Exception("关图后未取消重传");
        var clock=new Reconnect();
        int reads=0;
        async Task<FrameSnapshot> Recover()
        {
            await Task.Delay(65);
            if (++reads==1) clock.Epoch++;
            return New(low);
        }
        var reconnect=MockDevice.Make<IFrameFeed>((n,a)=>Recover());
        var log=new List<string>();
        var battle=new TaskContext(reconnect,input,log.Add,ExecutionControl:clock);
        var task=new BossFarmTask(nav,[],new CombatTemplate("test",[new CombatMove(CombatAction.E,100)]));
        var outcome=await task.FightAsync(New(live),battle,new BossFarmAssets(Path.Combine(AppContext.BaseDirectory,"assets","boss")),
            TimeSpan.FromSeconds(4),ct);
        if (attacks<2 || outcome!=BossFarmTask.FightOutcome.Timeout || !log.Any(x=>x.Contains("恢复后确认")))
            throw new Exception("网络恢复后未继续攻击残血 Boss");
        Console.WriteLine("PASS 模拟断线后恢复攻击，持续残血未提前记杀");
        Console.WriteLine("PASS 菇噜噜实图启动检查、截图中断、关图后见血条取消传送");
    }
}
