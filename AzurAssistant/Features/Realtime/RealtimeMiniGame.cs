using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Realtime;

/// <summary>Execution priority tier for realtime minigame coordinators.</summary>
public enum MiniGamePriority
{
    /// <summary>Frame-critical minigames (e.g. rhythm) checked before normal realtime observation.</summary>
    High = 0,
    /// <summary>Relaxed minigames (e.g. link game) probed only on Unknown pages and throttled while idle.</summary>
    Low = 1
}

/// <summary>
/// Pluggable minigame coordinator hosted by <see cref="RealtimeTask"/>.
/// New minigames implement this contract and register in FeatureCatalog without modifying the realtime loop.
/// </summary>
public interface IRealtimeMiniGame : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    MiniGamePriority Priority { get; }
    TimeSpan IdleProbeInterval { get; }
    bool IsActive { get; }
    /// <summary>When true and <see cref="IsActive"/> is true, requests full-speed expedited frames without PollInterval sleep.</summary>
    bool WantsExpeditedFrames => false;
    Task<bool> TryHandleAsync(FrameSnapshot frame, TaskContext context, CancellationToken token);
    /// <summary>Called when the outer realtime recognizer confirms a standard non-minigame page (World/Dialogue/Map).</summary>
    void NotifyExternalPage() { }
    void Invalidate();
}

/// <summary>Schedules active and idle realtime minigames by priority and probe throttling.</summary>
public sealed class RealtimeMiniGameHub : IDisposable
{
    private readonly IRealtimeMiniGame[] _games;
    private readonly TimeSpan[] _lastIdleProbeAt;

    public RealtimeMiniGameHub(IEnumerable<IRealtimeMiniGame> games)
    {
        _games = games.OrderBy(game => game.Priority).ToArray();
        _lastIdleProbeAt = new TimeSpan[_games.Length];
        Array.Fill(_lastIdleProbeAt, TimeSpan.MinValue);
    }

    public bool HasGames => _games.Length > 0;
    public bool WantsExpeditedFrames => _games.Any(game => game.IsActive && game.WantsExpeditedFrames);

    public string DescribeEnabled() => string.Join("，", _games.Select(game => $"自动小游戏-{game.DisplayName}"));

    /// <summary>
    /// Runs any currently active minigame first, then high-priority idle minigames (such as rhythm).
    /// Returns true if a minigame claimed this frame.
    /// </summary>
    public async Task<bool> HandlePriorityAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        for (var i = 0; i < _games.Length; i++)
        {
            if (!_games[i].IsActive) continue;
            if (await _games[i].TryHandleAsync(frame, context, token)) return true;
            _lastIdleProbeAt[i] = frame.SystemTimestamp;
        }

        for (var i = 0; i < _games.Length; i++)
        {
            var game = _games[i];
            if (game.Priority != MiniGamePriority.High || game.IsActive) continue;
            if (!IsProbeDue(i, game.IdleProbeInterval, frame.SystemTimestamp)) continue;
            _lastIdleProbeAt[i] = frame.SystemTimestamp;
            if (await game.TryHandleAsync(frame, context, token)) return true;
        }

        return false;
    }

    /// <summary>
    /// Probes low-priority idle minigames only when the frame did not match any standard realtime page.
    /// </summary>
    public async Task<bool> HandleIdleLowPriorityAsync(FrameSnapshot frame, TaskContext context, CancellationToken token)
    {
        for (var i = 0; i < _games.Length; i++)
        {
            var game = _games[i];
            if (game.Priority != MiniGamePriority.Low || game.IsActive) continue;
            if (!IsProbeDue(i, game.IdleProbeInterval, frame.SystemTimestamp)) continue;
            _lastIdleProbeAt[i] = frame.SystemTimestamp;
            if (await game.TryHandleAsync(frame, context, token)) return true;
        }

        return false;
    }

    public void NotifyExternalPage()
    {
        foreach (var game in _games) game.NotifyExternalPage();
    }

    public void Invalidate()
    {
        Array.Fill(_lastIdleProbeAt, TimeSpan.MinValue);
        foreach (var game in _games) game.Invalidate();
    }

    public void Dispose()
    {
        foreach (var game in _games) game.Dispose();
    }

    private bool IsProbeDue(int index, TimeSpan interval, TimeSpan timestamp)
    {
        if (interval <= TimeSpan.Zero) return true;
        var last = _lastIdleProbeAt[index];
        return last == TimeSpan.MinValue || timestamp - last >= interval;
    }
}
