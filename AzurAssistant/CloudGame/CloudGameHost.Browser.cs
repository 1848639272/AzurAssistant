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

/// <summary>Who drives the cloud game page right now.</summary>
public enum CloudControlMode
{
    Manual,
    /// <summary>A task or the self-test drives the page: manual input is blocked, focus emulation is on.</summary>
    Automation,
    /// <summary>The real-time assist runs while the user keeps playing: nothing is blocked, the page stays at 1920×1080,
    /// and the assistant only clicks or presses keys when the user's input allows it (CloudCoexistGuard).</summary>
    Coexist
}

/// <summary>Browser view setup: 1080p scale emulation, control mode (manual / automation / coexist), browser warnings, navigation and cache commands.</summary>
public sealed partial class CloudGameHost
{
    /// <summary>A panel size change invalidates every observation until the new scale is in place.</summary>
    private void BeginScaleChange()
    {
        lock (_gate)
        {
            _viewportVersion++;
            _settleUntil = Now + TimeSpan.FromMilliseconds(700);
        }
    }

    /// <summary>The 1080p lock applies only while the assistant drives the page: scaled down to the panel, Chromium enlarges
    /// real mouse movement by 1/scale, so manual play shows the page at its real size. Coexist mode always locks because
    /// recognition needs the 1920×1080 stream; it turns with the real mouse (see TurningDpr).</summary>
    private bool EmulationWanted => Lock1080p && AutomationMode || ControlMode == CloudControlMode.Coexist;

    /// <summary>Fixes the page at 1920×1080 CSS pixels (device pixel ratio 1) and scales it to the panel.</summary>
    private async Task ApplyEmulationAsync()
    {
        if (_core is null || _view is null || _disposed) return;
        lock (_gate) _applyingEmulation++;
        try
        {
            if (EmulationWanted)
            {
                var width = _view.ActualWidth;
                if (width < 50) return;
                var scale = Math.Round(width / CloudGameOptions.ReferenceWidth, 4);
                await _core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", JsonSerializer.Serialize(new
                {
                    width = CloudGameOptions.ReferenceWidth, height = CloudGameOptions.ReferenceHeight, deviceScaleFactor = 1,
                    mobile = false, scale, screenWidth = CloudGameOptions.ReferenceWidth, screenHeight = CloudGameOptions.ReferenceHeight
                }));
                if (Math.Abs(scale - _appliedScale) > 0.0001)
                {
                    if (_appliedScale <= 0) LockAppliedAt = Now;
                    _appliedScale = scale;
                    _log($"1080p 画面锁定：已应用 (1920×1080, scale={scale:0.###})");
                }
            }
            else
            {
                await _core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
                if (_appliedScale > 0)
                    _log(Lock1080p ? "1080p 画面锁定：已暂停（手动游玩时网页按实际大小显示，转视角灵敏度与 Edge 一致；任务开始时自动恢复）"
                        : "1080p 画面锁定：已关闭");
                _appliedScale = 0;
            }
            await ApplyFocusEmulationAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _log($"应用画面锁定失败：{ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _applyingEmulation--;
                // Frames captured while the old scale was still in place must not be used for clicks.
                _viewportVersion++;
                _settleUntil = Now + TimeSpan.FromMilliseconds(600);
            }
        }
    }

    /// <summary>Sends focus emulation only when it changes; re-sending it on every resize could disturb the real focus.</summary>
    private async Task ApplyFocusEmulationAsync()
    {
        var wanted = AutomationMode;
        if (_core is null || _appliedFocusEmulation == wanted) return;
        await _core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", wanted ? "{\"enabled\":true}" : "{\"enabled\":false}");
        _appliedFocusEmulation = wanted;
        _log(wanted ? "焦点仿真：已打开（自动操作期间，窗口被遮挡也能收到按键）" : "焦点仿真：已关闭（手动游玩，与 Edge 一致）");
    }

    public CloudControlMode ControlMode { get; private set; }
    internal string ControlModeName => ControlMode switch
    {
        CloudControlMode.Automation => "自动", CloudControlMode.Coexist => "共存（实时辅助）", _ => "手动"
    };

    /// <summary>Raised on the UI thread after the control mode changed.</summary>
    internal event Action<CloudControlMode>? ControlModeChanged;

    /// <summary>The mode of the next run, set by CloudGameComposition.ValidateStart, which every upstream start passes through.</summary>
    internal CloudControlMode NextRunMode { get; set; } = CloudControlMode.Automation;

    /// <summary>Enters the mode of the starting run (task preparation, resume after pause). The self-test keeps its own.</summary>
    internal async Task EnterRunModeAsync()
    {
        if (IsSelfTestActive) { if (!AutomationMode) await SetControlModeAsync(CloudControlMode.Automation); return; }
        if (ControlMode != NextRunMode) await SetControlModeAsync(NextRunMode);
    }

    /// <summary>Tasks and the self-test switch this on before sending input; the window switches it off once nothing runs.</summary>
    internal Task SetAutomationModeAsync(bool on) => SetControlModeAsync(on ? CloudControlMode.Automation : CloudControlMode.Manual);

    /// <summary>Switches between manual play, automatic mode (manual input blocked, focus emulation on) and coexist mode
    /// (the user keeps playing at 1080p, no focus emulation).</summary>
    internal Task SetControlModeAsync(CloudControlMode mode) => OnUi(async () =>
    {
        if (ControlMode == mode) return 0;
        var emulatedBefore = EmulationWanted;
        var previous = ControlMode;
        ControlMode = mode;
        if (mode == CloudControlMode.Automation) { _automationLockNoted = false; ExitVirtualLock(); }
        _log(mode switch
        {
            CloudControlMode.Automation => "自动模式：开始（任务或自检正在操作游戏，已暂时屏蔽手动操作）",
            CloudControlMode.Coexist => "控制状态：共存（实时辅助运行中，可以同时手动游玩；画面锁定 1080p，不屏蔽手动操作，不开焦点仿真）",
            _ => previous == CloudControlMode.Coexist ? "控制状态：手动（实时辅助已结束）" : "自动模式：结束（可以继续手动游玩）"
        });
        if (previous == CloudControlMode.Automation || mode == CloudControlMode.Automation)
            AutomationModeChanged?.Invoke(mode == CloudControlMode.Automation);
        ControlModeChanged?.Invoke(mode);
        SendPerfInterval();
        var changesLayout = emulatedBefore != EmulationWanted && _view is not null;
        long reportsBefore;
        lock (_gate) reportsBefore = _stateReports;
        // Only a switch of the 1080p lock reflows the page; marking the geometry as changing otherwise fails the next
        // observation for nothing.
        if (changesLayout) BeginScaleChange();
        // Re-applying an unchanged lock would mark the game area as changed, and upstream's navigation stops on that.
        if (changesLayout || !EmulationWanted) await ApplyEmulationAsync();
        else await ApplyFocusEmulationAsync();
        // Switching the 1080p lock reflows the page. Wait for the page to report the new game area twice, so the
        // first observation of a task never uses the old geometry.
        if (changesLayout)
        {
            var started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            {
                lock (_gate) if (_stateReports >= reportsBefore + 2) break;
                await Task.Delay(50);
            }
            BeginScaleChange();
        }
        return 0;
    });

    private long _stateReports;

    internal bool IsPlayLabActive { get; set; }

    /// <summary>Browser-side warnings (interventions, violations) that mention pointer lock go to the log.</summary>
    private async Task ListenToBrowserWarningsAsync()
    {
        if (_core is null) return;
        try
        {
            _core.GetDevToolsProtocolEventReceiver("Log.entryAdded").DevToolsProtocolEventReceived += (_, e) =>
            {
                try
                {
                    using var document = JsonDocument.Parse(e.ParameterObjectAsJson);
                    if (!document.RootElement.TryGetProperty("entry", out var entry)) return;
                    var text = entry.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    if (text.Contains("pointer lock", StringComparison.OrdinalIgnoreCase) || text.Contains("pointerlock", StringComparison.OrdinalIgnoreCase))
                        _log($"浏览器提示（指针锁定）：{text[..Math.Min(text.Length, 300)]}{Context()}");
                }
                catch (JsonException) { }
            };
            await _core.CallDevToolsProtocolMethodAsync("Log.enable", "{}");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _log($"无法监听浏览器提示：{ex.Message}");
        }
    }

    private string Context()
    {
        var extra = DiagnosticContext?.Invoke();
        return $"；焦点仿真={(_appliedFocusEmulation == true ? "开" : "关")}，1080p={(_appliedScale > 0 ? $"锁定 scale={_appliedScale:0.###}" : "按实际大小")}" +
            (string.IsNullOrEmpty(extra) ? "" : "，" + extra);
    }

    public Task SetLock1080pAsync(bool value) => OnUi(async () => { Lock1080p = value; await ApplyEmulationAsync(); return 0; });

    public void SetMuted(bool muted) { if (_core is not null) _core.IsMuted = muted; }

    public Task NavigateCloudAsync() => OnUi(async () => { _loadedUrl = null; await BeginHostNavigationAsync(); _core?.Navigate(_rules.CloudGameUrl); return 0; });
    internal Task NavigateSelfTestAsync(string query = "") => OnUi(async () => { _loadedUrl = null; await BeginHostNavigationAsync(); _core?.Navigate(CloudGameOptions.SelfTestUrl + query); return 0; });

    /// <summary>The address of the last completed navigation; null from the moment the assistant starts one. Until
    /// NavigationStarting the old page still reports its stream, so stream state alone could accept the old page.</summary>
    internal string? LoadedUrl => _loadedUrl;
    private volatile string? _loadedUrl;
    public Task ReloadAsync() => OnUi(async () => { await BeginHostNavigationAsync(); _core?.Reload(); return 0; });

    /// <summary>Navigations the assistant starts must not show the browser's 「离开此网站？」 dialog, which would block the
    /// forced end of a frozen game. The page's leave prompt is switched off, and while the navigation runs a leave question
    /// is answered with "leave"; other dialogs are not shown.</summary>
    private async Task BeginHostNavigationAsync()
    {
        _hostNavigation = true;
        if (_core is null) return;
        _leavingWithoutPrompt = true;
        try { _core.Settings.AreDefaultScriptDialogsEnabled = false; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        try
        {
            // A frozen page may never answer; never wait more than a second.
            var script = _core.ExecuteScriptAsync(
                "window.onbeforeunload=null;window.addEventListener('beforeunload',function(e){e.stopImmediatePropagation();},true);");
            await Task.WhenAny(script, Task.Delay(1000));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload)
        {
            e.Accept();
            _log("网页询问「是否离开此网站」：助手正在结束或刷新页面，已自动选择离开");
        }
        else _log($"网页在助手刷新页面时弹出对话框（{e.Kind}：{e.Message}），未显示");
    }

    /// <summary>After the navigation the browser shows the page's own dialogs again, as before.</summary>
    private void EndHostNavigation()
    {
        if (!_leavingWithoutPrompt || _core is null) return;
        _leavingWithoutPrompt = false;
        try { _core.Settings.AreDefaultScriptDialogsEnabled = true; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private bool _leavingWithoutPrompt;

    public Task ClearCacheAsync() => OnUi(async () =>
    {
        RequireCore();
        await _core!.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache | CoreWebView2BrowsingDataKinds.CacheStorage
            | CoreWebView2BrowsingDataKinds.ServiceWorkers | CoreWebView2BrowsingDataKinds.DownloadHistory);
        _log("已清理浏览器缓存（保留登录信息），正在刷新页面");
        await BeginHostNavigationAsync();
        _core.Reload();
        return 0;
    });

    public Task ClearAllDataAsync() => OnUi(async () =>
    {
        RequireCore();
        await _core!.Profile.ClearBrowsingDataAsync();
        _log("已清除全部浏览器数据（包括登录信息），需要重新登录");
        await BeginHostNavigationAsync();
        _core.Navigate(_rules.CloudGameUrl);
        return 0;
    });

    private void RequireCore()
    {
        if (_core is null) throw new InvalidOperationException(_initializationError ?? "云游戏面板尚未就绪。");
    }
}
