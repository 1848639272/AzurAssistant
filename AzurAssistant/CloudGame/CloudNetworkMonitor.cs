using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace AzurAssistant.CloudGame;

internal enum CloudNetworkTier { Unknown, Good, Fluctuating, Severe }

/// <summary>Why tasks must wait: none, the normal stream switch after the 1080p lock, the network, or the page not drawing.</summary>
internal enum CloudPauseKind { None, Switching, Network, Render }

internal sealed record CloudNetworkVerdict(CloudNetworkTier Tier, CloudPauseKind Pause, string Reasons)
{
    public static readonly CloudNetworkVerdict Unknown = new(CloudNetworkTier.Unknown, CloudPauseKind.None, "");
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
    private const int FrameHistory = 64;
    /// <summary>Boss 速刷运行期间：掉帧/码流切换/模糊不触发暂停（只记日志）。</summary>
    internal static bool TolerateDegradedForBossFarm { get; set; }

    private readonly CloudGameHost _host;
    private readonly object _gate = new();
    private CloudNetworkThresholds _thresholds = CloudNetworkThresholds.Default;
    private CloudPageNetwork? _page;
    private TimeSpan _pageAt = TimeSpan.MinValue / 2; // halved: now − MinValue would throw OverflowException
    private CloudPageMenu? _menu;
    private TimeSpan _menuAt;
    private readonly Queue<(TimeSpan At, double Value)> _latencies = new(), _bandwidths = new(), _fpsSamples = new();
    private readonly Queue<(TimeSpan At, double Value)> _sharpBlur = new();
    private readonly LinkedList<FrameSample> _frames = new();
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

    private sealed record FrameSample(long Id, TimeSpan At, int Width, int Height, CloudFrameMetrics? Metrics, bool LowRes, bool Blurry);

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
    public static bool TolerateDegradedForBossFarm { get; set; }
        public int Pauses, Frames;
    }

    /// <summary>Self-test: shorter waits and the same rules.</summary>
    internal CloudNetworkThresholds Thresholds { get { lock (_gate) return _thresholds; } set { lock (_gate) _thresholds = value; } }

    public CloudPageNetwork? Page { get { lock (_gate) return Now - _pageAt <= _thresholds.PageDataStale ? _page : null; } }
    public CloudPageMenu? Menu { get { lock (_gate) return _menu; } }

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
    internal void OnFrame(long frameId, int width, int height, CloudFrameMetrics? metrics)
    {
        var now = Now;
        lock (_gate)
        {
            _captureFailingSince = null;
            var t = _thresholds;
            // 云串流画布常常是 1918×1080 这种"差两像素"的尺寸（浏览器取整），原来要求 >=1920 会永远判成低清、
            // 任务一直暂停。归一化本来就会缩放到 1920×1080，所以这里给 8 像素容差。
            const int tolerance = 8;
            var minWidth = CloudGameOptions.ReferenceWidth - tolerance;
            var minHeight = CloudGameOptions.ReferenceHeight - tolerance;
            var lowRes = _host.Is1080pApplied && (width < minWidth || height < minHeight
                || _host.Viewport is { } v && (v.Width < minWidth || v.Height < minHeight));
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
            Cond("low-res").Set(lowRes, now, $"画面低于 1920×1080（截图 {width}×{height}" +
                (_host.Viewport is { } g ? $"，码流 {g.Width}×{g.Height}）" : "）"));
            _frames.AddLast(new FrameSample(frameId, now, width, height, metrics, lowRes, blurry));
            while (_frames.Count > FrameHistory) _frames.RemoveFirst();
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
        if (Cond("fps-stalled").Held(now, t.StalledFpsFor)) network.Add(Cond("fps-stalled").Detail);
        if (Cond("latency-severe").Held(now, t.SevereLatencyFor)) network.Add(Cond("latency-severe").Detail);
        if (Cond("loss-severe").Held(now, t.SevereLossFor)) network.Add(Cond("loss-severe").Detail);
        if (Cond("blur-severe").Held(now, t.SevereBlurFor)) network.Add(Cond("blur-severe").Detail);
        if (_captureFailingSince is { } failing && now - failing >= t.CaptureFailureFor) network.Add($"截图连续失败 {(now - failing).TotalSeconds:0} 秒");
        var lowRes = Cond("low-res");
        var switching = false;
        if (lowRes.On)
        {
            if (now - _host.LockAppliedAt < t.LockSwitchGrace) switching = true;
            else network.Add(lowRes.Detail);
        }
        string? render = _host.IsHostMinimized ? "云游戏窗口被最小化" : _host.StallReason;
        if (status.Stage == CloudPageStage.Reconnecting || network.Count > 0)
            return new(CloudNetworkTier.Severe, CloudPauseKind.Network, string.Join("；", network));
        if (render is not null)
            return new(CloudNetworkTier.Severe, Tolerant(CloudPauseKind.Render), render);
        if (switching)
            return new(CloudNetworkTier.Severe, Tolerant(CloudPauseKind.Switching), "码流正在切换到 1920×1080（" + lowRes.Detail + "）");

        // Boss 速刷这类"有冗余判定"的任务由 BossFarmTask 打开这个开关：
        // 掉帧/码流切换/画面糊都只记日志不暂停（暂停等于整天空转）；真正断流（Network）仍然暂停。
        CloudPauseKind Tolerant(CloudPauseKind kind) => TolerateDegradedForBossFarm ? CloudPauseKind.None : kind;
        var fluctuating = new List<string>();
        if (Cond("latency").Held(now, t.FluctuatingLatencyFor)) fluctuating.Add(Cond("latency").Detail);
        if (Cond("loss").On) fluctuating.Add(Cond("loss").Detail);
        if (Cond("fps-low").Held(now, t.StalledFpsFor)) fluctuating.Add(Cond("fps-low").Detail);
        if (Cond("bandwidth-low").Held(now, t.LowBandwidthFor)) fluctuating.Add(Cond("bandwidth-low").Detail);
        if (Cond("blur-notice").Held(now, t.SevereBlurFor)) fluctuating.Add(Cond("blur-notice").Detail);
        if (fluctuating.Count > 0) { _lastFluctuatingCause = now; _lastFluctuatingReasons = string.Join("；", fluctuating); }
        if (now - _lastFluctuatingCause < t.FluctuatingHold)
            return new(CloudNetworkTier.Fluctuating, CloudPauseKind.None, fluctuating.Count > 0 ? _lastFluctuatingReasons : _lastFluctuatingReasons + "（刚恢复，观察中）");
        return new(CloudNetworkTier.Good, CloudPauseKind.None, "");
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

    /// <summary>Frames after <paramref name="since"/> that are full size and not clearly blurry.</summary>
    internal int GoodFramesSince(TimeSpan since)
    {
        lock (_gate) return _frames.Count(f => f.At > since && !f.LowRes && !f.Blurry);
    }

    /// <summary>False for a frame that must never reach a task (smaller than 1920×1080 while the page is locked to 1080p).</summary>
    internal bool IsFrameUsable(long frameId)
    {
        lock (_gate)
        {
            for (var node = _frames.Last; node is not null; node = node.Previous)
                if (node.Value.Id == frameId) return !node.Value.LowRes;
            return true;
        }
    }

    /// <summary>Extra wait after an input while the network fluctuates: latency above normal plus one frame, at most 600 ms.</summary>
    internal TimeSpan ExtraSettle()
    {
        lock (_gate)
        {
            var verdict = EvaluateLocked(Now);
            if (verdict.Tier != CloudNetworkTier.Fluctuating) return TimeSpan.Zero;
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
