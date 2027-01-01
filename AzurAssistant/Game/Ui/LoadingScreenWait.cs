using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Ui;

/// <summary>Tracks a single local transition on its task's active clock, including viewport recovery.</summary>
internal sealed class LoadingScreenWait(TaskExecution execution, TimeSpan originalBudget)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _start = execution.Elapsed;
    private FrameSnapshot? _previous;
    private int _generation;
    private TimeSpan? _world;

    internal TimeSpan Elapsed => execution.Elapsed - _start;
    private bool _extended;
    internal TimeSpan Budget => _extended ? Limit : originalBudget;
    internal TimeSpan Remaining
    {
        get
        {
            var left = Budget - Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    // A deadline timer can be queued behind recognition. Reject a late observation even in that gap.
    internal void CheckDeadline()
    {
        if (Elapsed >= Budget) throw new OperationCanceledException("已达到本次加载的有效等待时限。");
    }

    private int? _loadingGeneration;
    internal void ResetEvidence()
    {
        _previous = null;
        _loadingGeneration = null;
    }

    internal IDisposable? BeginNextRead()
    {
        var generation = _loadingGeneration;
        _loadingGeneration = null;
        return generation == execution.Generation && Remaining > Window
            ? execution.ObserveAtInterval?.Invoke(450) : null;
    }
    internal void SawWorld() => _world ??= Elapsed;
    internal string Timing => $"大世界{(_world is { } world ? $"{world.TotalSeconds:F1}秒" : "未确认")}，实际等待{Elapsed.TotalSeconds:F1}秒";

    // Only call on fresh unknown observations. A decision grants observation time, never input or success.
    internal void Observe(FrameSnapshot frame, TaskExecutionDeadline deadline, Action<string> log, string stage)
    {
        var elapsed = Elapsed;
        if (execution.ObserveAtInterval != null && Remaining > Window && execution.IsObservationCurrent(frame) && IsLoading(frame))
            _loadingGeneration = execution.Generation;
        if (Budget >= Limit || elapsed < Budget - Window || elapsed >= Budget)
            return;
        var generation = execution.Generation;
        if (!execution.IsObservationCurrent(frame) || !IsLoading(frame))
        {
            ResetEvidence();
            return;
        }
        var previous = _previous;
        if (previous is not null && (previous.Id >= frame.Id || previous.SystemTimestamp >= frame.SystemTimestamp))
        {
            ResetEvidence();
            return;
        }
        _previous = frame;
        var matches = previous is not null && _generation == generation && previous.SameViewport(frame)
            && frame.SystemTimestamp - previous.SystemTimestamp <= TimeSpan.FromSeconds(2);
        _generation = generation;
        if (!matches) return;
        ResetEvidence();
        deadline.Token.ThrowIfCancellationRequested();
        elapsed = Elapsed;
        if (elapsed >= Budget || generation != execution.Generation || !execution.IsObservationCurrent(frame)) return;
        deadline.CancelAfter(Limit - elapsed);
        _extended = true;
        log($"{stage}已等待{elapsed.TotalSeconds:F1}秒，连续两帧确认加载装饰和提示区，原时限{originalBudget.TotalSeconds:0.#}秒，仅观察至总计{Limit.TotalSeconds:0}秒");
    }

    internal static bool IsLoading(FrameSnapshot frame)
    {
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Pixels.Length != 1920 * 1080 * 4) return false;
        int Green(int x, int y) => frame.Pixels.Span[(y * 1920 + x) * 4 + 1];
        var background = Green(518, 936);
        if (background is > 50 and < 208) return false;
        var polarity = background < 128 ? 1 : -1;

        // Both variants have a plain footer, thin rules aligned on both sides, a central emblem and a line of tips.
        var uniform = 0;
        for (var y = 818; y <= 868; y += 10)
            for (var x = 180; x < 1740; x += 20)
                if (Math.Abs(Green(x, y) - background) <= 24) uniform++;
        if (uniform < 440) return false;

        int Line(int x, int y)
        {
            var count = 0;
            for (var i = x; i < x + 484; i += 2)
                if (polarity * (2 * Green(i, y) - Green(i, y - 5) - Green(i, y + 5)) >= 45) count++;
            return count;
        }

        int Foreground(int x, int y, int width, int height)
        {
            var count = 0;
            for (var j = y; j < y + height; j++)
                for (var i = x; i < x + width; i++)
                    if (polarity * (Green(i, j) - background) >= 30) count++;
            return count;
        }

        for (var y = 945; y <= 953; y++)
        {
            if (Line(316, y) < 170 || Line(1120, y) < 170) continue;
            return Foreground(889, 889, 71, 82) is >= 600 and <= 3200
                && Foreground(960, 889, 71, 82) is >= 600 and <= 3200
                && Foreground(460, 1006, 1000, 51) is >= 350 and <= 14500;
        }
        return false;
    }
}
