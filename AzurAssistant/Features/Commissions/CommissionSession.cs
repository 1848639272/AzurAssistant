using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;

namespace AzurAssistant.Features.Commissions;

internal sealed record CommissionFrame(FrameSnapshot Frame, CommissionObservation Ui, CommissionRead Read = CommissionRead.Details);
internal sealed class CommissionStepException(string message, bool allowPageRecovery = true) : Exception(message)
{
    public bool AllowPageRecovery { get; } = allowPageRecovery;
}

/// <summary>Bounded observations and actions within the runner's existing frame feed and input lease.</summary>
internal sealed partial class CommissionSession(TaskContext context, ICommissionRecognizer recognizer, CommissionLayout layout, DailyUiTiming timing)
{
    private TimeSpan _after = Now;
    private long _lastId;
    private FrameSnapshot? _identity;
    private readonly MainMenuEvidence _menu = MainMenuEvidence.For(context);
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private static bool Fresh(FrameSnapshot frame, TimeSpan? maximumAge = null) => Now - frame.SystemTimestamp is var age
        && age >= TimeSpan.Zero && age < (maximumAge ?? TimeSpan.FromSeconds(1));
    public void Log(string message) => context.Log(message);

    public async Task<CommissionFrame> WaitAsync(string step, Func<CommissionObservation, bool> accept, CancellationToken token,
        CommissionRead read = CommissionRead.Details, TimeSpan? timeout = null, TimeSpan? maxFrameAge = null,
        TimeSpan? autoBattlePollInterval = null, Func<CommissionFrame, CancellationToken, Task>? observeEntry = null, Action? interrupted = null)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(timeout ?? timing.StepTimeout);
        CommissionFrame? previous = null;
        var stableAt = TimeSpan.Zero;
        var last = "尚无有效新帧";
        var generation = context.Execution.Generation;
        try
        {
            while (true)
            {
                var frame = await context.Frames.ReadAfterAsync(_after, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                if (generation != context.Execution.Generation)
                { generation = context.Execution.Generation; previous = null; interrupted?.Invoke(); }
                if (frame.Id <= _lastId || frame.SystemTimestamp <= _after || !Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
                { previous = null; interrupted?.Invoke(); await context.Execution.DelayAsync(timing.PollInterval, deadline.Token); continue; }
                CheckIdentity(frame);
                if (previous is not null && !previous.Frame.SameViewport(frame)) { previous = null; interrupted?.Invoke(); }
                _after = frame.SystemTimestamp; _lastId = frame.Id;
                var recognitionStarted = Now;
                var ui = await recognizer.ObserveAsync(frame, read, deadline.Token);
                await context.Execution.WaitAsync(deadline.Token);
                if (!context.Execution.IsObservationCurrent(frame)) { previous = null; interrupted?.Invoke(); continue; }
                last = $"{ui.Page}；识别耗时 {(Now - recognitionStarted).TotalMilliseconds:F0}ms；帧龄 {(Now - frame.SystemTimestamp).TotalMilliseconds:F0}ms；{ui.EvidenceKey}；{ui.Diagnostic}";
                var current = new CommissionFrame(frame, ui, read);
                if (ui.Page != CommissionPage.Menu) _menu.Clear();
                if (observeEntry is not null) await observeEntry(current, deadline.Token);
                if (interrupted is not null && (!Fresh(frame, maxFrameAge) || !context.Execution.IsObservationCurrent(frame)))
                { previous = null; interrupted(); continue; }
                if (Fresh(frame, maxFrameAge) && ui.Page != CommissionPage.Unknown && accept(ui))
                {
                    var reuseMenu = ui.Page == CommissionPage.Menu && _menu.CanReuse(frame, context.Execution);
                    if (!reuseMenu && (previous is null || !Same(previous.Ui, ui))) { previous = current; stableAt = frame.SystemTimestamp; }
                    else if (reuseMenu || frame.SystemTimestamp - stableAt >= timing.StableDuration)
                    {
                        if (ui.Page == CommissionPage.Menu) _menu.Remember(frame, context.Execution);
                        return current;
                    }
                }
                else previous = null;
                var poll = autoBattlePollInterval is { } battlePoll && Fresh(frame, maxFrameAge)
                    && ui.Page == CommissionPage.Battle && ui.AutoRunning ? battlePoll : timing.PollInterval;
                await PollAsync(poll, frame, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new CommissionStepException($"{step}超时，停止该项；最后观察：{last}"); }
    }

    private async Task PollAsync(TimeSpan delay, FrameSnapshot source, CancellationToken token)
    {
        if (delay <= timing.PollInterval)
        { await context.Execution.DelayAsync(delay, token); return; }
        var generation = context.Execution.Generation;
        var due = context.Execution.Elapsed + delay;
        // The slower recognition cadence does not delay pause/stop; resume discards this old page's remaining wait.
        var slice = timing.PollInterval > TimeSpan.Zero ? timing.PollInterval : TimeSpan.FromMilliseconds(200);
        while (due - context.Execution.Elapsed is var remaining && remaining > TimeSpan.Zero)
        {
            await context.Execution.DelayAsync(remaining < slice ? remaining : slice, token);
            if (generation != context.Execution.Generation || !context.Execution.IsObservationCurrent(source)) return;
        }
    }

    public Task<CommissionFrame> PageAsync(string step, CancellationToken token, params CommissionPage[] pages)
        => WaitAsync(step, u => pages.Contains(u.Page), token);

    internal Task<CommissionFrame> EnterHubAsync(CommissionFrame initial, CombatMenuRecovery? recovery, CancellationToken token)
    {
        CommissionFrame? observed = initial;
        async Task<CommissionFrame> Enter()
        {
            var current = observed ?? await PageAsync("确认委托的主菜单入口", token, CommissionPage.World, CommissionPage.Menu, CommissionPage.Hub);
            observed = null;
            if (current.Ui.Page == CommissionPage.Hub) return current;
            if (current.Ui.Page == CommissionPage.World)
            {
                current = await OpenEntryAsync(current, null, "打开主菜单", "确认主菜单", CommissionPage.Menu, recovery, token);
            }
            return await OpenEntryAsync(current, "entry", "打开委托", "等待委托入口页", CommissionPage.Hub, recovery, token);
        }
        return recovery is null ? Enter() : recovery.EnterAsync(context, Enter, token);
    }

    internal async Task<CommissionFrame> RunAutoBattleAsync(CommissionFrame battle, Func<CommissionObservation, bool> endOfBattle,
        CommissionActionTiming actionTiming, TimeSpan battleTimeout, CancellationToken token)
    {
        if (endOfBattle(battle.Ui)) return battle;
        if (battle.Ui.AutoRunning)
            Log("已确认游戏内自动战斗正在运行，继续等待结算");
        else
        {
            battle = await DelayAndObserveAsync("等待自动战斗按钮可操作", actionTiming.AutoBattleDelay,
                u => u.Page == CommissionPage.Battle || endOfBattle(u), token, battle.Read);
            if (endOfBattle(battle.Ui)) return battle;
            if (!battle.Ui.AutoRunning)
            {
                await KeyAsync(battle, GameKey.AutoBattle, "按 F1 启用游戏内自动战斗", token);
                battle = await WaitAsync("确认自动战斗已启用（需该难度三星通关）", u => endOfBattle(u)
                    || u.Page == CommissionPage.Battle && u.AutoRunning, token);
                if (endOfBattle(battle.Ui)) return battle;
            }
            else Log("已确认游戏内自动战斗正在运行，继续等待结算");
        }
        return await WaitAsync("等待游戏自动战斗结束", endOfBattle, token,
            timeout: battleTimeout, autoBattlePollInterval: actionTiming.AutoBattlePollInterval);
    }

    public async Task<CommissionFrame> DelayAndObserveAsync(string step, TimeSpan delay,
        Func<CommissionObservation, bool> accept, CancellationToken token, CommissionRead read = CommissionRead.Details)
    {
        await context.Execution.DelayAsync(delay, token);
        _after = Now;
        return await WaitAsync(step, accept, token, read);
    }

    internal async Task<CommissionFrame> OpenEntryAsync(CommissionFrame source, string? target, string step, string confirm,
        CommissionPage destination, CombatMenuRecovery? recovery, CancellationToken token)
    {
        if (source.Ui.Page == CommissionPage.Menu && target is not null)
            source = await WaitAsync("核对主菜单入口", ui => ui.Page == CommissionPage.Menu && ui.Targets.ContainsKey(target), token);
        var sent = await PerformAsync(source, step, token, current => target is null
            ? context.Input.PressMenuKeyAsync(current.Frame, GameKey.Escape, token)
            : ClickTargetAsync(current, target, step, token));
        if (recovery is null || sent.Generation != context.Execution.Generation)
        {
            await SettleAsync(token);
            return await PageAsync(confirm, token, destination);
        }

        await recovery.ObserveAfterInputAsync(context, sent.Source.Frame, timing.ActionSettle, token);
        _after = Now;
        return await WaitAsync(confirm, ui => ui.Page == destination, token, observeEntry: (current, ct) =>
            current.Ui.Page == sent.Source.Ui.Page && sent.Generation == context.Execution.Generation
                && current.Frame.SameViewport(sent.Source.Frame)
                ? recovery.CheckFrameAsync(context, current.Frame, ct) : Task.CompletedTask);
    }

    private Task ClickTargetAsync(CommissionFrame source, string target, string step, CancellationToken token)
    {
        if (!source.Ui.Targets.TryGetValue(target, out var point)) throw new CommissionStepException(step + "：按钮缺失");
        return context.Input.ClickMenuAsync(source.Frame, point, token);
    }

    public async Task ClickAsync(CommissionFrame source, string target, string step, CancellationToken token, TimeSpan? settleDelay = null)
    {
        await PerformAsync(source, step, token, current => ClickTargetAsync(current, target, step, token));
        await SettleAsync(token, settleDelay);
    }
    public async Task KeyAsync(CommissionFrame source, GameKey key, string step, CancellationToken token)
    {
        await PerformAsync(source, step, token, current => key == GameKey.Escape
            ? context.Input.PressMenuKeyAsync(current.Frame, key, token)
            : context.Input.PressKeyAsync(current.Frame, key, token));
        await SettleAsync(token);
    }
    public async Task<(CommissionFrame Source, bool Dragged)> DragAsync(CommissionFrame source, string path,
        string step, CancellationToken token, string? targetChapter = null)
    {
        var page = source.Ui.Page;
        var supported = page switch
        {
            CommissionPage.Daily => path is "list-left" or "list-right",
            CommissionPage.Story => path is "story-left" or "story-right",
            CommissionPage.AncestralList => path is "ancestral-up" or "ancestral-down",
            CommissionPage.AncestralStage => targetChapter is not null && path is ("ancestral-left" or "ancestral-right"),
            CommissionPage.Teams => path is "team-up" or "team-down",
            CommissionPage.Crisis => path is "crisis-up" or "crisis-down" or "tier-up" or "tier-down",
            _ => false
        };
        if (!supported) throw new CommissionStepException(step + "：页面不支持该拖动路径");
        // Reconfirm the page before choosing the starting point for this gesture.
        // Reserve the observation's lifetime for the whole gesture; the caller reads the new list afterwards.
        var dragFrameAge = TimeSpan.FromMilliseconds(500);
        bool Ready(CommissionObservation ui) => ui.Page == page && page switch
        {
            CommissionPage.AncestralList => Same(source.Ui, ui),
            CommissionPage.AncestralStage => CommissionListSearch.CanReadChapters(ui, targetChapter!),
            _ => true
        };
        var fresh = await WaitAsync(step + "：拖动前重新确认页面", Ready, token,
            CommissionRead.Navigation, maxFrameAge: dragFrameAge);
        if (page == CommissionPage.AncestralStage)
        {
            if (fresh.Ui.Name == targetChapter || fresh.Ui.Has(targetChapter!)) return (fresh, false);
            if (CommissionListSearch.ChapterDirection(fresh.Ui, targetChapter!) != path)
                throw new CommissionStepException(step + "：目标方向已改变，停止拖动");
        }
        Task Drag(CommissionFrame current)
        {
            var start = layout.Points[path + "-from"];
            var to = layout.Points[path + "-to"];
            if (page == CommissionPage.AncestralStage)
            {
                // The gaps do not accept drags. Align the entire stroke with a recognized card on the input frame.
                var card = current.Ui.Targets.Where(t => CommissionOptions.AncestralChapters.Contains(t.Key))
                    .OrderBy(t => Math.Abs(t.Value.X - start.X)).FirstOrDefault();
                var offset = card.Value.X - start.X;
                if (card.Key is null || Math.Abs(offset) > AncestralWarSongRecognizer.CardPitch)
                    throw new CommissionStepException(step + "：拖动区域内未确认章节卡片");
                start = start with { X = card.Value.X };
                to = to with { X = to.X + offset };
                Log($"从「{card.Key}」卡片拖动：({start.X}, {start.Y}) → ({to.X}, {to.Y})");
            }
            return context.Input.DragMenuAsync(current.Frame, start, to, token, dragFrameAge);
        }
        var sent = await PerformAsync(fresh, step, token, Drag, dragFrameAge);
        await SettleAsync(token);
        return (sent.Source, true);
    }
    private async Task<(CommissionFrame Source, long Generation)> PerformAsync(CommissionFrame source, string step, CancellationToken token, Func<CommissionFrame, Task> action,
        TimeSpan? maximumAge = null)
    {
        var refreshExpired = false;
        while (true)
        {
            await context.Execution.WaitAsync(token);
            if (refreshExpired || !context.Execution.IsObservationCurrent(source.Frame))
            {
                refreshExpired = false;
                var expected = source.Ui;
                var check = source.Read == CommissionRead.WeeklyExit ? "：继续前确认页面及返回按钮" : "：继续前复核副本、资源和按钮";
                source = await WaitAsync(step + check, ui => Same(expected, ui), token, source.Read,
                    maxFrameAge: maximumAge);
            }
            CheckIdentity(source.Frame);
            if (!Fresh(source.Frame, maximumAge)) throw new CommissionStepException(step + "：观察过期");
            var generation = context.Execution.Generation;
            _menu.Clear();
            try { context.Log(step); await action(source); return (source, generation); }
            catch (ObservationInvalidatedException error) { refreshExpired = error.ExpiredBeforeInput; }
        }
    }
    private async Task SettleAsync(CancellationToken token, TimeSpan? delay = null)
    { await context.Execution.DelayAsync(delay ?? timing.ActionSettle, token); _after = Now; }
    private void CheckIdentity(FrameSnapshot frame)
    {
        _identity ??= frame;
        if (!_identity.SameClientSurface(frame))
            throw new InputUnavailableException("委托执行中窗口或视口已变化，请重新开始。");
    }
    internal static bool Same(CommissionObservation a, CommissionObservation b) => a.EvidenceKey == b.EvidenceKey
        && a.Targets.Count == b.Targets.Count && a.Targets.All(t => b.Targets.TryGetValue(t.Key, out var p)
            && Math.Abs(t.Value.X - p.X) <= 6 && Math.Abs(t.Value.Y - p.Y) <= 6);
}
