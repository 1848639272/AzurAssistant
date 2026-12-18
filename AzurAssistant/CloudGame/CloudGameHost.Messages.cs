using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AzurAssistant.Contracts;

namespace AzurAssistant.CloudGame;

/// <summary>Messages from the page bridge: pointer lock, perf, rules and shared buffer, page state.</summary>
public sealed partial class CloudGameHost
{
    private bool IsTrusted(string? source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return false;
        var origin = uri.GetLeftPart(UriPartial.Authority);
        return _rules.TrustedOrigins.Any(o => string.Equals(o.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase));
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsTrusted(e.Source)) return;
        JsonElement message;
        try { using var document = JsonDocument.Parse(e.WebMessageAsJson); message = document.RootElement.Clone(); }
        catch (JsonException) { return; }
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var type)) return;
        switch (type.GetString())
        {
            case "hello":
                lock (_gate) _awaitingHello = false;
                SendRulesAndBuffer();
                SendMouseFix();
                ResendOverlay();
                SendCaptureMode();
                SendPerfInterval();
                break;
            case "state":
                bool stale;
                lock (_gate) stale = _awaitingHello;
                if (!stale) { OnInputFocus(message); OnState(message); }
                break;
            case "frame": OnFrame(message); break;
            case "selftest-event": SelfTestEvent?.Invoke(message); break;
            case "lock": OnLockMessage(message); break;
            case "pagefocus":
                if (!AutomationMode && Status.Stage == CloudPageStage.Streaming && message.TryGetProperty("focused", out var focused))
                {
                    var wasLocked = message.TryGetProperty("locked", out var l) && l.ValueKind == JsonValueKind.True;
                    if (focused.ValueKind == JsonValueKind.False && (wasLocked || PointerLocked))
                        _log($"网页失去焦点（锁定中）：鼠标锁定会被解除，云游戏会补发一次 Esc{Context()}");
                }
                break;
            case "perf": OnPerf(message); break;
            case "capture-fallback":
                _log($"截图：网页后台线程读取画面不可用（{Str(message, "reason")}），已改回网页主线程读取（旧方式，每帧会让网页卡 20–50 毫秒）");
                break;
            case "mousefix-stats": OnMouseFixStats(message); break;
            case "vlock-request": OnVirtualLockRequest(message); break;
            case "vlock-release": OnVirtualLockReleased(); break;
            case "inputfocus": OnInputFocus(message); break;
            case "overlay-state": OnOverlayState(message); break;
            case "assist-watchdog": OnAssistWatchdog(message); break;
            case "notice-state": OnNoticeState(message); break;
        }
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static double Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    /// <summary>Pointer lock results reported by the page bridge. These lines decide which root cause applies.</summary>
    private void OnLockMessage(JsonElement m)
    {
        var ev = Str(m, "ev");
        var pageFocus = Bool(m, "focus") ? "有" : "无";
        bool? changedTo = null;
        switch (ev)
        {
            case "change":
            {
                var locked = Bool(m, "locked");
                TimeSpan held;
                lock (_gate)
                {
                    held = Now - _lockChangedAt;
                    _lockChangedAt = Now;
                    if (_pointerLocked != locked) changedTo = locked;
                    _pointerLocked = locked;
                }
                _log(locked
                    ? $"指针锁定：成功（元素 {Str(m, "target")}，网页焦点={pageFocus}）{Context()}"
                    : $"指针锁定：已解除（锁定了 {held.TotalSeconds:0.0} 秒，网页焦点={pageFocus}；按住 Alt、按 Esc 或焦点被抢走都会解除）{Context()}");
                break;
            }
            case "error" when AutomationMode:
                // The game asks to hide and lock the mouse whenever a menu closes. Tasks click inside the page and
                // need no lock, so the assistant refuses on purpose; say so once per task instead of every time.
                if (!_automationLockNoted)
                {
                    _automationLockNoted = true;
                    _log("任务运行中游戏请求锁定鼠标：助手按设计不锁定（任务在网页内部点击，不需要锁定鼠标，不影响任务）。本次任务不再重复记录");
                }
                break;
            case "error":
                _log($"指针锁定：被浏览器拒绝（pointerlockerror，网页焦点={pageFocus}，当前元素 {Str(m, "active")}，" +
                    $"距上次鼠标按下 {Number(m, "sinceDown") / 1000:0.0} 秒）{Context()}");
                _ = AssistPointerLockAsync(Number(m, "sinceDown"), Str(m, "last"));
                break;
            case "rejected":
                _log($"指针锁定：请求被拒绝，原因：{Str(m, "text")}（网页焦点={pageFocus}）{Context()}");
                _ = AssistPointerLockAsync(Number(m, "sinceDown"), Str(m, "last"));
                break;
        }
        if (changedTo == true) _assistAttempts = 0;
        if (changedTo is { } value) PointerLockChanged?.Invoke(value);
    }

    private void OnPerf(JsonElement m)
    {
        if (IsSelfTestActive) return;
        var video = Number(m, "videoFps");
        var dropped = Number(m, "dropped");
        var longTasks = Number(m, "longTasks");
        _log($"性能（过去 {Number(m, "seconds"):0} 秒）：视频 {(video >= 0 ? $"{video:0.#} fps" : "未知")}，" +
            $"丢帧 {(dropped >= 0 ? $"{dropped:0}" : "未知")}，网页渲染 {Number(m, "raf"):0.#} fps，" +
            $"网页主线程卡顿（超过 50 ms 的长任务）{(longTasks >= 0 ? $"{longTasks:0} 次共 {Number(m, "longTaskMs"):0} ms" : "未知")}，" +
            $"渲染间隔超过 33 ms {Number(m, "gaps33"):0} 次、超过 50 ms {Number(m, "gaps50"):0} 次（最长 {Number(m, "maxGap"):0} ms），" +
            (Number(m, "inputs") > 0 ? $"你的按键鼠标等待处理 {Number(m, "inputP50"):0.#} / {Number(m, "inputP95"):0.#} / {Number(m, "inputMax"):0.#} ms（中位 / 95% / 最大，{Number(m, "inputs"):0} 次），"
                : "这段时间没有你的按键鼠标，") +
            $"截图方式={(Str(m, "capture") == "main" ? "网页主线程" : "自动")}（后台线程：{Str(m, "worker")}），" +
            $"锁定={(Bool(m, "locked") ? "是" : "否")}，控制状态={ControlModeName}");
    }

    /// <summary>The page writes its performance line every 30 seconds during the real-time assist, every minute otherwise.</summary>
    private void SendPerfInterval()
    {
        try { _core?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "perf-interval", seconds = CoexistMode ? 30 : 60 })); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private void SendRulesAndBuffer()
    {
        if (_core is null || _buffer is null || !IsTrusted(_core.Source)) return;
        try
        {
            static object Texts(CloudTextRule[] rules) => rules.Select(r => new { text = r.Text }).ToArray();
            _core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "rules",
                rules = new
                {
                    gameElementIds = _rules.GameElementIds, disconnectedClassPrefix = _rules.DisconnectedClassPrefix,
                    fatal = Texts(_rules.Fatal), transient = Texts(_rules.Transient), notInGame = Texts(_rules.NotInGame)
                }
            }));
            _core.PostSharedBufferToScript(_buffer, CoreWebView2SharedBufferAccess.ReadWrite, "{\"type\":\"buffer\"}");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _log($"向页面发送截图缓冲区失败：{ex.Message}");
        }
    }

    private static CloudGameElement? ParseGame(JsonElement message)
    {
        if (!message.TryGetProperty("game", out var g) || g.ValueKind != JsonValueKind.Object) return null;
        static double D(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        long? frames = g.TryGetProperty("frames", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : null;
        bool? paused = g.TryGetProperty("paused", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
        return new CloudGameElement(g.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "", (int)D(g, "w"), (int)D(g, "h"),
            D(g, "x"), D(g, "y"), D(g, "cw"), D(g, "ch"), frames, paused, (long)D(g, "uid"));
    }

    private static (string Text, string Snippet)[] Hits(JsonElement message, string name)
    {
        if (!message.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) return [];
        return array.EnumerateArray().Select(h => (h.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "",
            h.TryGetProperty("snippet", out var s) ? s.GetString() ?? "" : "")).Where(h => h.Item1.Length > 0).ToArray();
    }

    private static string ViewportKey(CloudGameElement game) =>
        $"{game.Uid}|{game.Kind}|{game.Width}x{game.Height}|{Math.Round(game.X)},{Math.Round(game.Y)},{Math.Round(game.CssWidth)},{Math.Round(game.CssHeight)}";

    private void OnState(JsonElement m)
    {
        var now = Now;
        var game = ParseGame(m);
        // A WebRTC <video> reports 2×2 before its first decoded frame; that is not a game picture yet.
        if (game is { Width: < MinGameWidth } or { Height: < MinGameHeight }) game = null;
        var fatal = Hits(m, "fatal");
        var transient = Hits(m, "transient");
        var notInGame = Hits(m, "notInGame");
        var disconnected = m.TryGetProperty("disconnected", out var d) ? d.GetString() ?? "" : "";
        var visibility = m.TryGetProperty("visibility", out var v) ? v.GetString() ?? "" : "";
        var focused = m.TryGetProperty("focus", out var fo) && fo.ValueKind == JsonValueKind.True;
        var url = m.TryGetProperty("href", out var h) ? h.GetString() ?? "" : "";
        static double Num(JsonElement e, string n) => e.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
        var raf = (long)Num(m, "raf");
        if (!(m.TryGetProperty("hasBuffer", out var hb) && hb.ValueKind == JsonValueKind.True)) SendRulesAndBuffer();

        if (fatal.Length > 0)
        {
            var rule = _rules.Fatal.First(r => r.Text == fatal[0].Text);
            RaiseFatal($"{rule.Reason}（页面提示：{fatal[0].Snippet}）", rule.Resumable);
        }
        else if (disconnected.Length > 0 && (_wasStreaming || game is not null))
            RaiseFatal($"云游戏连接已断开（页面提示：{disconnected}）");

        CloudPageStage stage;
        string description;
        string? viewportLog = null;
        bool newStream;
        lock (_gate)
        {
            _stateReports++;
            newStream = game is not null && _viewport?.Uid != game.Uid;
            if (newStream) _lastDecoded = -1;
            if (game is not null)
            {
                _gameMissingSince = null;
                if (game.DecodedFrames is { } decoded) { if (decoded != _lastDecoded) { _lastDecoded = decoded; _lastDecodedChange = now; } }
                else _lastDecoded = -1;
                var key = ViewportKey(game);
                if (key != _viewportKey)
                {
                    _viewportKey = key;
                    _viewportVersion++;
                    viewportLog = $"检测到游戏画面：元素={game.Kind}，码流 {game.Width}×{game.Height}，网页区域 ({game.X:0.#},{game.Y:0.#},{game.CssWidth:0.#}×{game.CssHeight:0.#})，截图方式={CaptureMethod}";
                }
                _viewport = game;
            }
            else
            {
                _lastDecoded = -1;
                // The assistant ended (or restarts) the stream itself: the old stream is simply over.
                if (now < _expectedEndUntil) { _wasStreaming = false; _gameMissingSince = null; }
                else if (_wasStreaming) _gameMissingSince ??= now;
            }
            if (raf != _lastAnimationFrames) { _lastAnimationFrames = raf; _lastAnimationChange = now; }

            if (_fatal is not null)
            {
                // Only a new game element (a new stream) without disconnect text recovers; a frozen old element does not.
                if (game is not null && game.Uid != _fatalUid && fatal.Length == 0 && disconnected.Length == 0
                    && now - _fatalAt > TimeSpan.FromSeconds(5) && !IsSelfTestActive)
                {
                    _log($"画面已恢复（{_fatal} 之后），可以重新运行任务");
                    _fatal = null;
                }
                // Back on a clean page (start page, login, queue) with no game and no failure text: the old stream is
                // gone and tasks are refused as "not in game" anyway, so stop reporting the old failure.
                else if (game is null && fatal.Length == 0 && disconnected.Length == 0 && transient.Length == 0 && !IsSelfTestActive)
                {
                    _cleanNotInGameSince ??= now;
                    if (now - _cleanNotInGameSince.Value > CleanPageGrace && now - _fatalAt > CleanPageGrace)
                    {
                        _log($"页面已回到未进入游戏的状态，解除「{_fatal}」。进入游戏后可以重新运行任务");
                        _fatal = null;
                        _wasStreaming = false;
                        _gameMissingSince = null;
                    }
                }
                else _cleanNotInGameSince = null;
            }
            else _cleanNotInGameSince = null;
            if (_fatal is not null) { stage = CloudPageStage.Ended; description = "已结束：" + _fatal; }
            else if (transient.Length > 0) { stage = CloudPageStage.Reconnecting; description = transient[0].Text; }
            else if (game is not null) { stage = CloudPageStage.Streaming; description = "游戏中"; _wasStreaming = true; }
            else if (notInGame.Length > 0) { stage = CloudPageStage.NotInGame; description = notInGame[0].Text; }
            else { stage = CloudPageStage.NotInGame; description = "未进入游戏画面（登录、排队或尚未开始游戏）"; }
            if (stage == CloudPageStage.NotInGame && _viewport is not null)
            {
                _viewport = null;
                _viewportKey = null;
                _viewportVersion++;
            }
        }
        if (newStream) Network.ResetStream();
        if (viewportLog is not null) _log(viewportLog);
        // While the page shows 「网络重连中」 in a guarded run, a missing picture is part of the reconnect and the network pause
        // gate decides. Once the page stops reconnecting without a picture, it counts again.
        if (_wasStreaming && game is null && !IsSelfTestActive && _gameMissingSince is { } since && now - since > GameMissingGrace && FatalReason is null
            && !(NetworkGuardActive && stage == CloudPageStage.Reconnecting))
            RaiseFatal("云游戏画面已消失（串流可能已结束、页面被刷新或被踢下线）");
        if (visibility != _lastVisibility)
        {
            if (visibility == "hidden") _log("警告：网页报告为不可见（visibilityState=hidden），云游戏画面可能暂停。请不要最小化助手窗口。");
            else if (_lastVisibility == "hidden") _log("网页已恢复可见");
            _lastVisibility = visibility;
        }
        SetStatus(new CloudPageStatus(stage, description, game, url, visibility, focused, Num(m, "innerWidth"), Num(m, "innerHeight"), Num(m, "dpr"), raf));
        if (Num(m, "dpr") > 0 && _appliedScale <= 0) _pageDpr = Num(m, "dpr");
        if (stage == CloudPageStage.Streaming && !_sensitivityApplied) { _sensitivityApplied = true; _ = ApplyMouseSensitivityAsync("进入游戏画面"); }
        // The network monitor must never break the page state.
        try { Network.OnPageReport(Simulator.AdjustPage(CloudPageNetwork.Parse(Str(m, "net"))), CloudPageMenu.Parse(m)); }
        catch (Exception ex)
        {
            if (!_networkReportFailed) _log($"网络数据处理出错（不影响页面状态）：{ex}");
            _networkReportFailed = true;
        }
    }
}
