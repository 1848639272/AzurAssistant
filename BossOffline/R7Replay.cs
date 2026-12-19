using System.IO;
using System.Text.Json;
using AzurAssistant.Composition;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BossFarm;

internal static class R7Replay
{
    private static void Check(bool pass, string what)
    {
        if (!pass) throw new Exception(what);
    }
    private sealed class Cancelled : IGameTask
    {
        public string Name => "模拟停止";
        public string Id => "cancel";
        public Task<TaskResult> ExecuteAsync(TaskContext context,CancellationToken token) =>
            Task.FromCanceled<TaskResult>(new CancellationToken(true));
    }

    public static async Task RunAsync()
    {
        Check(AutomationController.BossFarmBudget == TimeSpan.FromHours(12),"12 小时");
        var all = BossFarmPoints.Load();
        var two = FeatureCatalog.ApplyRunSpec(all,"指定boss：菜鸡,森境鹿：");
        var rest = FeatureCatalog.ApplyRunSpec(all,"排除 BOSS：菜鸡，森境鹿、菜鸡；");
        Check(two.Count==2 && rest.Count==all.Count-2 && all.Except(two).SequenceEqual(rest),"反选");
        Check(FeatureCatalog.ApplyRunSpec(all,"").Count==all.Count &&
            FeatureCatalog.ApplyRunSpec(all,"指定位置：菜鸡").First().Name=="菜鸡","旧筛选");
        foreach (var spec in new[]{"排除boss：","排除boss：菜鸡,写错了","排除boss：菜鸡,森境鹿"})
        {
            try { FeatureCatalog.ApplyRunSpec(two,spec); throw new Exception("不应当全跑 "+spec); }
            catch(InvalidDataException) {}
        }
        Console.WriteLine("PASS 12 小时，指定、位置、排除、误拼与空集合保护");
        var run=new BossRunJournal(all.Take(4).ToArray(),false);
        for(int i=0;i<4;i++)
        {
            Check(run.Next()==i,"首轮顺序");
            run.Begin();
            if(i==1) run.Rows[i].Kills=2;
            run.Finish(i==0, i==0?"次数用尽":"定位失败", permanent:i==3);
        }
        Check(run.PrepareNextPass()!=null && run.Next()==1,"首次补跑");
        run.Begin();
        run.Rows[1].Kills+=3;
        run.Finish(true,"成功");
        Check(run.Next()==2,"跳过完成点");
        run.Begin();run.Finish(false,"定位失败");
        for(int i=0;i<5;i++)
        {
            Check(run.PrepareNextPass()!=null && run.Next()==2,"重复补跑");
            run.Begin();run.Finish(false,"定位失败");
        }
        Check(run.PrepareNextPass()==TimeSpan.FromSeconds(60),"无进展等待");
        Check(run.Next()==2,"最后仍在补跑的点位");
        run.Begin();run.Finish(true,"0/5");
        Check(run.PrepareNextPass()==null && run.Completed==3 && run.Rows[1].Kills==5,"缺坐标永久跳过");
        var walk=new BossRunJournal(two,true);
        walk.Begin();walk.Finish(false,"未到达");
        Check(walk.PrepareNextPass()==null,"纯跑图禁止反复补跑");
        Console.WriteLine("PASS 多轮只补失败点，保留击杀、顺序和退避，缺坐标及纯跑图不反复补跑");
        var dir=Path.Combine(AppContext.BaseDirectory,"logs","tests",Guid.NewGuid().ToString("N"));
        run.Save(Console.WriteLine,"离线模拟",dir);
        using var json=JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(dir,"*.json").Single()));
        Check(json.RootElement.GetProperty("Rows")[1].GetProperty("Kills").GetInt32()==5 &&
            File.ReadAllText(Directory.GetFiles(dir,"*.md").Single()).Contains("定位失败"),"统计内容");
        var stopped=new BossRunJournal(two,false);
        stopped.Begin();
        var messages=new List<string>();
        try { await new BossRunJournal.ReportingTask(new Cancelled(),stopped)
            .ExecuteAsync(new TaskContext(null!,null!,messages.Add),CancellationToken.None); }
        catch(OperationCanceledException) {}
        Check(stopped.Rows[0].Status=="中断" && stopped.Rows[1].Status=="未开始" &&
            messages.Any(m=>m.Contains("统计已保存")),"取消报告");
        Console.WriteLine("PASS 明细表和 JSON 内容核对，取消时区分中断及未开始");
    }
}
