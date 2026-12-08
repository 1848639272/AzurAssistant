using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;
using AzurAssistant.Platform;

namespace AzurAssistant.Features.Rhythm;

/// <summary>
/// Owns the rhythm page gate, note recognizer and note session. Entry only requires the page gate;
/// the note recognizer drives presses once inside. Exit is immediate and releases every active hold.
/// </summary>
public sealed class RhythmCoordinator(IRhythmRecognizer recognizer, RhythmPageGate pageGate,
    RhythmSession session, RhythmDebugCapture? debug = null) : IRealtimeMiniGame
{
    public string Id => "rhythm";
    public string DisplayName => "音游";
    public MiniGamePriority Priority => MiniGamePriority.High;
    public TimeSpan IdleProbeInterval => TimeSpan.Zero;
    public bool IsActive => _inside;
    public bool WantsExpeditedFrames => _inside;
    public Task<bool> TryHandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
        => HandleAsync(frame, context, token);
    /// <summary>Notes cross ~26px per 30fps frame; judging against anything older starts to cost accuracy.</summary>
    private static readonly TimeSpan StaleFrame = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan RefreshDeadline = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan RefreshBackoff = TimeSpan.FromMilliseconds(500);

    private bool _inside;
    private TimeSpan _refreshBlockedUntil;

    public async Task<bool> HandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        if (!_inside)
        {
            if (!pageGate.QuickCheck(frame)) return false;
            var entered = debug is null
                ? pageGate.IsRhythmPage(frame)
                : pageGate.Inspect(frame).PageHit;
            if (!entered) return false;

            _inside = true;
            (recognizer as RhythmRecognizer)?.Reset();
            debug?.Reset();
            context.Log("已进入音游：三个按钮标识和暂停按钮均已确认");
        }
        else if (!pageGate.IsActiveFast(frame))
        {
            _inside = false;
            session.Trace = null;
            debug?.Observe(frame);
            if (debug is not null)
            {
                var exitEvidence = pageGate.Inspect(frame);
                debug.SaveOnExit(context, frame, exitEvidence, session.Snapshot(frame.SystemTimestamp));
            }
            session.Invalidate();
            context.Input.ReleaseAll();
            (recognizer as RhythmRecognizer)?.Reset();
            context.Log("已退出音游：按钮标识消失，已立即松开按键");
            return false;
        }

        // A slow recognition pass leaves the loop holding an old frame; grab the newest one before judging.
        frame = await RefreshAsync(frame, context, token) ?? frame;
        debug?.Observe(frame);
        var notes = recognizer.Observe(frame);
        if (debug is not null)
        {
            // Every decision the session makes gets logged with the frame it was based on, so a miss can be
            // replayed from the trace instead of reconstructed from the video.
            session.Trace = (kind, detail, basis) =>
                debug.Record(kind, detail, basis, session.Snapshot(WindowsGraphicsFrameSource.SystemNow));
            debug.RecordNotes(notes, frame, session.Snapshot(frame.SystemTimestamp));
        }
        await session.HandleAsync(frame, notes, context, token);
        return true;
    }

    /// <summary>
    /// Called when pause, generation or viewport change drops the page lock and releases held keys.
    /// </summary>
    public void Invalidate()
    {
        _inside = false;
        _refreshBlockedUntil = TimeSpan.Zero;
        session.Trace = null;
        debug?.Reset();
        session.Invalidate();
        (recognizer as RhythmRecognizer)?.Reset();
    }

    public void Dispose()
    {
        _inside = false;
        session.Trace = null;
        debug?.Reset();
        session.Dispose();
        (recognizer as IDisposable)?.Dispose();
    }

    private async Task<FrameSnapshot?> RefreshAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        var now = WindowsGraphicsFrameSource.SystemNow;
        if (now - frame.SystemTimestamp < StaleFrame || now < _refreshBlockedUntil) return null;
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(RefreshDeadline);
        try
        {
            var fresh = await context.Frames.ReadForInputCheckAsync(frame.SystemTimestamp, deadline.Token);
            if (fresh is not { } newer || newer.Id <= frame.Id || !newer.SameViewport(frame)) return null;
            // If even the newest frame is old, capture is the bottleneck; stop paying the refresh cost.
            if (WindowsGraphicsFrameSource.SystemNow - newer.SystemTimestamp >= StaleFrame)
                _refreshBlockedUntil = WindowsGraphicsFrameSource.SystemNow + RefreshBackoff;
            return newer;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _refreshBlockedUntil = WindowsGraphicsFrameSource.SystemNow + RefreshBackoff;
            return null;
        }
    }
}
