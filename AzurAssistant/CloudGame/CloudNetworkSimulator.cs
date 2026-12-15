using System.Diagnostics;

namespace AzurAssistant.CloudGame;

internal enum CloudSimEffect { Latency, Freeze, LowRes, Blur, Reconnecting, Disconnect }

/// <summary>
/// Network simulation for testing: it changes what the assistant sees, never the real network. While it is on, the
/// launcher clicks nothing on the page, except for the 「真实断开测试」 the user confirms.
/// </summary>
internal sealed class CloudNetworkSimulator(CloudGameHost host, Action<string> log)
{
    internal const int LatencyMs = 300;
    /// <summary>「画面变糊」: down this many times and back up (calibrated so that even the very sharp self-test page reads as blurry).</summary>
    internal const int BlurFactor = 6;
    private static readonly TimeSpan DisconnectedShown = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan HomeLimit = TimeSpan.FromMinutes(3);
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private readonly object _gate = new();
    private bool _active;
    private TimeSpan _latencyUntil, _freezeUntil, _lowResUntil, _blurUntil, _reconnectingUntil;
    private TimeSpan? _disconnectAt;
    private bool _realDisconnectRequested;
    private int _realClicks;
    private CloudCapture? _frozen;
    private readonly Queue<CloudCapture> _delayed = new();

    /// <summary>Raised (any thread) when the switch or an effect changes.</summary>
    public event Action? Changed;

    public bool Active { get { lock (_gate) return _active; } }

    /// <summary>The master switch. Off clears every effect at once.</summary>
    public void SetActive(bool on)
    {
        lock (_gate)
        {
            if (_active == on) return;
            _active = on;
            ClearLocked();
        }
        _log(on ? "网络模拟：开启（只模拟助手看到的效果，不限制真实网络；模拟中助手不点「开始游戏」；关闭或重启助手后恢复）"
            : "网络模拟：关闭");
        host.SetSimulationMark(on);
        Changed?.Invoke();
    }

    /// <summary>Starts one effect; returns why it cannot start, or null.</summary>
    public string? Start(CloudSimEffect effect, TimeSpan duration)
    {
        string name;
        lock (_gate)
        {
            if (!_active) return "请先打开「网络模拟」开关。";
            var until = Now + duration;
            switch (effect)
            {
                case CloudSimEffect.Latency: _latencyUntil = until; name = $"延迟 +{LatencyMs} ms"; break;
                case CloudSimEffect.Freeze: _freezeUntil = until; _frozen = null; name = "没有新画面"; break;
                case CloudSimEffect.LowRes: _lowResUntil = until; name = "降到 720p"; break;
                case CloudSimEffect.Blur: _blurUntil = until; name = "画面变糊"; break;
                case CloudSimEffect.Reconnecting: _reconnectingUntil = until; name = "网络重连中"; break;
                default:
                    if (!host.NetworkGuardActive) return "只有一条龙、运行路线或导航测试正在运行时才能模拟断开。";
                    _disconnectAt = Now;
                    name = "断开回到首页";
                    break;
            }
        }
        var length = effect == CloudSimEffect.Disconnect ? "（等待模拟重进）" : $"（{duration.TotalSeconds:0} 秒）";
        _log($"【模拟】开始：{name}{length}");
        host.ShowGameNotice($"【网络模拟】{name}{length}", CloudNoticeKind.Info, TimeSpan.FromSeconds(4));
        Changed?.Invoke();
        return null;
    }

    /// <summary>Ends every effect (the switch stays on).</summary>
    public void ClearEffects()
    {
        lock (_gate) ClearLocked();
        _log("【模拟】已结束全部模拟效果");
        Changed?.Invoke();
    }

    private void ClearLocked()
    {
        _latencyUntil = _freezeUntil = _lowResUntil = _blurUntil = _reconnectingUntil = TimeSpan.Zero;
        _disconnectAt = null;
        _frozen = null;
        _delayed.Clear();
        _realDisconnectRequested = false;
    }

    /// <summary>The guarded run ended: a simulated disconnect still waiting for its re-entry ends with it.</summary>
    public void EndSimulatedDisconnect()
    {
        bool cleared;
        lock (_gate)
        {
            cleared = _disconnectAt is not null;
            _disconnectAt = null;
        }
        if (!cleared) return;
        _log("【模拟】任务已结束，模拟的「断开回到首页」随之结束（真实游戏一直在运行）");
        Changed?.Invoke();
    }

    /// <summary>The 「真实断开测试」 button: the run supervisor ends the game for real and enters it again.</summary>
    public string? RequestRealDisconnect()
    {
        if (!host.NetworkGuardActive) return "只有一条龙或运行路线正在运行时才能做真实断开测试。";
        if (!host.IsStreaming) return "云游戏当前不在游戏画面中。";
        lock (_gate) _realDisconnectRequested = true;
        _log("真实断开测试：你已确认，助手将通过「退出游戏」真的结束本次云游戏，再真实地重新进入（只点免费按钮，算 1 次真实重进）");
        return null;
    }

    internal bool TakeRealDisconnect() { lock (_gate) { var r = _realDisconnectRequested; _realDisconnectRequested = false; return r; } }

    /// <summary>The run supervisor's re-entry after a real disconnect test may click (free buttons, the usual checks).</summary>
    internal IDisposable AllowRealClicks()
    {
        Interlocked.Increment(ref _realClicks);
        return new Release(() => Interlocked.Decrement(ref _realClicks));
    }

    /// <summary>While the simulation is on the launcher clicks nothing, except inside <see cref="AllowRealClicks"/>.</summary>
    internal bool BlocksLaunch => Active && Volatile.Read(ref _realClicks) == 0;

    private sealed class Release(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    // What the assistant sees

    private bool On(TimeSpan until) => _active && Now < until;

    /// <summary>A simulated disconnect is waiting for its (simulated) re-entry.</summary>
    internal string? DisconnectReason { get { lock (_gate) return _active && _disconnectAt is not null ? "【模拟】云游戏连接已断开" : null; } }

    /// <summary>A simulated outage (disconnect or 「网络重连中」) is in progress: a re-entry for it only pretends.</summary>
    internal bool OutageActive { get { lock (_gate) return _active && (_disconnectAt is not null || Now < _reconnectingUntil); } }

    internal CloudPageStatus Overlay(CloudPageStatus real)
    {
        lock (_gate)
        {
            if (!_active || real.Stage is CloudPageStage.NotReady) return real;
            if (_disconnectAt is { } at)
            {
                if (Now - at > DisconnectedShown + HomeLimit) { _disconnectAt = null; return real; }
                return Now - at < DisconnectedShown
                    ? real with { Stage = CloudPageStage.Ended, Description = "已结束：【模拟】云游戏连接已断开", Game = null }
                    : real with { Stage = CloudPageStage.NotInGame, Description = "【模拟】网页回到了首页", Game = null };
            }
            if (real.Stage == CloudPageStage.Streaming && Now < _reconnectingUntil)
                return real with { Stage = CloudPageStage.Reconnecting, Description = "网络重连中（模拟）" };
            if (real.Game is { } game && Now < _lowResUntil) return real with { Game = game with { Width = 1280, Height = 720 } };
            return real;
        }
    }

    /// <summary>The page's network line as the assistant sees it (one is made up when the page shows none).</summary>
    internal CloudPageNetwork? AdjustPage(CloudPageNetwork? page)
    {
        lock (_gate)
        {
            var latency = On(_latencyUntil);
            var freeze = On(_freezeUntil);
            if (!latency && !freeze) return page;
            page ??= new CloudPageNetwork(null, null, null, null, "（网页没有网络数据，模拟补上）");
            return page with
            {
                LatencyMs = latency ? (page.LatencyMs ?? 30) + LatencyMs : page.LatencyMs,
                Fps = freeze ? 0 : page.Fps,
                Raw = "【模拟】" + page.Raw
            };
        }
    }

    /// <summary>The captured picture as the assistant sees it (always with the real capture time, like a real slow stream).</summary>
    internal CloudCapture Transform(CloudCapture capture)
    {
        bool latency, freeze, lowRes, blur;
        lock (_gate)
        {
            if (!_active) { if (_delayed.Count > 0 || _frozen is not null) { _delayed.Clear(); _frozen = null; } return capture; }
            latency = On(_latencyUntil);
            freeze = On(_freezeUntil);
            lowRes = On(_lowResUntil);
            blur = On(_blurUntil);
            if (!freeze || _frozen?.ViewportVersion != capture.ViewportVersion) _frozen = null;
            if (_delayed.TryPeek(out var pending) && pending.ViewportVersion != capture.ViewportVersion) _delayed.Clear();
            if (freeze)
            {
                _frozen ??= capture;
                capture = Fresh(_frozen, capture);
            }
            else if (latency)
            {
                _delayed.Enqueue(capture);
                while (_delayed.Count > 8) _delayed.Dequeue();
                var due = capture.Timestamp - TimeSpan.FromMilliseconds(LatencyMs);
                var picked = _delayed.Where(c => c.Timestamp <= due).LastOrDefault() ?? _delayed.Peek();
                capture = Fresh(picked, capture);
            }
            else _delayed.Clear();
        }
        if (lowRes) capture = Resize(capture, 1280, 720);
        else if (blur) capture = Soften(capture, BlurFactor);
        return capture;
    }

    // The frame source converts RGBA in place. Never mutate or republish a previous observation's buffer.
    private static CloudCapture Fresh(CloudCapture picture, CloudCapture now) =>
        picture with { Pixels = (byte[])picture.Pixels.Clone(), Timestamp = now.Timestamp };

    /// <summary>Bilinear resample to <paramref name="width"/>×<paramref name="height"/> (4 bytes per pixel, any channel order).</summary>
    internal static CloudCapture Resize(CloudCapture c, int width, int height) =>
        new(Resample(c.Pixels, c.Width, c.Height, width, height), c.IsBgra, width, height, c.ViewportVersion, c.Timestamp);

    /// <summary>Like a starved stream: down by <paramref name="factor"/> and back up to the same size (soft, same resolution).</summary>
    internal static CloudCapture Soften(CloudCapture c, int factor)
    {
        var small = Resample(c.Pixels, c.Width, c.Height, c.Width / factor, c.Height / factor);
        return new(Resample(small, c.Width / factor, c.Height / factor, c.Width, c.Height), c.IsBgra, c.Width, c.Height, c.ViewportVersion, c.Timestamp);
    }

    private static byte[] Resample(byte[] source, int sw, int sh, int dw, int dh)
    {
        var target = new byte[dw * dh * 4];
        var sx = (double)sw / dw;
        var sy = (double)sh / dh;
        for (var y = 0; y < dh; y++)
        {
            var fy = Math.Clamp((y + 0.5) * sy - 0.5, 0, sh - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, sh - 1);
            var wy = fy - y0;
            for (var x = 0; x < dw; x++)
            {
                var fx = Math.Clamp((x + 0.5) * sx - 0.5, 0, sw - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, sw - 1);
                var wx = fx - x0;
                int a = (y0 * sw + x0) * 4, b = (y0 * sw + x1) * 4, cc = (y1 * sw + x0) * 4, d = (y1 * sw + x1) * 4, t = (y * dw + x) * 4;
                for (var k = 0; k < 4; k++)
                {
                    var top = source[a + k] + (source[b + k] - source[a + k]) * wx;
                    var bottom = source[cc + k] + (source[d + k] - source[cc + k]) * wx;
                    target[t + k] = (byte)Math.Round(top + (bottom - top) * wy);
                }
            }
        }
        return target;
    }

    /// <summary>A simulated re-entry: nothing on the page is clicked; the simulated outage ends after a few seconds.</summary>
    public async Task SimulateRelaunchAsync(CancellationToken token)
    {
        _log("【模拟】重进：不点任何网页按钮，3 秒后当作已重新进入游戏");
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        lock (_gate) { _disconnectAt = null; _reconnectingUntil = TimeSpan.Zero; }
        _log("【模拟】重进完成（真实游戏一直在运行）");
        Changed?.Invoke();
    }

    public string Describe()
    {
        lock (_gate)
        {
            if (!_active) return "";
            var now = Now;
            var parts = new List<string>();
            void Add(string name, TimeSpan until) { if (now < until) parts.Add($"{name}（剩 {(until - now).TotalSeconds:0} 秒）"); }
            Add($"延迟 +{LatencyMs} ms", _latencyUntil);
            Add("没有新画面", _freezeUntil);
            Add("降到 720p", _lowResUntil);
            Add("画面变糊", _blurUntil);
            Add("网络重连中", _reconnectingUntil);
            if (_disconnectAt is not null) parts.Add("断开回到首页（等待模拟重进）");
            return "网络模拟中（测试用，只模拟助手看到的效果）" + (parts.Count > 0 ? "：" + string.Join("、", parts) : "：当前没有模拟效果");
        }
    }
}
