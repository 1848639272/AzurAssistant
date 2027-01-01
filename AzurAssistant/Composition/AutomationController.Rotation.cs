using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

public sealed partial class AutomationController
{
    internal DailyRunReport? ManagedRotation { get; init; }
    internal bool RotationAvailable => ManagedRotation is null && DailyReportRoot is not null && !Settings.IsCloudMode && FinishDailySession is null;

    internal string? StartRotation(DailyRotationOptions options)
    {
        lock (_completionGate)
            return log.WithTaskSource(DailyRunSource, () => StartRotationCore(options));
    }

    private bool StartManagedRotation()
    {
        if (ManagedRotation is null || runner.DailyReport != ManagedRotation || Settings.DailyRotation is null)
            return RejectStart("请先在本地助手保存多账号轮换方案。");
        try
        {
            var error = StartRotationCore(DailyRotationOptions.Read(Settings), ManagedRotation);
            return error is null || RejectStart(error);
        }
        catch (InvalidDataException ex) { return RejectStart(ex.Message); }
    }

    private string? StartRotationCore(DailyRotationOptions options, DailyRunReport? managed = null)
    {
        if (IsBusy) return "已有任务正在运行或收尾。";
        if (DailyReportRoot is null || Settings.IsCloudMode || FinishDailySession is not null ||
            managed != ManagedRotation || runner.DailyReport != managed) return "多账号轮换需要独立的本地国服会话。";
        if (SettingsError is { } error) return error;
        try
        {
            var plan = DailyRotationPlan.Create(Settings, options);
            foreach (var group in plan.Groups)
                if (validateStart?.Invoke("daily", group) is { } problem)
                    return $"任务组“{group.ActiveTaskGroup}”无法启动。{problem}";
            var first = plan.Groups[0];
            var response = ResponseTiming.FromLowPerformanceMode(first.LowPerformanceMode);
            Func<TaskExecution, IGameInput, CancellationToken, Task>? prepare = null;
            if (first.LaunchGame)
            {
                var path = OfficialLauncherInstallation.Resolve(first.GameExecutablePath);
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                    !File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return "首组勾选了启动游戏，请先选择有效的游戏启动器。";
                if (launcherPreparation is null) return "游戏启动器尚未配置。";
                plan.Groups[0] = first with { GameExecutablePath = path };
                prepare = (execution, input, token) => launcherPreparation.RunAsync(path, log.Write, execution, input,
                    response.Scale(TimeSpan.FromMinutes(2)), response.Scale(TimeSpan.FromMilliseconds(250)), token);
            }
            var report = managed ?? DailyRunReport.Create(DailyReportRoot);
            var finish = options.Finish switch
            {
                "exit" => "退出游戏",
                "main" => plan.Tail is null ? "末位为主号，无需再次切换" : "切回主号",
                _ => "停留在最后一个账号"
            };
            report.SetRotation(prepare is not null, finish);
            var task = new DailyRotationTask(plan, createDaily, DailyReportRoot, report);
            _startError = null;
            if (!Start(() => task, new TaskRunOptions(null, ResponseTiming: response, RecoverForeground: true,
                MinimumClickInterval: response.Scale(DailyUiTiming.MinimumClickInterval), PrepareWithExecutionAsync: prepare)
                { DailyReport = report }))
                return _startError ?? "启动轮换失败，请检查当前任务状态。";
            _dailyCompletionPending = true;
            var completion = runner.Completion;
            // 托管会话在自身清理后发布总报告，普通会话沿用本地关窗等待与防重复发布机制。
            _dailyPublication = managed is null ? new(report, completion) : null;
            DailyCompletion = CompleteDailyAsync(completion, _dailyPublication);
            return null;
        }
        catch (Exception ex) { return $"无法启动轮换。{ex.Message}"; }
    }
}
