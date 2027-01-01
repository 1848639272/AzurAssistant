using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.UI;

namespace AzurAssistant.Composition;

// 独占这一轮托管启动的控制和结果。任务仍由原有 AutomationController 与 TaskRunner 执行。
public sealed class ManagedDailySession
{
    internal DailyRunReport Report { get; }
    private readonly DailyStopSignal _signal;
    private bool _closing;
    private int? _published;

    internal bool Rotation { get; }

    internal ManagedDailySession(string userDirectory, bool rotation = false)
    {
        Rotation = rotation;
        Report = DailyRunReport.Create(userDirectory);
        _signal = new DailyStopSignal(Report.RunId);
        StandardOutputLog.Shared.WriteLine("AZAS_RUN " + JsonSerializer.Serialize(new
        {
            schemaVersion = 1, Report.RunId, Report.ReportPath
        }, DailyCommands.Json));
    }

    internal void Attach(MainWindow window, TaskRunner runner)
    {
        window.PrepareManagedDaily();
        runner.DailyReport = Report;
        window.ManagedStart = () =>
        {
            if (_closing || _published.HasValue) return;
            if (_signal.Requested)
            {
                _ = FinishAsync(window, null, "stopped_before_start");
                return;
            }
            try
            {
                window.ViewModel.Initialize();
                if (_signal.Requested && runner.IsRunning) _ = runner.StopAsync();
            }
            catch (Exception) { _ = FinishAsync(window, runner.LastResult, "initialization_failed"); }
        };
        window.ManagedClose = () =>
        {
            if (_published.HasValue) return false;
            if (!_closing)
            {
                if (runner.IsRunning) _ = runner.StopAsync();
                else if (runner.LastResult == null) _ = FinishAsync(window, null, "stopped_before_start");
            }
            return true;
        };
        // 与手动停止走同一个取消和松键流程，不能等界面线程空闲才发出取消。
        _signal.Register(() => _ = runner.StopAsync());
    }

    internal async Task FinishAsync(MainWindow window, TaskResult? result, string? error = null,
        bool cleanupComplete = true)
    {
        if (_closing || _published.HasValue) return;
        _closing = true;
        try { await window.ViewModel.StopAsync(); }
        catch (Exception) { cleanupComplete = false; error = "cleanup_failed"; }
        int code = result is null ? 2 : result.Success && error is null ? 0 : 1;
        System.Windows.Application.Current.Shutdown(Publish(result, code, error, cleanupComplete));
    }

    internal int Publish(TaskResult? result, int code, string? reason, bool cleaned)
    {
        if (_published is { } prior) return prior;
        string status;
        try
        {
            status = Report.Complete(result, code, reason, cleaned);
            if (status != "success" && code == 0) code = 1;
        }
        catch (Exception)
        {
            status = "unknown";
            if (code == 0) code = 1;
        }
        _published = code;
        _signal.Dispose();
        StandardOutputLog.Shared.WriteLine("AZAS_RESULT " + JsonSerializer.Serialize(new
        {
            schemaVersion = 1, Report.RunId, Report.ReportPath, status, exitCode = code
        }, DailyCommands.Json));
        return code;
    }
}
