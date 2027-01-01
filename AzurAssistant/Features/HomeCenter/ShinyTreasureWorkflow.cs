using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class ShinyTreasureException(string message) : Exception(message);
internal sealed class ShinyTreasureLostException(string message) : Exception(message);
internal sealed class ShinyBalanceStopException(string message) : Exception(message);
internal sealed class ShinyBalanceSkipException(string message) : Exception(message);

internal sealed record ShinyTreasureOutcome(
    string Summary,
    bool Completed,
    int Purchased,
    int Skipped,
    int SkippedUnknown,
    int RowsScanned,
    long? FinalBalance,
    TimeSpan Elapsed,
    string EndReason);

internal interface IShinyTreasureHost
{
    TimeSpan Elapsed { get; }
    /// <summary>最近一次观察到的帧，供余额失败时仅向本地 logs 保存诊断截图；没有帧时返回 null。</summary>
    FrameSnapshot? LastObservedFrame => null;
    Task<ClientPoint?> LocateHomeEntryAsync(CancellationToken token);
    Task<ShinyTreasureObservation> ObserveAsync(CancellationToken token);
    Task<bool> ClickAsync(ClientPoint point, CancellationToken token);
    Task<bool> DragAsync(ClientPoint from, ClientPoint to, CancellationToken token);
    Task<bool> PressEscapeAsync(CancellationToken token);
    Task WaitAsync(TimeSpan delay, CancellationToken token);
}

/// <summary>生产环境的闪亮奇珍交互：每次读取/点击前用 UiNavigator 重新确认页面与新鲜帧。</summary>
internal sealed class ShinyTreasureHost(
    TaskContext context, UiNavigator navigator, ShinyTreasureReader reader) : IShinyTreasureHost
{
    private FrameSnapshot? _decisionFrame;
    public TimeSpan Elapsed => context.Execution.Elapsed;
    public FrameSnapshot? LastObservedFrame => _decisionFrame;

    public async Task<ClientPoint?> LocateHomeEntryAsync(CancellationToken token)
    {
        try
        {
            var home = await navigator.WaitAsync("确认家园中枢闪亮奇珍入口", token, "home-shiny-treasure", DailyPage.HomeCenter);
            _decisionFrame = home.Frame;
            if (home.Ui.Targets.TryGetValue("home-shiny-treasure", out var point))
            {
                context.Log($"[闪亮奇珍] 家园中枢入口定位：OCR 读到「闪亮奇珍」按钮，点击坐标=({point.X},{point.Y})");
                return point;
            }
        }
        catch (UiStepException error)
        {
            context.Log($"[闪亮奇珍] WARN 定位家园中枢「闪亮奇珍」入口失败：{error.Message}");
        }
        return null;
    }

    public async Task<ShinyTreasureObservation> ObserveAsync(CancellationToken token)
    {
        var observed = await navigator.ObserveFreshAsync("观察闪亮奇珍界面", token);
        _decisionFrame = observed.Frame;
        if (observed.Ui.Page == DailyPage.HomeCenter)
            return ShinyTreasureObservation.Home(observed.Ui.Diagnostic);
        if (observed.Ui.Page == DailyPage.ShinyTreasure)
        {
            var snapshot = await reader.ReadShopAsync(observed.Frame, token);
            return new(ShinyTreasureScreen.Shop, Snapshot: snapshot, Diagnostic: observed.Ui.Diagnostic);
        }
        var dialog = await reader.ReadDialogAsync(observed.Frame, token);
        if (dialog.Screen is ShinyTreasureScreen.PurchaseDialog or ShinyTreasureScreen.CompleteDialog)
            return new(dialog.Screen, Purchase: dialog.Purchase, Complete: dialog.Complete, Balance: dialog.Balance,
                Diagnostic: dialog.Diagnostic);
        var transitional = observed.Ui.SuspectedTransition;
        return new(ShinyTreasureScreen.Unknown, Diagnostic: observed.Ui.Diagnostic + "；" + dialog.Diagnostic)
            { Transitional = transitional };
    }

    public async Task<bool> ClickAsync(ClientPoint point, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var observed = await navigator.ObserveFreshAsync("点击闪亮奇珍前确认画面", token);
                if (_decisionFrame is not { } previous || !context.Execution.IsObservationCurrent(previous) ||
                    !HomeActionCheck.Matches(previous, observed.Frame, point))
                    throw new ShinyTreasureException("画面或操作目标已变化，取消本次点击");
                await context.Input.ClickMenuAsync(observed.Frame, point, token);
                return true;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[闪亮奇珍] WARN 点击未能发出：{error.Message}");
                return false;
            }
        }
        context.Log("[闪亮奇珍] WARN 点击重试 3 次仍未发出");
        return false;
    }

    public async Task<bool> DragAsync(ClientPoint from, ClientPoint to, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var observed = await navigator.ObserveFreshAsync("滚动闪亮奇珍前确认画面", token);
                await context.Input.DragMenuAsync(observed.Frame, from, to, token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
                return true;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InterruptedDragException error)
            {
                context.Log($"[闪亮奇珍] WARN 滚动被打断：{error.Message}");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[闪亮奇珍] WARN 滚动未能执行：{error.Message}");
                return false;
            }
        }
        context.Log("[闪亮奇珍] WARN 滚动重试 3 次仍未成功");
        return false;
    }

    public async Task<bool> PressEscapeAsync(CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var observed = await navigator.ObserveFreshAsync("按 ESC 前确认闪亮奇珍画面", token);
                await context.Input.PressMenuKeyAsync(observed.Frame, GameKey.Escape, token);
                return true;
            }
            catch (ObservationInvalidatedException)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
            }
            catch (InputUnavailableException error)
            {
                context.Log($"[闪亮奇珍] WARN ESC 未能发出：{error.Message}");
                return false;
            }
        }
        context.Log("[闪亮奇珍] WARN ESC 重试 3 次仍未发出");
        return false;
    }

    public Task WaitAsync(TimeSpan delay, CancellationToken token) => context.Execution.DelayAsync(delay, token);
}

internal static class ShinyTreasureRules
{
    /// <summary>限购周期在勾选集合 ∧ 折扣满足单选 ∧ 未售罄；限购类型未识别时返回 unknown，不盲点。</summary>
    public static bool IsBuyable(ShinyTreasureCard card, ShinyTreasureSettings settings, out bool unknown, out string reason)
    {
        unknown = false;
        if (!card.FullyVisible)
        {
            reason = "商品未完整显示";
            return false;
        }
        if (card.DiscountUnreadable)
        {
            unknown = true;
            reason = "折扣不明";
            return false;
        }
        if (card.Cycle == ShinyTreasureCycle.Unknown || card.LimitText.Length == 0)
        {
            unknown = true;
            reason = "限购类型未识别/未读到限购文案，不猜测不盲点";
            return false;
        }
        if (!settings.Cycles.Contains(card.CycleText))
        {
            reason = $"限购类型「{card.CycleText}」未勾选";
            return false;
        }
        if (card.SoldOut)
        {
            reason = $"已售罄或限购余量为0（原文=[{card.SoldOutText}] 余量={card.LimitCount?.ToString() ?? "未识别"}）";
            return false;
        }
        if (settings.DiscountThreshold > 0)
        {
            if (card.DiscountPercent is not int actual)
            {
                reason = $"卡片无折扣标签，不满足所选 -{settings.DiscountThreshold}%";
                return false;
            }
            if (actual < settings.DiscountThreshold)
            {
                reason = $"折扣 -{actual}% 弱于所选 -{settings.DiscountThreshold}%";
                return false;
            }
        }
        reason = settings.DiscountThreshold > 0
            ? $"限购「{card.CycleText}」已勾选、未售罄、折扣 -{card.DiscountPercent}%（≥ -{settings.DiscountThreshold}%）"
            : $"限购「{card.CycleText}」已勾选、未售罄、折扣不限（实际 {(card.DiscountPercent is int d ? $"-{d}%" : "无折扣")}）";
        return true;
    }
}

/// <summary>
/// 闪亮奇珍自动购买：OCR 优先识别；逐行（6 列网格）从左到右、从上到下扫描，购买后重新采集本屏处理补齐前移；
/// 整店竖向滚动遍历五个分类，滚到底（连续两次滚动无新卡）正常 ESC 回家园中枢。
/// </summary>
internal sealed class ShinyTreasureWorkflow(
    TaskContext context, IShinyTreasureHost host, ShinyTreasureSettings settings, string? logDirectory = null)
{
    private const int MaxReadFailures = 3;
    private const int MaxActionAttempts = 3;
    private const int DialogBalanceAttempts = 3;
    private const int DialogBalanceRetryDelayMilliseconds = 400;
    private const int ScrollToTopMaximum = 8;
    private const int MaxScrollDrags = 40;
    private const int MaxDiagnosticShotsPerRun = 10;
    private const int LayoutJitter = 8;
    private const int ScrollDragX = 1470;
    private const int ScrollDragStartY = 900;
    private const int ScrollDragTopY = 300;
    private const int ScrollDragTopEndY = 800;
    private const int DragSettleMilliseconds = 700;
    private const int CardDialogFirstWaitMilliseconds = 1000;
    private const int CardDialogPollMilliseconds = 600;
    private const int CardDialogTimeoutMilliseconds = 2500;
    private const int MaxFirstWaitMilliseconds = 800;
    private const int MaxPollMilliseconds = 400;
    private const int MaxSettleTimeoutMilliseconds = 3000;
    private const int TransitionalGraceMilliseconds = 2000;
    private const int BuyFirstWaitMilliseconds = 1000;
    private const int BuyPollMilliseconds = 400;
    private const int BuyTimeoutMilliseconds = 3000;
    private const int CloseFirstWaitMilliseconds = 500;
    private const int ClosePollMilliseconds = 300;
    private const int CloseTimeoutMilliseconds = 2000;
    private const int MinCloseToCardCenterDistance = 160;
    private const int ClosePointGridStep = 20;
    private const int EscapeWaitMilliseconds = 800;
    private const int InputRetryDelayMilliseconds = 200;

    // 复核同卡身份匹配的行顶漂移容差（行距 RowPitch=360，60px 不会跨行/跨列）；滚动后稳定判定参数。
    internal const int SameCardMaxTopDrift = 60;
    internal const int ScrollStableMaxRowTopDelta = 2;
    internal const int ScrollStableMaxWaitMilliseconds = 1500;
    internal const int ScrollStablePollMilliseconds = 250;

    private sealed record Row(int Top, IReadOnlyList<ShinyTreasureCard> Cards);
    private sealed record PurchaseAttemptResult(ShinyTreasureSnapshot Snapshot, bool Skipped, bool Unaffordable = false);

    private TimeSpan _started;
    private int _observations;
    private int _scrollDrags;
    private int _rowsScanned;
    private int _purchased;
    private int _maxClicks;
    private int _skipped;
    private int _skippedUnknown;
    private int _balanceReadFailures;
    private int _discountReadFailures;
    private string? _currentCategory;
    private bool _balanceFailureFrameSaved;
    private int _diagnosticShotCount;
    private ShinyTreasureSnapshot? _snapshot;
    private string? _lastProcessedRowKey;
    private readonly HashSet<string> _doneRows = new(StringComparer.Ordinal);
    private bool _balanceStop;

    public async Task<ShinyTreasureOutcome> RunAsync(CancellationToken token)
    {
        _started = host.Elapsed;
        Log($"开跑：总开关={settings.Enabled} 商品折扣={(settings.DiscountThreshold == 0 ? "不限" : $"-{settings.DiscountThreshold}%")} "
            + $"刷新周期=[{string.Join("、", ShinyTreasurePreferences.AllCycles.Where(settings.Cycles.Contains))}]（勾选数={settings.Cycles.Count}） "
            + $"余额阈值={settings.BalanceThreshold}（余额≤阈值不买并停止整轮）");
        if (!settings.Enabled)
            return Outcome("总开关关闭，跳过闪亮奇珍", completed: true);

        string endReason;
        var completed = true;
        var entered = false;
        try
        {
            var enteredObs = await EnterShopAsync(token);
            entered = true;
            _snapshot = enteredObs;
            if (settings.Cycles.Count == 0)
            {
                Log("商品刷新周期全不勾选：不购买任何商品，正常 ESC 回家园中枢结束（不算报错）");
                endReason = "商品刷新周期全不勾选，不购买任何商品";
            }
            else if (enteredObs.Balance.Known && enteredObs.Balance.Amount <= settings.BalanceThreshold)
            {
                Log($"进店余额 {enteredObs.Balance.Amount} ≤ 阈值 {settings.BalanceThreshold}：免去回顶与扫描，直接结束（原文=[{enteredObs.Balance.Text}]）");
                endReason = $"余额≤阈值（余额={enteredObs.Balance.Amount}，阈值={settings.BalanceThreshold}），停止整轮";
            }
            else
            {
                _snapshot = await ScrollToTopAsync(enteredObs, token);
                endReason = await ScanAsync(token);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (ShinyBalanceStopException stop)
        {
            endReason = stop.Message;
            Log("余额≤阈值，停止整轮（正常结束）：" + stop.Message);
        }
        catch (ShinyTreasureException error)
        {
            endReason = "异常：" + error.Message;
            completed = false;
            Log("ERROR " + error.Message);
            SaveDiagnosticFrame("流程异常", error.Message);
        }
        catch (ShinyTreasureLostException lost)
        {
            endReason = "页面丢失：" + lost.Message;
            completed = false;
            Log("ERROR 页面丢失：" + lost.Message);
            SaveDiagnosticFrame("页面丢失", lost.Message);
        }
        catch (UiStepException error)
        {
            endReason = "界面操作异常：" + error.Message;
            completed = false;
            Log("ERROR 界面操作异常：" + error.Message);
            SaveDiagnosticFrame("界面操作异常", error.Message);
        }

        var exited = false;
        if (entered || !completed || _snapshot is not null)
        {
            try { exited = await ExitHomeAsync(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is UiStepException or ShinyTreasureException or ShinyTreasureLostException)
            {
                Log($"WARN ESC 回家园中枢时异常：{error.Message}");
            }
        }
        if (!exited)
        {
            endReason += "；ESC 返回家园中枢未确认";
            completed = false;
            Log("WARN 按一次 ESC 后未能确认回到家园中枢");
            SaveDiagnosticFrame("退店未确认", "ESC返回家园中枢未确认");
        }
        return Outcome(endReason, completed);
    }

    private ShinyTreasureOutcome Outcome(string endReason, bool completed)
    {
        var elapsed = host.Elapsed - _started;
        var summary = $"[闪亮奇珍] 结束汇总：购买={_purchased}，MAX点击={_maxClicks}，跳过={_skipped}，未识别={_skippedUnknown}，扫描行={_rowsScanned}，"
            + $"观察={_observations}，滚动={_scrollDrags}，最终余额={(_snapshot?.Balance.Amount is long balance ? balance.ToString() : "未识别")}，"
            + $"耗时={elapsed.TotalSeconds:F1}s，结束原因={endReason}";
        Log(summary);
        return new(summary, completed, _purchased, _skipped, _skippedUnknown, _rowsScanned, _snapshot?.Balance.Amount, elapsed, endReason);
    }

    private void Log(string message) => context.Log($"[闪亮奇珍] t={(host.Elapsed - _started).TotalSeconds:0.0}s {message}");

    // ---------------- 进店 / 退店 ----------------

    private async Task<ShinyTreasureSnapshot> EnterShopAsync(CancellationToken token)
    {
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var entry = await host.LocateHomeEntryAsync(token);
            if (entry is null)
            {
                Log($"进店 第{attempt}/{MaxActionAttempts}次：未定位到家园中枢「闪亮奇珍」入口（OCR 未读到按钮文字）");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            Log($"进店 第{attempt}/{MaxActionAttempts}次：点击家园中枢「闪亮奇珍」入口 ({entry.Value.X},{entry.Value.Y})，预期信号=左上角标题「闪亮奇珍」，等待=1s");
            var clicked = await host.ClickAsync(entry.Value, token);
            if (!clicked)
            {
                Log("WARN 入口点击未能发出，重试");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            await host.WaitAsync(TimeSpan.FromSeconds(1), token);
            var obs = await host.ObserveAsync(token);
            Log($"进店 第{attempt}次实际信号：画面={obs.Screen} 诊断={obs.Diagnostic}");
            if (obs.Screen == ShinyTreasureScreen.Shop && obs.Snapshot is { } snapshot)
            {
                AccountShopObservation(snapshot);
                return snapshot;
            }
        }
        throw new ShinyTreasureException($"点击家园中枢「闪亮奇珍」入口后未进入闪亮奇珍商店（重试 {MaxActionAttempts} 次未确认标题）");
    }

    private async Task<bool> ExitHomeAsync(CancellationToken token)
    {
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = await host.ObserveAsync(token);
            Log($"ESC 回家园中枢前观察 第{attempt}/{MaxActionAttempts}次：画面={before.Screen} 诊断=[{before.Diagnostic}]");
            if (before.Screen == ShinyTreasureScreen.Home)
            {
                Log("已确认回到家园中枢");
                return true;
            }
            if (before.Screen == ShinyTreasureScreen.Unknown)
                Log("WARN 当前画面未识别，仍尝试按 ESC 返回家园中枢");
            Log($"按 ESC 第{attempt}/{MaxActionAttempts}次：预期信号=家园中枢，等待=0.8s");
            var pressed = await host.PressEscapeAsync(token);
            if (!pressed)
            {
                Log("WARN ESC 未能发出，重试");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            await host.WaitAsync(TimeSpan.FromMilliseconds(EscapeWaitMilliseconds), token);
            var after = await host.ObserveAsync(token);
            Log($"按 ESC 第{attempt}次实际信号：画面={after.Screen} 诊断=[{after.Diagnostic}]");
            if (after.Screen == ShinyTreasureScreen.Home)
            {
                Log("已确认回到家园中枢");
                return true;
            }
        }
        return false;
    }

    // ---------------- 观察与记账 ----------------

    private async Task<ShinyTreasureSnapshot> ObserveShopAsync(CancellationToken token)
    {
        var obs = await host.ObserveAsync(token);
        if (obs.Screen != ShinyTreasureScreen.Shop || obs.Snapshot is null)
            throw new ShinyTreasureLostException($"预期闪亮奇珍商店画面，实际画面={obs.Screen}；诊断=[{obs.Diagnostic}]");
        AccountShopObservation(obs.Snapshot);
        return obs.Snapshot;
    }

    private void AccountShopObservation(ShinyTreasureSnapshot snapshot)
    {
        LogObservation(snapshot);
        if (snapshot.Balance.Known)
        {
            _balanceReadFailures = 0;
        }
        else
        {
            _balanceReadFailures++;
            Log($"WARN 余额读不到（连续第{_balanceReadFailures}次）：诊断=[{snapshot.Balance.Diagnostic}]");
            if (_balanceReadFailures >= MaxReadFailures)
                throw new ShinyTreasureException("余额连续 3 次读不到，结束闪亮奇珍阶段");
        }
    }

    private void LogObservation(ShinyTreasureSnapshot snapshot)
    {
        _observations++;
        var categories = snapshot.Categories.Count == 0
            ? "无"
            : string.Join("、", snapshot.Categories.Select(category => $"{category.Name}@{category.Y}"));
        var rows = Rows(snapshot);
        var rowText = rows.Count == 0
            ? "无"
            : string.Join(" | ", rows.Select(row => $"行顶{row.Top}[{row.Cards.Count}张]"));
        Log($"观察 第{_observations}次：{snapshot.TitleDiagnostic}；{snapshot.Balance.Describe()}；余额诊断=[{snapshot.Balance.Diagnostic}]；"
            + $"分类标题={categories}；行={rowText}；卡片总数={snapshot.Cards.Count}");
    }

    // ---------------- 滚动与扫描 ----------------

    private static bool IsAlreadyAtTop(ShinyTreasureSnapshot snapshot) =>
        snapshot.Cards.Count > 0
        && !Rows(snapshot).Any(row => row.Top < ShinyTreasureReader.RowMinTop)
        && snapshot.Categories.Any(c => string.Equals(c.Name, ShinyTreasureReader.CategoryNames[0], StringComparison.Ordinal) && c.Y <= 170);

    private async Task<ShinyTreasureSnapshot> ScrollToTopAsync(ShinyTreasureSnapshot initial, CancellationToken token)
    {
        var current = initial;
        // 刚进店时卡片列表可能仍在淡入（0 张卡），短暂等待 500ms 复采 1 次，避免误触发无意义回拖。
        if (current.Cards.Count == 0)
        {
            await host.WaitAsync(TimeSpan.FromMilliseconds(500), token);
            current = await ObserveShopAsync(token);
        }
        if (IsAlreadyAtTop(current))
        {
            Log($"回到顶部：已见首分类「{ShinyTreasureReader.CategoryNames[0]}」且上方无裁切行，确认已在顶部，免去多余回拖");
            return current;
        }

        var unchanged = 0;
        for (var attempt = 1; attempt <= ScrollToTopMaximum; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var before = current;
            var from = new ClientPoint(ScrollDragX, ScrollDragTopY);
            var to = new ClientPoint(ScrollDragX, ScrollDragTopEndY);
            var after = await DragAndObserveAsync(from, to, token);
            current = after;
            if (IsAlreadyAtTop(after))
            {
                Log($"回到顶部：第{attempt}次拖动后已见首分类「{ShinyTreasureReader.CategoryNames[0]}」，确认到顶");
                return after;
            }
            var moved = !LayoutSame(before, after);
            unchanged = moved ? 0 : unchanged + 1;
            Log($"回到列表顶部 第{attempt}次：拖动 ({from.X},{from.Y})→({to.X},{to.Y}) 前[{DescribeLayout(before)}] 后[{DescribeLayout(after)}] 有变化={moved} 连续不变={unchanged}");
            if (unchanged >= 2)
            {
                Log("回到顶部：连续两次向下拖动无变化，判定已在顶部");
                return after;
            }
        }
        Log("WARN 回到列表顶部超过拖动上限，按当前位置继续");
        return current;
    }

    private async Task<ShinyTreasureSnapshot> DragAndObserveAsync(ClientPoint from, ClientPoint to, CancellationToken token)
    {
        var ok = await host.DragAsync(from, to, token);
        if (!ok) throw new ShinyTreasureException("列表滚动操作重试 3 次仍未成功");
        _scrollDrags++;
        await host.WaitAsync(TimeSpan.FromMilliseconds(DragSettleMilliseconds), token);
        var observed = await ObserveShopAsync(token);
        return await WaitForStableScrollAsync(observed, token);
    }

    /// <summary>
    /// 滚动后等待画面稳定——连续两次观察行顶差≤2px 再继续扫描；最长额外等 1500ms，
    /// 超时按当前画面继续，不卡死、不误判。
    /// </summary>
    private async Task<ShinyTreasureSnapshot> WaitForStableScrollAsync(ShinyTreasureSnapshot first, CancellationToken token)
    {
        var previous = first;
        var waited = 0;
        while (waited < ScrollStableMaxWaitMilliseconds)
        {
            token.ThrowIfCancellationRequested();
            await host.WaitAsync(TimeSpan.FromMilliseconds(ScrollStablePollMilliseconds), token);
            waited += ScrollStablePollMilliseconds;
            var next = await ObserveShopAsync(token);
            var shift = RowTopShift(previous, next);
            if (shift is int value && value <= ScrollStableMaxRowTopDelta)
            {
                if (waited > ScrollStablePollMilliseconds)
                    Log($"滚动后画面稳定：连续两次行顶差={value}px≤{ScrollStableMaxRowTopDelta}px，稳定等待={waited}ms，当前[{DescribeLayout(next)}]");
                return next;
            }
            Log($"滚动后画面仍在移动：行顶差={(shift is int delta ? $"{delta}px" : "行数变化")}，已等={waited}ms/{ScrollStableMaxWaitMilliseconds}ms，继续等待稳定");
            previous = next;
        }
        Log($"WARN 滚动后画面稳定等待达到上限 {ScrollStableMaxWaitMilliseconds}ms 仍未达连续两次行顶差≤{ScrollStableMaxRowTopDelta}px，按当前画面继续扫描：[{DescribeLayout(previous)}]");
        return previous;
    }

    /// <summary>两次观察的有序行顶最大差；行数不同返回 null（视为不稳定）。</summary>
    internal static int? RowTopShift(ShinyTreasureSnapshot left, ShinyTreasureSnapshot right)
    {
        var a = Rows(left);
        var b = Rows(right);
        if (a.Count != b.Count) return null;
        if (a.Count == 0) return 0;
        var max = 0;
        for (var index = 0; index < a.Count; index++)
            max = Math.Max(max, Math.Abs(a[index].Top - b[index].Top));
        return max;
    }

    // 上沿缺少折扣，不能用折扣值区分新行与上一行。此签名仅用于限制回拖，不作为购买依据。
    private static string RowIdentity(Row row) => string.Join("|", row.Cards.Select(card =>
        $"{card.Column}:{card.Name}:{card.CycleText}"));

    internal static (ClientPoint From, ClientPoint To)? TopEdgeCorrection(
        ShinyTreasureSnapshot snapshot, ISet<string> handled)
    {
        var clipped = Rows(snapshot).FirstOrDefault(row => row.Top < ShinyTreasureReader.RowMinTop);
        if (clipped is null || !handled.Add(RowIdentity(clipped))) return null;
        var distance = Math.Clamp(195 - clipped.Top, 130, 260);
        return (new ClientPoint(ScrollDragX, ScrollDragTopY), new ClientPoint(ScrollDragX, ScrollDragTopY + distance));
    }

    private bool IsRowDone(Row row)
    {
        var key = RowKey(row);
        return _doneRows.Contains(key) || key == _lastProcessedRowKey;
    }

    private async Task<string> ScanAsync(CancellationToken token)
    {
        var handledEdges = new HashSet<string>(StringComparer.Ordinal);
        var unchangedDrags = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_scrollDrags >= MaxScrollDrags)
                throw new ShinyTreasureException($"整店向下滚动次数达到安全上限（{MaxScrollDrags} 次），停止遍历防死循环");

            _snapshot ??= await ObserveShopAsync(token);
            var snapshot = _snapshot;
            if (snapshot.Balance.Known && snapshot.Balance.Amount <= settings.BalanceThreshold)
            {
                Log($"余额 {snapshot.Balance.Amount} ≤ 阈值 {settings.BalanceThreshold}：不买并停止整轮（原文=[{snapshot.Balance.Text}]）");
                return $"余额≤阈值（余额={snapshot.Balance.Amount}，阈值={settings.BalanceThreshold}），停止整轮";
            }

            var correction = TopEdgeCorrection(snapshot, handledEdges);
            if (correction is { } drag)
            {
                Log("未处理行的折扣被顶部遮挡，向下微调后重新识别。");
                _snapshot = await DragAndObserveAsync(drag.From, drag.To, token);
                continue;
            }
            var rows = Rows(snapshot);
            var completeRows = rows.Where(row => row.Top >= ShinyTreasureReader.RowMinTop && row.Top <= ShinyTreasureReader.RowMaxTop)
                .OrderBy(row => row.Top).ToList();
            // 优先取当前屏最靠上且尚未处理的完整行（含底屏第 2 行，彻底杜绝滚到底时漏扫最后一行）。
            var targetRow = completeRows.FirstOrDefault(row => !IsRowDone(row));
            if (targetRow is not null)
            {
                handledEdges.Add(RowIdentity(targetRow));
                ApplyHeadersAbove(targetRow.Top);
                var keyBefore = RowKey(targetRow);
                Log($"开始处理行：行顶={targetRow.Top} 可见列={targetRow.Cards.Count}/6 当前分类={_currentCategory ?? "未判定"} 行签名=[{keyBefore}]");
                _rowsScanned++;
                await ProcessRowAsync(targetRow, token);
                if (_balanceStop)
                {
                    Log("行内判定余额≤阈值，立即停止整轮，不再扫描其余商品");
                    return $"余额≤阈值（行内判定，阈值={settings.BalanceThreshold}），停止整轮";
                }
                var post = Rows(_snapshot!).FirstOrDefault(row => Math.Abs(row.Top - targetRow.Top) <= 30);
                _lastProcessedRowKey = post is not null ? RowKey(post) : keyBefore;
                _doneRows.Add(keyBefore);
                _doneRows.Add(_lastProcessedRowKey);
                Log($"行处理完成：行顶={targetRow.Top} 处理前签名=[{keyBefore}] 处理后签名=[{_lastProcessedRowKey}] "
                    + $"累计购买={_purchased} 跳过={_skipped} 未识别={_skippedUnknown}");

                // 若当前屏还有下一行尚未处理的完整行（例如刚处理完底屏倒数第 2 行，下面第 2 行也完整可见），
                // 先直接处理本屏其余完整行，再决定是否继续向下拖动，避免到底时漏买最后一行。
                var remainingOnScreen = Rows(_snapshot!)
                    .Where(row => row.Top >= ShinyTreasureReader.RowMinTop && row.Top <= ShinyTreasureReader.RowMaxTop)
                    .OrderBy(row => row.Top)
                    .FirstOrDefault(row => !IsRowDone(row));
                if (remainingOnScreen is not null && unchangedDrags > 0)
                    continue;
            }
            else if (completeRows.Count > 0)
            {
                var topRow = completeRows[0];
                Log($"当前屏 {completeRows.Count} 个完整行均已处理过（顶行行顶={topRow.Top}），继续向下滚动");
            }
            else
            {
                Log($"当前画面没有可处理的完整行：{DescribeLayout(snapshot)}");
            }

            var nowRows = Rows(_snapshot!).Where(row => row.Top >= ShinyTreasureReader.RowMinTop && row.Top <= ShinyTreasureReader.RowMaxTop)
                .OrderBy(row => row.Top).ToList();
            var topNow = nowRows.FirstOrDefault();
            var secondNow = nowRows.Skip(1).FirstOrDefault();
            var delta = ShinyTreasureReader.RowPitch;
            if (secondNow is not null) delta = Math.Clamp(secondNow.Top - 175, 220, 520);
            else if (topNow is not null) delta = Math.Clamp(topNow.Top + ShinyTreasureReader.RowPitch - 175, 220, 520);

            var before = _snapshot!;
            var from = new ClientPoint(ScrollDragX, ScrollDragStartY);
            var to = new ClientPoint(ScrollDragX, ScrollDragStartY - delta);
            Log($"向下滚动 第{_scrollDrags + 1}次：拖动 ({from.X},{from.Y})→({to.X},{to.Y}) 位移={delta}px 前[{DescribeLayout(before)}]");
            var after = await DragAndObserveAsync(from, to, token);
            var moved = !LayoutSame(before, after);
            unchangedDrags = moved ? 0 : unchangedDrags + 1;
            Log($"向下滚动结果：后[{DescribeLayout(after)}] 画面变化={moved} 连续无新卡={unchangedDrags}");
            _snapshot = after;
            if (unchangedDrags >= 2)
            {
                var missedBottomRow = Rows(after)
                    .Where(row => row.Top >= ShinyTreasureReader.RowMinTop && row.Top <= ShinyTreasureReader.RowMaxTop)
                    .OrderBy(row => row.Top)
                    .FirstOrDefault(row => !IsRowDone(row));
                if (missedBottomRow is not null)
                {
                    Log($"检测到列表底部仍有未处理完整行（行顶={missedBottomRow.Top}），先补扫后再收尾");
                    continue;
                }
                Log("连续两次滚动无新卡且底部所有完整行均已处理，判定滚到底，正常结束整店遍历");
                return "滚到底（连续两次滚动无新卡）";
            }
        }
    }

    private void ApplyHeadersAbove(int rowTop)
    {
        if (_snapshot is null) return;
        foreach (var header in _snapshot.Categories.Where(category => category.Y <= rowTop - 20).OrderBy(category => category.Y))
        {
            if (string.Equals(_currentCategory, header.Name, StringComparison.Ordinal)) continue;
            Log($"分类切换：{(_currentCategory ?? "未判定")} → {header.Name}（标题Y={header.Y}，行顶={rowTop}）");
            _currentCategory = header.Name;
        }
    }

    // ---------------- 行内逐卡处理 ----------------

    private async Task ProcessRowAsync(Row row, CancellationToken token)
    {
        var column = 0;
        var guard = 0;
        while (column < ShinyTreasureReader.ColumnCount && guard++ < 80)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = _snapshot!;
            var rowNow = Rows(snapshot).FirstOrDefault(candidate => Math.Abs(candidate.Top - row.Top) <= 30);
            if (rowNow is null)
            {
                Log($"行顶{row.Top} 已不在当前画面（可能因卡片补齐或滚动变化），结束本行交回主循环重新采集");
                return;
            }
            var card = rowNow.Cards.FirstOrDefault(candidate => candidate.Column == column);
            if (card is null)
            {
                Log($"行顶{rowNow.Top} 列{column + 1}：该位置未识别到卡片，跳过此格");
                column++;
                continue;
            }

            Log($"检查卡片：{card.Describe()} 分类={_currentCategory ?? "未判定"} 完整可见={card.FullyVisible} "
                + $"折扣诊断=[{card.DiscountDiagnostic}] 限购诊断=[{card.LimitDiagnostic}]");

            if (!card.FullyVisible)
            {
                Log($"行顶{card.Top} 列{column + 1}：卡片不完整可见，不点击，跳过");
                column++;
                continue;
            }
            if (card.DiscountUnreadable)
            {
                await host.WaitAsync(TimeSpan.FromMilliseconds(250), token);
                var newer = await ObserveShopAsync(token);
                _snapshot = newer;
                var updated = FindSameCard(newer, card);
                if (updated is null)
                {
                    _skippedUnknown++;
                    Log($"折扣复读时未找到同卡，跳过第{column + 1}列：{DescribeMissingSameCard(newer, card)}");
                    column++;
                    continue;
                }
                card = updated;
                snapshot = newer;
            }
            if (card.DiscountUnreadable)
            {
                _skippedUnknown++;
                _discountReadFailures++;
                Log($"WARN 卡片折扣读不到（连续第{_discountReadFailures}次）：行顶{card.Top} 列{column + 1} 诊断=[{card.DiscountDiagnostic}]");
                if (_discountReadFailures >= MaxReadFailures)
                    throw new ShinyTreasureException("折扣连续 3 次读不到，结束闪亮奇珍阶段");
                column++;
                continue;
            }
            _discountReadFailures = 0;

            var balance = snapshot.Balance;
            if (!balance.Known)
            {
                Log($"WARN 余额未识别，本张无法判断，不点击：行顶{card.Top} 列{column + 1} 诊断=[{balance.Diagnostic}]");
                column++;
                continue;
            }
            if (balance.Amount is long balanceValue && balanceValue <= settings.BalanceThreshold)
            {
                _balanceStop = true;
                Log($"余额 {balanceValue} ≤ 阈值 {settings.BalanceThreshold}：不买并停止整轮（原文=[{balance.Text}] 换算={balanceValue}）");
                return;
            }

            var buyable = ShinyTreasureRules.IsBuyable(card, settings, out var unknown, out var reason);
            if (unknown)
            {
                _skippedUnknown++;
                Log($"判定=未识别，不盲点，跳过：行顶{card.Top} 列{column + 1} 原因={reason}");
                column++;
                continue;
            }
            if (!buyable)
            {
                _skipped++;
                Log($"判定=不买，原因={reason}：行顶{card.Top} 列{column + 1} 名称=[{card.Name}]");
                column++;
                continue;
            }

            Log($"判定=可买，原因={reason}：行顶{card.Top} 列{column + 1} 名称=[{card.Name}] "
                + $"当前余额={balance.Amount}（原文=[{balance.Text}]）阈值={settings.BalanceThreshold}");
            // 只有同一商品在新画面上仍满足条件时，才允许打开购买弹窗。
            var confirmed = await ObserveShopAsync(token);
            _snapshot = confirmed;
            RequireMatchingBalance(balance, confirmed.Balance);
            var candidate = FindSameCard(confirmed, card);
            if (candidate is { DiscountUnreadable: true })
            {
                await host.WaitAsync(TimeSpan.FromMilliseconds(250), token);
                _snapshot = await ObserveShopAsync(token);
                RequireMatchingBalance(balance, _snapshot.Balance);
                candidate = FindSameCard(_snapshot, card);
            }
            if (candidate is null)
            {
                _skippedUnknown++;
                Log($"复核未找到同卡，跳过第{column + 1}列：{DescribeMissingSameCard(_snapshot!, card)}");
                column++;
                continue;
            }
            if (candidate.DiscountPercent != card.DiscountPercent)
            {
                _skippedUnknown++;
                var kind = candidate.DiscountUnreadable ? "复核折扣未识别" : "复核折扣变化";
                Log($"{kind}，跳过第{column + 1}列：{DescribeDiscountChange(card, candidate)}");
                column++;
                continue;
            }
            if (!ShinyTreasureRules.IsBuyable(candidate, settings, out _, out var reviewReason))
            {
                _skippedUnknown++;
                Log($"复核后不再可买，跳过第{column + 1}列：原因={reviewReason}（{candidate.Describe()}）");
                column++;
                continue;
            }
            var purchase = await PurchaseCardAsync(candidate, token);
            _snapshot = purchase.Snapshot;
            if (_balanceStop) return;
            if (purchase.Skipped)
            {
                if (purchase.Unaffordable) _skipped++;
                else _skippedUnknown++;
                column++;
                continue;
            }
            // 若本次已按 MAX 购买，但同一格仍是同商品（同名、同折扣、同周期）且限购余量严格减少仍未清零，
            // 说明余额已被该商品买至上限、剩余限购买不起，直接推进到下一列继续扫描后续更便宜的商品，避免死磕同一张卡。
            // （要求同折扣且余量严格减少，避免把买空后前移补齐的同名不同折扣卡——如 -90% 买空后前移的 -50% 同名卡——误跳过。）
            var remainingSame = _snapshot.Cards.FirstOrDefault(c =>
                c.Column == column
                && Math.Abs(c.Top - row.Top) <= SameCardMaxTopDrift
                && !c.SoldOut
                && !string.IsNullOrWhiteSpace(c.Name)
                && string.Equals(c.Name, candidate.Name, StringComparison.Ordinal)
                && c.DiscountPercent == candidate.DiscountPercent
                && c.Cycle == candidate.Cycle
                && candidate.LimitCount is int beforeLimit
                && c.LimitCount is int afterLimit
                && afterLimit > 0
                && afterLimit < beforeLimit);
            if (remainingSame is not null)
            {
                Log($"列{column + 1} 名称=[{candidate.Name}] 已按 MAX 买至余额上限（限购 {candidate.LimitCount}→{remainingSame.LimitCount}），切到下一列继续扫描");
                column++;
            }
            // 购买成功且该格变为售罄或换成了新商品时不递增 column：下轮循环会立刻处理前移补齐的新卡或自动跳过售罄卡。
        }
        if (guard >= 80)
            Log($"WARN 行顶{row.Top} 处理循环达到安全上限，结束本行");
    }

    /// <summary>
    /// 按身份匹配同一张卡：同列+同名+同周期+同限购余量/总量+同售罄+双方完整可见，
    /// 行顶允许漂移≤60px（约 18/19px 惯性漂移安全，远小于行距 360px 不跨行/跨列），多个候选取行顶最接近者。
    /// </summary>
    internal static ShinyTreasureCard? FindSameCard(ShinyTreasureSnapshot shop, ShinyTreasureCard card) =>
        shop.Cards
            .Where(other => card.FullyVisible && other.FullyVisible && other.Column == card.Column &&
                other.Name == card.Name && !string.IsNullOrWhiteSpace(card.Name) &&
                other.Cycle == card.Cycle && other.LimitCount == card.LimitCount &&
                other.LimitTotal == card.LimitTotal && other.SoldOut == card.SoldOut &&
                Math.Abs(other.Top - card.Top) <= SameCardMaxTopDrift)
            .OrderBy(other => Math.Abs(other.Top - card.Top))
            .ThenBy(other => other.Top)
            .FirstOrDefault();

    private static string DescribeDiscount(ShinyTreasureCard card) =>
        card.DiscountUnreadable
            ? $"读不到(原文=[{card.DiscountText}])"
            : card.DiscountPercent is int value ? $"-{value}%" : $"无折扣(原文=[{card.DiscountText}])";

    /// <summary>复核未找到同卡时的可分辨诊断：原行顶、新同列最近行顶与漂移量、同列候选差异。</summary>
    internal static string DescribeMissingSameCard(ShinyTreasureSnapshot shop, ShinyTreasureCard card)
    {
        var sameColumn = shop.Cards.Where(other => other.Column == card.Column)
            .OrderBy(other => Math.Abs(other.Top - card.Top)).ThenBy(other => other.Top).ToList();
        var nearest = sameColumn.FirstOrDefault(other => string.Equals(other.Name, card.Name, StringComparison.Ordinal))
            ?? sameColumn.FirstOrDefault();
        var nearestText = nearest is null
            ? "新行顶=未识别（同列无卡）"
            : $"新行顶={nearest.Top} 漂移={nearest.Top - card.Top}px（容差≤{SameCardMaxTopDrift}px）";
        var candidates = sameColumn.Count == 0
            ? "无"
            : string.Join("；", sameColumn.Take(4).Select(other =>
                $"顶{other.Top}(名称=[{other.Name}] 周期={other.CycleText} 限购={other.LimitCount?.ToString() ?? "?"}/{other.LimitTotal?.ToString() ?? "?"} "
                + $"售罄={(other.SoldOut ? "是" : "否")} 完整可见={(other.FullyVisible ? "是" : "否")} 折扣={DescribeDiscount(other)})"));
        return $"原行顶={card.Top} 列{card.Column + 1} 名称=[{card.Name}] 周期={card.CycleText} "
            + $"限购={card.LimitCount?.ToString() ?? "?"}/{card.LimitTotal?.ToString() ?? "?"} 售罄={(card.SoldOut ? "是" : "否")}；"
            + $"{nearestText}；同列候选={candidates}";
    }

    internal static string DescribeDiscountChange(ShinyTreasureCard original, ShinyTreasureCard candidate) =>
        $"原行顶={original.Top} 新行顶={candidate.Top} 漂移={candidate.Top - original.Top}px 列{original.Column + 1} "
        + $"名称=[{original.Name}] 原折扣={DescribeDiscount(original)} 新折扣={DescribeDiscount(candidate)}";

    private void RequireMatchingBalance(ShinyTreasureBalance? expected, ShinyTreasureBalance? current)
    {
        if (current is not { Known: true, Amount: long value })
        {
            var message = $"购买前余额未识别：期望=[{expected?.Describe() ?? "无"}] "
                + $"当前=[{current?.Describe() ?? "无"}] 诊断=[{current?.Diagnostic ?? "无"}]";
            Log("WARN " + message);
            throw new ShinyTreasureException(message + "，停止本轮购买");
        }
        if (expected?.Amount is not long expectedValue || expectedValue != value)
        {
            var message = $"购买前余额金额冲突：期望=[{expected?.Describe() ?? "无"}] "
                + $"当前=[{current.Describe()}] 诊断=[{current.Diagnostic}]";
            Log("WARN " + message);
            throw new ShinyTreasureException(message + "，停止本轮购买");
        }
        if (value <= settings.BalanceThreshold)
            throw new ShinyBalanceStopException($"余额 {value} 不高于阈值 {settings.BalanceThreshold}");
    }

    // ---------------- 购买流程 ----------------

    private async Task<PurchaseAttemptResult> PurchaseCardAsync(ShinyTreasureCard card, CancellationToken token)
    {
        var beforeBalance = _snapshot?.Balance;
        Log($"购买开始：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}] 购买前余额=[{beforeBalance?.Describe() ?? "无"}]");
        _balanceFailureFrameSaved = false;
        if (beforeBalance?.Amount is not long expectedAmount)
            throw new ShinyTreasureException($"购买前店铺余额缺失，停止本轮购买：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]");

        var dialog = await OpenPurchaseDialogAsync(card, token);
        if (dialog.Purchase is null)
        {
            Log("WARN 购买弹窗已出现但未读到「购买」按钮，等待重采（不点击）");
            dialog = await PollAsync("购买弹窗按钮复核", CardDialogPollMilliseconds, CardDialogPollMilliseconds,
                CardDialogTimeoutMilliseconds, o => o.Screen == ShinyTreasureScreen.PurchaseDialog && o.Purchase is not null, token);
        }
        if (dialog.Purchase is not { } purchase)
            throw new ShinyTreasureException($"未识别到购买弹窗的「MAX/购买」按钮（不盲点坐标）：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]");
        Log($"购买弹窗已确认：{purchase.Describe()}；弹窗内余额={dialog.Balance?.Describe() ?? "未读到"}；"
            + $"余额诊断=[{dialog.Balance?.Diagnostic ?? "无"}]");

        try
        {
            // 弹窗刚出现时可能仍处于滑入/弹性缩放尾声（实测 MAX/购买坐标会右移 ~18px），先等 300ms 再重采静止弹窗与余额，避免撞上点击前画面变动拦截。
            await host.WaitAsync(TimeSpan.FromMilliseconds(300), token);
            var verified = await EnsureDialogBalanceAsync("购买前余额复核", expectedAmount, card, token);
            if (verified.Purchase!.PriceInsufficient)
            {
                Log($"当前余额 {verified.Balance?.Amount?.ToString() ?? "未知"} 不足购买单件商品（购买条现价标红）：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]，按 ESC 关弹窗跳过此卡继续扫描");
                await ClosePurchaseDialogAndReturnShopAsync(token);
                _snapshot = await ObserveShopAsync(token);
                return new(_snapshot, true, Unaffordable: true);
            }
            purchase = await ConfirmMaxAsync(verified.Purchase!, token);
            var (purchased, completeDialog) = await ConfirmPurchaseAsync(card, verified.Balance, token);
            if (!purchased)
                throw new ShinyTreasureException($"购买结果无法确认（完成弹窗/余额下降/卡片变化都未出现）：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]");
            if (completeDialog is { } complete)
            {
                Log($"完成弹窗已确认：{complete.Describe()}");
                await ConfirmClosedAsync(token);
            }
            else
            {
                Log("购买已通过余额下降/卡片状态变化确认生效（未识别到完成弹窗），跳过关闭点击，直接重新采集本屏");
            }

            _purchased++;
            _snapshot = await ObserveShopAsync(token);
            Log($"单件购买完成：累计购买={_purchased} MAX实际点击={_maxClicks} 购买前余额=[{beforeBalance?.Describe() ?? "无"}] "
                + $"购买后余额=[{_snapshot.Balance.Describe()}]；重新采集本屏={_snapshot.Cards.Count}张并继续左→右、上→下扫描");
            if (_snapshot.Balance.Known && _snapshot.Balance.Amount <= settings.BalanceThreshold)
            {
                _balanceStop = true;
                Log($"购买后余额 {_snapshot.Balance.Amount} ≤ 阈值 {settings.BalanceThreshold}：立即停止后续购买");
            }
            return new(_snapshot, false);
        }
        catch (ShinyBalanceSkipException skip)
        {
            Log("WARN " + skip.Message);
            SaveBalanceFailureFrame("单卡余额未验证");
            await ClosePurchaseDialogAndReturnShopAsync(token);
            _snapshot = await ObserveShopAsync(token);
            Log($"余额未验证已跳过该卡：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]；"
                + "继续扫描下一张（不点 MAX、不点购买）");
            return new(_snapshot, true);
        }
    }

    /// <summary>
    /// 购买弹窗内余额必须与购买前店铺余额一致且高于阈值才允许 MAX/购买。
    /// 未识别或金额冲突只做有限重读；仍失败抛 ShinyBalanceSkipException，由调用方关弹窗跳过该卡。
    /// 已知余额不高于阈值则沿用正常「停止整轮」语义。
    /// </summary>
    private async Task<ShinyTreasureObservation> EnsureDialogBalanceAsync(string step, long expectedAmount,
        ShinyTreasureCard card, CancellationToken token)
    {
        ShinyTreasureObservation? last = null;
        for (var attempt = 1; attempt <= DialogBalanceAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 1)
                await host.WaitAsync(TimeSpan.FromMilliseconds(DialogBalanceRetryDelayMilliseconds), token);
            var observed = await host.ObserveAsync(token);
            last = observed;
            if (observed.Screen != ShinyTreasureScreen.PurchaseDialog || observed.Purchase is null)
            {
                Log($"WARN {step} 第{attempt}/{DialogBalanceAttempts}次：画面={observed.Screen}，"
                    + "购买弹窗或按钮不可用，暂不读取余额");
                if (observed.Screen == ShinyTreasureScreen.Shop)
                    throw new ShinyBalanceSkipException($"{step}：购买弹窗已消失，跳过该卡");
                if (observed.Screen == ShinyTreasureScreen.Home)
                    throw new ShinyTreasureLostException($"{step}：已回到家园中枢，停止闪亮奇珍购买");
                if (attempt == DialogBalanceAttempts)
                    throw new ShinyTreasureException($"{step}：购买弹窗状态无法确认（画面={observed.Screen}），停止本轮购买");
                continue;
            }

            var balance = observed.Balance;
            if (balance is null)
            {
                Log($"WARN {step} 第{attempt}/{DialogBalanceAttempts}次余额未识别：弹窗未读到任何余额通路；继续重读");
                continue;
            }
            // 双路已确认且不高于阈值仍按原口径停止整轮（即使与购买前余额不一致，也优先安全停止）。
            if (balance is { Known: true, Amount: long knownAmount } && knownAmount <= settings.BalanceThreshold)
                throw new ShinyBalanceStopException($"弹窗余额 {knownAmount} 不高于阈值 {settings.BalanceThreshold}");

            var verified = ShinyTreasureReader.VerifyDialogBalance(balance, expectedAmount);
            Log($"{step} 第{attempt}/{DialogBalanceAttempts}次：弹窗OCR原文=[{balance.Text}] 置信度={balance.Confidence:F2}；"
                + $"期望余额={expectedAmount}；判定={(verified.Known ? "通过" : "拒绝")}；依据=[{verified.Diagnostic}]");
            if (verified.Known && verified.Amount is long amount && amount == expectedAmount)
            {
                if (amount <= settings.BalanceThreshold)
                    throw new ShinyBalanceStopException($"弹窗余额 {amount} 不高于阈值 {settings.BalanceThreshold}");
                return observed with { Balance = verified };
            }

            var reason = verified.Diagnostic.Contains("余额冲突", StringComparison.Ordinal) ? "余额冲突" : "余额未识别";
            if (ShinyTreasureReader.IsLikelyTruncatedDigits(balance, expectedAmount))
                Log($"WARN {step} 第{attempt}次数字区疑似截断误读：数字区原文=[{balance.DigitsText}] 解析={balance.DigitsAmount} "
                    + $"期望={expectedAmount}；仍 fail-closed，不点 MAX/不购买");
            Log($"WARN {step} 第{attempt}次{reason}；依据=[{verified.Diagnostic}]；继续重读");
        }

        SaveBalanceFailureFrame(step);
        var lastBalance = last?.Balance;
        var lastKind = lastBalance is { Known: true, Amount: long lastAmount }
            ? $"冲突/不一致（最后={lastAmount}）"
            : "未识别";
        throw new ShinyBalanceSkipException($"{step}：弹窗余额{lastKind}（期望={expectedAmount}，"
            + $"最后原文=[{lastBalance?.Text ?? ""}]，诊断=[{lastBalance?.Diagnostic ?? "无"}]），跳过该卡");
    }

    /// <summary>仅关闭当前购买弹窗回商店；不点任何卡片/按钮，ESC 最多 2 次。</summary>
    private async Task ClosePurchaseDialogAndReturnShopAsync(CancellationToken token)
    {
        var escapes = 0;
        for (var observation = 1; observation <= 8; observation++)
        {
            token.ThrowIfCancellationRequested();
            var observed = await host.ObserveAsync(token);
            Log($"关闭购买弹窗观察 第{observation}/8次：画面={observed.Screen}");
            if (observed.Screen == ShinyTreasureScreen.Shop) return;
            if (observed.Screen == ShinyTreasureScreen.Home)
                throw new ShinyTreasureLostException("关闭购买弹窗时已回到家园中枢，停止闪亮奇珍购买");
            if (observed.Screen != ShinyTreasureScreen.PurchaseDialog)
            {
                await host.WaitAsync(TimeSpan.FromMilliseconds(400), token);
                continue;
            }
            if (escapes >= 2)
            {
                Log("WARN 购买弹窗已按 ESC 2 次仍未关闭，停止本轮购买");
                break;
            }
            escapes++;
            var pressed = await host.PressEscapeAsync(token);
            if (!pressed)
            {
                Log("WARN 关闭购买弹窗 ESC 未能发出，稍后重试");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            Log($"关闭购买弹窗 第{escapes}/2次 ESC 已发出，等待画面回到商店");
            await host.WaitAsync(TimeSpan.FromMilliseconds(EscapeWaitMilliseconds), token);
        }
        throw new ShinyTreasureException("购买弹窗余额未验证，ESC 关闭弹窗失败，停止本轮购买");
    }

    private void SaveBalanceFailureFrame(string reason)
    {
        if (_balanceFailureFrameSaved) return;
        if (SaveDiagnosticFrame("购买弹窗余额", reason))
            _balanceFailureFrameSaved = true;
    }

    private bool SaveDiagnosticFrame(string stage, string reason)
    {
        if (logDirectory is null || host.LastObservedFrame is not { } frame) return false;
        if (_diagnosticShotCount >= MaxDiagnosticShotsPerRun) return false;
        var path = DiagnosticScreenshotStore.TrySave(logDirectory, frame, "闪亮奇珍", stage, reason, out var error);
        if (path is not null)
        {
            _diagnosticShotCount++;
            Log($"[异常截图] 已保存现场画面（阶段={stage}，仅本地 logs）：{path}");
            return true;
        }
        Log($"WARN [异常截图] 保存失败（阶段={stage}）：{error}");
        return false;
    }


    private async Task<ShinyTreasureObservation> OpenPurchaseDialogAsync(ShinyTreasureCard card, CancellationToken token)
    {
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var check = await host.ObserveAsync(token);
                Log($"点卡片 第{attempt}/{MaxActionAttempts}次前复核：画面={check.Screen} 过渡态={(IsTransitional(check) ? "是" : "否")} 诊断=[{check.Diagnostic}]");
                if (check.Screen == ShinyTreasureScreen.PurchaseDialog) return check;
                if (check.Screen != ShinyTreasureScreen.Shop)
                {
                    Log($"WARN 复核画面={check.Screen} 不是商店：不重复点击卡片（避免点在已弹出的弹窗上），先等过渡态恢复");
                    var grace = await PollAsync("点卡片后过渡等待", CardDialogPollMilliseconds, CardDialogPollMilliseconds,
                        TransitionalGraceMilliseconds, IsPurchaseDialog, token);
                    if (grace.Screen == ShinyTreasureScreen.PurchaseDialog) return grace;
                    continue;
                }
            }
            Log($"点卡片 第{attempt}/{MaxActionAttempts}次：坐标=({card.Center.X},{card.Center.Y}) 预期信号=购买弹窗(数量/MAX/购买) "
                + $"首次等待=1s，未出现则每600ms轮询至最多2.5s");
            var clicked = await host.ClickAsync(card.Center, token);
            if (!clicked)
            {
                Log("WARN 卡片点击未能发出（输入不可用），重试");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            var obs = await PollAsync("点卡片", CardDialogFirstWaitMilliseconds, CardDialogPollMilliseconds,
                CardDialogTimeoutMilliseconds, IsPurchaseDialog, token);
            if (obs.Screen == ShinyTreasureScreen.PurchaseDialog) return obs;
            Log($"点卡片 第{attempt}次等待结束仍未出现购买弹窗：画面={obs.Screen} 过渡态={(IsTransitional(obs) ? "是" : "否")}；下一轮点击前会先复核是否仍停在商店");
        }
        throw new ShinyTreasureException($"点击卡片后未等到购买弹窗（重试 {MaxActionAttempts} 次）：行顶{card.Top} 列{card.Column + 1} 名称=[{card.Name}]");
    }

    /// <summary>
    /// 点 MAX 只点 1 次：首次等 800ms，之后每 400ms 轮询到最多 3s；点 MAX 后游戏会盖约 1s+ 的过渡遮罩，
    /// 期间画面/弹窗都识别不到（过渡态），继续等待而不是重复点击。成功=购买弹窗仍在（数量不可读时用退化判据）。
    /// </summary>
    private async Task<ShinyPurchaseDialog> ConfirmMaxAsync(ShinyPurchaseDialog purchase, CancellationToken token)
    {
        var delivered = false;
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var clicked = await host.ClickAsync(purchase.MaxPoint, token);
            if (!clicked)
            {
                Log("WARN MAX 点击未能发出（输入不可用），重试（尚未产生实际点击）");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            delivered = true;
            break;
        }
        if (!delivered) throw new ShinyTreasureException("点击 MAX 未能发出（输入不可用，重试 3 次）");

        _maxClicks++;
        Log($"点MAX 实际点击第{_maxClicks}次：坐标=({purchase.MaxPoint.X},{purchase.MaxPoint.Y}) 本次购买内 MAX 只点 1 次；"
            + $"首次等待=800ms，之后每400ms轮询至最多3s（过渡遮罩继续等待，最多再延2s）");
        var obs = await PollAsync("点MAX", MaxFirstWaitMilliseconds, MaxPollMilliseconds,
            MaxSettleTimeoutMilliseconds, IsPurchaseDialog, token);
        if (obs.Screen != ShinyTreasureScreen.PurchaseDialog)
        {
            Log($"WARN 点MAX 后等待上限内仍未确认购买弹窗：画面={obs.Screen} 过渡态={(IsTransitional(obs) ? "是" : "否")} 诊断=[{obs.Diagnostic}]");
            throw new ShinyTreasureException($"点击 MAX 后未确认购买弹窗（MAX 只点击 1 次，等待 {MaxSettleTimeoutMilliseconds}ms+过渡宽限）");
        }
        Log("MAX 已确认：数量文本变化不可读，采用退化判据「购买弹窗仍在且点击后 ≥800ms 未消失」；继续点购买");
        return obs.Purchase ?? purchase;
    }

    private async Task<(bool Purchased, ShinyCompleteDialog? Dialog)> ConfirmPurchaseAsync(ShinyTreasureCard card,
        ShinyTreasureBalance? balanceBefore, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (balanceBefore?.Amount is not long expectedAmount)
            throw new ShinyTreasureException("购买前余额缺失，停止本轮购买");
        var verified = await EnsureDialogBalanceAsync("点购买前余额复核", expectedAmount, card, token);
        var fresh = verified.Purchase ?? throw new ShinyTreasureException("点购买前未识别到「购买」按钮，停止本轮购买");
        var verifiedBalance = verified.Balance;
        var buyPoint = fresh.BuyPoint;
        Log($"点购买：坐标=({buyPoint.X},{buyPoint.Y}) 来源=当帧OCR「购买」按钮 "
            + $"预期信号=完成弹窗/余额下降/卡片变化 首次等待=1s，未出现则每400ms轮询至最多3s "
            + $"点击前余额=[{verifiedBalance?.Describe() ?? "未读到"}] 诊断=[{verifiedBalance?.Diagnostic ?? "无"}]");
        var clicked = await host.ClickAsync(buyPoint, token);
        if (!clicked)
        {
            throw new ShinyTreasureException("购买输入状态无法确认，停止购买");
        }
        var obs = await PollAsync("点购买", BuyFirstWaitMilliseconds, BuyPollMilliseconds,
            BuyTimeoutMilliseconds, IsCompleteDialog, token);
        if (obs.Screen == ShinyTreasureScreen.CompleteDialog && obs.Complete is { } complete)
            return (true, complete);
        if (await ConfirmPurchaseEffectAsync(card, verifiedBalance, token))
            return (true, null);
        Log($"点购买后无法确认结果：画面={obs.Screen}，不重试盲点，结束阶段");
        throw new ShinyTreasureException("购买结果不明，停止本轮购买，不重复点击");
    }

    private async Task<bool> ConfirmPurchaseEffectAsync(ShinyTreasureCard card, ShinyTreasureBalance? balanceBefore, CancellationToken token)
    {
        var obs = await host.ObserveAsync(token);
        if (obs.Screen == ShinyTreasureScreen.CompleteDialog) return true;
        if (obs.Screen != ShinyTreasureScreen.Shop || obs.Snapshot is not { } shop)
        {
            Log($"购买结果旁证：当前画面={obs.Screen}，无法核对余额/卡片变化");
            return false;
        }
        if (balanceBefore is { Known: true, Amount: long before } && shop.Balance.Known && shop.Balance.Amount < before)
        {
            Log($"购买结果旁证=余额下降：{before} → {shop.Balance.Amount}（原文=[{shop.Balance.Text}]）");
            return true;
        }
        var now = shop.Cards.FirstOrDefault(candidate => candidate.Column == card.Column && Math.Abs(candidate.Top - card.Top) <= SameCardMaxTopDrift);
        if (now is null)
        {
            if (FindSameCard(shop, card) is null && shop.Cards.Count > 0)
            {
                Log($"购买结果旁证=原卡位置已清空（原卡=[{card.Name}] 未再出现）");
                return true;
            }
            Log("未能重新识别该卡，无法确认购买结果");
            return false;
        }
        if (!string.IsNullOrWhiteSpace(now.Name) && !string.Equals(now.Name, card.Name, StringComparison.Ordinal))
        {
            if (FindSameCard(shop, card) is null)
            {
                Log($"购买结果旁证=该格已由后续商品前移补齐（原卡=[{card.Name}] → 新卡=[{now.Name}]）");
                return true;
            }
            return false;
        }
        if (string.IsNullOrWhiteSpace(now.Name))
            return false;
        if (now.SoldOut && !card.SoldOut)
        {
            Log($"购买结果旁证=该卡变为已售罄（原文=[{now.SoldOutText}]）");
            return true;
        }
        if (card.LimitCount is int beforeCount && now.LimitCount is int afterCount && afterCount < beforeCount)
        {
            Log($"购买结果旁证=该卡限购余量减少：{beforeCount} → {afterCount}");
            return true;
        }
        Log("购买结果旁证：余额未下降、卡片状态未变化，购买结果无法确认");
        return false;
    }

    private async Task ConfirmClosedAsync(CancellationToken token)
    {
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var frame = await PollAsync($"关闭完成弹窗 第{attempt}次前复核", ClosePollMilliseconds, ClosePollMilliseconds,
                CloseTimeoutMilliseconds, o => o.Screen == ShinyTreasureScreen.Shop || o.Complete?.ClosePoint is not null, token);
            if (frame.Screen == ShinyTreasureScreen.Shop)
            {
                Log("完成弹窗已消失（当帧为商店），无需点击关闭");
                return;
            }
            if (frame.Screen != ShinyTreasureScreen.CompleteDialog || frame.Complete?.ClosePoint is not { } anchor)
            {
                Log($"WARN 关闭前未识别到完成弹窗关闭锚点：画面={frame.Screen}，不点击（不盲点固定坐标）");
                throw new ShinyTreasureException("关闭完成弹窗时未识别到「点击下方空白处关闭」锚点，不点击固定坐标");
            }
            if (!TryResolveClosePoint(anchor, CardHotSpots(), out var point, out var diagnostic))
                throw new ShinyTreasureException("未找到安全的完成弹窗关闭点：" + diagnostic);
            Log($"关闭完成弹窗 第{attempt}/{MaxActionAttempts}次：{diagnostic}；锚点文本中心=({anchor.X},{anchor.Y}) "
                + $"点击=({point.X},{point.Y}) 预期信号=回到闪亮奇珍商店 首次等待=0.5s，未出现则每300ms轮询至最多2s");
            var clicked = await host.ClickAsync(point, token);
            if (!clicked)
            {
                Log("WARN 关闭弹窗点击未能发出（输入不可用），重试");
                await host.WaitAsync(TimeSpan.FromMilliseconds(InputRetryDelayMilliseconds), token);
                continue;
            }
            var obs = await PollAsync("关闭完成弹窗", CloseFirstWaitMilliseconds, ClosePollMilliseconds,
                CloseTimeoutMilliseconds, IsShop, token);
            if (obs.Screen == ShinyTreasureScreen.Shop)
            {
                Log("完成弹窗已关闭：确认回到闪亮奇珍商店");
                return;
            }
            Log($"关闭完成弹窗 第{attempt}次未回到商店：画面={obs.Screen} 过渡态={(IsTransitional(obs) ? "是" : "否")} "
                + $"诊断=[{obs.Diagnostic}]；下一轮会重新识别完成弹窗后再点");
        }
        throw new ShinyTreasureException($"关闭完成弹窗后未确认弹窗消失（重试 {MaxActionAttempts} 次，未盲点）");
    }

    /// <summary>
    /// 由完成弹窗文本锚点推导安全关闭点：必须落在弹窗矩形内，且距任意卡片中心 ≥ MinCloseToCardCenterDistance，
    /// 取离锚点最近的候选点。找不到则不返回（调用方不点击）。
    /// </summary>
    internal static bool TryResolveClosePoint(ClientPoint anchor, IReadOnlyList<ClientPoint> cardCenters,
        out ClientPoint point, out string diagnostic)
    {
        var region = ShinyTreasureReader.DialogRegion;
        point = default;
        if (anchor.X < region.X || anchor.X > region.X + region.Width || anchor.Y < region.Y || anchor.Y > region.Y + region.Height)
        {
            diagnostic = $"锚点({anchor.X},{anchor.Y}) 不在弹窗矩形({region.X},{region.Y},{region.Width},{region.Height})内，拒绝点击";
            return false;
        }
        if (MinDistance(anchor, cardCenters) >= MinCloseToCardCenterDistance)
        {
            point = anchor;
            diagnostic = $"关闭点=({anchor.X},{anchor.Y})=识别锚点原样 距最近卡中心={MinDistance(anchor, cardCenters):F0}px"
                + $"(≥{MinCloseToCardCenterDistance}) 在弹窗矩形内=是 卡片中心数={cardCenters.Count}";
            return true;
        }
        var bestScore = double.MaxValue;
        for (var y = region.Y + ClosePointGridStep; y <= region.Y + region.Height - ClosePointGridStep; y += ClosePointGridStep)
        for (var x = region.X + ClosePointGridStep; x <= region.X + region.Width - ClosePointGridStep; x += ClosePointGridStep)
        {
            var candidate = new ClientPoint(x, y);
            if (MinDistance(candidate, cardCenters) < MinCloseToCardCenterDistance) continue;
            var score = Distance(candidate, anchor);
            if (score >= bestScore) continue;
            bestScore = score;
            point = candidate;
        }
        if (bestScore == double.MaxValue)
        {
            diagnostic = $"未找到满足「弹窗矩形内且距所有卡中心≥{MinCloseToCardCenterDistance}px」的关闭点：锚点=({anchor.X},{anchor.Y}) 卡片中心数={cardCenters.Count}";
            return false;
        }
        diagnostic = $"关闭点=({point.X},{point.Y}) 由锚点({anchor.X},{anchor.Y})推导 位移={bestScore:F0}px "
            + $"距最近卡中心={MinDistance(point, cardCenters):F0}px(≥{MinCloseToCardCenterDistance}) 在弹窗矩形内=是 卡片中心数={cardCenters.Count}";
        return true;
    }

    /// <summary>当前商店快照里的卡片点击热点（列中心 + top+150）；没有快照时用两行网格兜底。</summary>
    private IReadOnlyList<ClientPoint> CardHotSpots()
    {
        if (_snapshot is { Cards.Count: > 0 } snapshot)
            return snapshot.Cards.Select(card => new ClientPoint(card.Center.X, card.Top + ShinyTreasureReader.CardCenterOffsetY)).ToArray();
        const int firstHotSpotY = 183;
        return ShinyTreasureReader.ColumnCenters
            .SelectMany(x => new[] { firstHotSpotY, firstHotSpotY + ShinyTreasureReader.RowPitch }
                .Select(y => new ClientPoint(x, y)))
            .ToArray();
    }

    private static double Distance(ClientPoint left, ClientPoint right)
    {
        var dx = left.X - right.X;
        var dy = left.Y - right.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double MinDistance(ClientPoint point, IReadOnlyList<ClientPoint> others)
    {
        if (others.Count == 0) return double.MaxValue;
        var min = double.MaxValue;
        foreach (var other in others)
        {
            var distance = Distance(point, other);
            if (distance < min) min = distance;
        }
        return min;
    }

    /// <summary>
    /// 轮询观察：首次等 firstWaitMs，之后每 intervalMs 采样一次，直到 success 命中或等待上限；
    /// 命中过渡态（遮罩/全暗）时继续等待且不计入重试，最多再把上限延长 transitionalGraceMs。
    /// </summary>
    private async Task<ShinyTreasureObservation> PollAsync(string stage, int firstWaitMs, int intervalMs, int timeoutMs,
        Func<ShinyTreasureObservation, bool> success, CancellationToken token)
    {
        var waited = firstWaitMs;
        await host.WaitAsync(TimeSpan.FromMilliseconds(firstWaitMs), token);
        var polls = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            polls++;
            var obs = await host.ObserveAsync(token);
            var transitional = IsTransitional(obs);
            Log($"{stage} 轮询第{polls}次：已等待={waited}ms 画面={obs.Screen} 过渡态={(transitional ? "是→继续等待(不计重试)" : "否")} "
                + $"过渡态标记={obs.Transitional} 诊断=[{obs.Diagnostic}]");
            if (success(obs)) return obs;
            var limit = transitional ? timeoutMs + TransitionalGraceMilliseconds : timeoutMs;
            if (waited >= limit)
            {
                Log($"{stage} 轮询结束：已达等待上限 {limit}ms（过渡态宽限{(transitional ? "已用" : "未用")}），画面={obs.Screen}");
                return obs;
            }
            await host.WaitAsync(TimeSpan.FromMilliseconds(intervalMs), token);
            waited += intervalMs;
        }
    }

    /// <summary>过渡态：画面无法识别（遮罩/淡入淡出/全暗/弹窗未画完）。等待重采，既不计重试也不判失败。</summary>
    private static bool IsTransitional(ShinyTreasureObservation observation) =>
        observation.Screen == ShinyTreasureScreen.Unknown;

    private static bool IsPurchaseDialog(ShinyTreasureObservation observation) =>
        observation.Screen == ShinyTreasureScreen.PurchaseDialog;

    private static bool IsCompleteDialog(ShinyTreasureObservation observation) =>
        observation.Screen == ShinyTreasureScreen.CompleteDialog;

    private static bool IsShop(ShinyTreasureObservation observation) =>
        observation.Screen == ShinyTreasureScreen.Shop;

    // ---------------- 行/布局签名 ----------------

    private static List<Row> Rows(ShinyTreasureSnapshot snapshot)
    {
        var rows = new List<(int Top, List<ShinyTreasureCard> Cards)>();
        foreach (var card in snapshot.Cards.OrderBy(card => card.Top).ThenBy(card => card.Column))
        {
            if (rows.Count > 0 && Math.Abs(rows[^1].Top - card.Top) <= 24) rows[^1].Cards.Add(card);
            else rows.Add((card.Top, [card]));
        }
        return rows.Select(row => new Row(row.Top, row.Cards.OrderBy(card => card.Column).ToArray())).ToList();
    }

    private static string RowKey(Row row) =>
        string.Join("|", row.Cards.OrderBy(card => card.Column).Select(card =>
            $"{card.Column}:{card.Name}:{card.CycleText}:{card.LimitCount?.ToString() ?? "?"}:"
            + $"{card.DiscountPercent?.ToString() ?? (card.DiscountUnreadable ? "!" : "-")}:{(card.SoldOut ? "S" : "N")}"));

    private static string LooseRowKey(Row row) =>
        string.Join("|", row.Cards.OrderBy(card => card.Column).Select(card =>
            $"{card.Column}:{card.CycleText}:{card.LimitCount?.ToString() ?? "?"}:"
            + $"{card.DiscountPercent?.ToString() ?? "-"}:{(card.SoldOut ? "S" : "N")}"));

    private static bool LayoutSame(ShinyTreasureSnapshot left, ShinyTreasureSnapshot right)
    {
        var a = Rows(left);
        var b = Rows(right);
        if (a.Count != b.Count) return false;
        for (var index = 0; index < a.Count; index++)
        {
            if (Math.Abs(a[index].Top - b[index].Top) > LayoutJitter) return false;
            if (!string.Equals(LooseRowKey(a[index]), LooseRowKey(b[index]), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static string DescribeLayout(ShinyTreasureSnapshot snapshot)
    {
        var rows = Rows(snapshot);
        if (rows.Count == 0) return $"行数=0 卡数={snapshot.Cards.Count}";
        return $"行数={rows.Count} " + string.Join(" | ", rows.Select(row =>
            $"行顶{row.Top}[{row.Cards.Count}张:" + string.Join(",", row.Cards.Select(card => card.Name.Length > 0 ? card.Name : "?")) + "]"));
    }
}
