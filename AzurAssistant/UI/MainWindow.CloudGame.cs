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
    private CloudNotifier? _cloudNotifier;
    private string? _cloudLogDirectory;
    private Action<string>? _cloudLog;
    internal bool IsCloudMode => _cloud is not null;

    internal void AttachCloudGame(CloudGameHost? host, string logDirectory, Action<string> log, CapturePreviewService? preview = null)
    {
        ViewModel.RunningGameMode = host is null ? GameModes.Local : GameModes.Cloud;
        if (host is null) return;
        _cloud = host;
        _cloudLogDirectory = logDirectory;
        host.LogDirectory = logDirectory;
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
            Text = "云游戏模式：勾选「启动游戏」后，助手会自己点网页上的「开始游戏」（只走免费通道，免费时长不足时不启动）；" +
                   "「关闭游戏」会点悬浮球里的「退出游戏」结束云游戏。没勾「启动游戏」时，请先在右侧面板进入游戏。" +
                   "「自定义路线」在云游戏模式下可用，路线运行时同样屏蔽手动操作，运行中不能收起或全屏。" +
                   "任务运行中 90 秒没有操作时，助手会短按一次 Alt 防止被踢（约 5 分钟无操作会被踢）。",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 10)
        };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WarningInk");
        DailyPage.Children.Insert(1, notice);
        ApplyCloudDailyTexts();
        AddCloudRealtimeNotice();
        AddCloudRoutesNotice();
        InitializeCloudOverlay();
        host.SetCaptureMode(ViewModel.CloudCaptureMode);
        ViewModel.CloudCaptureModeChanged += () => host.SetCaptureMode(ViewModel.CloudCaptureMode);

        // Log which copy runs: a machine may hold more than one installed copy.
        var build = ReadBuildNumber();
        var version = "v" + new AssistantRelease().ProductVersion;
        LogCloud($"本次运行：{version}，构建 {(build > 0 ? build.ToString() : "开发版")}；程序目录 {AppContext.BaseDirectory}；日志目录 {logDirectory}");
        CloudGamePanel.SetBuildInfo(version + " · " + (build > 0 ? $"构建 {build}" : "开发版"), logDirectory);
        CleanCloudLogs(logDirectory, LogCloud);
        // Log a fatal error before the process closes as usual; otherwise it ends without a trace.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCloud($"程序出现未处理的错误，即将关闭：{e.ExceptionObject}");
        Dispatcher.UnhandledException += (_, e) => LogCloud($"界面线程出现未处理的错误：{e.Exception}");
        CloudGamePanel.Attach(host, ViewModel.CloudLock1080p, ViewModel.CloudGameMutedSetting, ViewModel.SaveCloudMuted,
            RunCloudDiagnosticAsync, RunCloudSelfTestAsync, RunCloudPlayLabAsync, RunCloudJumpTestAsync);
        ViewModel.CloudLock1080pChanged += value => _ = host.SetLock1080pAsync(value);
        _cloudNotifier = new CloudNotifier(host.DataDirectory, () => ViewModel.CloudNotifications, () => ViewModel.CloudNotificationSound, n =>
        {
            host.RaiseNotice($"{n.Title}：{n.Body}", n.Kind == CloudNotifyKind.Critical);
            if (n.Kind == CloudNotifyKind.Warning) FlashForAttention();
        }, log);
        host.NotificationRequested += n => Dispatcher.BeginInvoke(() => _cloudNotifier?.Show(n));
        Closed += (_, _) => _cloudNotifier?.Dispose();
        InitializeCloudShield();
        InitializeCloudLayout();
        InitializeCloudInput(host, preview);
        Loaded += (_, _) => RunRequestedCloudSelfTest();
    }

    internal void RestartForModeChange() => ViewModel.RestartElevated();

    /// <summary>The 一条龙 rows describe the local client; in cloud mode they act on the web page instead.</summary>
    private void ApplyCloudDailyTexts()
    {
        const string launch = "打开云游戏网页并点「开始游戏」，等排队，直到出现游戏画面；已在游戏中则跳过";
        if (LaunchGameOption.Content is StackPanel { Children.Count: > 1 } content && content.Children[1] is TextBlock hint)
        {
            System.Windows.Data.BindingOperations.ClearAllBindings(hint);
            hint.Text = launch;
            hint.ToolTip = launch;
        }
        EnterGameOption.ToolTip = "从游戏标题画面点「开始旅程」进入大世界，处理登录奖励、礼赠和月卡";
        ExitGameOption.ToolTip = "一条龙结束后点悬浮球 →「退出游戏」→「确认」结束云游戏（停止消耗时长）；中途失败时也会结束，手动停止时不结束";
        CloseAssistantAfterExitGameOption.Content = "云游戏结束后同时关闭蔚蓝助手（只在一条龙全部成功时）";
    }

    /// <summary>Applies the log store's 7-day retention to logs/cloud, removing only our own file names.</summary>
    private static void CleanCloudLogs(string logDirectory, Action<string> log)
    {
        var directory = Path.Combine(logDirectory, "cloud");
        if (!Directory.Exists(directory)) return;
        var oldest = DateTime.Now.Date.AddDays(-6);
        var removed = 0;
        foreach (var pattern in new[] { "page-snapshot-*", "cloud-diagnostic-*", "realtime-*", "nav-*" })
            foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.LastWriteTime >= oldest || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    info.Delete();
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        if (removed > 0) log($"已清理 logs\\cloud 中 7 天前的网页快照、识别诊断、实时辅助和导航画面 {removed} 个");
    }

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

    private async Task RunCloudDiagnosticAsync()
    {
        if (_cloud is null || _cloudLogDirectory is null || _cloudLog is null) return;
        try { await CloudRecognitionReport.RunAsync(_cloud, _cloudLogDirectory, _cloudLog, CancellationToken.None); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { ShowCloudMessage("识别诊断失败：" + ex.Message); }
    }

    private async Task RunCloudSelfTestAsync()
    {
        if (_cloud is null || _cloudLog is null) return;
        if (ViewModel.IsAnyTaskRunning) { ShowCloudMessage("请先停止正在运行的任务，再运行自检。"); return; }
        if (_cloud.IsStreaming && MessageBox.Show(this, "自检会离开云游戏页面，正在进行的云游戏会断开。确定继续吗？", "运行自检",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var summary = await RunCloudSelfTestCoreAsync();
        MessageBox.Show(this, summary.Replace(" / ", "\n"), "云游戏自检结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task<string> RunCloudSelfTestCoreAsync()
    {
        await ViewModel.StopAsync();
        var test = new CloudSelfTest(_cloud!, _cloudLog!, IsCloudPanelCovered, text => Dispatcher.Invoke(() => CloudGamePanel.ShowPrompt(text)),
            new CloudSelfTestLayout(SetCloudLayoutForTestAsync, () => Dispatcher.Invoke(() => IsCloudShieldBlocking),
                () => Dispatcher.Invoke(() => CloudLayoutName)))
        { NotificationResult = () => Dispatcher.Invoke(() => _cloudNotifier?.LastResult ?? "通知未接入") };
        _cloudSelfTestRunning = true;
        try { return await test.RunAsync(CancellationToken.None); }
        finally { _cloudSelfTestRunning = false; }
    }

    /// <summary>
    /// When <c>cloud-selftest.request</c> exists at start-up, runs the self-test, writes <c>cloud-selftest.result.txt</c>
    /// and closes the assistant.
    /// </summary>
    private async void RunRequestedCloudSelfTest()
    {
        var request = Path.Combine(Composition.Bootstrapper.DataRoot(), "cloud-selftest.request");
        if (_cloud is null || !File.Exists(request)) return;
        try { File.Delete(request); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var result = Path.ChangeExtension(request, ".result.txt");
        string summary;
        try
        {
            var watch = Stopwatch.StartNew();
            while ((!_cloud.IsInitialized || _cloud.Status.Stage == CloudPageStage.NotReady) && watch.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(500);
            await Task.Delay(3000);
            LogCloud("收到自检请求文件，自动运行自检");
            summary = await RunCloudSelfTestCoreAsync();
        }
        catch (Exception ex) { summary = "自动自检出错：" + ex; }
        try { await File.WriteAllTextAsync(result, summary.Replace(" / ", Environment.NewLine)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Close();
    }

    /// <summary>Switches to "normal", "collapsed" or "fullscreen" for the self-test and waits for the layout to settle.</summary>
    private async Task SetCloudLayoutForTestAsync(string layout)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            if (layout == "fullscreen") SetCloudFullscreen(true);
            else
            {
                SetCloudFullscreen(false);
                if ((layout == "collapsed") != _cloudCollapsed) SetCloudCollapsed(layout == "collapsed", save: false);
            }
        });
        await Task.Delay(300);
    }

    private async Task RunCloudPlayLabAsync()
    {
        if (_cloud is null || _cloudLog is null) return;
        if (ViewModel.IsAnyTaskRunning) { ShowCloudMessage("请先停止正在运行的任务，再运行操作自检。"); return; }
        if (_cloud.IsStreaming && MessageBox.Show(this, "操作自检会离开云游戏页面，正在进行的云游戏会断开。确定继续吗？", "操作自检",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ViewModel.StopAsync();
        var lab = new CloudPlayLab(_cloud, _cloudLog, _rawMouse, () => VisualTreeHelperDpi(),
            () => BlockedKeyMenuCount, () => ViewModel.CloudHotkeys);
        void Layout(string name) => lab.NotifyLayout(name);
        CloudLayoutChanged += Layout;
        string summary;
        try { summary = await lab.RunAsync(CancellationToken.None); }
        finally { CloudLayoutChanged -= Layout; }
        MessageBox.Show(this, summary, "云游戏操作自检结果", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 「跳跃测试」: about half a second of W with one double jump, through the navigation's own hold and jump. The page only
    /// sees that two Space taps were sent; the user checks that the game jumped twice.
    /// </summary>
    private async Task RunCloudJumpTestAsync()
    {
        if (_cloud is null || _cloudLog is null) return;
        if (ViewModel.IsAnyTaskRunning) { ShowCloudMessage("请先停止正在运行的任务，再做跳跃测试。"); return; }
        if (!_cloud.IsReadyForInput) { ShowCloudMessage("请先进入游戏，让角色站在空旷的平地上，再点「跳跃测试」。"); return; }
        if (MessageBox.Show(this, "助手会让角色向前走约半秒，途中做一次二段跳（和路线受阻时一样）。\n请确认角色站在空旷的平地上，没有打开任何菜单，然后看角色是跳了两下、一下还是没跳。\n开始吗？",
            "跳跃测试", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var source = new CloudFrameSource(_cloud);
        var input = new CloudGameInput(_cloud);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        try
        {
            // Right after manual play or a layout switch the picture may still be resizing; nothing was pressed, so retry.
            Contracts.IContinuousKeyHold? started = null;
            for (var attempt = 0; started is null; attempt++)
            {
                try { started = await input.BeginKeyHoldAsync(await source.ReadAsync(token), Contracts.GameKey.Forward, token); }
                catch (InvalidOperationException) when (attempt < 4)
                {
                    input.ReleaseAll();
                    await Task.Delay(500, token);
                }
            }
            using var hold = started;
            await Task.Delay(150, token);
            await hold.RefreshAsync(await source.ReadAsync(token), token);
            var watch = Stopwatch.StartNew();
            await hold.JumpAsync(await source.ReadAsync(token), token);
            var jumpMs = watch.ElapsedMilliseconds;
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(100, token);
                await hold.RefreshAsync(await source.ReadAsync(token), token);
            }
            LogCloud($"跳跃测试：W 按住约 0.5 秒，途中二段跳（空格两次，各按 25 毫秒，按下相隔 50 毫秒；本次跳跃共 {jumpMs} 毫秒）");
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            LogCloud($"跳跃测试失败：{ex.Message}");
            ShowCloudMessage("跳跃测试没有完成：" + ex.Message);
            return;
        }
        finally { input.ReleaseAll(); }
        MessageBox.Show(this, "跳跃测试已完成。角色应该向前走并跳了两下（二段跳）。\n请记下你看到的是两下、一下还是没跳，测试后告诉开发者。",
            "跳跃测试", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private double VisualTreeHelperDpi() => System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;

    /// <summary>True when another program's window lies over the centre of the game panel (the shield is ours).</summary>
    private bool IsCloudPanelCovered()
    {
        return Dispatcher.Invoke(() =>
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return false;
            var center = CloudGamePanel.ViewCenterOnScreen();
            var hit = WindowFromPoint(new NativePoint { X = (int)center.X, Y = (int)center.Y });
            return hit != 0 && CloudNative.GetAncestor(hit, CloudNative.GaRootOwner) != new WindowInteropHelper(this).Handle;
        });
    }

    internal void FlashForAttention()
    {
        var info = new CloudNative.FlashInfo
        {
            Size = (uint)Marshal.SizeOf<CloudNative.FlashInfo>(), Window = new WindowInteropHelper(this).Handle, Flags = 3 | 12, Count = 5
        };
        CloudNative.FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
}
