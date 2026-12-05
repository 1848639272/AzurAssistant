using AzurAssistant.Contracts;
using System.Runtime.CompilerServices;

namespace AzurAssistant.Game.Ui;

/// <summary>Shares only the stable menu boundary across child tasks that own the same input lease.</summary>
internal sealed class MainMenuEvidence
{
    private static readonly ConditionalWeakTable<IGameInput, MainMenuEvidence> Sessions = new();
    internal static MainMenuEvidence For(TaskContext context) => Sessions.GetOrCreateValue(context.Input);
    private FrameSnapshot? _stable;
    private int _generation;

    internal bool CanReuse(FrameSnapshot next, TaskExecution execution) => _stable is { } previous &&
        _generation == execution.Generation && next.Id > previous.Id && next.SystemTimestamp > previous.SystemTimestamp &&
        next.SystemTimestamp - previous.SystemTimestamp < TimeSpan.FromSeconds(1) && previous.SameViewport(next) &&
        execution.IsObservationCurrent(previous) && execution.IsObservationCurrent(next);

    internal void Remember(FrameSnapshot frame, TaskExecution execution)
    { _generation = execution.Generation; _stable = frame; }
    internal void Clear() => _stable = null;
}

/// <summary>Verifies a daily-task boundary, using at most three observed Escape presses to dismiss other pages.</summary>
public sealed class MenuRecovery(IDailyUiRecognizer recognizer, DailyUiTiming? timing = null)
{
    public Task<TaskResult> EnsureAsync(TaskContext context, CancellationToken token)
        => EnsureAsync(context, token, acceptHomeCenter: false);

    public async Task<TaskResult> EnsureAsync(TaskContext context, CancellationToken token, bool acceptHomeCenter)
    {
        var pace = timing ?? DailyUiTiming.Default with { StepTimeout = TimeSpan.FromSeconds(5) };
        var endpoint = new EndpointRecognizer(recognizer, acceptHomeCenter);
        var presses = 0;
        var confirm = acceptHomeCenter ? "确认大世界、主菜单或家园中枢" : "确认大世界或主菜单";
        DailyPage[] pages = acceptHomeCenter
            ? [DailyPage.World, DailyPage.Menu, DailyPage.HomeCenter, DailyPage.Unknown]
            : [DailyPage.World, DailyPage.Menu, DailyPage.Unknown];
        context.Input.ReleaseAll();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // Each attempt starts after the previous input and settling delay; no old observation is reused.
                var navigator = new UiNavigator(context, endpoint, pace);
                var current = await navigator.WaitAsync(confirm, token, null, pages);
                token.ThrowIfCancellationRequested();
                if (IsRecovered(current.Ui.Page, acceptHomeCenter))
                {
                    var page = current.Ui.Page == DailyPage.World ? "大世界"
                        : current.Ui.Page == DailyPage.Menu ? "主菜单" : "家园中枢";
                    var message = presses == 0 ? $"已确认{page}" : $"已恢复到{page}（{presses}/3）";
                    if (presses > 0) context.Log(message);
                    return new(true, message);
                }
                if (presses == 3)
                {
                    var expected = acceptHomeCenter ? "大世界、主菜单或家园中枢" : "大世界或主菜单";
                    return new(false, $"恢复失败：已尝试 Esc 3/3，仍未识别到{expected}；{current.Ui.Diagnostic}");
                }
                if (presses == 0) context.Log("识别到未知画面，尝试恢复到主菜单");
                context.Log($"尝试恢复页面（{presses + 1}/3）");
                try { await context.Input.PressKeyAsync(current.Frame, GameKey.Escape, token); presses++; }
                catch (ObservationInvalidatedException) { continue; }
                finally { context.Input.ReleaseAll(); }
                await context.Execution.DelayAsync(pace.ActionSettle, token);
            }
        }
        catch (UiStepException ex) { return new(false, $"恢复未完成（{presses}/3）：{ex.Message}"); }
        finally { context.Input.ReleaseAll(); }
    }

    private static bool IsRecovered(DailyPage page, bool acceptHomeCenter) =>
        page is DailyPage.World or DailyPage.Menu || acceptHomeCenter && page == DailyPage.HomeCenter;

    private sealed class EndpointRecognizer(IDailyUiRecognizer inner, bool acceptHomeCenter) : IDailyUiRecognizer
    {
        private FrameSnapshot? _initial;
        private long _lastId;
        private TimeSpan _lastTimestamp;
        public async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (frame.Id <= _lastId || frame.SystemTimestamp <= _lastTimestamp)
                throw new InputUnavailableException("恢复收到重复或回退画面，停止发送 Esc。");
            _lastId = frame.Id;
            _lastTimestamp = frame.SystemTimestamp;
            if (_initial is not null && !_initial.SameClientSurface(frame))
                throw new InputUnavailableException("恢复期间游戏窗口身份或尺寸发生变化，停止发送 Esc。");
            _initial ??= frame;
            var observed = await inner.ObserveAsync(frame, token);
            token.ThrowIfCancellationRequested();
            // Only endpoints authorize handoff. Other recognized popups are unknown to this boundary,
            // regardless of their changing reward details; no popup-specific coordinates are used.
            return IsRecovered(observed.Page, acceptHomeCenter) ? observed
                : new(DailyPage.Unknown, new Dictionary<string, ClientPoint>())
                    { Diagnostic = $"当前页面 {observed.Page}；{observed.Diagnostic}" };
        }
    }
}
