using AzurAssistant.Game.Combat;
using AzurAssistant.Runtime;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Features.BossFarm;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

Check(BossApproach.AllowStep(6,6,58.1) && !BossApproach.AllowStep(6,0,58.1)
    && !BossApproach.AllowStep(9,9,59),"有限追加补步");
Check(!BossFarmTask.Summary(0,1,["阿玛尔蒂亚"]).Success &&
    !BossFarmTask.Summary(1,2,["角斗蜥"]).Success && BossFarmTask.Summary(2,2,[]).Success,
    "未完成误报成功");
await R7Replay.RunAsync();
var roster = new SwitchMonitor();
TimeSpan tick = TimeSpan.Zero;
void Slot(int n,double delta=0.2) => roster.Observe(n,tick+=TimeSpan.FromSeconds(delta),Console.WriteLine);
void Miss(CombatAction action)
{
    roster.Issued(action,tick);
    Slot(1,1.4);
    Slot(1);
}
Slot(1); Slot(1);
Miss(CombatAction.Slot2); Miss(CombatAction.Slot3); Miss(CombatAction.Slot2);
Check(roster.UnavailableSlot<0,"混合失败或单次失败误触发");
Miss(CombatAction.Slot2);
Check(roster.UnavailableSlot==2,"2 号位失败漏报");
Slot(2); Slot(2);
Check(roster.UnavailableSlot<0,"换人恢复未消除");
roster.Issued(CombatAction.Slot1,tick);
Slot(0,2); Slot(0); Slot(0);
Check(roster.UnavailableSlot<0,"未知号位误报");
roster.Reset();
var catalogue = BossFarmPoints.Load();
Check(BossPanelStep.RecoveryPoint(catalogue,"100000")?.Id=="rookie-chicken" &&
    BossPanelStep.RecoveryPoint(catalogue,"101000")?.Id=="forest-deer" &&
    BossPanelStep.RecoveryPoint(catalogue,null)==null,"实际地区首黄错误");
var wing = new BossPointProgress(5);
for (int k=1;k<=5;k++)
{
    wing.Kill(tick);
    tick+=TimeSpan.FromSeconds(60);
    if (k<5) Check(wing.Observe(false,tick,TimeSpan.Zero)==BossWaitVerdict.Retry &&
        wing.Observe(true,tick,TimeSpan.Zero)==BossWaitVerdict.Fight && wing.Kills==k,"截图中见血条丢进度");
    Check(wing.NeedsCentreReturn==(k<5) && wing.RemainingAfterKills==5-k,"回血续刷次数错误");
}
Check(wing.Observe(true,tick,TimeSpan.Zero)==BossWaitVerdict.Done,"最后一场未结束");
Console.WriteLine("PASS 换人连续失败、恢复清零、两区实际首黄、怯影之翼刷新保留进度和末杀结束");
if (args.Length>6) await R5Replay.RunAsync(args[6]);
var target = new MapPosition("100000", 0, "test", 0, 0);
MapPosition At(double x, double y = 0) => target with { X = x, Y = y };
void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
CentrePlan New() => new(target, 5);
void Stop(MapPosition? here, CentreResult result, double? angle=90, bool bar=false, int elapsed=0)
{
    var r=New().Next(here,angle,bar,TimeSpan.FromSeconds(elapsed));
    Check(r.Step == null && r.Result == result, "停止条件 "+r.Reason);
}
Stop(At(5),CentreResult.Arrived);
Stop(At(0),CentreResult.Arrived,null);
Stop(null,CentreResult.Hold);
Stop(null,CentreResult.BossVisible,null,true);
Stop(At(30),CentreResult.Hold,null);
Stop(At(30),CentreResult.Hold,90,false,36);
Stop(At(double.NaN),CentreResult.Hold);
Stop(At(30) with { MapId="other" },CentreResult.Hold);
var plan=New();
var z=TimeSpan.Zero;
Check(plan.Next(At(82),90,false,z).Step!=null,"开始回中");
Check(plan.Next(At(87),90,false,z).Step?.Key==GameKey.Forward,"偏离后修正");
Check(plan.Next(At(89),90,false,z).Step==null,"连续偏离");
plan=New();
plan.Next(At(40),90,false,z);
Check(plan.Next(At(80),90,false,z).Step==null,"坐标突变");
plan=New();
plan.Next(At(40),90,false,z);
Check(plan.Next(At(40),90,true,z).Result==CentreResult.BossVisible,"中途刷新");
plan=New();
plan.Next(At(40),90,false,z);
plan.Next(At(40),90,false,z);
Check(plan.Next(At(40),90,false,z).Step==null,"原地卡住");
var progress=new BossPointProgress(2);
Check(progress.Observe(false,TimeSpan.FromSeconds(30),z)==BossWaitVerdict.Retry,"进场超时不算完成");
progress.Kill(TimeSpan.FromSeconds(100));
Check(progress.Kills<progress.Target && progress.NeedsCentreReturn,"非最后一次回中心");
Check(progress.Observe(false,TimeSpan.FromSeconds(145),z)==BossWaitVerdict.Wait,"回中心耗时计入刷新窗口");
Check(progress.Observe(false,TimeSpan.FromSeconds(159.9),z)==BossWaitVerdict.Wait,"提前重传");
Check(progress.Observe(false,TimeSpan.FromSeconds(160),z)==BossWaitVerdict.Retry,"确认击杀满60秒应重传");
Check(progress.Observe(true,TimeSpan.FromSeconds(160),z)==BossWaitVerdict.Fight,"临界帧血条优先");
progress.Kill(TimeSpan.FromSeconds(220));
Check(progress.Kills==progress.Target && !progress.NeedsCentreReturn,"最后一次直接换点");
var single=new BossPointProgress(1);
single.Kill(z);
Check(!single.NeedsCentreReturn,"重传只剩一次也直接换点");
Check(progress.Observe(true,TimeSpan.FromSeconds(280),z)==BossWaitVerdict.Done,"次数用尽不再重打");
Console.WriteLine("PASS 进场超时、回中心计时、60 秒重传、临界帧血条优先、最后一杀");
Console.WriteLine("PASS 停步、血条优先、次数及异常位置");
foreach(var cloud in new[]{false,true})
{
    int total=0,passed=0, longest=0;
    foreach(var distance in new[]{5.1, 8, 14, 25, 40, 60, 82})
    foreach(var speed in new[]{.012,.022,.035})
    foreach(var heading in Enumerable.Range(0,24).Select(i=>i*15))
    foreach(var error in new[]{0,90,180,-90})
    {
        total++;
        var p=New();
        var pos=At(distance);
        var time=z;
        for(var i=0;i<=24;i++)
        {
            var d=p.Next(pos,heading+90+error,false,time);
            if(d.Step is not {} step)
            {
                if(d.Result==CentreResult.Arrived && pos.DistanceTo(target)<=5) passed++;
                else if(total-passed<=3) Console.WriteLine($"STOP {distance} {speed} {heading} {error} {d.Reason} {pos.DistanceTo(target)}");
                longest=Math.Max(longest,i);
                break;
            }
            Check(step.Milliseconds is >=40 and <=500,"按键时长");
            var angle=heading+(step.Key switch{GameKey.Forward=>0,GameKey.Right=>90,GameKey.Backward=>180,GameKey.Left=>-90,_=>throw new Exception("非步行输入")});
            var a=angle*Math.PI/180;
            var length=speed*step.Milliseconds;
            pos=At(pos.X+length*Math.Cos(a),pos.Y+length*Math.Sin(a));
            time+=TimeSpan.FromMilliseconds(step.Milliseconds+(cloud?1050:550));
        }
    }
    Console.WriteLine($"{(cloud?"云端模拟":"本地模拟")} {passed}/{total} 最多 {longest} 步");
    Check(passed==total,"未全部到达");
}
var samples=Directory.GetFiles(args[0],"*timid-wing-page-unknown.png");
Check(samples.Length>=3,"缺少历史截图");
foreach(var file in samples)
{
    var raw=BitmapFrame.Create(new Uri(file));
    var img=new FormatConvertedBitmap(raw,PixelFormats.Bgra32,null,0);
    int w=img.PixelWidth,h=img.PixelHeight;
    var bytes=new byte[w*h*4];
    img.CopyPixels(bytes,w*4,0);
    var frame=new FrameSnapshot(1,z,DateTimeOffset.Now,w,h,1,0,bytes);
    Check(w>=1880 && h>=1040 && !EnemyHealthBars.BossFrameOnly(frame),"失败截图血条误报或尺寸异常");
}
Console.WriteLine($"PASS 历史挑战失败画面未误判为 Boss 血条 {samples.Length} 张");
using var doc=JsonDocument.Parse(File.ReadAllText(args[1]));
var points=doc.RootElement.GetProperty("Points").EnumerateArray().ToArray();
Check(points.Length==27 && points.All(p=>p.GetProperty("X").GetDouble()>0&&p.GetProperty("Y").GetDouble()>0),"点位不完整");
Console.WriteLine($"PASS 测试包点位坐标 {points.Length} 个");
Check(BossApproach.MapInterval(400,40).TotalSeconds==5 && BossApproach.MapInterval(120,40).TotalSeconds==2 &&
    BossApproach.MapInterval(240,40)<BossApproach.MapInterval(400,40),"按距离调整关图间隔");
Check(BossApproach.Brake(40)>60 && BossApproach.Brake(44)>66 &&
    BossApproach.AirStep(40)<BossApproach.AirStep(85),"高速提前松手，近处缩短补步");
foreach(var angle in new[]{175,178,-179})Check(BossApproach.Toward(angle)==GameKey.Backward,"反向不再按 W");
var driftGuard = new DistanceGuard();
Check(!driftGuard.Receding(100) && !driftGuard.Receding(105) && driftGuard.Receding(107),"连续偏离未停步");
Console.WriteLine("PASS 动态关图间隔、提前松键、雷雷云反向与连续偏离");
foreach(var scenario in new[]{"bar","after-map","back","walk-bar","wrong","drift","missing"})
    await Playback.Run(target,1918,scenario=="walk-bar",wrongMap:scenario=="wrong",landing:scenario);
await Playback.Run(target,1920,false,noMini:true);
await Playback.Run(target,1920,false);
await Playback.Run(target,1918,true);
await Playback.Run(target,1920,false,wrongMap:true);
await Playback.Run(target,1920,false,drift:true);
var loaded=BossFarmPoints.Load();
Check(loaded.Count==27 && loaded.All(p=>p.X>0 && p.Y>0),"实际读取点位失败");
Console.WriteLine("PASS 客户端载入 27 个点位");
var bundled = BossFarmPoints.Load(BossFarmPoints.FilePath);
Check(bundled.Count == 27 && bundled.All(p => p.HasCoordinates && p.TakeOffSeconds > 0)
    && bundled.Sum(p => p.Waypoints.Count) == 6, "默认点位缺少路线或起飞时间");
var albi = bundled.Single(p => p.Id == "golden-albi");
Check(albi.TakeOff == 16.5 && albi.RouteToBoss.SequenceEqual([(2615d,4407d),(1929d,4519d),(1550d,4971d)]),
    "黄羽阿尔比路线与顺序");
Console.WriteLine("PASS 不依赖本地覆盖文件的 27 个默认点位、6 个中转点与黄羽阿尔比路线");
using var reader=new PpOcrReader(args[3]);
var errors=new List<string>();
void Verify(bool condition,string name){if(!condition) errors.Add(name);}
for(int i=0;i<29;i++)
{
    var bmp=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(Path.Combine(args[2],i==27?"cross.png":i==28?"x4.png":i+".png"))),PixelFormats.Bgra32,null,0);
    var bytes=new byte[1920*1080*4];
    bmp.CopyPixels(bytes,7680,0);
    var f=new FrameSnapshot(i,z,DateTimeOffset.Now,1920,1080,1,0,bytes);
    Verify((BossSignals.Revive(f)!=null)==(i==26),"复苏"+i);
    Verify((BossSignals.Confirm(f)!=null)==(i is 6 or 17 or 27),"确认"+i);
    Verify(EnemyHealthBars.BossGauge(f)==(i is >=1 and <=4),"槽"+i);
    Verify(EnemyHealthBars.BossFrameOnly(f)==(i is >=2 and <=4),"红血"+i);
    if(i is 0 or 9 or 12 or 16 or 19 or >=20 and <=25)
    {
        var count=await BossCountReader.ReadRemainingAsync(reader,f,BossCountReader.TightRegion,CancellationToken.None,Console.WriteLine);
        Console.WriteLine($"样本 {i} 次数 {count} 追踪 {BossSignals.ActionButton(f,true)!=null} 传送 {BossSignals.ActionButton(f,false)!=null}");
        Verify(count==(i==0?0:i==9?1:5),"次数"+i);
        Verify(BossSignals.ActionButton(f,i is 9 or 19 or 24 or 25)!=null,"操作"+i);
    }
}
Console.WriteLine("实图不符 "+string.Join(",",errors));
Check(errors.Count==0,"实图");
foreach(var t in new[]{"","4/99","14/5","4/50","6/5","5/5 1/1","-1/5","4|5"})
    Check(BossCountReader.Parse(t)==null,"错误分母 "+t);
Check(new BossPointProgress(null).Target==0 && new BossPointProgress(0).Target==0,"无默认次数");
Check(BossCountReader.Parse(" 4 ／ 5 ")==4,"识别全角数字");
var normal=new byte[1920*1080*4];
for(int x=500;x<565;x++)
{
    var off=4*(1920*500+x);
    normal[off+2]=225;normal[off+1]=normal[off]=140;
    normal[off+7680+2]=220;normal[off+7680+1]=normal[off+7680]=70;
}
foreach(int x in new[]{500,510,520})Array.Fill(normal,(byte)255,4*(1920*469+x),3);
var mob=new FrameSnapshot(1,z,DateTimeOffset.Now,1920,1080,1,1,normal);
Check(EnemyHealthBars.Visible(mob) && !EnemyHealthBars.BossFrameOnly(mob),"仅有小怪");
Check(await BossCountReader.ReadRemainingAsync(reader,mob,BossCountReader.TightRegion,CancellationToken.None)==null,"空白面板");
for(int mode=0;mode<5;mode++)
{
    var track=new KillEvidence();
    for(int t=0;t<=40;t++)
    {
        var live=mode!=0 && (t<3 || t==25);
        var empty=mode==2 && t>=3 && t<25;
        bool kill=track.Observe(TimeSpan.FromSeconds(t),live,empty,mode>=2);
        if(mode==4 && t==8) track.Interrupt();
        if(mode<2 || mode==2 && t<38 || mode==4 && t<21)Check(!kill,"误判 "+mode);
        if(mode==2 && t==38 || mode==3 && t==15) Check(kill,"漏判");
    }
}
Console.WriteLine("PASS 空白面板、错误分母、普通怪、无攻击、空槽持续 22 秒、第二阶段、断帧");
var mountHud=new MountHud();
foreach(int id in new[]{0,1,4,5,6,7})
{
    var bmp=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(Path.Combine(args[2],"m"+id+".png"))),PixelFormats.Bgra32,null,0);
    var data=new byte[1920*1080*4];
    bmp.CopyPixels(data,7680,0);
    var f=new FrameSnapshot(id,z,DateTimeOffset.Now,1920,1080,1,1,data);
    var text=string.Concat((await reader.ReadAsync(f,CancellationToken.None,new(1640,550,280,330),2,OcrPreprocessing.WhiteText)).Select(t=>t.Text));
    var state=mountHud.IsFlying(f)?BossFlyMover.MountState.Flying:mountHud.IsGroundMount(f)?BossFlyMover.MountState.Mounted:mountHud.IsOnFoot(f)?BossFlyMover.MountState.OnFoot:BossFlyMover.ClassifyMountHints(text);
    Console.WriteLine($"状态 {id} {state} {text}");
    // m1 人物已站在地面，升降提示还没消失，v1.0.6 新增了下移的“骑乘”提示识别。
    var expected=id<6 ? BossFlyMover.MountState.OnFoot : BossFlyMover.MountState.Flying;
    Check(state==expected,$"姿态 m{id} 期望 {expected} 实际 {state}");
}
foreach(var a in Enum.GetValues<BossFlyMover.MountState>())
foreach(var b in Enum.GetValues<BossFlyMover.MountState>())
    Check(BossFlyMover.Grounded(a,b)==(a==b && (int)a is 1 or 2),"落地状态");
Console.WriteLine("PASS 姿态实图及 16 种落地组合");
if (args.Length>4)
{
    var files=Directory.GetFiles(args[4],"*boss-confirm-unresolved.png");
    Check(files.Length>0,"缺少已核对的追踪面板截图");
    foreach(var file in files)
    {
        var image=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(file)),PixelFormats.Bgra32,null,0);
        Check(image.PixelWidth==1920 && image.PixelHeight==1080,"面板样本尺寸不符");
        var data=new byte[1920*1080*4];
        image.CopyPixels(data,7680,0);
        var f=new FrameSnapshot(1,z,DateTimeOffset.Now,1920,1080,1,1,data);
        Check(BossSignals.Confirm(f)==null,"把追踪面板误认成弹窗 "+Path.GetFileName(file));
        Check(BossSignals.DailyLabel(f)!=null && BossSignals.ActionButton(f,true)!=null,"漏认追踪面板 "+Path.GetFileName(file));
    }
    Console.WriteLine($"PASS {files.Length} 张云端停止截图均为追踪面板，未误认传送弹窗");
}
Check(BossFlyMover.ClassifyMountHints("提升高度Space降低高度Ctrl")==BossFlyMover.MountState.Unknown,"升降提示误判");
Check(BossFlyMover.ClassifyMountHints("开启骑乘轮盘")==BossFlyMover.MountState.Unknown,"轮盘误判");
Check(BossFlyMover.ClassifyMountHints("起飞 双击Space退出骑乘")==BossFlyMover.MountState.Mounted,"爬行");
Check(BossFlyMover.ClassifyMountHints("提升高度Space降低高度Ctrl退出骑乘")==BossFlyMover.MountState.Flying,"直飞");
foreach(var name in new[]{"ground","air"})
{
    var path=Path.Combine(args[2],name+".png");
    var bmp=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(path)),PixelFormats.Bgra32,null,0);
    var data=new byte[1920*1080*4];
    bmp.CopyPixels(data,7680,0);
    var f=new FrameSnapshot(1,z,DateTimeOffset.Now,1920,1080,1,1,data);
    var text=string.Concat((await reader.ReadAsync(f,CancellationToken.None,new(1640,550,280,330),2,OcrPreprocessing.WhiteText)).Select(t=>t.Text));
    var state=mountHud.IsFlying(f)?BossFlyMover.MountState.Flying:mountHud.IsGroundMount(f)?BossFlyMover.MountState.Mounted:mountHud.IsOnFoot(f)?BossFlyMover.MountState.OnFoot:BossFlyMover.ClassifyMountHints(text);
    Console.WriteLine($"{name} {state} {text}");
    Check(state==(name=="ground"?BossFlyMover.MountState.Mounted:BossFlyMover.MountState.Flying),"坐骑实图"+name);
}
Console.WriteLine("PASS 爬行、直飞、地面假升降提示");
if(args.Length>5)
{
    var track=new KillEvidence();
    int gauge=0, live=0, i=0;
    var data=new byte[1920*1080*4];
    foreach(var file in Directory.GetFiles(args[5],"*.png").Order())
    {
        var strip=new FormatConvertedBitmap(BitmapFrame.Create(new Uri(file)),PixelFormats.Bgra32,null,0);
        strip.CopyPixels(data,7680,0);
        var f=new FrameSnapshot(i,z,DateTimeOffset.Now,1920,1080,1,1,data);
        var visible=EnemyHealthBars.BossFrameOnly(f);
        var rail=EnemyHealthBars.BossGauge(f);
        if(visible)live++;
        if(rail)gauge++;
        Check(!track.Observe(TimeSpan.FromSeconds(i*.25),visible,rail,true),"双阶段提前记杀");
        i++;
    }
    Console.WriteLine($"双阶段录像 {i} 帧，血槽 {gauge}，红血 {live}");
    Check(i>=36 && gauge>=i-2 && live>=4 && live<gauge,"双阶段录像识别不足");
}
Check(BossPanelStep.RetryTrackAllowed(new(1693,999),new(1668,999)),"取消追踪后重新追踪");
Check(!BossPanelStep.RetryTrackAllowed(new(1668,999),new(1693,999)),"不能补点取消追踪");
var oldMap=mob with {Id=5,SystemTimestamp=TimeSpan.FromSeconds(1)};
var freshMap=oldMap with {Id=6,SystemTimestamp=TimeSpan.FromSeconds(3)};
var mapKey=new ClientPoint(1775,1025);
Check(BossPanelStep.CanClickWorldMap(oldMap,freshMap,mapKey),"慢配准后未使用新帧");
Check(!BossPanelStep.CanClickWorldMap(oldMap,oldMap,mapKey),"重复帧");
Check(!BossPanelStep.CanClickWorldMap(oldMap,freshMap with {ViewportVersion=4},mapKey),"视口改变");
var changedMap=normal.ToArray();
for(int y=1010;y<1040;y++)Array.Fill(changedMap,(byte)255,y*7680+1730*4,90*4);
Check(!BossPanelStep.CanClickWorldMap(oldMap,freshMap with {Pixels=changedMap},mapKey),"世界地图按钮已变");
Console.WriteLine("PASS 慢配准后复核新帧，拒绝旧帧、视口变化和按钮变化");
foreach(var scenario in new[]{"late-map","drift","direct","cross","pause","revive","heal","confirm","retry","no-dialog"})
    await new PanelReplay().Run(args[2],reader,scenario);
