namespace AzurAssistant.Contracts;

public interface IGameTask
{
    string Id { get; }
    string Name { get; }
    Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token);
}

// 仅传递任务主动提供的展示说明，不从日志、异常或原始返回消息抽取。
internal sealed record TaskReportDetail(string Text, bool Skipped = false);

/// <summary>Reports task outcome; application exit is a host intent consumed only after run cleanup has completed.</summary>
public sealed record TaskResult(bool Success, string Message, bool FailureReported = false, bool RequestApplicationExit = false)
{
    internal TaskReportDetail? ReportDetail { get; init; }
    public bool AllowPageRecovery { get; init; } = true;
    public bool Stopped { get; init; }
}
public sealed class ElevationRequiredException() : InvalidOperationException("游戏以管理员权限运行，请先以管理员身份重启助手，再运行功能。");
/// <summary>An input precondition is unavailable. A continuing hold releases its owned key before this error propagates.</summary>
public sealed class InterruptedDragException(string message, Exception inner) : InvalidOperationException(message, inner);
// A WASD step may already have moved the character. Never replay the original input.
internal sealed class MovementFrameExpiredException(TimeSpan age)
    : InvalidOperationException($"移动中观察帧已过期（{age.TotalMilliseconds:F0}ms），已释放按键。");
internal sealed class ForegroundLostException() : InputUnavailableException("游戏暂时不在前台，需要重新观察。");
public class InputUnavailableException(string message) : InvalidOperationException(message);
internal sealed class ExpiredInputFrameException() : InputUnavailableException("观察帧已过期，等待重新观察。");
public sealed class UserContentionException(string message) : InputUnavailableException(message);
internal sealed class MovementFrameTimeoutException() : InputUnavailableException("持续移动未收到新定位，已自动松开W。");
/// <summary>Resuming invalidated an observation before any input was sent; callers must observe again.</summary>
public sealed class ObservationInvalidatedException(bool expiredBeforeInput = false)
    : InputUnavailableException(expiredBeforeInput ? "行动前画面过期，需要重新观察。" : "窗口状态变化，原画面已失效，请重新观察。")
{
    public bool ExpiredBeforeInput { get; } = expiredBeforeInput;
}
public sealed class TaskLogBranch
{
    public string? Sub { get; set; }
}

public sealed record TaskContext(IFrameFeed Frames, IGameInput Input, Action<string> Log,
    ITaskFailureReporter? Failures = null, TaskExecution? ExecutionControl = null)
{
    public TaskExecution Execution => ExecutionControl ?? TaskExecution.Uncontrolled;
    // 仅记录已确认的阶段性结果。后续取消、失败或恢复不撤销已经发生的操作。
    internal Action<TaskReportDetail>? ReportProgress { get; init; }
    internal Action<string>? Diagnostic { get; init; }
    internal Func<string, Action?, bool>? StopRequest { get; init; }
    internal bool RequestStop(string message, Action? afterStop = null) => StopRequest?.Invoke(message, afterStop) == true;
    public string? TaskPath { get; private init; }
    private Action<string>? LogSink { get; init; }
    private TaskLogBranch? Branch { get; init; }

    /// <summary>Names a child operation while sharing the same capture, input owner, execution and failure session.</summary>
    public TaskContext ForTask(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var path = TaskPath is null ? name : $"{TaskPath}-{name}";
        var sink = LogSink ?? Log;
        var branch = Branch ?? new TaskLogBranch();
        return this with
        {
            TaskPath = path,
            LogSink = sink,
            Branch = branch,
            Log = message =>
            {
                var label = string.IsNullOrEmpty(branch.Sub) ? name : $"{name}/{branch.Sub}";
                sink($"[{label}] {message}");
            }
        };
    }

    /// <summary>Sets the sub-step label under the current task name, e.g. 餐桌 under 家园中枢.</summary>
    public void SetSubLog(string? sub)
    {
        if (Branch is { } branch) branch.Sub = string.IsNullOrWhiteSpace(sub) ? null : sub;
    }
}

/// <summary>Records failure evidence in the current shared capture session; never sends game input.</summary>
public interface ITaskFailureReporter
{
    void SetTask(string id, string name);
    Task ReportAsync(string reason, Exception? error = null);
}

public interface IFrameFeed
{
    Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token);
    // Request a prompt, read-only frame for the next part of an input gesture. A blocking overlay can veto it.
    async Task<FrameSnapshot?> ReadForInputCheckAsync(TimeSpan timestamp, CancellationToken token)
        => await ReadAfterAsync(timestamp, token);
}

public readonly record struct ClientPoint(int X, int Y);
public readonly record struct DesktopPointerState(int X, int Y, bool LeftButtonDown, bool RightButtonDown, bool EscapeDown, uint? LastInputTick);
public sealed record HumanClickOptions(int DriftTolerancePixels = 14, int MinMoveMilliseconds = 110, int MaxMoveMilliseconds = 300,
    int MinHoldMilliseconds = 45, int MaxHoldMilliseconds = 90)
{
    public static HumanClickOptions Default { get; } = new();
}
public enum GameKey { Escape = 0x1B, Interact = 0x46, AutoBattle = 0x70, Slot1 = 0x31, Slot2 = 0x32, Slot3 = 0x33, Slot4 = 0x34, Slot5 = 0x35, KiboCapture = 0x47, Q = 0x51, E = 0x45, R = 0x52,
    Map = 0x4D, HomePortal = 0x48, Forward = 0x57, Left = 0x41, Backward = 0x53, Right = 0x44, Mount = 0x54, MovementMode = 0x11, Jump = 0x20,
    Gacha = 0x72,
    /// <summary>C 键：大世界进入角色界面。</summary>
    Character = 0x43,
    /// <summary>左 Shift：长按跑步。游戏里 Ctrl 只是切走路，Shift 才是真的加速。</summary>
    Sprint = 0x10 }

/// <summary>前进长按期间的互斥按键状态。抬升同时保持前进，后退和侧移时释放前进。</summary>
public enum FlightMotion { Forward, Backward, Climb, StrafeLeft, StrafeRight }

/// <summary>A single held movement key that expires without fresh observations; pause, cancellation and disposal release it.</summary>
public interface IContinuousKeyHold : IDisposable
{
    // Only an already active forward hold can enter sustained flight.
    Task SetFlightMotionAsync(FrameSnapshot observation, FlightMotion motion, CancellationToken token) =>
        throw new NotSupportedException("当前输入不支持飞行脱困。");
    void BeginFlightCruise() { }
    bool CloudWatchdogReleased => false;
    /// <summary>在限时长按结束前检查后台是否已经中断，不延长按键有效期。</summary>
    void VerifyActive() { }
    Task RefreshAsync(FrameSnapshot observation, CancellationToken token);
    /// <summary>Taps Space once during the forward hold, or twice 50 ms apart for a confirmed retry.</summary>
    Task JumpAsync(FrameSnapshot observation, CancellationToken token, bool doubleJump = false) => throw new NotSupportedException("当前输入不支持向前跳跃。");
    /// <summary>在按住前进键期间补按一下其它键（例如飞行坐骑的 Shift 加速），不松开前进键。</summary>
    Task TapAsync(FrameSnapshot observation, GameKey key, CancellationToken token, TimeSpan? hold = null) => throw new NotSupportedException("当前输入不支持长按期间补按其它键。");
    /// <summary>按住前进键期间长按另一个键一段时间（如飞行受阻时长按空格抬升）；期间用 renew 取新帧续期，不松开前进键。</summary>
    Task LongPressAsync(FrameSnapshot observation, GameKey key, TimeSpan hold,
        Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token) =>
        throw new NotSupportedException("当前输入不支持长按期间补按其它键。");
    /// <summary>松开前进键、单独按住后退键（S）一段时间后再恢复前进键；卡在拐角时上下左右都过不去，必须先退出来。</summary>
    Task BackpedalAsync(FrameSnapshot observation, TimeSpan hold,
        Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token) =>
        throw new NotSupportedException("当前输入不支持后退脱离。");
}

/// <summary>One simultaneous A/D hold for a rhythm note; release is explicit and disposal is always safe.
/// Several holds may overlap: keys already down are shared and only released by the last owner.</summary>
public interface IRhythmHold : IDisposable
{
    Task RefreshAsync(FrameSnapshot observation, CancellationToken token);
    Task ReleaseAsync(FrameSnapshot observation, CancellationToken token);
}

/// <summary>Foreground ownership and client geometry of the explicitly selected input window.</summary>
public interface IGameWindowFocus
{
    Task PrepareForObservationAsync(CancellationToken token);
    uint? LastInputTick { get; }
    bool IsOtherProcessForeground { get; }
    bool IsTargetForeground { get; }
    bool HasInputFocus(nint handle, int processId);
    bool HasMovedSince(FrameSnapshot frame);
    string DescribeForeground();
}

public enum DragPace { Standard, Slow }

internal static class DragMotion
{
    internal const int StepMilliseconds = 40;
    internal static int Steps(DragPace pace) => pace == DragPace.Slow ? 13 : 8;
}

public interface IGameInput
{
    // Read-only check. A backend without window focus evidence cannot authorize a viewport rebind.
    internal bool? HasObservationFocus(FrameSnapshot frame) => this is IGameWindowFocus focus
        ? focus.HasInputFocus(frame.WindowHandle, frame.ProcessId) && !focus.HasMovedSince(frame) : null;
    Task ActivateAsync(CancellationToken token);
    Task<bool> TryActivateWindowAsync(nint window, int processId, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持指定窗口的置前确认。");
    Task PrepareForObservationAsync(CancellationToken token) => ActivateAsync(token);
    // 仅在已识别的嵌入面板的一次菜单点击内，允许输入端核查同进程子窗口。
    internal IDisposable? BindEmbeddedMenu(FrameSnapshot frame, ClientPoint point) => null;
    // 只有明确标记的静态界面交互允许随机等待。原始输入保持即时，适用于移动、战斗和连续手势。
    internal Task ClickMenuAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token, TimeSpan? maxAge = null)
        => ClickAsync(frame, point, token);
    // 同一按钮重新识别后的补点仍受原时效约束，仅首次点击采样交互延迟。
    internal Task ClickMenuAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token, TimeSpan maxAge, bool retry)
        => retry ? ClickAsync(frame, point, token) : ClickMenuAsync(frame, point, token, maxAge);
    internal Task PressMenuKeyAsync(FrameSnapshot frame, GameKey key, CancellationToken token)
        => PressKeyAsync(frame, key, token);
    internal Task DragMenuAsync(FrameSnapshot frame, ClientPoint from, ClientPoint to, CancellationToken token, TimeSpan? maxAge = null)
        => DragAsync(frame, from, to, token);
    internal Task ScrollMenuAsync(FrameSnapshot frame, int notches, CancellationToken token)
        => ScrollAsync(frame, notches, token);
    internal Task MoveMenuPointerAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        => MovePointerAsync(frame, point, token);
    internal Task MoveMenuPointerToAsync(FrameSnapshot frame, ClientPoint point, CancellationToken token)
        => MovePointerToAsync(frame, point, token);

    Task ClickAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token);
    /// <summary>Moves the pointer to a client-area point without pressing any mouse button.</summary>
    Task MovePointerToAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持绝对移动鼠标。");
    /// <summary>Reads the live desktop pointer coordinates and physical mouse/escape button state for user contention checks.</summary>
    bool TryReadPointerState(out DesktopPointerState state) { state = default; return false; }
    /// <summary>Moves smoothly along a human-like curve to the target point and clicks, aborting immediately on user contention.</summary>
    async Task<DesktopPointerState?> HumanClickAsync(FrameSnapshot observation, ClientPoint point, HumanClickOptions? options, CancellationToken token)
    {
        await ClickAsync(observation, point, token);
        return TryReadPointerState(out var state) ? state : null;
    }
    /// <summary>A bounded left-button drag, cancelled and released when the foreground or viewport changes.</summary>
    Task DragAsync(FrameSnapshot observation, ClientPoint from, ClientPoint to, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持拖动。");
    Task DragAsync(FrameSnapshot observation, ClientPoint from, ClientPoint to, DragPace pace, CancellationToken token)
        => DragAsync(observation, from, to, token);
    /// <summary>Clicks at the current pointer position without moving the mouse.</summary>
    Task ClickCurrentAsync(FrameSnapshot observation, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持原位点击。");
    Task HoldCurrentMouseAsync(FrameSnapshot frame, TimeSpan duration, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持原位按住鼠标。");
    Task ClickMiddleAsync(FrameSnapshot frame, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持鼠标中键。");
    Task PressKeyAsync(FrameSnapshot observation, GameKey key, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持键盘。");
    Task PressKeysAsync(FrameSnapshot observation, IReadOnlyList<GameKey> keys, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持组合按键。");
    /// <summary>Taps a party slot without releasing active movement keys.</summary>
    Task TapSlotKeyAsync(FrameSnapshot observation, int slot, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持独立角色切换。");
    /// <summary>Holds one movement key for at most 500ms, revalidating foreground/geometry and releasing on every exit.</summary>
    Task HoldKeyAsync(FrameSnapshot observation, GameKey key, TimeSpan duration, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持短步移动。");
    /// <summary>A bounded relative pointer movement without pressing a button, guarded by the same observation and lease.</summary>
    Task ScrollAsync(FrameSnapshot frame, int notches, CancellationToken token)
        => throw new NotSupportedException();
    Task MovePointerAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持绝对鼠标移动。");
    Task MovePointerRelativeAsync(FrameSnapshot observation, int horizontal, int vertical, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持相对转向。");
    Task<IContinuousKeyHold> BeginKeyHoldAsync(FrameSnapshot observation, GameKey key, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持可续期长按。");
    Task<IRhythmHold> BeginRhythmHoldAsync(FrameSnapshot observation, IReadOnlyList<GameKey> keys, CancellationToken token)
        => throw new NotSupportedException("当前输入后端不支持音游长按。");
    void ReleaseAll();
}
