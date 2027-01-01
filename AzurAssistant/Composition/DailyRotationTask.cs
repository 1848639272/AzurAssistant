using AzurAssistant.Contracts;
using AzurAssistant.Features.StartJourney;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

/// <summary>一轮共用一次输入和暂停会话，每个任务组有独立的任务实例、计时和报告。</summary>
internal sealed class DailyRotationTask : IGameTask
{
    private sealed record Entry(AssistantSettings Settings, IGameTask Task, DailyRunReport.Step? Row);
    private readonly Entry[] _groups;
    private readonly string[] _labels;
    private readonly string? _mainLabel;
    private readonly Entry? _tail;
    private readonly bool _skipFailed;
    private readonly string _reportRoot;

    public DailyRotationTask(DailyRotationPlan plan, Func<AssistantSettings, IGameTask> createDaily, string reportRoot,
        DailyRunReport? summary = null)
    {
        _labels = plan.AccountLabels;
        _mainLabel = plan.MainLabel;
        // 先登记整轮，再装配所有任务。后续组配置不合法时，各组均标记未开始。
        var rows = plan.Groups.Select((settings, i) =>
            summary?.AddAccount(i + 1, _labels[i], settings.ActiveTaskGroup)).ToArray();
        var finish = plan.Tail is null ? null : summary?.Add("rotation-finish",
            plan.Tail.ExitGame ? "退出游戏" : $"切回主号 · {_mainLabel}");
        _groups = plan.Groups.Select((settings, i) => new Entry(settings, createDaily(settings), rows[i])).ToArray();
        _tail = plan.Tail is null ? null : new(plan.Tail, createDaily(plan.Tail), finish);
        _skipFailed = plan.SkipFailed;
        _reportRoot = reportRoot;
    }

    public string Id => "daily-rotation";
    public string Name => "多账号轮换";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (context.ExecutionControl is not TaskPauseController clock || clock.DailyReport is not null)
            return new(false, "多账号轮换需要独立运行会话。", true);
        var completed = 0;
        var failed = new List<string>();
        for (var i = 0; i < _groups.Length; i++)
        {
            var entry = _groups[i];
            var name = $"{_labels[i]} · {entry.Settings.ActiveTaskGroup}";
            var result = await Run(entry, $"{i + 1}/{_groups.Length} · {name}", true, _labels[i]);
            if (result.Success) completed++;
            else
            {
                failed.Add(name);
                if (result.Stopped || !_skipFailed || !result.AllowPageRecovery)
                    return result with { Message = $"轮换停止于“{name}”，已完成 {completed}/{_groups.Length} 组。{result.Message}",
                        FailureReported = true, RequestApplicationExit = false };
                context.Log($"“{name}”有未完成项，页面已恢复，继续下一组。");
            }
        }

        if (_tail is { } tail)
        {
            var action = tail.Settings.ExitGame ? "退出游戏" : $"切回主号 · {_mainLabel}";
            var result = await Run(tail, action, false);
            if (!result.Success)
                return result with { Message = $"轮换完成 {completed}/{_groups.Length} 组，{action}失败。{result.Message}",
                    FailureReported = true, RequestApplicationExit = false };
        }
        var summary = $"多账号轮换完成 {completed}/{_groups.Length} 组";
        return failed.Count == 0 ? new(true, summary) :
            new(false, summary + $"，有未完成项的任务组为“{string.Join("、", failed)}”。", true);

        async Task<TaskResult> Run(Entry entry, string label, bool group, string? account = null)
        {
            token.ThrowIfCancellationRequested();
            await clock.WaitAsync(token);
            context.Input.ReleaseAll();
            clock.InvalidateObservations();
            var child = context.ForTask(label);
            child.Log("开始执行");
            using var limit = clock.CreateDeadline(token);
            limit.CancelAfter(Budget(entry.Settings));
            entry.Row?.Start();
            DailyRunReport? report = null;
            if (group)
            {
                try
                {
                    report = DailyRunReport.Create(_reportRoot);
                    var info = DailyCommands.Group(entry.Settings.ActiveTaskGroup, entry.Settings.ActiveTaskGroupId, true);
                    report.SetGroup(info.Id, info.Name);
                    report.SetAccountLabel(account!);
                    report.BeginRun();
                }
                catch (Exception)
                {
                    entry.Row?.Finish("failed", "report_failed");
                    return new(false, "无法创建任务组报告，请检查报告目录。", true) { AllowPageRecovery = false };
                }
            }

            TaskResult outcome = new(false, "该组执行中断。", true);
            Exception? error = null;
            var released = false;
            var published = false;
            try
            {
                outcome = report is null ? await entry.Task.ExecuteAsync(child, limit.Token)
                    : await clock.ExecuteReportedAsync(entry.Task, report, child, limit.Token);
                await clock.WaitAsync(limit.Token);
                limit.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                outcome = new(false, "已停止轮换。", true) { Stopped = true };
                throw;
            }
            catch (OperationCanceledException) when (limit.Token.IsCancellationRequested)
            {
                error = new TimeoutException();
                outcome = new(false, "该组已超时，请核对执行结果。", true);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                try { context.Input.ReleaseAll(); released = true; }
                finally
                {
                    if (report is not null)
                    {
                        report.FinishRun(outcome, error is TimeoutException, released, error);
                        try
                        {
                            report.Complete(outcome, outcome.Success ? 0 : 1, null, released);
                            published = true;
                            child.Log(report.Summary);
                            child.Log($"一条龙报告：{report.ReadablePath ?? report.ReportPath}");
                        }
                        catch (Exception) { child.Log("该组报告未能保存，请检查报告目录。"); }
                        entry.Row?.FinishGroup(report);
                    }
                    else if (entry.Row is { } tailRow)
                    {
                        if (outcome.Success && released && error is null) tailRow.Finish("success");
                        else if (outcome.Stopped) tailRow.Finish("cancelled", "stopped");
                        else if (error is TimeoutException) tailRow.Finish("timeout", "timeout");
                        else tailRow.Finish("failed", "finalization_failed");
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (group && !published)
                return new(false, "无法保存任务组报告，已停止轮换。", true) { AllowPageRecovery = false };
            // 只有任务序列明确确认过页面恢复，才可在部分失败后切到下一个账号。
            return outcome with { AllowPageRecovery = report?.RecoveredAllFailures == true, RequestApplicationExit = false };
        }
    }

    private static TimeSpan Budget(AssistantSettings group)
    {
        var response = ResponseTiming.FromLowPerformanceMode(group.LowPerformanceMode);
        var minutes = group.DailyCommissions || group.WeeklyEchoes || group.CrisisRaids ||
            group.StoryCommissions || group.AncestralWarSong ? 180 : 10;
        return response.Scale(TimeSpan.FromMinutes(minutes)) +
            (group.EnterGame ? StartJourneyTask.UpdateTimeout + StartJourneyTask.RestartTimeout + AccountSwitchTask.Timeout : TimeSpan.Zero) +
            (group.CustomRoutes ? TimeSpan.FromMinutes(180d * group.DailyRoutes.Count) : TimeSpan.Zero);
    }
}
