using System.Windows;

namespace AzurAssistant.UI;

/// <summary>Navigation stops when the game area changes size, so the layout is fixed while a route runs.</summary>
public partial class MainWindow
{
    private DateTime _lastLayoutLockToast;

    /// <summary>True (and the user is told why) while a navigating run is busy: resizing for full screen would stop it.</summary>
    private bool CloudLayoutLockedForNavigation()
    {
        if (_cloud is null || _cloudSelfTestRunning) return false;
        var locked = _cloudBusy && _cloud.NavigationRun || _cloud.Takeover is not null;
        if (!locked) return false;
        if (DateTime.UtcNow - _lastLayoutLockToast > TimeSpan.FromSeconds(2))
        {
            _lastLayoutLockToast = DateTime.UtcNow;
            const string text = "路线运行中切换全屏会中断导航，请等结束或按停止快捷键后再切换";
            _shield?.ShowToast($"{text}（{ViewModel.EffectiveStopHotkey}）", TimeSpan.FromSeconds(3));
            LogCloud(text + "（全屏已忽略）");
        }
        return true;
    }

    /// <summary>Inserted by code so MainWindow.xaml stays unchanged.</summary>
    private void AddCloudRoutesNotice()
    {
        RouteMountHint.TextWrapping = TextWrapping.Wrap;
        RouteMountHint.Text += "\n云游戏模式：运行路线和导航测试时屏蔽手动操作（和一条龙一样），运行中可隐藏云游戏，不能切换全屏。" +
            $"录制时可以照常游玩，按 {ViewModel.CloudRecordPointHotkeyText} 记录当前点（普通、收起、全屏都可以），画面上会提示结果；" +
            "「前往目标传送点」时助手接管几秒，完成后交还。";
    }
}
