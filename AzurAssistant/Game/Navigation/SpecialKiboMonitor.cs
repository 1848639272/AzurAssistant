using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

internal sealed class WorldMarkerCounter(TimeSpan clearDelay)
{
    private int _confirmed, _candidate = -1;
    private TimeSpan _since, _last;
    private readonly object _gate = new();
    private FrameSnapshot? _prior;
    private int _generation;

    internal bool Confirm(int count, FrameSnapshot sample, int generation)
    {
        lock (_gate)
        {
            var reset = _prior is null || generation != _generation || !_prior.SameViewport(sample);
            if (!reset && (sample.Id <= _prior!.Id || sample.SystemTimestamp <= _prior.SystemTimestamp ||
                sample.Pixels.Span.SequenceEqual(_prior.Pixels.Span))) return false;
            _prior = sample;
            _generation = generation;
            return Observe(count, sample.SystemTimestamp, reset);
        }
    }

    public bool Observe(int current, TimeSpan time, bool newObservationSeries = false)
    {
        lock (_gate)
        {
            if (time <= _last && _candidate >= 0) return false;
            var interrupted = time - _last >= TimeSpan.FromSeconds(2);
            _last = time;
            if (_candidate != current || interrupted || newObservationSeries)
            {
                _candidate = current;
                _since = time;
                return false;
            }
            if (current < _confirmed && time - _since < clearDelay) return false;
            var rose = current > _confirmed;
            _confirmed = current;
            return rose;
        }
    }
}

/// <summary>独立于定位取样。只报告经新帧复核的特殊奇波图标，停止和截图由任务决定。</summary>
internal class SpecialKiboMonitor(TaskContext context, Func<FrameSnapshot, bool> worldHud, Action<FrameSnapshot> onFound)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(450);
    internal WorldMarkerCounter Counter { get; } = new(TimeSpan.FromSeconds(10));
    // In screenshot-only mode normal travel owns the observation so it can also capture the map.
    internal volatile bool NavigationCapturesMap;

    internal async Task RunAsync(CancellationToken token)
    {
        using var reader = new WorldMarkerReader(false, true);
        var after = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(token);
                if (!NavigationCapturesMap)
                {
                    var frame = await context.Frames.ReadAfterAsync(after, token);
                    after = frame.SystemTimestamp;
                    var current = context.Execution.Generation;
                    if (!NavigationCapturesMap && NavigationSession.Fresh(frame) && context.Execution.IsObservationCurrent(frame)
                        && worldHud(frame))
                    {
                        var result = reader.Count(frame, current, token).Kibo;
                        token.ThrowIfCancellationRequested();
                        if (current == context.Execution.Generation && !NavigationCapturesMap &&
                            context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame))
                        {
                            if (Counter.Confirm(result, frame, current))
                                onFound(frame);
                        }
                    }
                }
                await context.Execution.DelayAsync(Interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
