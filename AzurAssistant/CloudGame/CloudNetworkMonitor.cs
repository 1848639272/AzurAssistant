using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AzurAssistant.Contracts;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace AzurAssistant.CloudGame;

internal enum CloudNetworkTier { Unknown, Good, Fluctuating, Severe }

internal enum CloudPauseKind { None, Switching, Resolution, Network, Blur, Capture, Frozen, Minimized, Render, Disconnected }

internal sealed record CloudNetworkVerdict(CloudNetworkTier Tier, CloudPauseKind Pause, string Reasons)
{
    public static readonly CloudNetworkVerdict Unknown = new(CloudNetworkTier.Unknown, CloudPauseKind.None, "");
    public static string PauseName(CloudPauseKind kind) => kind switch
    {
        CloudPauseKind.Switching => "码流切换中",
        CloudPauseKind.Resolution => "分辨率或画面比例异常",
        CloudPauseKind.Network => "网络异常",
        CloudPauseKind.Blur => "画面模糊",
        CloudPauseKind.Capture => "取帧失败",
        CloudPauseKind.Frozen => "网页帧率过低",
        CloudPauseKind.Minimized => "最小化后画面停止刷新",
        CloudPauseKind.Render => "画面停止刷新",
        CloudPauseKind.Disconnected => "串流已断开",
        _ => "正常"
    };

    public string TierName => Tier switch
    {
        CloudNetworkTier.Good => "良好", CloudNetworkTier.Fluctuating => "一般", CloudNetworkTier.Severe => "很差", _ => "未知"
    };
}

/// <summary>The network thresholds in one place; the blur values were calibrated with OfflineReplay network-blur.</summary>
internal sealed record CloudNetworkThresholds
{
    public double FluctuatingLatencyMs { get; init; } = 100;
    public TimeSpan FluctuatingLatencyFor { get; init; } = TimeSpan.FromSeconds(3);
    public double SevereLatencyMs { get; init; } = 500;
    public TimeSpan SevereLatencyFor { get; init; } = TimeSpan.FromSeconds(5);
    public double FluctuatingLossPercent { get; init; } = 2;
    public double SevereLossPercent { get; init; } = 15;
    public TimeSpan SevereLossFor { get; init; } = TimeSpan.FromSeconds(5);
    public double FluctuatingFpsRatio { get; init; } = 0.7;
    public double StalledFps { get; init; } = 3;
    public TimeSpan StalledFpsFor { get; init; } = TimeSpan.FromSeconds(2);
    public double LowBandwidthRatio { get; init; } = 0.35;
    public TimeSpan LowBandwidthFor { get; init; } = TimeSpan.FromSeconds(5);
    public double NoticeBlur { get; init; } = 0.37;
    public double SevereBlur { get; init; } = 0.42;
    /// <summary>Below 超清 the whole picture is softer: severe only this far above the session's own sharp baseline.</summary>
    public double RelativeBlurMargin { get; init; } = 0.10;
    public TimeSpan SevereBlurFor { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan CaptureFailureFor { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>A smaller stream this soon after the 1080p lock is the normal switch, not the network.</summary>
    public TimeSpan LockSwitchGrace { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>A fluctuating verdict stays this long after its last cause (no flapping in the log and the status line).</summary>
    public TimeSpan FluctuatingHold { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>The page line is considered gone after this long without a report.</summary>
    public TimeSpan PageDataStale { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan ExtraSettleLimit { get; init; } = TimeSpan.FromMilliseconds(600);

    // Pause gate (CloudNetworkGuard)
    public TimeSpan RecoverAfter { get; init; } = TimeSpan.FromSeconds(3);
    public int RecoverFrames { get; init; } = 2;
    public TimeSpan NotifyPauseAfter { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan DisconnectAfter { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan RenderStallLimit { get; init; } = TimeSpan.FromMinutes(10);

    public static CloudNetworkThresholds Default { get; } = new();
}

/// <summary>
/// What the assistant knows about the stream quality right now, from the page's network line and each frame's size and
/// sharpness. Thread-safe: the page reports on the UI thread, frames arrive on the capture thread.
/// </summary>
internal sealed partial class CloudNetworkMonitor
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    private readonly CloudGameHost _host;
    private readonly object _gate = new();
    private CloudNetworkThresholds _thresholds = CloudNetworkThresholds.Default;
    private CloudPageNetwork? _page;
    private TimeSpan _pageAt = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private CloudPageMenu? _menu;
    private TimeSpan _menuAt;
    private readonly Queue<(TimeSpan At, double Value)> _latencies = new(), _bandwidths = new(), _fpsSamples = new();
    private readonly Queue<(TimeSpan At, double Value)> _sharpBlur = new();
    // Frame numbers restart per source. Metadata-only copies retain the same owned pixel buffer.
    private readonly ConditionalWeakTable<byte[], FrameSample> _samples = new();
    private FrameSample? _lastFrame;
    private FrameSnapshot? _canvasFrame;
    private TimeSpan _canvasChanged;
    private volatile bool _canvasStalled;
    internal bool CanvasStalled => _canvasStalled;

    // Canvas 没有视频解码计数。网页仍在绘制时，重复读到同一张图不能证明串流正常。
    // 暂停期间仍允许取帧，画面变化后由原有的连续新帧检查恢复任务。
    private void ObserveMinimizedCanvas(FrameSnapshot? frame, CloudGameElement stream, TimeSpan now)
    {
        if (!_host.IsHostMinimized || !_host.NetworkGuardActive || stream.Kind != "canvas" || frame is null)
        {
            _canvasFrame = null;
            _canvasStalled = false;
            return;
        }
        if (_canvasFrame is null || _canvasFrame.ViewportVersion != frame.ViewportVersion ||
            !_canvasFrame.Pixels.Span.SequenceEqual(frame.Pixels.Span))
            _canvasChanged = now;
        _canvasFrame = frame;
        _canvasStalled = now - _canvasChanged >= TimeSpan.FromSeconds(3);
    }
    private readonly Dictionary<string, Condition> _conditions = new();
    private TimeSpan _lastFluctuatingCause = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private string _lastFluctuatingReasons = "";
    private TimeSpan? _captureFailingSince;
    private TimeSpan _lastJudgeableFrame = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private CloudNetworkVerdict _lastLogged = CloudNetworkVerdict.Unknown;
    private TimeSpan _lastTierLog = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private Window _window = new();
    private TimeSpan _windowStarted = Now;
    private TimeSpan _lastCsv = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private TimeSpan _lastMetricsAt = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private bool _pagePrompted;
    private readonly object _csvGate = new();

    public CloudNetworkMonitor(CloudGameHost host) => _host = host;

    private sealed record FrameSample(int Width, int Height, CloudFrameMetrics? Metrics, bool LowRes, bool Blurry);

    private sealed class Condition
    {
        public TimeSpan? Since;
        public string Detail = "";
        public void Set(bool on, TimeSpan now, string detail = "") { if (on) { Since ??= now; Detail = detail; } else Since = null; }
        public bool Held(TimeSpan now, TimeSpan duration) => Since is { } s && now - s >= duration;
        public bool On => Since is not null;
    }

    /// <summary>Accumulated values for the periodic log line.</summary>
    private sealed class Window
    {
        public readonly List<double> Latency = [], Blur = [];
        public double LossMax = -1, BandwidthMin = double.MaxValue, BandwidthMax = -1, FpsMin = double.MaxValue, FpsMax = -1;
        public double LowResSeconds, SevereSeconds, FluctuatingSeconds, NoPageSeconds;
        public int Pauses, Frames;
    }

    /// <summary>Self-test: shorter waits and the same rules.</summary>
    internal CloudNetworkThresholds Thresholds { get { lock (_gate) return _thresholds; } set { lock (_gate) _thresholds = value; } }

    public CloudPageNetwork? Page { get { lock (_gate) return Now - _pageAt <= _thresholds.PageDataStale ? _page : null; } }
    public CloudPageMenu? Menu { get { lock (_gate) return _menu; } }

    internal void ResetStream()
    {
        lock (_gate)
        {
            _page = null;
            _menu = null;
            _pageAt = _lastJudgeableFrame = _lastFluctuatingCause = _lastMetricsAt = TimeSpan.MinValue / 2;
            _latencies.Clear();
            _bandwidths.Clear();
            _fpsSamples.Clear();
            _sharpBlur.Clear();
            _conditions.Clear();
            _samples.Clear();
            _lastFrame = null;
            _canvasFrame = null;
            _canvasStalled = false;
            _captureFailingSince = null;
        }
    }

    /// <summary>The bridge's state report (UI thread, every 500 ms): the page's network line and menu choices.</summary>
    internal void OnPageReport(CloudPageNetwork? page, CloudPageMenu? menu)
    {
        var now = Now;
        string? menuLog = null;
        lock (_gate)
        {
            if (page is not null)
            {
                _page = page;
                _pageAt = now;
                if (page.LatencyMs is { } latency) Add(_latencies, now, latency, TimeSpan.FromMinutes(5));
                if (page.BandwidthMBps is { } bandwidth && bandwidth > 0) Add(_bandwidths, now, bandwidth, TimeSpan.FromMinutes(10));
                if (page.Fps is { } fps) Add(_fpsSamples, now, fps, TimeSpan.FromMinutes(2));
            }
            if (menu is not null)
            {
                var merged = menu.MergeInto(_menu);
                if (merged != _menu) menuLog = $"网页菜单设置：画质 {merged.Quality ?? "未知"}，网络状态 {merged.NetworkMode ?? "未知"}，帧率 {merged.FrameRate ?? "未知"}" +
                    (merged.Quality is not null && !merged.QualityHighEnough ? "。建议画质用「超清」或「原画」" : "") +
                    (merged.NetworkMode is not null && merged.NetworkMode != "详细" ? "。请把「网络状态」设为「详细」，助手要读延迟和丢包" : "");
                _menu = merged;
                _menuAt = now;
            }
            UpdatePageConditions(now);
        }
        if (menuLog is not null) _host.Log(menuLog);
        Tick(now);
    }

    /// <summary>The frame source took a frame (capture thread). Metrics are null when they were not measured for this frame.</summary>
    internal void OnFrame(FrameSnapshot? frame, int width, int height, CloudFrameMetrics? metrics, CloudGameElement stream)
    {
        var now = Now;
        lock (_gate)
        {
            _captureFailingSince = null;
            var t = _thresholds;
            if (frame is not null && frame.ViewportVersion != _host.ViewportVersion) return;
            var lowRes = !CloudGameOptions.IsUsableFrame(width, height, stream, _host.Is1080pApplied);
            ObserveMinimizedCanvas(lowRes ? null : frame, stream, now);
            var blurry = false;
            if (metrics is { Judgeable: true } m)
            {
                _lastJudgeableFrame = now;
                var limit = SevereBlurLimit(t);
                blurry = m.Blur >= limit;
                Cond("blur-severe").Set(blurry, now, $"画面明显变糊（模糊度 {m.Blur:0.000} ≥ {limit:0.00}）");
                Cond("blur-notice").Set(!blurry && m.Blur >= t.NoticeBlur, now, $"画面略糊（模糊度 {m.Blur:0.000}）");
                if (!lowRes && m.Blur < t.NoticeBlur) Add(_sharpBlur, now, m.Blur, TimeSpan.FromMinutes(3));
                _window.Blur.Add(m.Blur);
            }
            else if (now - _lastJudgeableFrame > TimeSpan.FromSeconds(10))
            {
                // Flat frames (loading, black) say nothing about sharpness; an old verdict expires after 10 seconds.
                Cond("blur-severe").Set(false, now);
                Cond("blur-notice").Set(false, now);
            }
            Cond("low-res").Set(lowRes, now,
                $"网页区域 {stream.CssWidth:0.#}×{stream.CssHeight:0.#}，码流 {stream.Width}×{stream.Height}，截图 {width}×{height}");
            _lastFrame = new FrameSample(width, height, metrics, lowRes, blurry);
            if (frame is not null && MemoryMarshal.TryGetArray(frame.Pixels, out var pixels)) _samples.AddOrUpdate(pixels.Array!, _lastFrame);
            _window.Frames++;
            if (metrics is not null) _lastMetricsAt = now;
        }
    }

    /// <summary>The frame source could not get a frame (capture thread).</summary>
    internal void OnCaptureFailure()
    {
        lock (_gate) _captureFailingSince ??= Now;
    }

    /// <summary>Whether the frame source should measure the sharpness of the next frame (always during a guarded task).</summary>
    internal bool WantsFrameMetrics(bool guarded)
    {
        if (guarded) return true;
        lock (_gate) return Now - _lastMetricsAt >= TimeSpan.FromSeconds(2);
    }

    internal void NotePause() { lock (_gate) _window.Pauses++; }

    /// <summary>Severe causes are immediate or held for their time; fluctuating causes are held for a few seconds.</summary>
    internal CloudNetworkVerdict Evaluate()
    {
        var now = Now;
        lock (_gate) return EvaluateLocked(now);
    }

    private CloudNetworkVerdict EvaluateLocked(TimeSpan now)
    {
        var t = _thresholds;
        var status = _host.Status;
        if (status.Stage is CloudPageStage.NotReady or CloudPageStage.NotInGame or CloudPageStage.Ended) return CloudNetworkVerdict.Unknown;
        UpdatePageConditions(now);
        var network = new List<string>();
        if (status.Stage == CloudPageStage.Reconnecting) network.Add($"网页显示「{status.Description}」");
        if (Cond("latency-severe").Held(now, t.SevereLatencyFor)) network.Add(Cond("latency-severe").Detail);
        if (Cond("loss-severe").Held(now, t.SevereLossFor)) network.Add(Cond("loss-severe").Detail);
        if (network.Count > 0)
            return new(CloudNetworkTier.Severe, CloudPauseKind.Network, string.Join("；", network));

        var fluctuating = new List<string>();
        if (Cond("latency").Held(now, t.FluctuatingLatencyFor)) fluctuating.Add(Cond("latency").Detail);
        if (Cond("loss").On) fluctuating.Add(Cond("loss").Detail);
        if (Cond("bandwidth-low").Held(now, t.LowBandwidthFor)) fluctuating.Add(Cond("bandwidth-low").Detail);
        if (fluctuating.Count > 0) { _lastFluctuatingCause = now; _lastFluctuatingReasons = string.Join("；", fluctuating); }
        var recent = now - _lastFluctuatingCause < t.FluctuatingHold;
        var tier = recent ? CloudNetworkTier.Fluctuating
            : now - _pageAt <= t.PageDataStale && _page is { LatencyMs: not null } or { LossPercent: not null } or { BandwidthMBps: not null }
                ? CloudNetworkTier.Good : CloudNetworkTier.Unknown;

        if (_host.IsHostHidden) return new(tier, CloudPauseKind.Render, "云游戏窗口已隐藏，请重新显示窗口");
        if (_host.StallReason is { } render)
            return new(tier, _host.IsHostMinimized ? CloudPauseKind.Minimized : CloudPauseKind.Render, render);
        if (_captureFailingSince is { } failing && now - failing >= t.CaptureFailureFor)
            return new(tier, CloudPauseKind.Capture, $"连续 {(now - failing).TotalSeconds:0} 秒未取得画面");
        if (Cond("fps-stalled").Held(now, t.StalledFpsFor)) return new(tier, CloudPauseKind.Frozen, Cond("fps-stalled").Detail);
        if (Cond("low-res").On)
        {
            var switching = _host.Is1080pApplied && now - _host.LockAppliedAt < t.LockSwitchGrace;
            return new(tier, switching ? CloudPauseKind.Switching : CloudPauseKind.Resolution, Cond("low-res").Detail);
        }
        if (Cond("blur-severe").Held(now, t.SevereBlurFor)) return new(tier, CloudPauseKind.Blur, Cond("blur-severe").Detail);
        if (_host.IsHostMinimized && _canvasStalled)
            return new(tier, CloudPauseKind.Minimized, "连续 3 秒画面完全相同，若未恢复请还原云游戏窗口");
        var notices = new List<string>();
        if (recent) notices.Add(fluctuating.Count > 0 ? _lastFluctuatingReasons : _lastFluctuatingReasons + "（刚恢复，观察中）");
        if (Cond("fps-low").Held(now, t.StalledFpsFor)) notices.Add(Cond("fps-low").Detail);
        if (Cond("blur-notice").Held(now, t.SevereBlurFor)) notices.Add(Cond("blur-notice").Detail);
        return new(tier, CloudPauseKind.None, string.Join("；", notices));
    }

    private void UpdatePageConditions(TimeSpan now)
    {
        var t = _thresholds;
        var page = now - _pageAt <= t.PageDataStale ? _page : null;
        var latency = page?.LatencyMs;
        var loss = page?.LossPercent;
        var fps = page?.Fps;
        var bandwidth = page?.BandwidthMBps;
        Cond("latency").Set(latency >= t.FluctuatingLatencyMs, now, $"延迟 {latency:0} ms");
        Cond("latency-severe").Set(latency >= t.SevereLatencyMs, now, $"延迟 {latency:0} ms（≥ {t.SevereLatencyMs:0} ms）");
        Cond("loss").Set(loss >= t.FluctuatingLossPercent, now, $"丢包 {loss:0.#}%");
        Cond("loss-severe").Set(loss >= t.SevereLossPercent, now, $"丢包 {loss:0.#}%（≥ {t.SevereLossPercent:0}%）");
        Cond("fps-stalled").Set(fps <= t.StalledFps, now, $"网页帧率 {fps:0}（没有新画面）");
        var nominal = NominalFps();
        Cond("fps-low").Set(fps > t.StalledFps && nominal is { } n && fps < n * t.FluctuatingFpsRatio, now, $"帧率 {fps:0}（设定 {nominal:0}）");
        var median = Median(_bandwidths);
        Cond("bandwidth-low").Set(bandwidth is { } b && median is { } m && _bandwidths.Count >= 20 && b < m * t.LowBandwidthRatio, now,
            $"带宽 {bandwidth:0.0#} MB/s（本次中位 {median:0.0#}）");
    }

    /// <summary>The quality the page's bandwidth suggests; display and log only, since loading screens also lower it.</summary>
    internal static string? QualityFromBandwidth(IEnumerable<double> lastMinute)
    {
        var values = lastMinute.Where(v => v > 0).Order().ToList();
        if (values.Count < 20) return null;
        var median = values[values.Count / 2];
        return median >= 1.2 ? "原画" : median >= 0.7 ? "超清" : null;
    }

    /// <summary>The quality as shown in the page menu, or else as the bandwidth suggests (marked as such). Under <see cref="_gate"/>.</summary>
    private string? QualityTextLocked(TimeSpan now)
    {
        if (_menu?.Quality is { } shown) return shown;
        return QualityFromBandwidth(_bandwidths.Where(b => now - b.At <= TimeSpan.FromMinutes(1)).Select(b => b.Value)) is { } guessed
            ? guessed + "（按带宽推测）" : null;
    }

    private double SevereBlurLimit(CloudNetworkThresholds t)
    {
        // Below 超清 the stream is softer as a whole: compare with the session's own sharp frames instead.
        if (_menu is { Quality: not null } menu && !menu.QualityHighEnough && Median(_sharpBlur) is { } baseline)
            return Math.Max(t.SevereBlur, baseline + t.RelativeBlurMargin);
        return t.SevereBlur;
    }

    private double? NominalFps()
    {
        if (_menu?.FrameRateSetting is { } setting) return setting;
        if (_fpsSamples.Count < 20) return null;
        var sorted = _fpsSamples.Select(s => s.Value).Order().ToList();
        return sorted[(int)(sorted.Count * 0.9)];
    }

    internal bool IsFrameUsable(FrameSnapshot frame, bool recovering = false) =>
        MemoryMarshal.TryGetArray(frame.Pixels, out var pixels) && pixels.Array is not null
        && _samples.TryGetValue(pixels.Array, out var sample) && !sample.LowRes && !(recovering && sample.Blurry);

    /// <summary>Extra wait after an input while the network fluctuates: latency above normal plus one frame, at most 600 ms.</summary>
    internal TimeSpan ExtraSettle()
    {
        lock (_gate)
        {
            var verdict = EvaluateLocked(Now);
            if (verdict.Tier != CloudNetworkTier.Fluctuating && !Cond("fps-low").Held(Now, _thresholds.StalledFpsFor)
                && !Cond("blur-notice").Held(Now, _thresholds.SevereBlurFor)) return TimeSpan.Zero;
            var page = Now - _pageAt <= _thresholds.PageDataStale ? _page : null;
            var extra = 0.0;
            if (page?.LatencyMs is { } latency) extra += Math.Max(0, latency - BaselineLatency());
            var fps = page?.Fps ?? NominalFps() ?? 30;
            extra += 1000 / Math.Max(5, fps);
            return TimeSpan.FromMilliseconds(Math.Clamp(extra, 0, _thresholds.ExtraSettleLimit.TotalMilliseconds));
        }
    }

    /// <summary>The session's normal latency: the lower quarter of the last five minutes (30 ms until enough is known).</summary>
    private double BaselineLatency()
    {
        if (_latencies.Count < 20) return _latencies.Count == 0 ? 30 : Math.Min(_latencies.Min(s => s.Value), 60);
        var sorted = _latencies.Select(s => s.Value).Order().ToList();
        return sorted[sorted.Count / 4];
    }
}
