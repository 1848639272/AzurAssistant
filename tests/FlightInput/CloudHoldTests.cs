using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AzurAssistant.CloudGame;
using AzurAssistant.Contracts;

namespace NavigationRegression;

public static class CloudHoldTests
{
    private static readonly TimeSpan LongHold = TimeSpan.FromMilliseconds(2150);
    private static readonly TimeSpan PageWatchdog = TimeSpan.FromMilliseconds(1200);

    public static async Task<(int passed, int failed)> RunAsync()
    {
        var cases = new List<(string Name, Func<Task> Run)>
        {
            ("fake page watchdog expires an unrenewed key", PageWatchdogExpiresAsync),
            ("W + Jump renew every held key for more than two seconds", ForwardJumpAsync),
            ("S renews without W and resumes W only after S up", BackpedalAsync),
            ("equal timestamps can renew the same hold", EqualTimestampAsync),
            ("local 800ms watchdog still releases an unobserved hold", LocalWatchdogAsync)
        };
        foreach (var stalled in new[] { true, false })
        {
            var state = stalled ? "minimized stream stall" : "hidden host";
            cases.Add(($"{state} releases W and preserves fault", async () =>
            {
                using var host = new CloudGameHost();
                var input = new CloudGameInput(host);
                using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
                if (stalled) host.MinimizedStreamStalled = true;
                else host.IsHostHidden = true;
                await WaitUntilAsync(() => !host.IsDown("KeyW") && !host.NavigationKeyHeld, TimeSpan.FromMilliseconds(1500));
                AssertReleased(host);
                AssertNoWatchdogRelease(host);
                var error = await CaptureAsync(() => hold.RefreshAsync(host.NewFrame(), CancellationToken.None));
                Check(error.GetType() == (stalled ? typeof(ObservationInvalidatedException) : typeof(InputUnavailableException)),
                    $"Unexpected {state} fault: {error.GetType().Name}");
            }));
        }
        foreach (var backpedal in new[] { false, true })
        {
            foreach (var invalid in new[] { "stale", "viewport", "cancel" })
            {
                var direction = backpedal; var kind = invalid;
                cases.Add(($"{GestureName(direction)} invalid entry {kind} releases W", async () =>
                {
                    using var host = new CloudGameHost(); var input = new CloudGameInput(host);
                    using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
                    using var canceled = new CancellationTokenSource();
                    if (kind == "cancel") canceled.Cancel();
                    var frame = kind == "cancel" ? host.NewFrame() : InvalidFrame(host.NewFrame(), kind);
                    var error = await CaptureAsync(() => RunGestureAsync(hold, frame, direction, (_, _) => Task.FromResult(host.NewFrame()), canceled.Token));
                    Check(error is InputUnavailableException or OperationCanceledException, "Expected invalid entry failure");
                    AssertReleased(host);
                    Check(host.Events.Count(e => e.Type == "keyDown") == 1, "Entry failure must not press supplemental keys or restore W");
                }));
            }
            foreach (var failure in new[] { "cancel", "lifetime cancel", "renew exception" })
            {
                var isBackward = backpedal;
                var mode = failure;
                cases.Add(($"{GestureName(isBackward)} {mode} releases every key without resuming W",
                    () => GestureFailureAsync(isBackward, mode)));
            }
            foreach (var invalid in new[] { "stale", "viewport" })
            {
                var isBackward = backpedal;
                var kind = invalid;
                cases.Add(($"{GestureName(isBackward)} invalid {kind} renewal releases every key",
                    () => InvalidGestureRenewalAsync(isBackward, kind)));
            }
        }
        foreach (var invalid in new[] { "stale", "older", "future", "window", "process", "viewport" })
        {
            var kind = invalid;
            cases.Add(($"Refresh rejects {kind} observation and releases the hold", () => InvalidRefreshAsync(kind)));
        }

        var passed = 0;
        var failed = 0;
        foreach (var test in cases)
        {
            try
            {
                await test.Run();
                passed++;
                Console.WriteLine("PASS CloudHold: " + test.Name);
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine("FAIL CloudHold: " + test.Name + Environment.NewLine + error);
            }
        }
        return (passed, failed);
    }

    private static async Task PageWatchdogExpiresAsync()
    {
        using var host = new CloudGameHost();
        var jump = CloudKeyMap.For(GameKey.Jump);
        await host.ArmKeyWatchdogAsync(jump, PageWatchdog);
        await host.KeyAsync("keyDown", jump);
        await WaitUntilAsync(() => host.WatchdogReleases == 1, TimeSpan.FromMilliseconds(1700));
        var release = host.Events.Single(e => e.Watchdog);
        Check(release.Code == "Space" && release.Type == "keyUp", "Expired watchdog must emit Space keyUp.");
        Check(release.At - host.Events[0].At >= TimeSpan.FromMilliseconds(1180), "Page watchdog fired before its 1200ms deadline.");
        Check(!host.IsDown("Space"), "Expired key remains pressed in the fake page.");
    }

    private static async Task ForwardJumpAsync()
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
        var callbacks = 0;
        await hold.LongPressAsync(host.NewFrame(), GameKey.Jump, LongHold, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            callbacks++;
            Check(host.IsDown("KeyW") && host.IsDown("Space"), "W and Jump must stay down until the long press finishes.");
            Check(host.WatchdogReleases == 0, "A held key expired during fresh-frame renewals.");
            return Task.FromResult(host.NewFrame());
        }, CancellationToken.None);

        Check(callbacks >= 20, "Long press did not request enough fresh observations.");
        Check(host.KeyboardEnables == 1, "The supplemental hold must not refocus the keyboard while W is held.");
        Check(host.IsDown("KeyW") && !host.IsDown("Space"), "Successful Jump must release only Space.");
        AssertRenewed(host, "KeyW");
        AssertRenewed(host, "Space");
        AssertNoWatchdogRelease(host);
        var down = host.Events.Single(e => e.Code == "Space" && e.Type == "keyDown");
        var up = host.Events.Single(e => e.Code == "Space" && e.Type == "keyUp");
        Check(up.At - down.At >= TimeSpan.FromSeconds(2), "Jump hold must actually exceed two seconds.");
        Check(host.Events.Count(e => e.Code == "KeyW" && e.Type == "keyDown") == 1
            && host.Events.All(e => e.Code != "KeyW" || e.Type != "keyUp"), "W was interrupted during W + Jump.");
        hold.Dispose();
        AssertReleased(host);
    }

    private static async Task BackpedalAsync()
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
        var callbacks = 0;
        await hold.BackpedalAsync(host.NewFrame(), LongHold, (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            callbacks++;
            Check(!host.IsDown("KeyW") && host.IsDown("KeyS"), "Backpedaling must hold S without holding W.");
            Check(host.WatchdogReleases == 0, "S expired despite fresh-frame renewals.");
            return Task.FromResult(host.NewFrame());
        }, CancellationToken.None);

        Check(callbacks >= 20, "Backpedal did not request enough fresh observations.");
        Check(host.IsDown("KeyW") && !host.IsDown("KeyS"), "Successful backpedal must resume W and release S.");
        AssertRenewed(host, "KeyS");
        AssertNoWatchdogRelease(host);
        var events = host.Events;
        var sDown = events.Single(e => e.Code == "KeyS" && e.Type == "keyDown");
        var sUp = events.Single(e => e.Code == "KeyS" && e.Type == "keyUp");
        var wDowns = events.Where(e => e.Code == "KeyW" && e.Type == "keyDown").ToArray();
        var wUp = events.Single(e => e.Code == "KeyW" && e.Type == "keyUp");
        Check(sUp.At - sDown.At >= TimeSpan.FromSeconds(2), "S hold must actually exceed two seconds.");
        Check(wDowns.Length == 2 && wUp.Sequence < sDown.Sequence && sUp.Sequence < wDowns[1].Sequence,
            "Expected initial W down, W up, S down, S up, then restored W down.");
        Check(events.All(e => e.Code != "KeyW" || e.Type != "keyDown"
            || e.Sequence < sDown.Sequence || e.Sequence > sUp.Sequence), "W went down while S was active.");
        Check(host.Renewals.Where(r => r.Code == "KeyW").All(r => r.At <= sDown.At || r.At >= sUp.At),
            "Backpedal renewed W instead of the currently held S.");
        hold.Dispose();
        AssertReleased(host);
    }

    private static async Task GestureFailureAsync(bool backpedal, string failure)
    {
        using var host = new CloudGameHost();
        using var actionCancellation = new CancellationTokenSource();
        using var lifetimeCancellation = new CancellationTokenSource();
        var input = new CloudGameInput(host);
        using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, lifetimeCancellation.Token);
        var initialWDowns = host.Events.Count(e => e.Code == "KeyW" && e.Type == "keyDown");
        var injected = new InvalidOperationException("Injected renewal failure");
        var callbacks = 0;
        if (failure == "cancel") actionCancellation.CancelAfter(210);
        if (failure == "lifetime cancel") lifetimeCancellation.CancelAfter(210);
        Task<FrameSnapshot> Renew(FrameSnapshot _, CancellationToken token)
        {
            callbacks++;
            if (failure == "renew exception" && callbacks == 2) return Task.FromException<FrameSnapshot>(injected);
            return Task.FromResult(host.NewFrame());
        }

        var error = await CaptureAsync(() => RunGestureAsync(hold, host.NewFrame(), backpedal, Renew, actionCancellation.Token));
        Check(callbacks > 0, "The gesture must have started and requested a frame before failing.");
        if (failure == "renew exception") Check(ReferenceEquals(error, injected), "The original renewal exception must propagate.");
        else Check(error is OperationCanceledException, "Cancellation must propagate as OperationCanceledException.");
        AssertReleased(host);
        Check(host.Events.Count(e => e.Code == "KeyW" && e.Type == "keyDown") == initialWDowns,
            "Failed gesture pressed W again.");
        Check(host.Events.Any(e => e.Code == (backpedal ? "KeyS" : "Space") && e.Type == "keyDown"),
            "Failure path was not exercised with a supplemental key actually down.");
        AssertNoWatchdogRelease(host);
    }

    private static async Task InvalidGestureRenewalAsync(bool backpedal, string invalid)
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
        var error = await CaptureAsync(() => RunGestureAsync(hold, host.NewFrame(), backpedal,
            (_, _) => Task.FromResult(InvalidFrame(host.NewFrame(), invalid)), CancellationToken.None));
        Check(error is InputUnavailableException, "Invalid renewal must report an input availability failure.");
        AssertReleased(host);
        Check(host.Events.Count(e => e.Code == "KeyW" && e.Type == "keyDown") == 1,
            "Invalid renewal must not restore W.");
    }

    private static async Task InvalidRefreshAsync(string invalid)
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        var initial = host.NewFrame();
        using var hold = await input.BeginKeyHoldAsync(initial, GameKey.Forward, CancellationToken.None);
        var error = await CaptureAsync(() => hold.RefreshAsync(InvalidFrame(initial, invalid), CancellationToken.None));
        Check(error is InvalidOperationException, "Invalid observation was accepted or returned an unrelated exception.");
        AssertReleased(host);
        Check(host.Events.Count(e => e.Code == "KeyW" && e.Type == "keyDown") == 1,
            "Invalid observation caused W to be pressed again.");
        AssertNoWatchdogRelease(host);
    }

    private static FrameSnapshot InvalidFrame(FrameSnapshot frame, string invalid) => invalid switch
    {
        "stale" => frame with { SystemTimestamp = Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(700) },
        "older" => frame with { SystemTimestamp = frame.SystemTimestamp - TimeSpan.FromMilliseconds(1) },
        "future" => frame with { SystemTimestamp = Stopwatch.GetElapsedTime(0) + TimeSpan.FromSeconds(1) },
        "window" => frame with { WindowHandle = frame.WindowHandle + 1 },
        "process" => frame with { ProcessId = frame.ProcessId + 1 },
        "viewport" => frame with { ViewportVersion = frame.ViewportVersion + 1 },
        _ => throw new ArgumentOutOfRangeException(nameof(invalid))
    };

    private static async Task EqualTimestampAsync()
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        var initial = host.NewFrame();
        using var hold = await input.BeginKeyHoldAsync(initial, GameKey.Forward, CancellationToken.None);
        await hold.RefreshAsync(initial, CancellationToken.None);
        var newer = host.NewFrame();
        await hold.RefreshAsync(newer, CancellationToken.None);
        await hold.RefreshAsync(newer with { Id = newer.Id + 1 }, CancellationToken.None);
        Check(host.IsDown("KeyW"), "Equal timestamps invalidated a valid active hold.");
        Check(host.Renewals.Count(r => r.Code == "KeyW") == 4, "Each equal-timestamp Refresh must renew the page watchdog.");
        AssertNoWatchdogRelease(host);
        hold.Dispose();
        AssertReleased(host);
    }

    private static async Task LocalWatchdogAsync()
    {
        using var host = new CloudGameHost();
        var input = new CloudGameInput(host);
        using var hold = await input.BeginKeyHoldAsync(host.NewFrame(), GameKey.Forward, CancellationToken.None);
        await WaitUntilAsync(() => !host.IsDown("KeyW"), TimeSpan.FromMilliseconds(1500));
        AssertReleased(host);
        Check(hold.CloudWatchdogReleased, "The local stale-frame timeout must remain observable on the hold.");
        AssertNoWatchdogRelease(host);
        var error = await CaptureAsync(() => hold.RefreshAsync(host.NewFrame(), CancellationToken.None));
        Check(error is MovementFrameTimeoutException, "A timed-out hold must not be revived by a fresh frame.");
        Check(host.Events.Count(e => e.Type == "keyDown") == 1, "Refreshing a timed-out hold pressed W again.");
    }

    private static Task RunGestureAsync(IContinuousKeyHold hold, FrameSnapshot frame, bool backpedal,
        Func<FrameSnapshot, CancellationToken, Task<FrameSnapshot>> renew, CancellationToken token) => backpedal
        ? hold.BackpedalAsync(frame, LongHold, renew, token)
        : hold.LongPressAsync(frame, GameKey.Jump, LongHold, renew, token);

    private static string GestureName(bool backpedal) => backpedal ? "Backpedal" : "LongPress";
    private static void AssertRenewed(CloudGameHost host, string code)
    {
        var renewals = host.Renewals.Where(r => r.Code == code).ToArray();
        Check(renewals.Length >= 20, code + " watchdog was not repeatedly renewed.");
        Check(renewals.All(r => r.Timeout == PageWatchdog), code + " must use the actual 1200ms page watchdog.");
    }

    private static void AssertNoWatchdogRelease(CloudGameHost host) =>
        Check(host.WatchdogReleases == 0 && host.Events.All(e => !e.Watchdog), "A page watchdog released a held key.");

    private static void AssertReleased(CloudGameHost host)
    {
        Check(host.HeldCodes.Length == 0, "Keys still held before disposal: " + string.Join(", ", host.HeldCodes));
        Check(!host.NavigationKeyHeld, "NavigationKeyHeld was not cleared on release.");
    }

    private static async Task<Exception> CaptureAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { return error; }
        throw new InvalidOperationException("Expected operation to fail, but it completed successfully.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) >= timeout) throw new TimeoutException("Timed out waiting for key release.");
            await Task.Delay(10);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
