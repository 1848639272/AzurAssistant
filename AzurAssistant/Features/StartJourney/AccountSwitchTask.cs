using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.StartJourney;

/// <summary>进入游戏的可选前置步骤。沿用同一输入会话，状态只在本次执行中有效。</summary>
internal sealed class AccountSwitchTask(string account, DailyUiTiming timing,
    Func<FrameSnapshot, AccountStep, string, CancellationToken, Task<AccountObservation>> observe)
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    internal static string? ConfigurationError(string account, bool enterGame, bool cloud) => account switch
    {
        "" => null,
        _ when !JourneyPhone.IsMask(account) => "账号设置无效，请重新绑定。",
        _ when cloud => "账号切换仅支持本地国服，请切换模式或解除本组的账号绑定。",
        _ when !enterGame => "本组已绑定账号，请先勾选进入游戏或解除绑定。",
        _ => null
    };

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        if (!JourneyPhone.IsMask(account)) return Stop("账号设置无效，请重新绑定。");
        var clock = context.Execution;
        using var deadline = clock.CreateDeadline(token);
        deadline.CancelAfter(Timeout);
        var ct = deadline.Token;
        var step = AccountStep.Locate;
        var search = new AccountListSearch();
        var checkedInitialPanel = false;
        var termsAccepted = false;
        var termsConfirmed = false;
        FrameSnapshot? previous = null;
        AccountObservation evidence = default;
        var generation = clock.Generation;
        var after = Now;
        long lastId = 0;
        var since = clock.Elapsed;
        context.Log("开始核对本组账号，仅选择游戏已记住的账号");
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await clock.DelayAsync(timing.PollInterval, ct);
                    var frame = await context.Frames.ReadAfterAsync(after, ct);
                    await clock.WaitAsync(ct);
                    if (frame.IsJapaneseClient || frame.Width != 1920 || frame.Height != 1080)
                        return Stop("账号切换仅支持本地国服标准画面。");
                    if (previous is not null && !previous.SameClientSurface(frame))
                        return Stop("切号期间游戏窗口已变化，请手动核对账号。");
                    if (frame.Id <= lastId || frame.SystemTimestamp <= after || !Current(frame))
                    {
                        evidence = default;
                        continue;
                    }
                    if (generation != clock.Generation || previous is not null && !previous.SameViewport(frame))
                    {
                        if (step >= AccountStep.List) return Stop("选账号时窗口或任务状态已变化，请重新核对。");
                        generation = clock.Generation;
                        evidence = default;
                    }
                    if (frame.SystemTimestamp - after > TimeSpan.FromSeconds(1)) evidence = default;
                    after = frame.SystemTimestamp;
                    lastId = frame.Id;
                    previous = frame;
                    var seen = await observe(frame, step, account, ct);
                    await clock.WaitAsync(ct);
                    if (seen.Page is not null)
                    {
                        // OCR 可能跨过原帧时限。仅当新帧中整个面板内容一致时，才计入本次观察。
                        var fresh = await context.Frames.ReadAfterAsync(Now, ct);
                        await clock.WaitAsync(ct);
                        if (generation != clock.Generation || !Current(fresh) || fresh.Id <= frame.Id ||
                            fresh.SystemTimestamp <= frame.SystemTimestamp ||
                            !AccountSwitchRecognizer.SameList(frame, fresh))
                            return Stop("核对时账号列表已变化，未继续操作。");
                        frame = previous = fresh;
                        after = fresh.SystemTimestamp;
                        lastId = fresh.Id;
                    }
                    if (!Current(frame) || generation != clock.Generation ||
                        seen.Action == AccountAction.Wait && seen.Page is null)
                    {
                        evidence = default;
                        continue;
                    }
                    if (seen.Action == AccountAction.Ambiguous)
                        return Stop("列表中有多个相同掩码的账号，请手动选择。");
                    if (seen.Action == AccountAction.Verification)
                        return Stop("登录需要人工验证，请手动完成。");
                    if (step == AccountStep.List && search.Active && seen.Page is null)
                        return Stop("账号列表状态已变化，请手动核对。");
                    if (seen.Action == AccountAction.AcceptTerms && termsAccepted ||
                        seen.Action == AccountAction.ConfirmTerms && termsConfirmed)
                    {
                        evidence = default;
                        continue;
                    }
                    if (evidence.Action != seen.Action || seen.Page is { } view && !view.SameAs(evidence.Page) ||
                        Math.Abs(evidence.Point.X - seen.Point.X) > 5 ||
                        Math.Abs(evidence.Point.Y - seen.Point.Y) > 5)
                    {
                        evidence = seen;
                        since = clock.Elapsed;
                        continue;
                    }
                    if (clock.Elapsed - since < timing.StableDuration) continue;
                    ct.ThrowIfCancellationRequested();
                    if (!checkedInitialPanel && step == AccountStep.Locate &&
                        (seen.Page is not null || seen.Action is AccountAction.Expand or AccountAction.AcceptTerms))
                    {
                        // 从已打开的内嵌面板启动时，焦点可能仍在助手。只在首次操作前请求置前一次。
                        checkedInitialPanel = true;
                        var anchor = seen.Page is null ? seen.Point : AccountListSearch.HoverPoint;
                        try { using var scope = context.Input.BindEmbeddedMenu(frame, anchor); }
                        catch (InputUnavailableException)
                        {
                            // 主窗口和子面板的焦点可能不同。请求结果不能授权输入，必须用新帧重验面板。
                            await context.Input.TryActivateWindowAsync(frame.WindowHandle, frame.ProcessId, ct);
                            evidence = default;
                            after = Now;
                            continue;
                        }
                    }
                    if (seen.Page is { } page)
                    {
                        step = AccountStep.List;
                        var point = AccountListSearch.HoverPoint;
                        if (search.Active && (!context.Input.TryReadPointerState(out var cursor) ||
                            cursor.LeftButtonDown || cursor.RightButtonDown ||
                            Math.Abs(cursor.X - frame.ClientLeft - point.X * frame.ContentWidth / 1920.0) > 5 ||
                            Math.Abs(cursor.Y - frame.ClientTop - point.Y * frame.ContentHeight / 1080.0) > 5))
                            return Stop("账号列表的鼠标位置已变化，未继续操作。");
                        var move = search.Advance(page, account);
                        if (move == AccountListMove.Stop) return Stop(search.Error);
                        if (move != AccountListMove.Choose)
                        {
                            using (context.Input.BindEmbeddedMenu(frame, point))
                            {
                                if (move == AccountListMove.Hover)
                                    await context.Input.MoveMenuPointerAsync(frame, point, ct);
                                else
                                    await context.Input.ScrollMenuAsync(frame, move == AccountListMove.Up ? 1 : -1, ct);
                            }
                            evidence = default;
                            await clock.DelayAsync(TimeSpan.FromMilliseconds(320), ct);
                            after = Now;
                            continue;
                        }
                        if (seen.Action != AccountAction.Choose) return Stop("未确认目标所在行。");
                    }
                    switch (seen.Action)
                    {
                        case AccountAction.Complete:
                            context.Log("已核对所选账号并确认登录返回");
                            return new(true, "已切换账号");
                        case AccountAction.WrongSelection: return Stop("选中栏与绑定账号不一致，未点击登录。");
                        case AccountAction.ConfirmTerms when !termsAccepted:
                            return Stop("未观察到本次协议的第一步，请手动核对。");
                    }
                    var (next, message) = (step, seen.Action) switch
                    {
                        (AccountStep.Locate, AccountAction.Escape) => (AccountStep.Menu, "打开游戏主菜单"),
                        (AccountStep.Locate or AccountStep.Menu, AccountAction.Return) => (AccountStep.ReturnPrompt, "请求返回登录界面"),
                        (AccountStep.ReturnPrompt, AccountAction.ConfirmReturn) => (AccountStep.Title, "确认返回登录界面"),
                        (AccountStep.Title or AccountStep.Locate, AccountAction.Logout) => (AccountStep.LogoutPrompt, "点击 MJ 账号按钮，等待登出确认"),
                        (AccountStep.LogoutPrompt, AccountAction.ConfirmLogout) => (AccountStep.Picker, "确认登出，等待账号列表入口"),
                        (AccountStep.Picker or AccountStep.Locate, AccountAction.Expand) => (AccountStep.List, "展开已记住的账号"),
                        (AccountStep.List or AccountStep.Picker or AccountStep.Locate, AccountAction.Choose) => (AccountStep.Verify, "已选择当前画面的匹配账号，等待选中栏复核"),
                        (AccountStep.Verify, AccountAction.Login) => (AccountStep.Submitted, "已复核目标账号，等待登录结果"),
                        (_, AccountAction.AcceptTerms) => (step, "已点击协议提示中的同意，等待画面变化"),
                        (_, AccountAction.ConfirmTerms) => (step, "已确认协议二次提示，继续核对登录状态"),
                        _ => throw new InvalidOperationException("账号切换步骤不匹配。")
                    };
                    if (seen.Action == AccountAction.Escape)
                        await context.Input.PressMenuKeyAsync(frame, GameKey.Escape, ct);
                    else
                    {
                        using var panel = seen.Action is AccountAction.Expand or AccountAction.Choose or AccountAction.Login
                            or AccountAction.AcceptTerms or AccountAction.ConfirmTerms
                            ? context.Input.BindEmbeddedMenu(frame, seen.Point) : null;
                        await context.Input.ClickMenuAsync(frame, seen.Point, ct);
                        if (seen.Action == AccountAction.AcceptTerms) termsAccepted = true;
                        if (seen.Action == AccountAction.ConfirmTerms) termsConfirmed = true;
                    }
                    context.Log(message);
                    step = next;
                    evidence = default;
                    await clock.DelayAsync(timing.ActionSettle, ct);
                    after = Now;
                }
                catch (ObservationInvalidatedException)
                {
                    if (step >= AccountStep.List) return Stop("账号选择画面已失效，请重新核对。");
                    evidence = default;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Stop(step switch
            {
                AccountStep.Picker => "游戏画面中未识别到登录面板，请检查是否弹出了独立登录窗口。",
                AccountStep.List => "未在账号列表中唯一确认目标，请检查账号是否已记住。",
                AccountStep.Verify => "未确认所选账号，未点击登录。",
                AccountStep.Submitted => "已提交登录但未确认返回游戏，请手动核对，未重复提交。",
                _ => "未确认切号所需的游戏画面，请检查游戏状态。"
            });
        }
        catch (InputUnavailableException) { return Stop("切号期间输入条件已变化，请手动核对账号。"); }
        finally { context.Input.ReleaseAll(); }

        bool Current(FrameSnapshot frame) => clock.IsObservationCurrent(frame) &&
            (Now - frame.SystemTimestamp) is var age && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1);
        TaskResult Stop(string message)
        {
            // 登录面板可能包含个人信息，只写通用原因，跳过常规失败截图和页面恢复。
            context.Log(message);
            return new(false, message, FailureReported: true) { AllowPageRecovery = false };
        }
    }

    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
}
