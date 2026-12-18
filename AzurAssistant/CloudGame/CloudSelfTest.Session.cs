using System.Diagnostics;
using System.Text.Json;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>
/// Game-session self-test checks (offline): drag timing, the stream-size switch and a task stopping on a disconnect.
/// </summary>
internal sealed partial class CloudSelfTest
{
    /// <summary>All self-test events of one kind that arrive within <paramref name="window"/>.</summary>
    private async Task<List<JsonElement>> CollectAsync(TimeSpan window, CancellationToken token, params string[] kinds)
    {
        var list = new List<JsonElement>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(window);
        try
        {
            while (true)
            {
                var e = await _events.Reader.ReadAsync(deadline.Token);
                if (e.TryGetProperty("ev", out var ev) && kinds.Contains(ev.GetString())) list.Add(e);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return list;
    }
    /// <summary>The cloud drag holds still before releasing (list inertia) and ends on the target point.</summary>
    private async Task<string> DragAsync(CloudFrameSource source, CloudGameInput input, CancellationToken token)
    {
        var frame = await source.ReadAsync(token);
        Drain();
        await input.DragAsync(frame, new ClientPoint(400, 500), new ClientPoint(1400, 500), token);
        var events = await CollectAsync(TimeSpan.FromSeconds(1), token, "down", "move", "up");
        static double N(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
        var down = events.FirstOrDefault(e => e.GetProperty("ev").GetString() == "down");
        var up = events.FirstOrDefault(e => e.GetProperty("ev").GetString() == "up");
        var moves = events.Where(e => e.GetProperty("ev").GetString() == "move" && N(e, "buttons") == 1).ToList();
        if (down.ValueKind == JsonValueKind.Undefined || up.ValueKind == JsonValueKind.Undefined || moves.Count == 0)
            return $"拖动 FAIL（按下 {(down.ValueKind == JsonValueKind.Undefined ? "未收到" : "收到")}，按住移动 {moves.Count} 次，松开 {(up.ValueKind == JsonValueKind.Undefined ? "未收到" : "收到")}）";
        var last = moves[^1];
        var hold = N(up, "t") - N(last, "t");
        var tolerance = Math.Max(1.5, 1 / host.InputScale + 0.5);
        var endError = Math.Abs(N(last, "x") - 1400.5);
        var ok = hold >= 300 && endError <= tolerance;
        return $"拖动 {(ok ? "PASS" : "FAIL")}（按住移动 {moves.Count} 次，用时 {N(up, "t") - N(down, "t"):0} ms，松开前停顿 {hold:0} ms（要求 ≥ 300），终点误差 {endError:0.#}px）";
    }

    /// <summary>At task start frames wait for the 1920×1080 stream, and its size change is not a different game window.</summary>
    internal async Task<string> StreamSwitchAsync(CancellationToken token)
    {
        try
        {
            var source = new CloudFrameSource(host);
            var before = await source.ReadAsync(token);
            await host.PostToPageAsync(new { type = "selftest-stream", w = 1280, h = 720, ms = 1500 });
            await WaitUntilAsync(() => host.Viewport?.Width == 1280, TimeSpan.FromSeconds(3), "模拟码流变小", token);
            var watch = Stopwatch.StartNew();
            var first = await source.ReadAsync(token);
            var waited = watch.Elapsed;
            var firstSize = host.LastCaptureSize;
            var waitOk = firstSize is (1920, 1080);
            var identityOk = before.SameClientSurface(first);

            // After the wait, a small stream can still be previewed but must not allow input.
            await host.PostToPageAsync(new { type = "selftest-stream", w = 1280, h = 720, ms = 0 });
            await WaitUntilAsync(() => host.Viewport?.Width == 1280, TimeSpan.FromSeconds(3), "模拟码流保持变小", token);
            watch.Restart();
            var low = await new CloudFrameSource(host).ReadAsync(token);
            var lowWait = watch.Elapsed;
            var lowOk = host.LastCaptureSize is (1280, 720) && before.SameClientSurface(low) && lowWait >= TimeSpan.FromSeconds(4);
            var ok = waitOk && identityOk && lowOk && !host.Network.IsFrameUsable(low);
            return $"码流切换 {(ok ? "PASS" : "FAIL")}（变小 1.5 秒：等了 {waited.TotalSeconds:0.0} 秒拿到 {firstSize?.Width}×{firstSize?.Height}；" +
                $"一直变小：{lowWait.TotalSeconds:0.0} 秒后仅显示放大预览；画面身份{(identityOk && lowOk ? "保持不变" : "发生变化")}）";
        }
        catch (TimeoutException ex) { return $"码流切换 FAIL（{ex.Message}）"; }
        finally
        {
            await host.PostToPageAsync(new { type = "selftest-stream", w = 1920, h = 1080, ms = 0 });
            try { await WaitUntilAsync(() => host.Viewport?.Width == 1920, TimeSpan.FromSeconds(3), "恢复码流", token); }
            catch (TimeoutException) { }
        }
    }

    // Disconnect stops a running task

    private async Task<string> StopsOnFatalAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await new CloudFrameSource(host).ReadAsync(token);
            return "；掉线后取画面 FAIL（仍然返回了画面）";
        }
        catch (InvalidOperationException) { return $"；掉线后任务取画面立即停止 PASS（{watch.ElapsedMilliseconds} ms）"; }
        catch (TimeoutException) { return "；掉线后取画面 FAIL（超时而不是立即停止）"; }
    }
}
