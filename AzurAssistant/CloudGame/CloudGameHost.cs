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
using AzurAssistant.Runtime;

namespace AzurAssistant.CloudGame;

public enum CloudPageStage { NotReady, NotInGame, Streaming, Reconnecting, Ended }

/// <summary>The game element as the page reports it. Native size is the stream size; X/Y/CssWidth/CssHeight are CSS pixels.</summary>
public sealed record CloudGameElement(string Kind, int Width, int Height, double X, double Y, double CssWidth, double CssHeight,
    long? DecodedFrames, bool? Paused, long Uid);

public sealed record CloudPageStatus(CloudPageStage Stage, string Description, CloudGameElement? Game, string Url,
    string Visibility, bool PageFocused, double InnerWidth, double InnerHeight, double DevicePixelRatio, long AnimationFrames);

/// <summary>Pixels from the page. <see cref="IsBgra"/> is false for page-read RGBA pixels.</summary>
internal sealed record CloudCapture(byte[] Pixels, bool IsBgra, int Width, int Height, long ViewportVersion, TimeSpan Timestamp);

internal sealed class CloudCaptureException(string message) : Exception(message);

/// <summary>Owns the embedded WebView2 for the cloud game: private profile, CDP calls on the UI thread, the read-only
/// page bridge, page state and browser data clearing. Shared by the frame source and the input backend.</summary>
public sealed partial class CloudGameHost : IDisposable
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private const int MaxFrameBytes = (CloudGameOptions.ReferenceWidth + CloudGameOptions.StreamTolerance)
        * (CloudGameOptions.ReferenceHeight + CloudGameOptions.StreamTolerance) * 4;
    private static readonly TimeSpan GameMissingGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CleanPageGrace = TimeSpan.FromSeconds(5);
    private const int MinGameWidth = 320;
    private const int MinGameHeight = 180;

    private readonly CloudBrowserProfile _profile;
    private readonly CancellationTokenSource _profileLifetime = new();
    private readonly Action<string> _log;
    private readonly CloudPageRules _rules;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private WebView2? _view;
    private CoreWebView2? _core;
    private CoreWebView2Environment? _environment;
    private CoreWebView2SharedBuffer? _buffer;
    private Dispatcher? _dispatcher;
    private CloudPageStatus _status = new(CloudPageStage.NotReady, "云游戏面板尚未就绪", null, "", "", false, 0, 0, 0, 0);
    private string? _fatal;
    private TimeSpan _fatalAt;
    private long _fatalUid = -1;
    private bool _hostNavigation;
    /// <summary>Set when a navigation starts; state reports are ignored until the new document says hello, so a late
    /// report from the old page cannot mark the new page as streaming.</summary>
    private bool _awaitingHello;
    private TimeSpan? _cleanNotInGameSince;
    private string? _initializationError;
    private long _viewportVersion;
    private string? _viewportKey;
    private CloudGameElement? _viewport;
    private bool _wasStreaming;
    private TimeSpan? _gameMissingSince;
    private long _captureId;
    private long _pendingId, _pendingViewportVersion;
    private TaskCompletionSource<CloudCapture>? _pending;
    private TimeSpan _pendingStarted;
    private int _bridgeFailures;
    private bool _useScreenshot;
    private long _lastDecoded = -1;
    private TimeSpan _lastDecodedChange = Now;
    private long _lastAnimationFrames = -1;
    private TimeSpan _lastAnimationChange = Now;
    private string _lastVisibility = "visible";
    private double _appliedScale;
    private bool _disposed;
    // Focus emulation makes the page believe it is focused while the window is covered. Automatic tasks need it;
    // manual play must not have it (the page would miss real blur events and Chromium still refuses pointer lock).
    private bool? _appliedFocusEmulation;
    private TimeSpan _settleUntil;
    private int _applyingEmulation;
    private bool _pointerLocked;
    private bool _automationLockNoted;
    private TimeSpan _lockChangedAt;

    public CloudGameHost(string dataRoot, Action<string> log)
    {
        _profile = CloudBrowserProfile.Resolve(dataRoot, AssistantPaths.Current);
        _log = CloudLog.WithPrefix(log);
        _rules = CloudPageRules.Load();
        Network = new CloudNetworkMonitor(this);
        Simulator = new CloudNetworkSimulator(this, log);
    }

    internal CloudNetworkMonitor Network { get; }
    /// <summary>Network simulation for testing; kept in memory only.</summary>
    internal CloudNetworkSimulator Simulator { get; }
    /// <summary>When the 1080p lock was last switched on; a smaller stream right after it is the normal switch.</summary>
    internal TimeSpan LockAppliedAt { get; private set; }
    /// <summary>True while the network pause gate holds a task; the keep-alive key is suppressed.</summary>
    internal bool NetworkPaused { get => _networkPaused; set => _networkPaused = value; }
    private volatile bool _networkPaused;

    public string DataDirectory => _profile.Target;
    public string CloudGameUrl => _rules.CloudGameUrl;
    public bool Lock1080p { get; private set; } = true;
    /// <summary>The WebView2 host window; frames carry it as their window handle.</summary>
    public nint SurfaceHandle { get; private set; }
    private volatile bool _initialized;
    public bool IsInitialized => _initialized;
    // WPF 最小化时，浏览器仍可能正常绘制。只有真正隐藏或停止刷新时才拦截操作。
    private volatile bool _minimized, _hidden;
    public bool IsHostMinimized { get => _minimized; internal set => _minimized = value; }
    internal bool IsHostHidden { get => _hidden; set => _hidden = value; }
    internal bool MinimizedStreamStalled => IsHostMinimized && (StallReason is not null || Network.CanvasStalled);
    internal bool IsSelfTestActive { get; set; }
    public string CaptureMethod => _useScreenshot ? "CDP 截图（备用）" : "页面内读取";
    public DateTimeOffset? LastAssistantInput { get; private set; }
    public event Action? StatusChanged;
    public event Action<string>? FatalRaised;
    internal event Action<JsonElement>? SelfTestEvent;
    /// <summary>Raised on the UI thread when automatic mode (tasks, self-test) starts or ends.</summary>
    internal event Action<bool>? AutomationModeChanged;
    /// <summary>Raised on the UI thread when the page reports a pointer lock change (true = locked).</summary>
    internal event Action<bool>? PointerLockChanged;
    /// <summary>Extra state of the assistant window (foreground, keyboard focus) appended to pointer-lock diagnostics.</summary>
    internal Func<string>? DiagnosticContext { get; set; }

    /// <summary>True while a task or the self-test drives the page: focus emulation is on and manual input is blocked.
    /// The real-time assist uses <see cref="CloudControlMode.Coexist"/> instead.</summary>
    public bool AutomationMode => ControlMode == CloudControlMode.Automation;
    public bool PointerLocked { get { lock (_gate) return _pointerLocked; } }

    /// <summary>True from a panel size change until the new scale is applied and the page has reported again;
    /// clicks computed in between would land in the wrong place.</summary>
    internal bool IsScaleSettling { get { lock (_gate) return _applyingEmulation > 0 || Now < _settleUntil; } }

    /// <remarks>Includes the network simulation while it is on.</remarks>
    public CloudPageStatus Status { get { lock (_gate) return Simulator.Overlay(_status); } }
    public string? FatalReason { get { lock (_gate) return _fatal; } }
    /// <summary>Whether the current failure allows an automatic re-entry (not for time used up or risk control).</summary>
    internal bool FatalResumable { get { lock (_gate) return _fatal is not null && _fatalResumable; } }
    private bool _fatalResumable;
    internal long ViewportVersion { get { lock (_gate) return _viewportVersion; } }
    internal CloudGameElement? Viewport { get { lock (_gate) return _viewport; } }
    public bool IsStreaming { get { lock (_gate) return _fatal is null && Simulator.Overlay(_status).Stage == CloudPageStage.Streaming; } }
    internal bool IsReadyForInput => IsStreaming && !IsHostHidden;

    /// <summary>Why fresh frames cannot be trusted right now (page throttled or video decoding stopped), or null.</summary>
    internal string? StallReason
    {
        get
        {
            lock (_gate)
            {
                var now = Now;
                if (_lastAnimationFrames >= 0 && now - _lastAnimationChange > TimeSpan.FromSeconds(2))
                    return "网页渲染已暂停（窗口可能被最小化，或被系统节流）";
                if (_lastDecoded >= 0 && now - _lastDecodedChange > TimeSpan.FromSeconds(3))
                    return "视频超过 3 秒没有新帧";
                return null;
            }
        }
    }

    public async Task InitializeAsync(WebView2 view, bool lock1080p, bool muted)
    {
        if (_view is not null) return;
        _view = view;
        _dispatcher = view.Dispatcher;
        Lock1080p = lock1080p;
        var stage = "检查 WebView2 运行时";
        var runtime = "未知";
        var token = _profileLifetime.Token;
        try
        {
            try { runtime = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (WebView2RuntimeNotFoundException)
            {
                FailInitialization("未找到 Microsoft Edge WebView2 运行时。请安装 Evergreen WebView2 运行时（https://go.microsoft.com/fwlink/p/?LinkId=2124703）后重启助手。");
                return;
            }
            stage = "准备云游戏登录目录";
            await Task.Run(() => _profile.PrepareAsync(_log, token), token);
            token.ThrowIfCancellationRequested();
            stage = "创建 WebView2 环境";
            _environment = await CoreWebView2Environment.CreateAsync(null, DataDirectory,
                new CoreWebView2EnvironmentOptions(CloudGameOptions.BrowserArguments));
            token.ThrowIfCancellationRequested();
            stage = "创建 WebView2 浏览器";
            await view.EnsureCoreWebView2Async(_environment);
            token.ThrowIfCancellationRequested();
            stage = "配置云游戏网页";
            _core = view.CoreWebView2;
            SurfaceHandle = ((HwndHost)view).Handle;
            _log($"WebView2 运行时版本 {runtime}；数据目录 {DataDirectory}");
            var settings = _core.Settings;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.IsPasswordAutosaveEnabled = false;
            // The cloud page has no use for the browser's own right-click menu (reload, save as, inspect…).
            settings.AreDefaultContextMenusEnabled = false;
            _core.IsMuted = muted;
            _core.SetVirtualHostNameToFolderMapping(CloudGameOptions.SelfTestHost, CloudGameOptions.AssetDirectory,
                CoreWebView2HostResourceAccessKind.Deny);
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(CloudGameOptions.AssetDirectory, "bridge.js")));
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(CloudGameOptions.AssetDirectory, "mousefix.js")));
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(CloudGameOptions.AssetDirectory, "overlay.js")));
            InitializePageFeatures();
            InitializeKeepAlive();
            _core.WebMessageReceived += OnWebMessage;
            _core.NavigationStarting += OnNavigationStarting;
            _core.NavigationCompleted += OnNavigationCompleted;
            _core.ScriptDialogOpening += OnScriptDialogOpening;
            _core.ProcessFailed += (_, e) => RaiseFatal($"浏览器进程异常（{e.ProcessFailedKind}），请点击面板的「刷新」重新进入云游戏");
            _core.PermissionRequested += (_, e) =>
            {
                if (e.PermissionKind is CoreWebView2PermissionKind.Microphone or CoreWebView2PermissionKind.Camera
                    or CoreWebView2PermissionKind.Geolocation or CoreWebView2PermissionKind.Notifications)
                    e.State = CoreWebView2PermissionState.Deny;
                _log($"网页请求权限：{e.PermissionKind}（{(e.IsUserInitiated ? "用户操作触发" : "网页自动请求")}）→ {(e.State == CoreWebView2PermissionState.Deny ? "已拒绝" : "按浏览器默认处理")}");
            };
            await ListenToBrowserWarningsAsync();
            _buffer = _environment.CreateSharedBuffer(MaxFrameBytes);
            view.SizeChanged += (_, _) => { BeginScaleChange(); _ = ApplyEmulationAsync(); };
            await ApplyEmulationAsync();
            token.ThrowIfCancellationRequested();
            _core.Navigate(_rules.CloudGameUrl);
            _initialized = true;
            SetStatus(_status with { Stage = CloudPageStage.NotInGame, Description = "正在打开云游戏页面" });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (_disposed) return;
            _log($"云游戏初始化失败（{stage}，0x{ex.HResult:X8}，WebView2 {runtime}，数据目录 {DataDirectory}）：{ex.Message}");
            var hint = InitializationHint(ex);
            FailInitialization($"{stage}失败（0x{ex.HResult:X8}）。{hint} 数据目录：{DataDirectory}。请保留原登录数据。");
        }
    }

    internal static string InitializationHint(Exception ex) => ex.HResult switch
    {
        unchecked((int)0x80070020) or unchecked((int)0x80070021) => "登录数据正被占用，请关闭其他助手和云游戏窗口后重试。",
        unchecked((int)0x80070005) => "无法访问登录数据，请检查旧目录的读取权限和当前用户目录的写入权限。",
        unchecked((int)0x8000FFFF) => "请关闭其他助手，检查当前用户目录能否写入，重启后仍失败请修复 WebView2 运行时。",
        _ => ex.Message
    };

    private void FailInitialization(string message)
    {
        _initializationError = message;
        _log(message);
        SetStatus(_status with { Stage = CloudPageStage.NotReady, Description = message });
        RaiseNotice(message, error: true);
    }

    /// <summary>A full navigation ends any running stream. Only a navigation the page did by itself is reported as a failure.</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        bool endedStream;
        lock (_gate)
        {
            // The mouse "back" side button (or Alt+Left) would leave the game page and end the stream. Only the
            // assistant itself may navigate away while a game picture is shown.
            if (e.NavigationKind == CoreWebView2NavigationKind.BackOrForward && !_hostNavigation && (_wasStreaming || IsSelfTestActive))
            {
                e.Cancel = true;
                _log($"已拦截网页的后退/前进跳转（例如鼠标侧键），避免串流被意外结束：{e.Uri}");
                return;
            }
            endedStream = _wasStreaming && !_hostNavigation && !IsSelfTestActive && Now >= _expectedEndUntil;
            _wasStreaming = false;
            _gameMissingSince = null;
            _viewport = null;
            // Element ids restart in every document, so a new page must always count as a new viewport.
            _viewportKey = null;
            _viewportVersion++;
            _lastDecoded = _lastAnimationFrames = -1;
            _fatalUid = -1;
            _hostNavigation = false;
            _awaitingHello = true;
            _cleanNotInGameSince = null;
            _sensitivityApplied = false;
        }
        Network.ResetStream();
        OnVirtualLockReleased();
        if (endedStream) RaiseFatal($"云游戏页面发生跳转或刷新，串流已结束（{e.Uri}）");
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        lock (_gate) { _awaitingHello = false; _pointerLocked = false; }
        EndHostNavigation();
        var url = _core?.Source ?? "";
        _loadedUrl = e.IsSuccess ? url : null;
        _log(e.IsSuccess ? $"页面加载完成：{url}" : $"页面加载失败（{e.WebErrorStatus}）：{url}");
        _appliedFocusEmulation = null;
        await ApplyEmulationAsync();
    }

    private bool _networkReportFailed;

    private void SetStatus(CloudPageStatus status)
    {
        lock (_gate) _status = status;
        StatusChanged?.Invoke();
    }

    /// <param name="resumable">Whether a task may re-enter the game afterwards. Page rules mark each text;
    /// the assistant's own findings (picture gone, page jump, browser crash) are resumable.</param>
    internal void RaiseFatal(string reason, bool resumable = true)
    {
        if (!reason.StartsWith("浏览器进程异常", StringComparison.Ordinal) && SuppressExpectedFatal(reason)) return;
        lock (_gate)
        {
            if (_fatal is not null) return;
            _fatal = reason;
            _fatalResumable = resumable;
            _fatalAt = Now;
            _fatalUid = _viewport?.Uid ?? -1;
            if (_status.Stage != CloudPageStage.NotReady) _status = _status with { Stage = CloudPageStage.Ended, Description = "已结束：" + reason };
        }
        var idle = LastAssistantInput is { } last ? $"；距离助手最后一次操作 {(DateTimeOffset.Now - last).TotalMinutes:0.0} 分钟（如期间你没有手动操作，可据此估算挂机踢出时长）" : "";
        _log($"状态：{reason}{(IsSelfTestActive ? "（自检模拟）" : "")}{idle}");
        FatalRaised?.Invoke(reason);
        StatusChanged?.Invoke();
    }

    internal void ClearFatal()
    {
        lock (_gate) _fatal = null;
        StatusChanged?.Invoke();
    }

    internal void ThrowIfInitializationFailed()
    {
        if (_initializationError is { } error) throw new InvalidOperationException(error);
    }

    internal void ThrowIfFatal()
    {
        ThrowIfInitializationFailed();
        if (FatalReason is { } reason) throw new InvalidOperationException($"云游戏已断开：{reason}。请在右侧面板处理后重新进入游戏。");
    }

    /// <summary>Hard failures throw InvalidOperationException; recoverable states throw InputUnavailableException.</summary>
    internal void EnsureInputReady()
    {
        ThrowIfFatal();
        if (_core is null) throw new InvalidOperationException("云游戏面板尚未就绪。");
        if (IsHostHidden) throw new InputUnavailableException("云游戏窗口已隐藏，请重新显示窗口。");
        var status = Status;
        if (status.Stage == CloudPageStage.Reconnecting) throw new InputUnavailableException("云游戏网络重连中，等待恢复。");
        if (status.Stage != CloudPageStage.Streaming)
            throw new InvalidOperationException($"云游戏尚未进入游戏画面（{status.Description}）。请先在右侧云游戏面板登录、开始游戏并进入大世界，然后再运行。");
    }

    internal void NoteInput() => LastAssistantInput = DateTimeOffset.Now;

    internal void Log(string message) => _log(message);

    /// <summary>Stream size of the last captured frame (frames themselves always report 1920×1080).</summary>
    internal (int Width, int Height)? LastCaptureSize { get; set; }

    private Task<T> OnUi<T>(Func<Task<T>> action)
    {
        var dispatcher = _dispatcher ?? throw new InvalidOperationException(_initializationError ?? "云游戏面板尚未就绪。");
        if (_core is null) throw new InvalidOperationException(_initializationError ?? "云游戏面板尚未就绪。");
        return dispatcher.CheckAccess() ? action() : dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _initialized = false;
        _profileLifetime.Cancel();
        _profileLifetime.Dispose();
        _pending?.TrySetCanceled();
        _buffer?.Dispose();
        _buffer = null;
    }
}
