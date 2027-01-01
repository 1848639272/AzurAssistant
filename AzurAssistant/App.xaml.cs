using System.Windows;
using AzurAssistant.Composition;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using System.IO;

namespace AzurAssistant;

public partial class App : Application
{
    private Mutex? _instance;
    private DailyLogStore? _log;
    private ManagedDailySession? _managed;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An earlier development build may still have a retired, non-elevated login host on disk.
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), "AzurAssistant-Login.exe", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown();
            return;
        }
        bool HasSwitch(string key) => e.Args.Any(arg => arg == key || arg.StartsWith(key + "=", StringComparison.Ordinal));
        var query = HasSwitch("--list-task-groups");
        var stopping = HasSwitch("--stop-run");
        var managedRequest = HasSwitch("--unattended");
        var automatic = managedRequest || e.Args.Any(arg => arg is "--run-daily" or "--exit-after-daily" ||
            arg.StartsWith("--task-group", StringComparison.Ordinal));
        void FailStartup(string message, string reason = "startup_failed")
        {
            if (query) { Shutdown(DailyCommands.GroupsResult([], reason)); return; }
            if (stopping) { Shutdown(DailyStopSignal.Result(null, reason)); return; }
            if (managedRequest && _managed == null)
            {
                StandardOutputLog.Shared.WriteLine("AZAS_ERROR " + System.Text.Json.JsonSerializer.Serialize(
                    new { schemaVersion = 1, error = reason, exitCode = 2 }));
                Shutdown(2);
                return;
            }
            _managed?.Publish(null, 2, reason, true);
            var error = $"最终结果：失败；启动未完成，未执行任务：{message}";
            if (_log is not null) _log.Write(error, LogLevel.Error);
            else StandardOutputLog.Shared.WriteLine(error);
            if (!automatic) AzurAssistant.UI.AssistantDialog.Show(null, message, "蔚蓝助手");
            Shutdown(2);
        }
        StartupOptions options;
        try { options = StartupOptions.Parse(e.Args); }
        catch (ArgumentException ex) { FailStartup(ex.Message, "invalid_arguments"); return; }
        if (!ProcessPrivileges.IsElevated(Environment.ProcessId))
        {
            FailStartup("请从桌面快捷方式或 AzurAssistant.exe 启动，并允许管理员权限请求。外部重定向调用需先以管理员身份运行调用者。", "elevation_required");
            return;
        }
        try
        {
            if (options.ListTaskGroups) { Shutdown(DailyCommands.ListGroups(AssistantPaths.Current)); return; }
            if (options.StopRun is { } runId) { Shutdown(DailyStopSignal.Request(runId)); return; }
            if (options.Unattended) _managed = new(AssistantPaths.Current.UserDirectory, options.Rotation);
        }
        catch (Exception) { FailStartup("无法准备命令行任务。", "command_unavailable"); return; }
        if (options.WaitForProcess is { } previous)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(previous);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (ArgumentException) { }
            catch (OperationCanceledException) { FailStartup("旧助手仍未退出，请关闭旧窗口后重启。"); return; }
        }
        _instance = TryEnterDesktop("Local\\AzurAssistant.DesktopInstance");
        if (_instance == null) { FailStartup("蔚蓝助手已经运行，本次未执行任务；请先关闭已有窗口。", "already_running"); return; }
        try
        {
            if (options.Unattended && UI.MainWindow.SystemVersionWarning(Environment.OSVersion.Version) is { } warning)
            {
                FailStartup(warning, "unsupported_windows");
                return;
            }
            Window? splash = null;
            var introClock = System.Diagnostics.Stopwatch.StartNew();
            if (!options.RunDaily)
            {
                splash = CreateStartupSplash();
                splash.Show();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            var paths = AssistantPaths.Current;
            if (paths.Installed)
            {
                using var cancellation = new CancellationTokenSource();
                void CancelImport(object? sender, EventArgs args) => cancellation.Cancel();
                if (splash is not null) splash.Closed += CancelImport;
                try { await Task.Run(() => paths.ImportLegacy(cancellation.Token)); }
                catch (OperationCanceledException) { Shutdown(); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FailStartup($"用户数据迁移未完成。原件保留在 {paths.ProgramDirectory}，请检查 {paths.UserDirectory} 的权限、可用空间和文件占用后重启。\n{ex.Message}");
                    return;
                }
                finally { if (splash is not null) splash.Closed -= CancelImport; }
            }
            if (options.Unattended && !File.Exists(Path.Combine(paths.UserDirectory, "settings.json")))
            {
                FailStartup("请先在助手中保存任务配置。", "configuration_required");
                return;
            }
            var startup = Bootstrapper.OpenStores(paths,
                startupMessage: $"助手进程启动：{System.IO.Path.GetFileName(Environment.ProcessPath)}；Windows {Environment.OSVersion.Version}；目标游戏进程：AzurPromilia.exe");
            _log = startup.Log;
            var taskGroup = options.TaskGroup;
            if (options.Unattended || options.TaskGroupId != null)
            {
                if (startup.Settings.Error != null)
                {
                    FailStartup("配置无效，未运行一条龙。", "invalid_configuration");
                    return;
                }
                if (!options.Rotation)
                {
                    var group = DailyCommands.Resolve(startup.Settings.Current, options);
                    if (group == null) { FailStartup("没有匹配的任务组。", "group_not_found"); return; }
                    _managed?.Report.SetGroup(group.Id, group.Name);
                    taskGroup = group.Name;
                }
            }
            MainWindow = Bootstrapper.CreateWindow(options.RunDaily, enableStartupActions: !options.SkipStartupActions,
                exitAfterDaily: options.ExitAfterDaily, startupLog: _log, startupTaskGroup: taskGroup, startupSettings: startup.Settings, managed: _managed,
                startupBossOnce: options.BossOnce);
            if (splash != null)
            {
                var intro = splash;
                MainWindow.ContentRendered += async (_, _) =>
                {
                    var hold = TimeSpan.FromMilliseconds(650) - introClock.Elapsed;
                    if (hold > TimeSpan.Zero) await Task.Delay(hold);
                    if (!intro.IsVisible) return;
                    var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
                    fade.Completed += (_, _) => intro.Close();
                    intro.BeginAnimation(Window.OpacityProperty, fade);
                };
                MainWindow.SourceInitialized += (_, _) =>
                {
                    intro.Background = MainWindow.Background;
                    intro.Owner = MainWindow;
                    intro.Left = MainWindow.Left;
                    intro.Top = MainWindow.Top;
                    intro.Width = MainWindow.ActualWidth > 0 ? MainWindow.ActualWidth : MainWindow.Width;
                    intro.Height = MainWindow.ActualHeight > 0 ? MainWindow.ActualHeight : MainWindow.Height;
                };
            }
            MainWindow.Show();
        }
        catch (Exception ex) { FailStartup($"初始化失败：{ex}"); }
    }

    internal static Mutex? TryEnterDesktop(string name)
    {
        Mutex? instance = null;
        try
        {
            instance = new Mutex(false, name);
            if (instance.WaitOne(0)) return instance;
        }
        catch (AbandonedMutexException) { return instance; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException) { }
        instance?.Dispose();
        return null;
    }

    internal static Window CreateStartupSplash()
    {
        var area = SystemParameters.WorkArea;
        var logo = new System.Windows.Controls.Image
        {
            Width = 148, Height = 148, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Stretch = System.Windows.Media.Stretch.Uniform,
            Source = System.Windows.Media.Imaging.BitmapDecoder.Create(
                new Uri("pack://application:,,,/AzurAssistant;component/assets/branding/app.ico"),
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.MaxBy(image => image.PixelWidth)
        };
        return new Window
        {
            Width = Math.Min(1180, area.Width), Height = Math.Min(820, area.Height),
            AllowsTransparency = true, Content = logo, Background = (System.Windows.Media.Brush)Application.Current.FindResource("WindowBackground"),
            WindowStartupLocation = WindowStartupLocation.CenterScreen, WindowStyle = WindowStyle.None,
            IsHitTestVisible = false, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_managed != null) e.ApplicationExitCode = _managed.Publish(null, 2, "unexpected_exit", false);
        _log?.Write($"助手进程退出；退出码={e.ApplicationExitCode}；进程结束不代表任务成功，请核对最终结果日志");
        _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
