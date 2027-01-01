using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

/// <summary>一次一条龙共用的任务明细。运行方在收尾后发布，普通运行和托管使用同一份结果。</summary>
public sealed class DailyRunReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly List<Step> _tasks = [];
    private readonly string _root;
    private string? _groupId, _groupName, _published, _error;
    private bool _started, _finished, _released = true, _timeout;

    public string RunId { get; } = Guid.NewGuid().ToString("N");
    public string ReportPath { get; }
    public string Summary { get; private set; } = "";
    public string? ReadablePath { get; private set; }
    internal bool RecoveredAllFailures => _finished && _released && _error is null &&
        _tasks.Any(t => t.Status == "skipped" && t.ReasonCode == "recovered_after_failure") &&
        _tasks.All(t => t.Status is "success" or "skipped" or "not_started");

    private DailyRunReport(string userDirectory)
    {
        if (!Path.IsPathFullyQualified(userDirectory)) throw new ArgumentException("运行报告需要绝对数据目录。");
        _root = Path.GetFullPath(userDirectory);
        ReportPath = Path.Combine(_root, "reports", "daily", RunId + ".json");
        EnsureDirectory();
        // Refuse before dispatching game input if this directory cannot hold a new report.
        using var probe = new FileStream(ReportPath + ".probe", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
    }

    public static DailyRunReport Create(string userDirectory) => new(userDirectory);

    private void EnsureDirectory() => DirectoryFor(_root, readable: false);

    internal static string ReadableDirectory(string root) => DirectoryFor(root, readable: true);

    private static string DirectoryFor(string root, bool readable)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("运行报告需要绝对数据目录。");
        var path = Path.GetFullPath(root);
        foreach (var part in new[] { "", "reports", "daily", readable ? "中文报告" : null })
        {
            if (part == null) break;
            path = Path.Combine(path, part);
            if ((Directory.CreateDirectory(path).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("运行报告目录不能指向链接。");
        }
        return path;
    }

    private string? _accountLabel;
    internal void SetAccountLabel(string name) => _accountLabel = Label(name);

    internal const string RotationId = "daily-rotation";
    internal bool IsRotation => _groupId == RotationId;
    private Step? _preparation;
    private string? _finishPlan;

    internal Step Preparation() => _preparation ??= Add("run-preparation", "运行准备");

    internal void SetRotation(bool prepare, string finishPlan)
    {
        SetGroupCore(RotationId, "多账号轮换");
        if (prepare) Preparation();
        _finishPlan = finishPlan;
    }

    internal Step AddAccount(int index, string account, string group)
    {
        var alias = Label(account);
        if (alias == "[已隐藏]") alias = $"第 {index} 位";
        return Add("rotation-account", $"{alias} · {Label(group)}");
    }

    public void SetGroup(string id, string name) => SetGroupCore(id, Label(name));

    private void SetGroupCore(string id, string displayName)
    {
        if (_started || _groupId != null || _published != null) throw new InvalidOperationException("本轮任务组已确定。");
        _groupId = Identifier(id);
        _groupName = displayName;
    }

    internal void BeginRun()
    {
        if (_started || _published != null) throw new InvalidOperationException("不能复用上一轮运行报告。");
        _started = true;
        _released = false;
    }

    internal Step Add(string id, string name)
    {
        var entry = new Step(_tasks.Count + 1, Identifier(id), Label(name));
        _tasks.Add(entry);
        return entry;
    }

    internal void FinishRun(TaskResult result, bool deadline, bool released, Exception? error)
    {
        _timeout = deadline || error is TimeoutException;
        _released = released;
        _error = deadline ? "deadline" : result.Stopped ? "stopped" : error switch
        {
            TimeoutException => "timeout",
            ElevationRequiredException => "elevation_required",
            InputUnavailableException => "input_unavailable",
            UnauthorizedAccessException => "access_denied",
            null => null,
            _ => "execution_error"
        };
        foreach (var entry in _tasks.Where(t => t.Status == "running"))
            entry.Finish(_timeout ? "timeout" : result.Stopped ? "cancelled" : "failed", _error ?? "interrupted");
        _finished = true;
    }

    // Never export raw exceptions, task messages, command lines, screenshot contents or settings.
    private static string Label(string value) =>
        value.Length > 128 || value.Any(char.IsControl) ||
        Regex.IsMatch(value, @"(?i)uid|token|cookie|password|secret|bearer|登录|账号|密码|凭据|密钥|验证码|[\\/@=]|\d{3}\*{4}\d{4}|\d{6,}",
            RegexOptions.CultureInvariant) ? "[已隐藏]" : value;

    private static string Identifier(string value) =>
        Guid.TryParseExact(value, "N", out _) || Regex.IsMatch(value, @"\Alegacy-[a-f0-9]{64}\z")
            ? value : Label(value);

    public string Complete(TaskResult? result, int exitCode, string? reasonCode, bool cleanupComplete)
    {
        lock (_tasks)
        {
            if (_published != null) return _published;
            if (_started && !_finished) throw new InvalidOperationException("任务输入尚未完成清理。");
            var clean = cleanupComplete && _released;
            var failure = _tasks.FirstOrDefault(t => t.Status != "success");
            var status = !_started && reasonCode == "stopped_before_start" ? "cancelled"
                : !_started ? "not_started"
                : _timeout ? "timeout"
                : result?.Stopped == true ? "cancelled"
                : result is null ? "unknown"
                : !clean ? "failed"
                : result.Success && failure == null && _tasks.Count > 0 && exitCode == 0 ? "success"
                : failure != null && (_tasks.Any(t => t.Status == "success") || failure.Status is "skipped" or "partial_failed") ? "partial_failed"
                : "failed";
            if (status != "success" && exitCode == 0) exitCode = 1;
            var reason = reasonCode is not null && Regex.IsMatch(reasonCode, @"\A[a-z][a-z_]{0,62}\z")
                ? reasonCode : null;
            var document = new
            {
                schemaVersion = 1, RunId,
                assistantVersion = typeof(DailyRunReport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                startedAt = _startedAt, endedAt = DateTimeOffset.UtcNow,
                taskGroupId = _groupId, taskGroupName = _groupName, status, exitCode,
                reasonCode = status == "success" ? null : reason ?? (!clean ? "cleanup_failed" : _error ?? failure?.ReasonCode ?? status),
                inputReleased = _released, cleanupComplete = clean,
                hasUnconfirmedActions = _started && status != "success", tasks = _tasks
            };
            EnsureDirectory();
            var pending = ReportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(output, document, Json);
                    output.Flush(flushToDisk: true);
                }
                File.Move(pending, ReportPath);
                _published = status;
                // 托管回执只以原子提交的 JSON 为准。中文副本不可写时不改变已经确定的执行结果。
                // 条件不满足时正常结束该步骤，保留 v1 执行状态，与失败后恢复跳过区分。
                var skipped = _tasks.Count(t => t.Detail?.Skipped == true);
                var completed = _tasks.Count(t => t.Status == "success") - skipped;
                var note = skipped > 0 ? $"，按条件跳过 {skipped} 步" : "";
                Summary = $"一条龙{StatusText(status)}，完成 {completed}/{_tasks.Count} 步{note}，耗时 {Duration(document.endedAt - _startedAt)}";
                if (IsRotation)
                {
                    var accounts = _tasks.Where(t => t.TaskId == "rotation-account").ToArray();
                    var done = accounts.Count(t => t.Status == "success");
                    var waiting = accounts.Count(t => t.Status == "not_started");
                    Summary = $"多账号轮换{StatusText(status)}，共 {accounts.Length} 个账号，成功 {done}，未完成 {accounts.Length - done - waiting}，未开始 {waiting}，总耗时 {Duration(document.endedAt - _startedAt)}";
                }
                try { WriteReadable(document.endedAt, status, document.reasonCode, clean); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    ArgumentException or NotSupportedException or System.Security.SecurityException) { ReadablePath = null; }
                return status;
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
    }

    private static string Duration(TimeSpan elapsed) =>
        elapsed.TotalMilliseconds < 100 ? "不足 0.1 秒" : elapsed.TotalMinutes < 1 ? $"{elapsed.TotalSeconds:0.0} 秒"
            : $"{(long)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒";

    private static string StatusText(string status) => status switch
    {
        "success" => "已完成", "partial_failed" => "部分未完成", "failed" => "失败",
        "not_started" => "未开始", "cancelled" => "已停止", "timeout" => "超时",
        "skipped" => "失败后跳过", _ => "结果未确认"
    };

    private static string ReasonText(string reason) => reason switch
    {
        "precondition_failed" => "起点检查未通过",
        "report_failed" => "分组报告保存失败，重试前请核对游戏内进度",
        "partial_failed" => "部分任务未完成，请查看分组报告",
        "task_failed" => "任务未成功，请按执行时间查看助手日志",
        "recovered_after_failure" => "本项失败，已恢复页面并继续后续任务",
        "recovery_failed" => "失败后未能恢复页面",
        "finalization_failed" => "收尾步骤未完成",
        "stopped_before_start" => "启动前已停止",
        "cancelled" or "stopped" => "收到停止请求",
        "timeout" or "deadline" => "已达到运行时间上限",
        "input_unavailable" => "游戏输入不可用",
        "elevation_required" => "当前权限不足，请以管理员身份运行",
        "access_denied" => "访问被拒绝",
        "start_rejected" => "启动条件不满足，任务未运行",
        "cloud_cleanup_failed" => "云端收尾未能完成，请检查云游戏窗口",
        "cloud_cleanup_timeout" => "云端收尾等待超时，请检查云游戏窗口",
        "cleanup_failed" => "未确认清理完成",
        "initialization_failed" => "初始化失败",
        "interrupted" or "execution_error" => "执行中断，请按执行时间查看助手日志",
        _ => "请按执行时间查看助手日志"
    };

    private void WriteReadable(DateTimeOffset ended, string status, string? reason, bool clean)
    {
        var start = _startedAt.ToLocalTime();
        var text = new System.Text.StringBuilder()
            .AppendLine(IsRotation ? "蔚蓝助手 · 多账号轮换总报告" : "蔚蓝助手 · 一条龙执行报告")
            .AppendLine(Summary)
            .Append(_accountLabel is null ? "" : $"账号　{_accountLabel}{Environment.NewLine}")
            .AppendLine(IsRotation ? $"结束设置　{_finishPlan}" : $"任务组　{_groupName ?? "未选择"}")
            .AppendLine($"时间　{start:yyyy-MM-dd HH:mm:ss} 至 {ended.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (reason != null && !_tasks.Any(step => step.ReasonCode == reason)) text.AppendLine("原因　" + ReasonText(reason));
        if (!clean && reason is not ("cloud_cleanup_failed" or "cloud_cleanup_timeout" or "cleanup_failed"))
            text.AppendLine("运行清理尚未确认完成，请检查游戏窗口。");
        text.AppendLine().AppendLine("执行明细");
        foreach (var step in _tasks)
        {
            var duration = step.DurationMs is long ms ? "　" + Duration(TimeSpan.FromMilliseconds(ms)) : "";
            var state = step.Detail?.Skipped == true ? "按条件跳过"
                : step.ReasonCode == "recovered_after_failure" && step.Detail != null ? "失败后已恢复"
                : StatusText(step.Status);
            text.AppendLine($"{step.Order:00}　{step.Name}　{state}{duration}");
            if (step.Group is { } group)
            {
                text.AppendLine("　　" + group.Summary);
                text.AppendLine("　　分组报告　" + (step.ReadableFile ?? group.RunId + ".json"));
            }
            if (step.Detail is { } detail) text.AppendLine("　　" + detail.Text);
            if (step.ReasonCode is { } code) text.AppendLine("　　" + ReasonText(code));
        }
        if (_tasks.Count == 0) text.AppendLine("没有已登记的执行步骤。");
        if (_started && status != "success") text.AppendLine().AppendLine("重试前请核对已完成的操作和奖励，避免重复执行。");
        text.AppendLine().AppendLine("运行编号　" + RunId);

        var title = IsRotation ? "多账号轮换总报告_" : "";
        var path = Path.Combine(ReadableDirectory(_root), $"{start:yyyy-MM-dd_HH-mm-ss}_{title}{RunId}.txt");
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, System.Text.Encoding.UTF8)) writer.Write(text);
            File.Move(pending, path);
            ReadablePath = path;
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    internal sealed record GroupResult(string RunId, string? TaskGroupId, string Summary, IReadOnlyList<Step> Tasks);

    internal sealed class Step(int order, string taskId, string name)
    {
        private long _start;
        public int Order { get; } = order;
        public string TaskId { get; } = taskId;
        public string Name { get; } = name;
        public string ExecutionId { get; } = Guid.NewGuid().ToString("N");
        public string Status { get; private set; } = "not_started";
        public string? ReasonCode { get; private set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public TaskReportDetail? Detail { get; private set; }
        public DateTimeOffset? StartedAt { get; private set; }
        public DateTimeOffset? EndedAt { get; private set; }
        public long? DurationMs { get; private set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public GroupResult? Group { get; private set; }
        internal string? ReadableFile { get; private set; }

        internal void FinishGroup(DailyRunReport report)
        {
            if (report._published is not { } status)
            {
                Finish("failed", "report_failed");
                return;
            }
            Group = new(report.RunId, report._groupId, report.Summary, report._tasks);
            ReadableFile = Path.GetFileName(report.ReadablePath);
            var issue = report._tasks.FirstOrDefault(t => t.Status != "success");
            Finish(status, status == "success" ? null : report._error ?? issue?.ReasonCode ??
                (status == "failed" ? "task_failed" : status));
        }

        internal void Start()
        {
            StartedAt = DateTimeOffset.UtcNow;
            _start = Stopwatch.GetTimestamp();
            Status = "running";
        }

        internal void RecordProgress(TaskReportDetail detail)
        {
            if (Status == "running" && !detail.Skipped)
                Detail = detail with { Text = Label(detail.Text) };
        }

        internal void Finish(string status, string? reasonCode = null, TaskReportDetail? detail = null)
        {
            // 恢复只修正状态。失败消息和跳过提示不能覆盖已经确认的阶段性结果。
            if (status == "success" && detail is not null)
                Detail = detail with { Text = Label(detail.Text) };
            Status = status;
            ReasonCode = reasonCode;
            EndedAt = DateTimeOffset.UtcNow;
            DurationMs = (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        }
    }
}
