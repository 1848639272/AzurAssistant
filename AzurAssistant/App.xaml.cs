using System.Windows;
using AzurAssistant.Composition;
using AzurAssistant.Platform;
using AzurAssistant.Runtime;
using System.IO;

namespace AzurAssistant;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsInstance;
    private DailyLogStore? _log;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An earlier development build may still have a retired, non-elevated login host on disk.
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), "AzurAssistant-Login.exe", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown();
            return;
        }
        var automatic = e.Args.Contains("--run-daily") || e.Args.Contains("--exit-after-daily");
        void FailStartup(string message)
        {
            var error = $"最终结果：失败；启动未完成，未执行任务：{message}";
            if (_log is not null) _log.Write(error, LogLevel.Error);
            else StandardOutputLog.Shared.WriteLine(error);
            if (!automatic) MessageBox.Show(message, "蔚蓝助手");
            Shutdown(2);
        }
        StartupOptions options;
        try { options = StartupOptions.Parse(e.Args); }
        catch (ArgumentException ex) { FailStartup(ex.Message); return; }
        if (!ProcessPrivileges.IsElevated(Environment.ProcessId))
        {
            FailStartup("请从桌面快捷方式或 AzurAssistant.exe 启动，并允许管理员权限请求。外部重定向调用需先以管理员身份运行调用者。");
            return;
        }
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
        try
        {
            _instance = new Mutex(false, "Local\\AzurAssistant.DesktopInstance");
            try { _ownsInstance = _instance.WaitOne(0); } catch (AbandonedMutexException) { _ownsInstance = true; }
        }
        catch (UnauthorizedAccessException) { _ownsInstance = false; }
        if (!_ownsInstance) { FailStartup("蔚蓝助手已经运行，本次未执行任务；请先关闭已有窗口。"); return; }
        try
        {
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
            _log = new DailyLogStore(Path.Combine(paths.UserDirectory, "logs"));
            _log.Write($"助手进程启动：{System.IO.Path.GetFileName(Environment.ProcessPath)}；Windows {Environment.OSVersion.Version}；目标游戏进程：AzurPromilia.exe");
            MainWindow = Bootstrapper.CreateWindow(options.RunDaily, enableStartupActions: !options.SkipStartupActions,
                exitAfterDaily: options.ExitAfterDaily, startupLog: _log, startupTaskGroup: options.TaskGroup,
                startupWalkTest: options.BossWalkTest, startupFarmTest: options.BossFarmTest, startupRecord: options.BossRecord, startupRoute: options.BossRoute);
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
        _log?.Write($"助手进程退出；退出码={e.ApplicationExitCode}；进程结束不代表任务成功，请核对最终结果日志");
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
