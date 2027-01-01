using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.LaunchGame;
using AzurAssistant.Platform;
using AzurAssistant.Vision;

namespace AzurAssistant.Composition;

public sealed class LauncherPreparation
{
    private GameWindow? _launcher;
    public GameWindow InputWindow() => _launcher ?? GameWindow.FindGame();

    public async Task RunAsync(string path, Action<string> log, TaskExecution execution, IGameInput input,
        TimeSpan budget, TimeSpan poll, CancellationToken token)
    {
        using var deadline = execution.CreateDeadline(token);
        deadline.CancelAfter(budget);
        var runToken = deadline.Token;
        var stage = "等待游戏窗口";
        var processSeen = false;
        bool GameStarted()
        {
            if (processSeen) return true;
            if (!GameLauncher.IsGameRunning()) return false;
            processSeen = true;
            log("已检测到游戏进程，等待游戏窗口就绪");
            return true;
        }
        try
        {
            await execution.WaitAsync(runToken);
            var awaitingLaunch = !GameStarted();
            if (awaitingLaunch)
            {
                path = Path.GetFullPath(path);
                var filename = Path.GetFileName(path);
                if (GameWindow.IsGameName(Path.GetFileNameWithoutExtension(filename)))
                    throw new InvalidOperationException("请在设置中选择官方启动器 launcher.exe，公测客户端需要从启动器进入。");
                var official = filename.Equals("launcher.exe", StringComparison.OrdinalIgnoreCase);
                if (!official || GameLauncher.FindLauncher(path) is null)
                {
                    using var action = await execution.EnterActionAsync(runToken);
                    if (!GameStarted() && (!official || GameLauncher.FindLauncher(path) is null))
                    {
                        GameLauncher.Start(path);
                        log("已打开设置中的启动文件");
                    }
                }
                if (official)
                {
                    stage = "等待启动器主窗口";
                    GameWindow? updating = null;

                    while (!GameStarted())
                    {
                        await execution.WaitAsync(runToken);
                        if (updating is not null && !File.Exists(path))
                            path = OfficialLauncherInstallation.Resolve(path);
                        _launcher = GameLauncher.FindLauncher(path);
                        if (_launcher is not null && (updating is null ||
                            _launcher.ProcessId != updating.ProcessId || _launcher.Handle != updating.Handle))
                        {
                            stage = "识别启动器的“启动游戏”按钮";
                            try
                            {
                                if (updating is not null)
                                    log("已重新找到更新后的启动器，重新取帧确认");
                                var clickedUpdate = await ClickStartAsync(_launcher, execution, input, poll, log, runToken, GameStarted,
                                    static window => new WindowsGraphicsFrameSource(window), updating is null
                                        ? () => OfficialLauncherInstallation.IsOfficial(path) : null);
                                if (clickedUpdate)
                                {
                                    updating = _launcher;
                                    _launcher = null;
                                    stage = "等待官方启动器完成更新并自动重开";
                                    deadline.CancelAfter(budget + TimeSpan.FromMinutes(3));
                                    continue;
                                }
                            }
                            catch (InvalidOperationException) when (GameStarted())
                            {
                                // The launcher can disappear between the process check and the next capture.
                                log("游戏进程已启动，结束启动器观察");
                            }
                            break;
                        }
                        await execution.DelayAsync(poll, runToken);
                    }
                }
            }
            _launcher = null;
            stage = awaitingLaunch ? "等待游戏窗口并从启动器切换到游戏" : "等待 游戏客户端 的游戏窗口";
            await WaitForGameAsync(() =>
            {
                GameStarted();
                return GameWindow.FindGameIfPresent();
            }, awaitingLaunch, execution, input, log, poll, runToken);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException($"启动游戏超时（{stage}），请检查启动器、游戏更新或登录提示。"); }
        finally { _launcher = null; }
    }

    internal static async Task WaitForGameAsync(Func<GameWindow?> find, bool launched, TaskExecution execution,
        IGameInput input, Action<string> log, TimeSpan poll, CancellationToken token)
    {
        GameWindow? game;
        do
        {
            await execution.WaitAsync(token);
            game = find();
            if (game is null) await execution.DelayAsync(poll, token);
        } while (game is null);
        log($"游戏窗口已就绪（PID={game.ProcessId}）");
        if (launched)
        {
            log("正在从启动器切换到游戏窗口");
            var focused = await input.TryActivateWindowAsync(game.Handle, game.ProcessId, token);
            log(focused ? "游戏窗口已置前，等待首帧" : "游戏窗口置前未确认，后续输入前须重新确认焦点");
        }
    }

    internal static async Task<bool> ClickStartAsync(GameWindow window, TaskExecution execution, IGameInput input,
        TimeSpan poll, Action<string> log, CancellationToken token, Func<bool> gameStarted, Func<GameWindow, IFrameSource> capture,
        Func<bool>? authorizeUpdate = null)
    {
        if (gameStarted()) return false;
        log($"已找到蓝色星原启动器（PID={window.ProcessId}），正在确认前台");
        await input.PrepareForObservationAsync(token);
        if (gameStarted()) return false;
        var focused = await input.TryActivateWindowAsync(window.Handle, window.ProcessId, token);
        if (gameStarted()) return false;
        log(focused ? "启动器已置前，正在识别“启动游戏”" : "启动器置前未确认，点击前须重新确认焦点");
        using var source = capture(window);
        using var reader = new PpOcrReader();
        var recognizer = new LauncherButtonRecognizer(reader);
        ClientPoint? previous = null;
        bool previousUpdate = false, verifiedLauncher = false;
        long viewport = 0;
        TimeSpan last = TimeSpan.Zero;
        var generation = execution.Generation;
        bool seenFrame = false, seenButton = false, warnedTimeout = false, warnedInvalid = false;
        while (!gameStarted())
        {
            await execution.WaitAsync(token);
            if (generation != execution.Generation)
            {
                previous = null;
                if (gameStarted()) return false;
                await input.PrepareForObservationAsync(token);
                generation = execution.Generation;
            }
            FrameSnapshot frame;
            try { frame = await source.ReadAsync(token); }
            catch (TimeoutException)
            {
                if (!warnedTimeout) log("启动器未及时取得新画面，重新取帧");
                warnedTimeout = true;
                previous = null;
                continue;
            }
            if (gameStarted()) return false;
            if (!seenFrame) log($"已取得启动器首帧（{frame.Width}×{frame.Height}）");
            seenFrame = true;
            var update = await recognizer.FindUpdateAsync(frame, token);
            var button = update is null ? await recognizer.FindButtonAsync(frame, token) : null;
            var age = WindowsGraphicsFrameSource.SystemNow - frame.SystemTimestamp;
            if (frame.WindowHandle != window.Handle || frame.ProcessId != window.ProcessId ||
                !execution.IsObservationCurrent(frame) || age < TimeSpan.Zero || age >= TimeSpan.FromSeconds(1))
            { previous = null; continue; }
            if (update is not null && !verifiedLauncher && authorizeUpdate is not null)
            {
                if (!authorizeUpdate()) throw new InvalidOperationException("无法核实官方启动器发布者，请手动检查更新。");
                verifiedLauncher = true;
                // 校验签名可能耗时较长。校验完成后重新采集两帧，旧帧不参与授权。
                previous = null;
                continue;
            }
            var point = update ?? button?.Point;
            var style = button?.Hovered == true ? "悬停" : "普通";
            if (point is not null && !seenButton)
            {
                log(update is not null ? "已识别官方启动器更新提示，等待下一帧确认" :
                    $"已识别“启动游戏”按钮（{style}），等待下一帧确认");
                seenButton = true;
            }
            if (point is { } current && previous is { } prior && frame.ViewportVersion == viewport
                && previousUpdate == (update is not null)
                && frame.SystemTimestamp > last && frame.SystemTimestamp - last <= TimeSpan.FromSeconds(1)
                && Math.Abs(current.X - prior.X) <= 6 && Math.Abs(current.Y - prior.Y) <= 6)
            {
                if (gameStarted()) return false;
                try
                {
                    if (update is not null && !verifiedLauncher)
                        throw new InvalidOperationException("官方启动器仍提示更新，已停止以避免重复点击。");
                    using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var click = input.ClickMenuAsync(frame, current, pending.Token);
                    // A configured interaction delay or foreground recovery can outlast manual launch.
                    while (!click.IsCompleted && await Task.WhenAny(click, Task.Delay(40)) != click)
                    {
                        if (!gameStarted()) continue;
                        pending.Cancel();
                        try { await click; }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        return false;
                    }
                    await click;
                }
                catch (ObservationInvalidatedException)
                {
                    if (!warnedInvalid) log("点击前启动器画面或焦点已变化，重新双帧确认");
                    warnedInvalid = true;
                    previous = null;
                    continue;
                }
                if (update is not null)
                {
                    log("已点击官方启动器的“立即更新”（双帧确认），等待自动重开");
                    return true;
                }
                log($"已点击启动器的“启动游戏”（双帧确认，{style}），等待游戏窗口");
                return false;
            }
            previousUpdate = update is not null;
            previous = point;
            viewport = frame.ViewportVersion;
            last = frame.SystemTimestamp;
            await execution.DelayAsync(poll, token);
        }
        return false;
    }
}
