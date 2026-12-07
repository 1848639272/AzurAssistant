using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace AzurAssistant.CloudGame;

/// <summary>Status line, log, CSV and helpers.</summary>
internal sealed partial class CloudNetworkMonitor
{
    /// <summary>One line for the panel and the tier for its colour.</summary>
    internal (string Text, CloudNetworkTier Tier) StatusLine()
    {
        var now = Now;
        lock (_gate)
        {
            var verdict = EvaluateLocked(now);
            var status = _host.Status;
            if (status.Stage is CloudPageStage.NotReady or CloudPageStage.NotInGame) return ("", CloudNetworkTier.Unknown);
            var parts = new List<string> { verdict.Tier == CloudNetworkTier.Unknown ? "网络 —" : "网络 " + verdict.TierName };
            var page = now - _pageAt <= _thresholds.PageDataStale ? _page : null;
            if (page is not null)
            {
                if (page.LatencyMs is { } l) parts.Add($"延迟 {l:0}ms");
                if (page.LossPercent is { } p) parts.Add($"丢包 {p:0.#}%");
                if (page.BandwidthMBps is { } b) parts.Add($"{b:0.0#}MB/s");
                if (page.Fps is { } f) parts.Add($"{f:0}帧");
            }
            if (status.Game is { } g) parts.Add($"{g.Width}×{g.Height}");
            if (_frames.Last?.Value.Metrics is { Judgeable: true } m) parts.Add($"清晰度 {(m.Blur < _thresholds.NoticeBlur ? "正常" : m.Blur < SevereBlurLimit(_thresholds) ? "略糊" : "糊")}");
            if (_menu?.Quality is { } q) parts.Add(q + (_menu.QualityHighEnough ? "" : "（建议超清或原画）"));
            else if (QualityTextLocked(now) is { } guessed) parts.Add(guessed);
            var text = string.Join(" · ", parts);
            if (page is null && status.Stage == CloudPageStage.Streaming)
                text += " · 读不到网页网络数据：请在悬浮球菜单把「网络状态」设为「详细」";
            if (verdict.Tier is CloudNetworkTier.Severe or CloudNetworkTier.Fluctuating && verdict.Reasons.Length > 0) text += $"（{verdict.Reasons}）";
            return (text, verdict.Tier);
        }
    }

    /// <summary>Called on every page report: tier changes, the periodic summary, the CSV and the one-time prompt.</summary>
    private void Tick(TimeSpan now)
    {
        string? tierLog = null, summary = null, csv = null, prompt = null;
        lock (_gate)
        {
            var verdict = EvaluateLocked(now);
            var status = _host.Status;
            var streaming = status.Stage is CloudPageStage.Streaming or CloudPageStage.Reconnecting;
            AccumulateWindow(verdict, now);
            if (verdict.Tier != _lastLogged.Tier || verdict.Pause != _lastLogged.Pause)
            {
                // Severe changes are logged at once; good ↔ fluctuating at most every 10 seconds (no flapping lines).
                var important = verdict.Tier == CloudNetworkTier.Severe || _lastLogged.Tier == CloudNetworkTier.Severe;
                if (important || now - _lastTierLog >= TimeSpan.FromSeconds(10))
                {
                    if (verdict.Tier != CloudNetworkTier.Unknown || _lastLogged.Tier != CloudNetworkTier.Unknown)
                        tierLog = $"网络：{_lastLogged.TierName} → {verdict.TierName}" +
                            (verdict.Pause == CloudPauseKind.None ? "" : verdict.Pause switch
                            {
                                CloudPauseKind.Network => "（严重变差）", CloudPauseKind.Render => "（画面停止刷新）", _ => "（码流切换）"
                            }) + (verdict.Reasons.Length > 0 ? "：" + verdict.Reasons : "") + "；" + ValuesLocked(now);
                    _lastLogged = verdict;
                    _lastTierLog = now;
                }
            }
            var interval = _host.AutomationMode ? TimeSpan.FromSeconds(60) : TimeSpan.FromMinutes(5);
            if (now - _windowStarted >= interval)
            {
                if (streaming) summary = SummaryLocked(now);
                _window = new Window();
                _windowStarted = now;
            }
            if (streaming && now - _lastCsv >= TimeSpan.FromSeconds(2))
            {
                _lastCsv = now;
                csv = CsvLineLocked(verdict, now);
            }
            if (status.Stage == CloudPageStage.Streaming && !_pagePrompted && _host.AutomationMode && now - _pageAt > TimeSpan.FromSeconds(10))
            {
                _pagePrompted = true;
                prompt = "读不到网页的网络数据（延迟、丢包、带宽、帧率）。请在网页悬浮球菜单里把「网络状态」设为「详细」；" +
                    "读不到时只能按画面判断网络，卡住可能发现得晚";
            }
            if (now - _pageAt <= _thresholds.PageDataStale) _pagePrompted = false;
        }
        if (tierLog is not null) _host.Log(tierLog);
        if (summary is not null) _host.Log(summary);
        if (prompt is not null) _host.Log(prompt);
        if (csv is not null) WriteCsv(csv);
    }

    private void AccumulateWindow(CloudNetworkVerdict verdict, TimeSpan now)
    {
        const double step = 0.5; // one page report
        var w = _window;
        var page = now - _pageAt <= _thresholds.PageDataStale ? _page : null;
        if (page is null) w.NoPageSeconds += step;
        else
        {
            if (page.LatencyMs is { } l) w.Latency.Add(l);
            if (page.LossPercent is { } p) w.LossMax = Math.Max(w.LossMax, p);
            if (page.BandwidthMBps is { } b) { w.BandwidthMin = Math.Min(w.BandwidthMin, b); w.BandwidthMax = Math.Max(w.BandwidthMax, b); }
            if (page.Fps is { } f) { w.FpsMin = Math.Min(w.FpsMin, f); w.FpsMax = Math.Max(w.FpsMax, f); }
        }
        if (Cond("low-res").On) w.LowResSeconds += step;
        if (verdict.Tier == CloudNetworkTier.Severe) w.SevereSeconds += step;
        else if (verdict.Tier == CloudNetworkTier.Fluctuating) w.FluctuatingSeconds += step;
    }

    private string SummaryLocked(TimeSpan now)
    {
        var w = _window;
        var seconds = (now - _windowStarted).TotalSeconds;
        static string Range(double min, double max, string unit, string format) => max < 0 ? "未知" : $"{min.ToString(format, CultureInfo.InvariantCulture)}–{max.ToString(format, CultureInfo.InvariantCulture)}{unit}";
        var latency = w.Latency.Count == 0 ? "未知" : $"中位 {Pct(w.Latency, 0.5):0} / 最高 {w.Latency.Max():0} ms";
        var blur = w.Blur.Count == 0 ? "未测" : $"中位 {Pct(w.Blur, 0.5):0.000} / 最高 {w.Blur.Max():0.000}";
        return $"网络（过去 {seconds:0} 秒）：延迟 {latency}；丢包最高 {(w.LossMax < 0 ? "未知" : $"{w.LossMax:0.#}%")}；" +
            $"带宽 {Range(w.BandwidthMin, w.BandwidthMax, " MB/s", "0.0#")}；帧率 {Range(w.FpsMin, w.FpsMax, "", "0")}；" +
            $"低于 1080p {w.LowResSeconds:0} 秒；模糊度 {blur}（{w.Frames} 帧）；一般 {w.FluctuatingSeconds:0} 秒、很差 {w.SevereSeconds:0} 秒；" +
            $"暂停 {w.Pauses} 次{(w.NoPageSeconds > seconds / 2 ? $"；读不到网页网络数据 {w.NoPageSeconds:0} 秒" : "")}；画质 {QualityTextLocked(now) ?? "未知"}";
    }

    private string ValuesLocked(TimeSpan now)
    {
        var page = now - _pageAt <= _thresholds.PageDataStale ? _page : null;
        var frame = _frames.Last?.Value;
        return (page is null ? "网页数据：无" : $"网页：{page.Raw}") +
            (frame is null ? "" : $"；最近一帧 {frame.Width}×{frame.Height}" + (frame.Metrics is { } m ? "，" + m : ""));
    }

    private string CsvLineLocked(CloudNetworkVerdict verdict, TimeSpan now)
    {
        var page = now - _pageAt <= _thresholds.PageDataStale ? _page : null;
        var frame = _frames.Last?.Value;
        var status = _host.Status;
        static string N(double? v, string format = "0.###") => v?.ToString(format, CultureInfo.InvariantCulture) ?? "";
        static string Q(string s) => "\"" + s.Replace("\"", "'") + "\"";
        return string.Join(",", DateTime.Now.ToString("HH:mm:ss.f", CultureInfo.InvariantCulture), status.Stage, verdict.Tier, verdict.Pause,
            N(page?.LatencyMs), N(page?.LossPercent), N(page?.BandwidthMBps), N(page?.Fps),
            status.Game?.Width.ToString(CultureInfo.InvariantCulture) ?? "", status.Game?.Height.ToString(CultureInfo.InvariantCulture) ?? "",
            frame is null ? "" : $"{frame.Width}x{frame.Height}", N(frame?.Metrics is { Judgeable: true } m ? m.Blur : null),
            N(frame?.Metrics?.Texture, "0.0"), QualityTextLocked(now) ?? "", _menu?.NetworkMode ?? "", _host.AutomationMode ? "auto" : "manual",
            _host.NetworkPaused ? "paused" : "", Q(verdict.Reasons));
    }

    private void WriteCsv(string line)
    {
        if (_host.LogDirectory is not { } directory) return;
        _ = Task.Run(() =>
        {
            try
            {
                lock (_csvGate)
                {
                    var folder = Path.Combine(directory, "cloud");
                    Directory.CreateDirectory(folder);
                    var path = Path.Combine(folder, $"network-{DateTime.Now:yyyyMMdd}.csv");
                    using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    var needsHeader = file.Length == 0;
                    using var writer = new StreamWriter(file, Encoding.UTF8);
                    if (needsHeader)
                        writer.WriteLine("时间,页面状态,网络等级,暂停原因,延迟ms,丢包%,带宽MB/s,网页帧率,码流宽,码流高,截图,模糊度,细节,画质,网络状态,控制,暂停,原因");
                    writer.WriteLine(line);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    private Condition Cond(string name)
    {
        if (!_conditions.TryGetValue(name, out var condition)) _conditions[name] = condition = new Condition();
        return condition;
    }

    private static void Add(Queue<(TimeSpan At, double Value)> queue, TimeSpan now, double value, TimeSpan keep)
    {
        queue.Enqueue((now, value));
        while (queue.Count > 0 && now - queue.Peek().At > keep) queue.Dequeue();
    }

    private static double? Median(Queue<(TimeSpan At, double Value)> queue)
    {
        if (queue.Count == 0) return null;
        var sorted = queue.Select(s => s.Value).Order().ToList();
        return sorted[sorted.Count / 2];
    }

    private static double Pct(List<double> values, double p)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1)];
    }
}
