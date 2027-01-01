using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

public sealed class TaskSequence(IReadOnlyList<IGameTask> tasks,
    Func<IGameTask, TaskContext, CancellationToken, Task<TaskResult>>? beforeTask = null,
    Func<TaskContext, CancellationToken, Task<TaskResult>>? recoverFailure = null,
    Func<TaskContext, CancellationToken, Task<TaskResult>>? afterTasks = null,
    string? afterTaskName = null, bool requireInitialGameFrame = false) : IGameTask
{
    public string Id => "daily-sequence";
    public string Name => "日常一条龙";
    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var clock = context.ExecutionControl as TaskPauseController;
        var report = clock?.GroupReport ?? clock?.DailyReport;
        var initial = requireInitialGameFrame ? report?.Add(Id + "-initial-frame", "启动游戏画面") : null;
        var steps = report is null ? null : tasks.Select(task => report.Add(task.Id, task.Name)).ToArray();
        var closing = afterTasks is null ? null : report?.Add(Id + "-after-tasks", afterTaskName ?? "收尾");
        if (requireInitialGameFrame)
        {
            initial?.Start();
            await context.Frames.ReadAfterAsync(TimeSpan.Zero, token);
            initial?.Finish("success");
        }
        var incomplete = new List<string>();
        var requestApplicationExit = false;
        var index = 0;
        foreach (var task in tasks)
        {
            var step = steps?[index++];
            var child = context.ForTask(task.Name);
            if (step is not null) child = child with { ReportProgress = step.RecordProgress };
            await context.Execution.WaitAsync(token);
            step?.Start();
            context.Failures?.SetTask(task.Id, task.Name);
            context.Input.ReleaseAll();
            TaskResult result;
            try
            {
                try
                {
                    await context.Input.PrepareForObservationAsync(token);
                    child.Log("开始执行");
                    if (beforeTask is not null)
                    {
                        var prepared = await beforeTask(task, child, token);
                        await context.Execution.WaitAsync(token);
                        if (!prepared.Success)
                        {
                            context.Input.ReleaseAll();
                            step?.Finish("failed", "precondition_failed");
                            await ReportAsync(prepared);
                            return new(false, $"一条龙停止于{task.Name}的起点检查：{prepared.Message}{PriorFailures()}", context.Failures is not null);
                        }
                    }
                    result = await task.ExecuteAsync(child, token);
                    await context.Execution.WaitAsync(token);
                }
                finally { context.Input.ReleaseAll(); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (context.Failures is { } reporter) await reporter.ReportAsync(ex.Message, ex);
                throw;
            }
            step?.Finish(result.Success ? "success" : result.Stopped ? "cancelled" : "failed",
                result.Success ? null : result.Stopped ? "stopped" : "task_failed", result.ReportDetail);
            child.Log($"{(result.Success ? "完成" : "未完成")}：{result.Message}");
            if (result.Success) continue;
            if (clock?.GroupReport is not null && result.Stopped) return result;
            await ReportAsync(result);
            incomplete.Add(task.Name);
            if (recoverFailure is null || !result.AllowPageRecovery)
                return new(false, $"一条龙停止于{task.Name}：{result.Message}{PriorFailures()}", context.Failures is not null);
            child.Log("先恢复页面；不会重新执行该任务或重复领取");
            TaskResult recovery;
            try
            {
                try { recovery = await recoverFailure(child, token); }
                finally { context.Input.ReleaseAll(); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (context.Failures is { } reporter) await reporter.ReportAsync($"恢复页面失败：{ex.Message}", ex);
                throw;
            }
            await context.Execution.WaitAsync(token);
            child.Log(recovery.Message);
            if (!recovery.Success)
            {
                step?.Finish("failed", "recovery_failed");
                await ReportAsync(recovery);
                return new(false, $"一条龙停止于{task.Name}：{result.Message}；{recovery.Message}{PriorFailures()}", context.Failures is not null);
            }
            step?.Finish("skipped", "recovered_after_failure");
            if (clock?.GroupReport is not null)
                return new(false, $"{task.Name}未完成，页面已恢复，跳过本组剩余任务。", true);
            child.Log("已恢复，跳过此项并继续后续任务");
        }
        if (afterTasks is not null)
        {
            var finalContext = context.ForTask(afterTaskName ?? "收尾");
            await context.Execution.WaitAsync(token);
            closing?.Start();
            context.Failures?.SetTask(Id + "-after-tasks", Name + "收尾");
            context.Input.ReleaseAll();
            TaskResult final;
            try
            {
                try { final = await afterTasks(finalContext, token); }
                finally { context.Input.ReleaseAll(); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (context.Failures is { } reporter) await reporter.ReportAsync(ex.Message, ex);
                throw;
            }
            await context.Execution.WaitAsync(token);
            closing?.Finish(final.Success ? "success" : "failed", final.Success ? null : "finalization_failed");
            finalContext.Log(final.Message);
            if (!final.Success)
            {
                await ReportAsync(final);
                return new(false, $"一条龙收尾失败：{final.Message}{PriorFailures()}", context.Failures is not null);
            }
            requestApplicationExit = final.RequestApplicationExit;
        }
        await context.Execution.WaitAsync(token);
        return incomplete.Count == 0 ? new(true, "日常一条龙完成", RequestApplicationExit: requestApplicationExit)
            : new(false, $"日常一条龙执行结束；未完成并跳过：{string.Join("、", incomplete)}；其余任务已执行完成", context.Failures is not null, requestApplicationExit);

        string PriorFailures() => incomplete.Count == 0 ? "" : $"；未完成项：{string.Join("、", incomplete)}";
        Task ReportAsync(TaskResult failure) => !failure.FailureReported && context.Failures is { } reporter
            ? reporter.ReportAsync(failure.Message) : Task.CompletedTask;
    }
}
