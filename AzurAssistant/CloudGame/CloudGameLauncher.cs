using System.Diagnostics;

namespace AzurAssistant.CloudGame;

/// <summary>
/// 「启动游戏」 in cloud mode: from the cloud web page to a running game picture. Clicks only free buttons (「开始游戏」,
/// the node dialog's 开始游戏(N), plain notices), never the queue's paid options, and stops on login, verification,
/// exhausted time or a low free balance.
/// </summary>
internal sealed class CloudGameLauncher(CloudGameHost host, Func<int> minimumFreeMinutes, Action<string> log)
{
    /// <summary>Whole launch including the queue. Added to the 一条龙 time limit.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StartRetry = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NodeAutoStart = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UnknownDialogLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NoStartButtonLimit = TimeSpan.FromSeconds(90);

    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private readonly CloudPageDriver _page = new(host, log);

    // 已保存的账号在网页初始化时可能先显示登录按钮。仅在首次启动、尚未发起游戏且无表单时短暂观察。
    internal static bool WaitForAccount(CloudStartPage state, bool loginForm, bool hasStarted,
        TimeSpan elapsed, ref TimeSpan? firstLogin)
    {
        if (state != CloudStartPage.LoginRequired || loginForm || hasStarted) return false;
        firstLogin ??= elapsed;
        return elapsed - firstLogin.Value < TimeSpan.FromSeconds(12);
    }

    public async Task RunAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        _log("启动游戏：开始");
        await WaitInitializedAsync(token);
        if (host.IsStreaming)
        {
            _log("启动游戏：已在游戏中，跳过启动");
            return;
        }
        // The network simulation never clicks the page (a simulated re-entry only pretends).
        if (host.Simulator.BlocksLaunch)
            throw new InvalidOperationException("【模拟】网络模拟开启时助手不点「开始游戏」等网页按钮。请先在云游戏面板关闭「网络模拟」。");
        // The 1080p lock and the task shield first, so page positions do not change between a scan and a click.
        await host.SetAutomationModeAsync(true);
        await RecoverEndedPageAsync(token);

        var clicks = 0;
        TimeSpan? lastStartClick = null, nodeSince = null, dialogSince = null, noButtonSince = null;
        TimeSpan? lastQueueLog = null, firstLogin = null;
        var dismissed = 0;
        var balanceChecked = false;
        var lastState = (CloudStartPage)(-1);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (watch.Elapsed > Budget)
                await FailAsync($"启动游戏超时：{Budget.TotalMinutes:0} 分钟内没有进入游戏画面（{host.Status.Description}）。");
            if (host.FatalReason is { } fatal) await FailAsync($"启动游戏失败：{fatal}。");
            if (host.IsStreaming)
            {
                await WaitForFullStreamAsync(token);
                _log($"启动游戏：已进入游戏画面（用时 {watch.Elapsed.TotalSeconds:0} 秒）");
                return;
            }
            if (host.Status.Stage == CloudPageStage.Reconnecting) { await Task.Delay(Poll, token); continue; }

            CloudPageScan scan;
            try { scan = await _page.ScanAsync(); }
            catch (InvalidOperationException ex) { _log($"启动游戏：读取网页失败（{ex.Message}），稍后重试"); await Task.Delay(TimeSpan.FromSeconds(1), token); continue; }
            var state = _page.Classify(scan);
            var now = watch.Elapsed;
            if (state != lastState)
            {
                _log($"启动游戏：网页状态 {Describe(state)}；{scan.Describe()}");
                lastState = state;
            }
            if (state != CloudStartPage.NodeSelect) nodeSince = null;
            if (state != CloudStartPage.UnknownDialog) dialogSince = null;
            if (state is not (CloudStartPage.Unknown or CloudStartPage.Loading)) noButtonSince = null;

            switch (state)
            {
                case CloudStartPage.Shop:
                    await FailAsync("云游戏网页跳到了商城页面，助手已停止（助手不会购买任何东西）。");
                    break;
                case CloudStartPage.LoginRequired:
                    if (WaitForAccount(state, _page.HasLoginForm(scan), clicks != 0 || balanceChecked,
                        now, ref firstLogin))
                    {
                        if (now == firstLogin) _log("启动游戏：网页仅显示登录按钮，等待账号状态恢复，期间不操作网页");
                        break;
                    }
                    await FailAsync("云游戏登录已失效：请在右侧面板手动登录（手机验证码）后再运行一条龙。");
                    break;
                case CloudStartPage.Verification:
                    await FailAsync("云游戏网页要求验证（验证码、安全验证或实名认证）：请在右侧面板手动完成后再运行。");
                    break;
                case CloudStartPage.TimeExhausted:
                    await FailAsync("云游戏时长不足：助手不会购买或切换付费通道，已停止。");
                    break;
                case CloudStartPage.QueueFailed:
                    await FailAsync("云游戏排队失败（云服务器资源紧张）：请稍后再运行。");
                    break;
                case CloudStartPage.Ready:
                    if (!balanceChecked) { await CheckBalanceAsync(token); balanceChecked = true; continue; }
                    if (lastStartClick is { } at && now - at < StartRetry) break;
                    if (clicks >= 3) await FailAsync("已点击「开始游戏」3 次，网页仍没有开始：请在右侧面板查看。");
                    if (_page.FindStart(scan) is { } start && await _page.ClickAsync(start, token)) { clicks++; lastStartClick = now; }
                    break;
                case CloudStartPage.Loading:
                    noButtonSince = null;
                    break;
                case CloudStartPage.NodeSelect:
                    nodeSince ??= now;
                    // The dialog starts by itself when its countdown ends; click only if it is still there afterwards.
                    if (now - nodeSince.Value > NodeAutoStart && _page.FindNodeStart(scan) is { } node && await _page.ClickAsync(node, token))
                        nodeSince = now;
                    break;
                case CloudStartPage.DailyReward:
                    if (dismissed++ < 5 && _page.FindDailyRewardHint(scan) is { } hint) await _page.ClickAsync(hint, token);
                    break;
                case CloudStartPage.Notice:
                    if (dismissed++ < 5 && _page.FindDismiss(scan) is { } dismiss)
                    {
                        _log($"启动游戏：关闭通知弹窗：{string.Join(" | ", scan.Dialogs)}");
                        await _page.ClickAsync(dismiss, token);
                    }
                    break;
                case CloudStartPage.Queuing or CloudStartPage.PaidQueuing:
                    if (lastQueueLog is not { } logged || now - logged >= TimeSpan.FromMinutes(1))
                    {
                        lastQueueLog = now;
                        _log(state == CloudStartPage.PaidQueuing
                            ? "启动游戏：网页正在「加速排队」（这是网页或你之前的选择，助手不会点任何付费选项），继续等待"
                            : "启动游戏：正在免费排队，继续等待（助手不会点「加速」等付费选项）");
                    }
                    break;
                case CloudStartPage.UnknownDialog:
                    dialogSince ??= now;
                    if (now - dialogSince.Value > UnknownDialogLimit)
                        await FailAsync($"云游戏网页弹出了助手不认识的窗口，已停止，请手动处理：{string.Join(" | ", scan.Dialogs)}");
                    break;
                default:
                    noButtonSince ??= now;
                    if (now - noButtonSince.Value > NoStartButtonLimit)
                        await FailAsync($"云游戏网页 {NoStartButtonLimit.TotalSeconds:0} 秒内没有出现「开始游戏」按钮：请在右侧面板查看。");
                    break;
            }
            await Task.Delay(Poll, token);
        }
    }

    private async Task WaitInitializedAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (!host.IsInitialized)
        {
            host.ThrowIfInitializationFailed();
            if (watch.Elapsed > TimeSpan.FromSeconds(60)) throw new InvalidOperationException($"云游戏面板 60 秒内没有就绪：{host.Status.Description}");
            await Task.Delay(250, token);
        }
        // Give a freshly opened page a moment to report its state before deciding anything.
        while (host.Status.Stage == CloudPageStage.NotReady && watch.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(250, token);
    }

    /// <summary>A page left over from an ended stream (kicked, time out) is reopened, so the start page is clean.</summary>
    private async Task RecoverEndedPageAsync(CancellationToken token)
    {
        if (host.FatalReason is not { } reason) return;
        _log($"启动游戏：上一次云游戏已结束（{reason}），重新打开云游戏网页");
        await host.NavigateCloudAsync();
        var watch = Stopwatch.StartNew();
        while (host.FatalReason is not null)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(30)) await FailAsync($"重新打开云游戏网页后仍是「{host.FatalReason}」。");
            await Task.Delay(Poll, token);
        }
    }

    /// <summary>Free time (with no active pass card) below the user's minimum: do not start, the page would use paid time.</summary>
    private async Task CheckBalanceAsync(CancellationToken token)
    {
        var minimum = minimumFreeMinutes();
        if (minimum <= 0) { _log("启动游戏：未开启剩余时长检查（设定值为 0）"); return; }
        var balance = host.TimeBalance;
        if (balance is null)
        {
            // The page fetches the balance when it loads; reload once so its answer can be read.
            _log("启动游戏：还没有读到剩余时长，重新打开云游戏网页以读取");
            await host.NavigateCloudAsync();
            var watch = Stopwatch.StartNew();
            while ((balance = host.TimeBalance) is null && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(Poll, token);
        }
        if (balance is null)
            await FailAsync($"读不到云游戏剩余时长，为避免网页在免费时长用完后自动扣付费时长，助手没有开始游戏。" +
                "如果确定时长足够，可以在「设置 → 运行模式」把「免费时长少于 N 分钟时不启动」设为 0 关闭检查。");
        _log($"启动游戏：剩余时长 {balance!.Describe()}；设定：免费时长少于 {minimum} 分钟时不启动");
        if (!balance.CardActive && balance.FreeMinutes < minimum)
            await FailAsync($"免费时长只剩 {balance.FreeMinutes:0} 分钟（少于设定的 {minimum} 分钟），畅玩卡未生效。" +
                "官方规则是免费时长用完后自动扣付费时长，所以助手没有开始游戏。可以在「设置 → 运行模式」调整设定值（0 = 不检查）。");
    }

    /// <summary>The 1080p-locked page brings the stream back to 1920×1080 about a second after the picture appears.</summary>
    private async Task WaitForFullStreamAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (CloudGameOptions.IsFullStream(host.Viewport)) return;
            if (!host.IsStreaming) return;
            await Task.Delay(250, token);
        }
        _log($"启动游戏：码流 15 秒后仍为 {host.Viewport?.Width}×{host.Viewport?.Height}，后续按实际画面检查分辨率");
    }

    private async Task FailAsync(string message)
    {
        await CloudPageSnapshot.SaveAsync(host, "启动游戏失败：" + message);
        throw new InvalidOperationException(message);
    }

    private static string Describe(CloudStartPage state) => state switch
    {
        CloudStartPage.Ready => "可以开始游戏",
        CloudStartPage.Loading => "正在启动",
        CloudStartPage.NodeSelect => "节点选择（等待自动开始）",
        CloudStartPage.DailyReward => "免费时长领取提示",
        CloudStartPage.Notice => "通知弹窗",
        CloudStartPage.Queuing => "免费排队中",
        CloudStartPage.PaidQueuing => "加速排队中",
        CloudStartPage.LoginRequired => "需要登录",
        CloudStartPage.Verification => "需要验证",
        CloudStartPage.TimeExhausted => "时长不足",
        CloudStartPage.QueueFailed => "排队失败",
        CloudStartPage.Shop => "商城页面",
        CloudStartPage.UnknownDialog => "不认识的弹窗",
        _ => "页面加载中或未识别"
    };
}
