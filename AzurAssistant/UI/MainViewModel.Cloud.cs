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
}
