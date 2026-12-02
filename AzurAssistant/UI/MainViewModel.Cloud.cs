using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>Cloud game mode settings. The running mode is fixed at start-up; a changed mode applies after a restart.</summary>
public sealed partial class MainViewModel
{
    private string _runningGameMode = GameModes.Local;

    public string RunningGameMode
    {
        get => _runningGameMode;
        internal set { _runningGameMode = value; Notify(string.Empty); }
    }

    public bool IsCloudRunning => GameModes.IsCloud(RunningGameMode);
    public string TargetLabel => IsCloudRunning ? "云游戏（官方网页）" : "AzurPromilia.exe";

    public bool IsCloudModeSelected
    {
        get => Settings.IsCloudMode;
        set { if (value && !Settings.IsCloudMode) SaveSettings(Settings with { GameMode = GameModes.Cloud }); }
    }

    public bool IsLocalModeSelected
    {
        get => !Settings.IsCloudMode;
        set { if (value && Settings.IsCloudMode) SaveSettings(Settings with { GameMode = GameModes.Local }); }
    }

    public bool ModeChangePending => Settings.IsCloudMode != IsCloudRunning;

    public string GameModeHint => ModeChangePending
        ? $"已选择「{(Settings.IsCloudMode ? "云游戏" : "本地客户端")}」，重启助手后生效。"
        : IsCloudRunning
            ? "当前为云游戏模式：游戏画面显示在窗口右侧，任务在浏览器内部操作，窗口可以被遮挡但不能最小化。"
            : "当前为本地客户端模式。";

    public bool CloudLock1080p
    {
        get => Settings.CloudLock1080p;
        set { if (SaveSettings(Settings with { CloudLock1080p = value })) CloudLock1080pChanged?.Invoke(value); }
    }

    internal event Action<bool>? CloudLock1080pChanged;
    internal int CloudPanelWidthSetting => Settings.CloudPanelWidth;
    internal bool CloudGameMutedSetting => Settings.CloudGameMuted;
    internal void SaveCloudMuted(bool muted) => SaveSettings(Settings with { CloudGameMuted = muted });
    internal void SaveCloudPanelWidth(int width) { if (width > 0 && width != Settings.CloudPanelWidth) SaveSettings(Settings with { CloudPanelWidth = width }); }
    internal bool IsAnyTaskRunning => IsBusy;
    /// <summary>The run in progress is the real-time assist (cloud coexist mode: the user may keep playing).</summary>
    internal bool IsRealtimeRunning => automation?.RunningRealtimeSelection is not null;

    internal bool CloudSidebarCollapsedSetting => Settings.CloudSidebarCollapsed;
    internal void SaveCloudSidebarCollapsed(bool collapsed) { if (collapsed != Settings.CloudSidebarCollapsed) SaveSettings(Settings with { CloudSidebarCollapsed = collapsed }); }

    public string CloudCollapseHotkeyText => Settings.CloudCollapseHotkey;
    public string CloudFullscreenHotkeyText => Settings.CloudFullscreenHotkey;
    /// <summary>The effective 「记录当前点」 key; F7 when unset.</summary>
    public string CloudRecordPointHotkeyText => CloudHotkeys.RecordPoint.Text;
    private string? _cloudHotkeyError;
    public string? CloudHotkeyError { get => _cloudHotkeyError; private set { _cloudHotkeyError = value; Notify(nameof(CloudHotkeyError)); Notify(nameof(HasCloudHotkeyError)); } }
    public bool HasCloudHotkeyError => !string.IsNullOrEmpty(_cloudHotkeyError);
    internal event Action? CloudHotkeysChanged;

    /// <summary>The cloud shortcuts in effect; invalid or conflicting saved values fall back to F8 / F11 / F7.</summary>
    internal CloudGame.CloudHotkeySet CloudHotkeys =>
        CloudGame.CloudHotkeySet.TryParse(Settings.CloudCollapseHotkey, Settings.CloudFullscreenHotkey, Settings.CloudRecordPointHotkey,
            Settings.PauseHotkey, Settings.StopHotkey, out var set, out _) ? set : CloudGame.CloudHotkeySet.Default;

    /// <summary>Saves one cloud shortcut ("collapse", "fullscreen", "record") after checking it against the others.</summary>
    internal bool RecordCloudHotkey(string target, string value)
    {
        var c = target == "collapse" ? value : Settings.CloudCollapseHotkey;
        var f = target == "fullscreen" ? value : Settings.CloudFullscreenHotkey;
        var r = target == "record" ? value : Settings.CloudRecordPointHotkey;
        if (!CloudGame.CloudHotkeySet.TryParse(c, f, r, Settings.PauseHotkey, Settings.StopHotkey, out var set, out var error))
        { CloudHotkeyError = error; return false; }
        CloudHotkeyError = null;
        if (SaveSettings(Settings with { CloudCollapseHotkey = set.Collapse.Text, CloudFullscreenHotkey = set.Fullscreen.Text, CloudRecordPointHotkey = set.RecordPoint.Text }))
        {
            Notify(nameof(CloudCollapseHotkeyText));
            Notify(nameof(CloudFullscreenHotkeyText));
            Notify(nameof(CloudRecordPointHotkeyText));
            CloudHotkeysChanged?.Invoke();
        }
        return true;
    }

    internal bool IsRouteRecordingRunning => automation?.IsRecording == true;

    public bool CloudNavigationSamples
    {
        get => Settings.CloudNavigationSamples;
        set { if (value != Settings.CloudNavigationSamples) SaveSettings(Settings with { CloudNavigationSamples = value }); }
    }

    public bool CloudNotifications
    {
        get => Settings.CloudNotifications;
        set { if (value != Settings.CloudNotifications) SaveSettings(Settings with { CloudNotifications = value }); }
    }

    public bool CloudNotificationSound
    {
        get => Settings.CloudNotificationSound;
        set { if (value != Settings.CloudNotificationSound) SaveSettings(Settings with { CloudNotificationSound = value }); }
    }

    internal void ShowCloudHotkeyError(string? error) => CloudHotkeyError = error;

    internal event Action? CloudTurningChanged;

    public bool CloudRawMouseFix
    {
        get => Settings.CloudRawMouseFix;
        set { if (value != Settings.CloudRawMouseFix && SaveSettings(Settings with { CloudRawMouseFix = value })) CloudTurningChanged?.Invoke(); }
    }

    /// <summary>Speed factor on the slider (0.1–3).</summary>
    public double CloudMouseFactor
    {
        get => Settings.CloudMouseSensitivity > 0 ? Settings.CloudMouseSensitivity : 1;
        set
        {
            var v = Math.Round(Math.Clamp(value, 0.1, 3), 2);
            if (Math.Abs(v - CloudMouseFactor) < 0.001) return;
            if (SaveSettings(Settings with { CloudMouseSensitivity = v })) { Notify(nameof(CloudMouseFactorText)); CloudTurningChanged?.Invoke(); }
        }
    }

    public string CloudMouseFactorText => $"×{CloudMouseFactor:0.00}";

    public int CloudMinFreeMinutes
    {
        get => Math.Max(0, Settings.CloudMinFreeMinutes);
        set
        {
            var v = Math.Clamp((int)Math.Round(value / 10d) * 10, 0, 300);
            if (v != CloudMinFreeMinutes && SaveSettings(Settings with { CloudMinFreeMinutes = v })) Notify(nameof(CloudMinFreeMinutesText));
        }
    }
    public string CloudMinFreeMinutesText => CloudMinFreeMinutes == 0 ? "不检查" : $"{CloudMinFreeMinutes} 分钟";

    internal string CloudCaptureMode => Settings.CloudCaptureMode == "main" ? "main" : "auto";
    internal event Action? CloudCaptureModeChanged;

    /// <summary>0 = automatic (page worker), 1 = the page's main thread.</summary>
    public int CloudCaptureModeIndex
    {
        get => CloudCaptureMode == "main" ? 1 : 0;
        set
        {
            if (value is not (0 or 1) || value == CloudCaptureModeIndex) return;
            if (SaveSettings(Settings with { CloudCaptureMode = value == 1 ? "main" : "auto" })) CloudCaptureModeChanged?.Invoke();
        }
    }

    public bool CloudRealtimeSamples
    {
        get => Settings.CloudRealtimeSamples;
        set { if (value != Settings.CloudRealtimeSamples) SaveSettings(Settings with { CloudRealtimeSamples = value }); }
    }
}
