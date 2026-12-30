using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.BossFarm;

// 一次启动对应一份记录，重传、跨区、补跑及云端重连均沿用。
internal sealed class BossRunJournal(IReadOnlyList<BossFarmPoint> points, bool walkOnly)
{
    internal bool Monitoring { get; set; }
    internal string? MonitorStopReason { get; set; }

    // 同一次启动的重连副本共用这份记录。断线时战斗结果可能未知，不能重新发起挑战。
    private int singleBattleClaimed;
    internal bool TryClaimSingleBattle() => Interlocked.Exchange(ref singleBattleClaimed, 1) == 0;

    internal sealed class Row(BossFarmPoint point)
    {
        public string Id => point.Id;
        public string Name => point.Name;
        public string Status { get; internal set; } = "未开始";
        public int Visits { get; internal set; }
        public int Kills { get; internal set; }
        public int TakeoverKills { get; internal set; }
        public int UnconfirmedDeductions { get; private set; }
        private int? previousRemaining;
        private int killsAtRead;

        // 只比较同一次到访内相邻的可信面板。接管时不知道目标归属，不能抵扣本点的差额。
        internal int RecordPanel(int? remaining)
        {
            if (remaining is not (>= 0 and <= 5))
            {
                previousRemaining = null;
                return 0;
            }
            var read = remaining.Value;
            var missing = previousRemaining is { } previous && read < previous
                ? Math.Max(0, previous - read - (Kills - killsAtRead)) : 0;
            previousRemaining = read;
            killsAtRead = Kills;
            PanelReads.Add(read);
            UnconfirmedDeductions += missing;
            return missing;
        }

        public int Retries { get; internal set; }
        public int Defeats { get; internal set; }
        public int Heals { get; internal set; }
        public List<int> PanelReads { get; } = [];
        public Dictionary<string,int> Issues { get; } = [];
        public TimeSpan Duration { get; internal set; }
        public string LastResult { get; internal set; } = "";
        internal bool Complete;
        internal bool Permanent;
        internal void Issue(string label)
        {
            Issues[label] = Issues.GetValueOrDefault(label) + 1;
        }
    }

    internal Row[] Rows { get; } = points.Select(p => new Row(p)).ToArray();
    private readonly DateTimeOffset started = DateTimeOffset.Now;
    private readonly string key = Guid.NewGuid().ToString("N")[..8];
    private long visitStart;
    private int cursor;
    private int progress;
    private int stagnant;
    internal string EnvironmentName { get; set; } = "离线测试";
    internal int Pass { get; private set; } = 1;
    internal Row? Current { get; private set; }
    internal int UnassignedKills { get; private set; }
    internal void RecordTakeover()
    {
        UnassignedKills++;
        if (Current is { } row) row.TakeoverKills++;
    }

    internal int Completed => Rows.Count(r => r.Complete);
    internal string[] Unfinished => Rows.Where(r => !r.Complete)
        .Select(r => $"{r.Name}（{(r.LastResult.Length == 0 ? r.Status : r.LastResult)}）").ToArray();

    internal int Next()
    {
        while (cursor < Rows.Length && (Rows[cursor].Complete || Rows[cursor].Permanent)) cursor++;
        return cursor;
    }

    internal void Begin()
    {
        Current = Rows[cursor];
        Current.RecordPanel(null);
        Current.Status = "进行中";
        Current.Visits++;
        visitStart = Stopwatch.GetTimestamp();
    }

    private void StopVisit()
    {
        if (Current == null) return;
        lastVisit = Current;
        Current.Duration += Stopwatch.GetElapsedTime(visitStart);
        Current = null;
    }

    private Row? lastVisit;
    internal string Notice(TimeSpan duration)
    {
        var missing = Rows.Where(r => !r.Complete && r.Visits > 0).ToArray();
        int pending = Rows.Count(r => r.Visits == 0);
        int confirmed = Rows.Sum(r => r.Kills) + UnassignedKills;
        var current = Current ?? lastVisit;
        var progress = Completed == Rows.Length
            ? (walkOnly ? "全部走完" : confirmed == Rows.Length * 5 ? "全部击杀" : "全部点位已完成")
            : current == null ? "未开始" : walkOnly ? current.Name : $"{current.Name} {current.Kills}/5";
        string absent = missing.Length == 0 ? "无" :
            string.Join("、",missing.Take(3).Select(r=>r.Name)) + (missing.Length>3 ? $" 等 {missing.Length} 只" : "");
        var special = !Monitoring ? "未开启检测" :
            MonitorStopReason == BossFarmTask.SpecialKiboStopMessage ? "已发现" :
            MonitorStopReason != null ? "检测异常" : "未发现";
        var kills = walkOnly ? "纯跑图" :
            $"确认击杀 {confirmed}/{Rows.Length*BossPointProgress.DailyKills} 次（含接管）";
        return $"耗时 {duration:hh\\:mm\\:ss}　{kills}\n" +
            $"点位 {Completed}/{Rows.Length}　{progress}\n" +
            $"遗漏 {absent}　未开始 {pending} 只\n特殊奇波 {special}";
    }

    internal void Interrupt(string reason)
    {
        if (Current == null) return;
        Current.Status = "中断";
        Current.LastResult = reason;
        Current.Issue(reason);
        StopVisit();
    }

    internal void Finish(bool success, string message, bool permanent = false)
    {
        var row = Current!;
        row.Complete = success;
        row.Permanent = permanent || walkOnly;
        row.Status = success ? "完成" : row.Permanent ? "跳过" : "待补跑";
        row.LastResult = message;
        if (!success) row.Issue(message);
        StopVisit();
        cursor++;
    }

    internal TimeSpan? PrepareNextPass()
    {
        if (walkOnly || !Rows.Any(r => !r.Complete && !r.Permanent)) return null;
        int value = Completed + Rows.Sum(r => r.Kills);
        stagnant = value == progress ? Math.Min(stagnant + 1, 3) : 0;
        progress = value;
        cursor = 0;
        Pass++;
        return TimeSpan.FromSeconds(stagnant switch { 0 => 3, 1 => 15, 2 => 30, _ => 60 });
    }

    internal void Save(Action<string> log, string reason, string? directory = null)
    {
        try
        {
            var end = DateTimeOffset.Now;
            string dir = directory ?? Path.Combine(AssistantPaths.Current.DefaultLogDirectory, "BossFarm", "Reports");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"BossFarm-{started:yyyyMMdd-HHmmss}-{key}");
            string mode = walkOnly ? "纯跑图" : "速刷";
            var data = new { Version = typeof(BossRunJournal).Assembly.GetName().Version?.ToString(),
                EnvironmentName, Mode = mode, Start = started, End = end, Reason = reason, Pass, Completed, UnassignedKills,
                Kills = Rows.Sum(r => r.Kills), UnconfirmedDeductions = Rows.Sum(r => r.UnconfirmedDeductions), Rows };
            var md = new StringBuilder("# Boss " + mode + "统计\n\n")
                .AppendLine($"{EnvironmentName} · {data.Version} · 确认击杀 {data.Kills} 次 · 战败 {Rows.Sum(r => r.Defeats)} 次")
                .AppendLine().AppendLine($"{started:yyyy-MM-dd HH:mm:ss} 至 {end:yyyy-MM-dd HH:mm:ss}，完成 {Completed}/{Rows.Length}，{reason}")
                .AppendLine().AppendLine("耗时为各次到访累计。面板列按顺序列出实际读到的剩余次数。击杀只统计明确确认的本点战斗。")
                .AppendLine($"现场接管且未归属目标的击杀共 {UnassignedKills} 次，按接管时正在处理的点位列出，不计入本点击杀。")
                .AppendLine($"面板扣次但未确认本点击杀共 {data.UnconfirmedDeductions} 次，可能与现场接管重叠，不累加为击杀。")
                .AppendLine().AppendLine("| Boss | 状态 | 累计耗时 | 确认击杀 | 现场接管 | 未确认扣次 | 面板 | 到访 | 重试 | 战败 | 回血传送 | 异常及次数 | 最后结果 |")
                .AppendLine("|---|---|---|---:|---:|---:|---|---:|---:|---:|---:|---|---|");
            static string Cell(string s) => s.Replace('|','／').ReplaceLineEndings(" ");
            foreach (var row in Rows)
            {
                string issues = string.Join("、", row.Issues.Select(e => $"{e.Key} ×{e.Value}"));
                string reads = string.Join("→",row.PanelReads.Select(v => $"{v}/5"));
                md.AppendLine($"| {Cell(row.Name)} | {row.Status} | {row.Duration:hh\\:mm\\:ss} | {row.Kills} | {row.TakeoverKills} | {row.UnconfirmedDeductions} | {reads} | {row.Visits} | {row.Retries} | {row.Defeats} | {row.Heals} | {Cell(issues)} | {Cell(row.LastResult)} |");
            }
            File.WriteAllText(file+".md",md.ToString(),Encoding.UTF8);
            File.WriteAllText(file+".json",JsonSerializer.Serialize(data,new JsonSerializerOptions
                { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            log($"Boss 统计已保存 {file}.md 和同名 JSON");
        }
        catch (Exception ex) { log("Boss 统计保存失败，任务结果不变。"+ex.Message); }
    }

    internal sealed class ReportingTask(IGameTask inner, BossRunJournal journal, string? logDirectory = null) : IGameTask
    {
        public string Id => inner.Id;
        public string Name => inner.Name;
        public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
        {
            string reason = "任务中断";
            try
            {
                var result = await inner.ExecuteAsync(context, token);
                reason = result.Success ? "任务完成" : result.Message;
                return result;
            }
            catch (OperationCanceledException)
            {
                reason = journal.MonitorStopReason ?? (context.Execution.Elapsed >= Composition.AutomationController.BossFarmBudget
                    ? "达到 12 小时运行时限" : "任务取消或中断，请核对当天日志");
                throw;
            }
            catch (Exception ex) { reason = "异常中止，" + ex.Message; throw; }
            finally
            {
                var title = reason == "任务完成" ? "每日 Boss 速刷完成" :
                    token.IsCancellationRequested ? "每日 Boss 速刷已停止" : "每日 Boss 速刷结束";
                var notice = journal.Notice(DateTimeOffset.Now - journal.started);
                journal.Interrupt(reason);
                context.Log(title + " · " + notice.ReplaceLineEndings(" · "));
                BossFarmNotice.Show(title, notice);
                journal.Save(context.Log, reason, logDirectory is null ? null : Path.Combine(logDirectory, "BossFarm", "Reports"));
            }
        }
    }
}
