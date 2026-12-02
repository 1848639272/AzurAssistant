#if !UPSTREAM
using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

/// <summary>
/// NavigationSession.SetMovementModeAsync (upstream rc5) with stand-in frames and a scripted walk/run toast: a missed
/// toast makes it stop and re-check the mode on a fresh stationary frame, then switch again only if still needed.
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
        /// <summary>The stationary re-check frame (one the recognizer just located on) shows the current mode.</summary>
        public bool ReadOnRecheck;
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
    private sealed class Reader(Game game) : INavigationRecognizer
    {
        private long _located = -1;
        public NavigationLayout Layout => throw new NotSupportedException();
        public Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
        {
            Interlocked.Exchange(ref _located, frame.Id);
            return Task.FromResult(new NavigationObservation(frame, NavigationPage.World, new MapPosition("200000", 0, "v1", 100, 100)));
        }
        public Task<MovementMode> ReadMovementModeAsync(FrameSnapshot frame, CancellationToken token)
        {
            if (game.ReadOnRecheck && game.Presses > 0 && frame.Id == Interlocked.Read(ref _located)) return Task.FromResult(game.Mode);
            var since = frame.SystemTimestamp - game.LastPress;
            var shown = since >= TimeSpan.Zero && since < TimeSpan.FromSeconds(1.5) && !game.MissedToasts.Contains(game.Presses);
            return Task.FromResult(shown ? game.Mode : MovementMode.Unknown);
        }
    }

    private static async Task<(Game Game, string? Error, List<string> Logs)> RunAsync(bool readOnRecheck, MovementMode desired, params int[] missed)
    {
        var game = new Game { ReadOnRecheck = readOnRecheck };
        foreach (var press in missed) game.MissedToasts.Add(press);
        var logs = new List<string>();
        using var execution = new TaskPauseController();
        var context = new TaskContext(new Frames(), new Keys(game), message => { lock (logs) logs.Add(message); Console.WriteLine("    " + message); },
            null, execution).ForTask("切换移动状态");
        var session = new NavigationSession(context, new Reader(game));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await session.SetMovementModeAsync(desired, limit.Token); return (game, null, logs); }
        catch (NavigationException ex) { return (game, ex.Message, logs); }
    }

    private static int Rechecks((Game, string?, List<string> Logs) run)
    {
        lock (run.Logs) return run.Logs.Count(l => l.Contains("停步重新定位并核对移动状态", StringComparison.Ordinal));
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("== Ctrl 走 / 跑提示读不出：作者 rc5 先停步核对，再决定要不要再按（本地、云模式相同）");
        var normal = await RunAsync(false, MovementMode.Run);
        check(normal.Error is null && normal.Game.Mode == MovementMode.Run && normal.Game.Presses == 1 && Rechecks(normal) == 0,
            $"提示正常：只按 1 次，不核对（按了 {normal.Game.Presses} 次，{normal.Error ?? "成功"}）");

        var found = await RunAsync(true, MovementMode.Run, 1);
        check(found.Error is null && found.Game.Mode == MovementMode.Run && found.Game.Presses == 1 && Rechecks(found) == 1,
            $"第 1 次提示读不出 → 停步核对读到「奔跑」→ 不再按，最终 {found.Game.Mode}，按 Ctrl {found.Game.Presses} 次（{found.Error ?? "成功"}）");

        var again = await RunAsync(false, MovementMode.Run, 1);
        check(again.Error is null && again.Game.Mode == MovementMode.Run && again.Game.Presses == 3 && Rechecks(again) == 1,
            $"第 1 次提示读不出、核对也读不出 → 再按（读到「步行」）→ 再按一次到「奔跑」，最终 {again.Game.Mode}，按 Ctrl {again.Game.Presses} 次（{again.Error ?? "成功"}）");

        var both = await RunAsync(false, MovementMode.Run, 1, 2);
        check(both.Error?.Contains("再次切换后仍未读到移动状态", StringComparison.Ordinal) == true && both.Game.Presses == 2 && Rechecks(both) == 1,
            $"核对后再按的那次也读不出就停步（只核对一次），按 Ctrl {both.Game.Presses} 次（{both.Error ?? "没有停止"}）");
    }
}
#endif
