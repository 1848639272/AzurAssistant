using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Combat;

/// <summary>One probe per search attempt. A single reticle suppresses a toggle but cannot confirm a lock.</summary>
internal sealed class TargetLockProbe
{
    private ClientPoint? _previous;
    private long _id;
    private TimeSpan _stamp;
    private bool _pressed;
    internal bool Confirmed { get; private set; }
    internal bool CanPress => !_pressed && _previous is null;

    internal void Observe(FrameSnapshot frame, ClientPoint? marker)
    {
        Confirmed = Continuous(_previous, _id, _stamp, marker, frame.Id, frame.SystemTimestamp);
        _id = frame.Id;
        _stamp = frame.SystemTimestamp;
        _previous = marker;
    }

    internal static bool Continuous(ClientPoint? before, long beforeId, TimeSpan beforeAt,
        ClientPoint? current, long id, TimeSpan at) =>
        before is { } a && current is { } b && id > beforeId && at > beforeAt &&
        at - beforeAt <= TimeSpan.FromMilliseconds(500) && TargetLockMarker.Nearby(a, b);

    internal async Task PressAsync(TaskContext context, FrameSnapshot frame, CancellationToken token)
    {
        if (!CanPress || frame.Id != _id || frame.SystemTimestamp != _stamp || !context.Execution.IsObservationCurrent(frame))
            throw new ObservationInvalidatedException();
        await context.Input.ClickMiddleAsync(frame, token);
        _pressed = true;
    }
}
