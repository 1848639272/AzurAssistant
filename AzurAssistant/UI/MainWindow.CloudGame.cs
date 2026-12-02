using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AzurAssistant.CloudGame;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

/// <summary>Cloud game mode presentation. In local mode none of this runs and the window is unchanged.</summary>
public partial class MainWindow
{
    private CloudGameHost? _cloud;
    private Action<string>? _cloudLog;
    internal bool IsCloudMode => _cloud is not null;

    internal void AttachCloudGame(CloudGameHost? host, string logDirectory, Action<string> log, CapturePreviewService? preview = null)
    {
        ViewModel.RunningGameMode = host is null ? GameModes.Local : GameModes.Cloud;
        if (host is null) return;
        _cloud = host;
        _cloudLog = log;

        // A permanent 16:9 panel on the right; about 1600×860 on a 1080p work area.
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Math.Max(Width, 1600), work.Width);
        Height = Math.Min(Math.Max(Height, 860), work.Height);
        MinWidth = Math.Min(MinWidth + 406, work.Width);
        var panel = ViewModel.CloudPanelWidthSetting;
        if (panel < 400 || panel > work.Width - 900) panel = (int)Math.Max(400, Width - 986);
        CloudPanelColumn.Width = new GridLength(panel);
        CloudPanelColumn.MinWidth = 400;
        CloudSplitterColumn.Width = new GridLength(6);
        CloudPanelSplitter.Visibility = Visibility.Visible;
        CloudGamePanel.Visibility = Visibility.Visible;
        CloudPanelSplitter.DragCompleted += (_, _) => ViewModel.SaveCloudPanelWidth((int)Math.Round(CloudPanelColumn.ActualWidth));

        // Local-only controls stay visible but explain why they do not apply.
        _requestBorderAccessOnLoad = false;
        CaptureBorderPermissionButton.IsEnabled = false;
        CaptureBorderPermissionText.Text = "云游戏模式不使用 Windows 窗口捕获，无需此权限。";
        CloseToTrayOption.IsEnabled = ViewModel.CloseToTray;
        CloseToTrayOption.ToolTip = "云游戏模式下收至托盘会让浏览器停止绘制，已停用；如已勾选可在此取消。";
        ChooseGameExecutableButton.IsEnabled = false;
        ChooseGameExecutableButton.ToolTip = "云游戏模式不需要游戏启动器。";
        var notice = new TextBlock
        {
            Text = "云游戏模式：请先在右侧面板进入游戏，再运行一条龙。" +
                   "任务运行中 90 秒没有操作时，助手会短按一次 Alt 防止被踢（约 5 分钟无操作会被踢）。",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 10)
        };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        DailyPage.Children.Insert(1, notice);

        // Log which copy runs: a machine may hold more than one installed copy.
        var build = ReadBuildNumber();
        var version = "v" + new AssistantRelease().ProductVersion;
        LogCloud($"本次运行：{version}，构建 {(build > 0 ? build.ToString() : "开发版")}；程序目录 {AppContext.BaseDirectory}；日志目录 {logDirectory}");
        CloudGamePanel.SetBuildInfo(version + " · " + (build > 0 ? $"构建 {build}" : "开发版"), logDirectory);
        // Log a fatal error before the process closes as usual; otherwise it ends without a trace.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCloud($"程序出现未处理的错误，即将关闭：{e.ExceptionObject}");
        Dispatcher.UnhandledException += (_, e) => LogCloud($"界面线程出现未处理的错误：{e.Exception}");
        CloudGamePanel.Attach(host, ViewModel.CloudLock1080p, ViewModel.CloudGameMutedSetting, ViewModel.SaveCloudMuted);
        ViewModel.CloudLock1080pChanged += value => _ = host.SetLock1080pAsync(value);
        InitializeCloudShield();
        InitializeCloudInput(host, preview);
    }

    internal void RestartForModeChange() => ViewModel.RestartElevated();

    private static long ReadBuildNumber()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "release.json");
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<AssistantRelease>(File.ReadAllText(path))?.BuildNumber ?? 0 : 0;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return 0; }
    }

    internal async Task ClearCloudCacheAsync()
    {
        if (_cloud is null) { ShowCloudMessage("请先切换到云游戏模式并重启助手。"); return; }
        if (ViewModel.IsAnyTaskRunning) { ShowCloudMessage("请先停止正在运行的任务。"); return; }
        try { await _cloud.ClearCacheAsync(); ShowCloudMessage("已清理缓存，登录信息已保留。"); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { ShowCloudMessage("清理缓存失败：" + ex.Message); }
    }

    internal async Task ClearCloudDataAsync()
    {
        if (_cloud is null) { ShowCloudMessage("请先切换到云游戏模式并重启助手。"); return; }
        if (ViewModel.IsAnyTaskRunning) { ShowCloudMessage("请先停止正在运行的任务。"); return; }
        if (MessageBox.Show(this, "将清除内置浏览器的全部数据，包括登录信息。之后需要用手机验证码重新登录。\n\n此操作无法撤销，确定继续吗？",
            "清除全部数据", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await _cloud.ClearAllDataAsync(); ShowCloudMessage("已清除全部浏览器数据，请在右侧面板重新登录。"); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { ShowCloudMessage("清除数据失败：" + ex.Message); }
    }

    internal void OpenCloudDataDirectory()
    {
        if (_cloud is null) { ShowCloudMessage("请先切换到云游戏模式并重启助手。"); return; }
        try
        {
            Directory.CreateDirectory(_cloud.DataDirectory);
            Process.Start(new ProcessStartInfo(_cloud.DataDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { ShowCloudMessage("无法打开数据目录：" + ex.Message); }
    }

    private void ShowCloudMessage(string message)
    {
        LogCloud(message);
        MessageBox.Show(this, message, "蔚蓝助手", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>The window's own cloud log lines; <see cref="_cloudLog"/> stays plain for the classes it is passed to.</summary>
    private void LogCloud(string message) => _cloudLog?.Invoke(CloudLog.Prefix + message);

    internal void FlashForAttention()
    {
        var info = new CloudNative.FlashInfo
        {
            Size = (uint)Marshal.SizeOf<CloudNative.FlashInfo>(), Window = new WindowInteropHelper(this).Handle, Flags = 3 | 12, Count = 5
        };
        CloudNative.FlashWindowEx(ref info);
    }
}
