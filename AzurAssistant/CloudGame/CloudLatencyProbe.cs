using System.Diagnostics;

namespace AzurAssistant.CloudGame;

/// <summary>Measures the time from a key going down to the picture changing. The probe captures the picture centre just
/// before upstream's Space press and then as fast as it can for 1.5 s; the median of the last five measurements, clamped,
/// is the wait added after short steps and turns. It runs in the background and never blocks the task.</summary>
internal sealed class CloudLatencyProbe(CloudGameHost host)
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    public static readonly TimeSpan DefaultSettle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MinimumSettle = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan MaximumSettle = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1500);
    private readonly object _gate = new();
    private readonly List<double> _recent = [];
    private bool _running;

    /// <summary>The picture centre sampled twice before the key: the second sample's difference is the idle noise.</summary>
    internal sealed record Baseline(byte[] Gray, double Noise);

    /// <summary>The extra wait after a short step or a turn: the recent median latency, clamped; the default until measured.</summary>
    public TimeSpan Settle
    {
        get
        {
            lock (_gate)
            {
                if (_recent.Count == 0) return DefaultSettle;
                var ordered = _recent.Order().ToArray();
                var median = ordered[ordered.Length / 2];
                return TimeSpan.FromMilliseconds(Math.Clamp(median, MinimumSettle.TotalMilliseconds, MaximumSettle.TotalMilliseconds));
            }
        }
    }

    /// <summary>Most recent measurements (ms), oldest first.</summary>
    public double[] Recent { get { lock (_gate) return [.. _recent]; } }

    /// <summary>Two quick captures of the centre before the key. Null when a measurement is running or capture fails.</summary>
    public async Task<Baseline?> CaptureBaselineAsync(CancellationToken token)
    {
        lock (_gate) { if (_running) return null; _running = true; }
        try
        {
            var first = Sample(await host.CaptureAsync(token));
            var second = Sample(await host.CaptureAsync(token));
            if (first is null || second is null || first.Length != second.Length) { Finish(); return null; }
            return new Baseline(second, Difference(first, second));
        }
        catch (Exception ex) when (ex is TimeoutException or CloudCaptureException or InvalidOperationException or OperationCanceledException)
        {
            Finish();
            return null;
        }
    }

    public void Start(Baseline baseline, TimeSpan keyDownAt, string what) => _ = Task.Run(() => MeasureAsync(baseline, keyDownAt, what));

    /// <summary>Releases a baseline that will not be measured (the key was not sent).</summary>
    public void Cancel() => Finish();

    private void Finish() { lock (_gate) _running = false; }

    private async Task MeasureAsync(Baseline baseline, TimeSpan keyDownAt, string what)
    {
        try
        {
            var threshold = Math.Max(2.5, baseline.Noise * 2.5 + 1);
            var captures = 0;
            var largest = 0d;
            while (Now - keyDownAt < Window && host.IsStreaming)
            {
                var requested = Now;
                byte[]? gray;
                try { gray = Sample(await host.CaptureAsync(CancellationToken.None)); }
                catch (Exception ex) when (ex is TimeoutException or CloudCaptureException or InvalidOperationException) { break; }
                captures++;
                // A stream size change in between makes the samples incomparable; skip such captures.
                if (gray is null || gray.Length != baseline.Gray.Length) continue;
                var difference = Difference(baseline.Gray, gray);
                largest = Math.Max(largest, difference);
                if (difference < threshold) continue;
                var latency = (requested - keyDownAt).TotalMilliseconds;
                lock (_gate)
                {
                    _recent.Add(latency);
                    if (_recent.Count > 5) _recent.RemoveAt(0);
                }
                host.Log($"输入到画面延迟（{what}）：{latency:0} 毫秒（画面变化 {difference:0.0}，静止噪声 {baseline.Noise:0.0}，截图 {captures} 张）；" +
                    $"最近 {Recent.Length} 次中位 → 短步和转向后多等 {Settle.TotalMilliseconds:0} 毫秒");
                return;
            }
            host.Log($"输入到画面延迟（{what}）：1.5 秒内没有测到明显变化（最大变化 {largest:0.0}，门槛 {threshold:0.0}，截图 {captures} 张），" +
                $"继续使用 {Settle.TotalMilliseconds:0} 毫秒");
        }
        finally { Finish(); }
    }

    /// <summary>Grey values of the central half of the picture, every 6th pixel; null for an empty capture.</summary>
    private static byte[]? Sample(CloudCapture capture)
    {
        int w = capture.Width, h = capture.Height;
        if (w < 64 || h < 64 || capture.Pixels.Length < w * h * 4) return null;
        var list = new List<byte>(w * h / 144);
        for (var y = h / 4; y < h * 3 / 4; y += 6)
            for (var x = w / 4; x < w * 3 / 4; x += 6)
            {
                var i = (y * w + x) * 4;
                list.Add((byte)((capture.Pixels[i] + capture.Pixels[i + 1] + capture.Pixels[i + 2]) / 3));
            }
        return [.. list];
    }

    private static double Difference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return double.PositiveInfinity;
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }
}
