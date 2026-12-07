using System.Runtime.InteropServices;
using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>Kind of a one-line notice on the game picture (colour of the line).</summary>
internal enum CloudNoticeKind { Info, Success, Failure, Takeover }

/// <summary>Route recording runs next to manual play. Recording a teleport step switches to automatic mode for a few
/// seconds (shield shown, keyboard kept out of the game) and back to coexist. Both modes lock the page to 1080p, so the
/// game area and the recording's position session are left alone.</summary>
public sealed partial class CloudGameHost
{
    private volatile string? _takeover;

    /// <summary>What the assistant is doing during a takeover inside a coexist run (null otherwise).</summary>
    internal string? Takeover => _takeover;

    /// <summary>Raised on the UI thread when a takeover starts (text) or ends (null).</summary>
    internal event Action<string?>? TakeoverChanged;

    /// <summary>The assistant drives the game for a moment: automatic mode, shield with <paramref name="text"/>.</summary>
    internal async Task BeginTakeoverAsync(string text)
    {
        _takeover = text;
        await OnUi(() => { TakeoverChanged?.Invoke(text); return Task.FromResult(0); });
        await SetControlModeAsync(CloudControlMode.Automation);
        _log($"助手接管：{text}（屏蔽手动操作）");
        ShowGameNotice("助手接管：" + text, CloudNoticeKind.Takeover, TimeSpan.FromSeconds(30));
    }

    /// <summary>Ends a takeover: back to the run's own mode (coexist), the result as a notice.</summary>
    internal async Task EndTakeoverAsync(string result, bool ok)
    {
        _takeover = null;
        try { await SetControlModeAsync(NextRunMode); }
        finally { await OnUi(() => { TakeoverChanged?.Invoke(null); return Task.FromResult(0); }); }
        _log($"助手接管结束，已交还控制：{result}");
        ShowGameNotice(result, ok ? CloudNoticeKind.Success : CloudNoticeKind.Failure, TimeSpan.FromSeconds(ok ? 4 : 6));
    }

    private object? _notice;

    /// <summary>Shows one line over the game picture for <paramref name="duration"/> (replaces the previous line). Any thread.</summary>
    internal void ShowGameNotice(string text, CloudNoticeKind kind, TimeSpan duration)
    {
        var color = kind switch
        {
            CloudNoticeKind.Success => "#2E9E5B", CloudNoticeKind.Failure => "#C98A00", CloudNoticeKind.Takeover => "#1E6FD9", _ => "#3A4650"
        };
        _notice = new { text, color, ms = (int)duration.TotalMilliseconds, id = Environment.TickCount64 };
        if (_dispatcher is null || _core is null) return;
        _dispatcher.InvokeAsync(SendNotice);
    }

    /// <summary>overlay.js: the notice line, sent alone so the UID mask and status overlay stay as they are.</summary>
    private void SendNotice()
    {
        if (_core is null || _notice is null) return;
        var message = new Dictionary<string, object?> { ["type"] = "overlay", ["gameIds"] = _rules.GameElementIds, ["notice"] = _notice };
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    /// <summary>The last state overlay.js reported for the notice line (self-test reads it).</summary>
    internal (bool Shown, bool OnTop)? NoticeState { get; private set; }

    private void OnNoticeState(JsonElement m) => NoticeState = (Bool(m, "shown"), Bool(m, "onTop"));

    internal void ResetNoticeState() => NoticeState = null;
}
