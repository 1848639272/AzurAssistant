#if !UPSTREAM
using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

/// <summary>
/// NavigationSession.SetMovementModeAsync with stand-in frames and a scripted walk/run toast: without a retry delay a
/// missed toast still stops; with one, Ctrl is pressed once more and the mode switched again if needed.
/// </summary>
static class OfflineMovementRetry
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    private sealed class Game
    {
        public MovementMode Mode = MovementMode.Walk;
        public int Presses;
        public TimeSpan LastPress = TimeSpan.MinValue / 2;
        public HashSet<int> MissedToasts = [];
    }

    private sealed class Frames : IFrameFeed
    {
        private long _id;
        public async Task<FrameSnapshot> ReadAfterAsync(TimeSpan timestamp, CancellationToken token)
        {
            await Task.Delay(30, token);
            var now = Now;
            return new FrameSnapshot(Interlocked.Increment(ref _id), now, DateTimeOffset.Now, 1920, 1080, 1, 1, ReadOnlyMemory<byte>.Empty);
        }
    }

    private sealed class Keys(Game game) : IGameInput
    {
        public Task ActivateAsync(CancellationToken token) => Task.CompletedTask;
        public Task ClickAsync(FrameSnapshot observation, ClientPoint point, CancellationToken token) => Task.CompletedTask;
        public void ReleaseAll() { }
        public Task PressKeyAsync(FrameSnapshot observation, GameKey key, CancellationToken token)
        {
            if (key != GameKey.MovementMode) return Task.CompletedTask;
            game.Presses++;
            game.Mode = game.Mode == MovementMode.Walk ? MovementMode.Run : MovementMode.Walk;
            game.LastPress = Now;
            return Task.CompletedTask;
        }
    }

    /// <summary>World with a position; the toast shows for 1.5 s after a Ctrl press unless that press is in MissedToasts.</summary>
    private sealed class Reader(Game game, TimeSpan? retryDelay) : INavigationRecognizer
    {
        public NavigationLayout Layout => throw new NotSupportedException();
        public Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) =>
            Task.FromResult(new NavigationObservation(frame, NavigationPage.World, new MapPosition("200000", 0, "v1", 100, 100)));
        public Task<MovementMode> ReadMovementModeAsync(FrameSnapshot frame, CancellationToken token)
        {
            var since = frame.SystemTimestamp - game.LastPress;
            var shown = since >= TimeSpan.Zero && since < TimeSpan.FromSeconds(1.5) && !game.MissedToasts.Contains(game.Presses);
            return Task.FromResult(shown ? game.Mode : MovementMode.Unknown);
        }
        public TimeSpan? MovementToggleRetryDelay => retryDelay;
    }

    private static async Task<(Game Game, string? Error, List<string> Logs)> RunAsync(TimeSpan? retryDelay, MovementMode desired, params int[] missed)
    {
        var game = new Game();
        foreach (var press in missed) game.MissedToasts.Add(press);
        var logs = new List<string>();
        using var execution = new TaskPauseController();
        var context = new TaskContext(new Frames(), new Keys(game), message => { lock (logs) logs.Add(message); Console.WriteLine("    " + message); },
            null, execution).ForTask("切换移动状态");
        var session = new NavigationSession(context, new Reader(game, retryDelay));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await session.SetMovementModeAsync(desired, limit.Token); return (game, null, logs); }
        catch (NavigationException ex) { return (game, ex.Message, logs); }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var retry = TimeSpan.FromSeconds(1);

        Console.WriteLine("== Ctrl 走 / 跑提示读不出：本地模式照旧停止；云模式等一会儿再按一次 Ctrl");
        var upstream = await RunAsync(null, MovementMode.Run, 1);
        check(upstream.Error?.Contains("Ctrl后未确认", StringComparison.Ordinal) == true && upstream.Game.Presses == 1,
            $"本地模式（不重试）：第 1 次提示读不出就停止，按 Ctrl {upstream.Game.Presses} 次（{upstream.Error ?? "没有停止"}）");

        var cloud = await RunAsync(retry, MovementMode.Run, 1);
        check(cloud.Error is null && cloud.Game.Mode == MovementMode.Run && cloud.Game.Presses == 3,
            $"云模式：第 1 次提示读不出 → 等待后再按（读到「步行」）→ 再按一次到「奔跑」，最终 {cloud.Game.Mode}，按 Ctrl {cloud.Game.Presses} 次（{cloud.Error ?? "成功"}）");
        lock (cloud.Logs) check(cloud.Logs.Count(l => l.Contains("再按一次 Ctrl", StringComparison.Ordinal)) == 1, "日志写一次「等待后再按一次 Ctrl」");

        var both = await RunAsync(retry, MovementMode.Run, 1, 2);
        check(both.Error?.Contains("Ctrl后未确认", StringComparison.Ordinal) == true && both.Game.Presses == 2,
            $"云模式：重试那次也读不出就停止（只重试一次），按 Ctrl {both.Game.Presses} 次（{both.Error ?? "没有停止"}）");

        var normal = await RunAsync(retry, MovementMode.Run);
        check(normal.Error is null && normal.Game.Mode == MovementMode.Run && normal.Game.Presses == 1, $"云模式：提示正常时只按 1 次（按了 {normal.Game.Presses} 次）");
    }
}
#endif
