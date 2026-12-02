using System.Windows;
using System.Windows.Controls;
using AzurAssistant.CloudGame;

namespace AzurAssistant.UI;

/// <summary>The real-time assist runs while the user keeps playing, so it shows a notice instead of the task shield.</summary>
public partial class MainWindow
{
    /// <summary>The real-time assist or a route recording started or ended (seen by the 0.25 s input tick).</summary>
    private void OnCloudCoexistChanged(string? kind, bool running)
    {
        if (_cloud is null) return;
        if (kind == "recording")
        {
            if (running)
            {
                _shield?.ShowToast($"路线录制中，可以继续游玩 · 按 {ViewModel.CloudRecordPointHotkeyText} 记录当前点", TimeSpan.FromSeconds(4));
                LogCloud($"路线录制运行中：手动操作不屏蔽；「记录当前点」快捷键 {ViewModel.CloudRecordPointHotkeyText}，" +
                    $"暂停 / 停止快捷键（{ViewModel.EffectivePauseHotkey} / {ViewModel.EffectiveStopHotkey}）在录制期间由助手占用");
            }
            else _shield?.ShowToast("路线录制会话已结束", TimeSpan.FromSeconds(3));
            return;
        }
        if (running)
        {
            _shield?.ShowToast($"实时辅助已开启，可以继续游玩 · 按 {ViewModel.EffectivePauseHotkey} 暂停、{ViewModel.EffectiveStopHotkey} 停止", TimeSpan.FromSeconds(4));
            LogCloud($"实时辅助运行中：手动操作不屏蔽，暂停 / 停止快捷键（{ViewModel.EffectivePauseHotkey} / {ViewModel.EffectiveStopHotkey}）在运行期间由助手占用");
        }
        else _shield?.ShowToast("实时辅助已结束", TimeSpan.FromSeconds(3));
    }

    /// <summary>There is no native game window to follow, so the status border and log are drawn inside the page.</summary>
    private void InitializeCloudOverlay()
    {
        _gameStatus?.Dispose();
        _gameStatus = null;
    }

    private void RefreshCloudStatusOverlay()
    {
        if (_cloud is null) return;
        var border = ViewModel.ShowGameStatusBorder;
        var showLog = ViewModel.ShowGameStatusLog;
        if (!border && !showLog) { _cloud.SetStatusOverlay(null); return; }
        var color = !border ? null : ViewModel.OverlayColor(DateTimeOffset.UtcNow) switch
        {
            GameStatusColor.Active => "#1E90FF", GameStatusColor.Paused => "#FF0000", GameStatusColor.Error => "#FFD700", _ => "#3CB371"
        };
        var names = ViewModel.RunningRealtimeNames;
        _cloud.SetStatusOverlay(new CloudStatusOverlay(color, showLog && names.Length > 0 ? "实时辅助　" + names : null,
            showLog ? ViewModel.Logs.Take(40).ToArray() : null, ViewModel.GameStatusLogScalePercent));
    }

    /// <summary>The real-time page explains how the assist behaves next to manual play in cloud mode.</summary>
    private void AddCloudRealtimeNotice()
    {
        var notice = new TextBlock
        {
            Text = "云游戏模式：实时辅助运行时你可以照常手动游玩。助手只在你玩的时候操作（助手窗口在前台、游戏画面有键盘焦点），" +
                   "你按住 Alt 或 Ctrl、在聊天框打字、鼠标锁定在视角模式时，助手不会点击或按 F。运行期间画面固定为 1080p，" +
                   "暂停 / 停止快捷键由助手占用。「隐藏 UID」在网页画面上遮挡，助手的识别仍读取原始画面。",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 10)
        };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        RealtimePage.Children.Insert(Math.Min(1, RealtimePage.Children.Count), notice);
    }
}
