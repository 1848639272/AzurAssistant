using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Combat;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Realtime;

public sealed record RealtimeTiming(TimeSpan PollInterval, TimeSpan DialogueCooldown,
    TimeSpan PickupCooldown, TimeSpan ResultTimeout)
{
    public int RequiredObservations { get; init; } = 2;
    public static TimeSpan DoubleClickGap { get; } = TimeSpan.FromMilliseconds(30);
    public TimeSpan ConfirmationSettle { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan TeleportRetryInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public static RealtimeTiming Default { get; } = new(TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(8));
    private static RealtimeTiming Fast { get; } = new(TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(100), Default.ResultTimeout) { RequiredObservations = 1 };
    public static RealtimeTiming ForMode(bool fast) => fast ? Fast : Default;
}

public sealed class RealtimeTask(IRealtimeRecognizer recognizer, bool skipDialogue, bool autoPickup,
    RealtimeTiming? timing = null, bool autoMining = false, bool autoLogging = false, bool autoTeleport = false,
    CombatTemplate? combatTemplate = null, IReadOnlyList<IRealtimeMiniGame>? miniGames = null, bool preferTeleportInList = false) : IGameTask
{
    public string Id => "realtime-assist";
    public string Name => "实时辅助";

    public async Task<TaskResult> ExecuteAsync(TaskContext context, CancellationToken token)
    {
        var combat = combatTemplate is null ? null : new FieldCombat(combatTemplate, combatTemplate.Strategy != null ? _ => true : null);
        using var miniGameHub = new RealtimeMiniGameHub(miniGames ?? []);
        if (!skipDialogue && !autoPickup && !autoMining && !autoLogging && !autoTeleport && combat is null && !miniGameHub.HasGames)
            return new(false, "请至少选择一项实时辅助功能");
        var delays = timing ?? RealtimeTiming.Default;
        if (delays.PollInterval <= TimeSpan.Zero || delays.DialogueCooldown <= TimeSpan.Zero
            || delays.PickupCooldown <= TimeSpan.Zero || delays.ResultTimeout <= TimeSpan.Zero
            || delays.ConfirmationSettle <= TimeSpan.Zero || delays.TeleportRetryInterval <= TimeSpan.Zero
            || delays.RequiredObservations is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(timing));
        var after = Now;
        var nextAction = TimeSpan.Zero;
        var skipArrowAllowedAfter = TimeSpan.Zero;

        var previousKey = "";
        var stable = 0;
        var absent = 0;
        string? pending = null;
        TimeSpan pendingAt = default;
        var timeoutReported = false;
        var dialogueRetryReported = false;
        TimeSpan? reminderRetryAfter = null;
        var selection = autoTeleport && preferTeleportInList ? new TeleportListSelection() : null;
        const int maxTeleportAttempts = 3;
        var teleportAttempts = 0;
        string? pendingTeleportTarget = null;
        TimeSpan trackedConfirmUntil = TimeSpan.MinValue;
        string? previousTeleportTarget = null;
        var viewportNotice = false;
        string? inputWaitReason = null;
        FrameSnapshot? previousFrame = null;
        var generation = context.Execution.Generation;
        context.Log($"实时辅助已启动（{(delays.RequiredObservations == 1 ? "高性能模式" : "普通模式")}）");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var wantsRetry = miniGameHub.WantsExpeditedFrames || pending is "teleport" || pending?.StartsWith("dialogue:", StringComparison.Ordinal) == true;
            var frame = wantsRetry ? await context.Frames.ReadForInputCheckAsync(after, token)
                : await context.Frames.ReadAfterAsync(after, token);
            if (frame is null) { ResetObservation(); await context.Execution.DelayAsync(delays.PollInterval, token); continue; }
            await context.Execution.WaitAsync(token);
            if (generation != context.Execution.Generation)
            { selection?.Interrupt(); generation = context.Execution.Generation; trackedConfirmUntil = TimeSpan.MinValue; ResetObservation(); miniGameHub.Invalidate(); }
            if (frame.SystemTimestamp <= after || (previousFrame is not null && frame.Id <= previousFrame.Id) || !Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
            { ResetObservation(); await context.Execution.DelayAsync(delays.PollInterval, token); continue; }
            after = frame.SystemTimestamp;
            if (previousFrame is not null)
            {
                if (previousFrame.WindowHandle != frame.WindowHandle || previousFrame.ProcessId != frame.ProcessId)
                    return new(false, "游戏窗口身份已变化，实时辅助已停止，请重新连接");
                if (previousFrame.ViewportVersion != frame.ViewportVersion || previousFrame.ClientLeft != frame.ClientLeft
                    || previousFrame.ClientTop != frame.ClientTop || previousFrame.Width != frame.Width || previousFrame.Height != frame.Height)
                {
                    selection?.Interrupt();
                    ResetObservation();
                    miniGameHub.Invalidate();
                    trackedConfirmUntil = TimeSpan.MinValue;
                    if (!viewportNotice) context.Log("游戏窗口位置或尺寸变化，等待新画面稳定后继续");
                    viewportNotice = true;
                    previousFrame = frame;
                    await context.Execution.DelayAsync(delays.PollInterval, token);
                    continue;
                }
            }
            previousFrame = frame;
            if (await miniGameHub.HandlePriorityAsync(frame, context, token))
            {
                ResetObservation();
                if (!miniGameHub.WantsExpeditedFrames) await context.Execution.DelayAsync(delays.PollInterval, token);
                continue;
            }
            var confirmation = autoTeleport && context.Execution.Elapsed < trackedConfirmUntil ? recognizer.TrackedTeleportConfirmation(frame) : null;
            var observation = confirmation ?? await recognizer.ObserveAsync(frame, token, autoTeleport,
                readDialogueText: skipDialogue && delays.RequiredObservations > 1, readPickup: autoPickup || autoMining || autoLogging);
            var list = selection is not null && observation.Page == RealtimePage.Map
                ? await recognizer.ReadTeleportListAsync(frame, token) : null;
            await context.Execution.WaitAsync(token);
            if (!Fresh(frame) && context.Execution.IsObservationCurrent(frame) && SelectedPickup(observation) is { } candidate)
            {
                var fresh = await context.Frames.ReadForInputCheckAsync(Now, token);
                if (fresh is not null && fresh.Id > frame.Id && Fresh(fresh) && context.Execution.IsObservationCurrent(fresh)
                    && await recognizer.ConfirmSelectionAsync(frame, fresh, candidate, token) && Fresh(fresh) && context.Execution.IsObservationCurrent(fresh))
                {
                    frame = previousFrame = fresh;
                    after = fresh.SystemTimestamp;
                }
            }
            if (!Fresh(frame) || !context.Execution.IsObservationCurrent(frame))
            { ResetObservation(); await context.Execution.DelayAsync(delays.PollInterval, token); continue; }

            if (selection is not null)
            {
                if (generation != context.Execution.Generation) { selection.Interrupt(); continue; }
                var choice = selection.Observe(observation, list, context.Execution.Elapsed, out var suppressDetail);
                if (suppressDetail) observation = observation with { TeleportButton = null };
                if (choice is not null && pending is null && context.Execution.Elapsed >= nextAction)
                {
                    try
                    {
                        await context.Input.ClickMenuAsync(frame, choice.Point, token);
                        selection.Selected(choice, context.Execution.Elapsed);
                        context.Log($"多选列表已选择{choice.Node!.Name}，等待核对详情");
                        after = Now;
                    }
                    catch (InputUnavailableException error)
                    {
                        if (inputWaitReason != error.Message) context.Log("实时辅助等待：" + error.Message);
                        inputWaitReason = error.Message;
                    }
                    ResetObservation();
                    await context.Execution.DelayAsync(delays.PollInterval, token);
                    continue;
                }
            }
            if (observation.Page is RealtimePage.World or RealtimePage.Dialogue or RealtimePage.Map)
                miniGameHub.NotifyExternalPage();
            else if (observation.Page == RealtimePage.Unknown && await miniGameHub.HandleIdleLowPriorityAsync(frame, context, token))
            {
                ResetObservation();
                if (!miniGameHub.WantsExpeditedFrames) await context.Execution.DelayAsync(delays.PollInterval, token);
                continue;
            }

            // A fading top-right control can overlap the world HUD. It cannot count as a stable skip frame.
            if (observation is { Page: RealtimePage.Dialogue, Action: DialogueAction.SkipArrow }
                && frame.SystemTimestamp < skipArrowAllowedAfter)
                observation = new(RealtimePage.Unknown);

            // Once the option has appeared, a missing row on the same prompt cannot confirm the toggle.
            if (observation.Page == RealtimePage.Dialogue && observation.Action == DialogueAction.CheckLoginReminder)
                reminderRetryAfter ??= TimeSpan.Zero;
            else if (observation.Page is not (RealtimePage.Dialogue or RealtimePage.Unknown)
                || observation is { Page: RealtimePage.Dialogue, Action: DialogueAction.SkipArrow or DialogueAction.ConfirmSummary })
                reminderRetryAfter = null;
            var reminderReady = observation.Action switch
            {
                DialogueAction.CheckLoginReminder => frame.SystemTimestamp >= reminderRetryAfter.GetValueOrDefault(),
                DialogueAction.ConfirmPrompt => reminderRetryAfter is null || observation.LoginReminderChecked,
                _ => true
            };
            if (combat != null)
            {
                if (observation.Page != RealtimePage.World) combat.SuspendStrategy();
                else
                {
                    bool pickupPending = observation.Pickup != null || observation.PickupBlocked;
                    if ((combatTemplate!.Strategy != null || !pickupPending || Vision.CombatHud.BreakPrompt(frame))
                        && await combat.ObserveAsync(frame, context, token, pickupPending)) continue;
                }
            }
            var pickup = SelectedPickup(observation);
            var key = ActionKey(observation, pickup);
            if (observation.Page is RealtimePage.World or RealtimePage.Map or RealtimePage.Dialogue)
                trackedConfirmUntil = TimeSpan.MinValue;
            var teleportTarget = key == "teleport" ? observation.TeleportTarget : null;
            if (teleportTarget is not null && previousTeleportTarget != teleportTarget) stable = 0;
            stable = key.Length > 0 && SamePrompt(key, previousKey) ? stable + 1 : key.Length > 0 ? 1 : 0;
            previousKey = key;
            var actionConfirmed = pickup is not null || stable >= delays.RequiredObservations;
            if (pending == "teleport") pendingTeleportTarget ??= teleportTarget;
            var differentNode = pending == "teleport" && pendingTeleportTarget is not null
                && teleportTarget is not null && teleportTarget != pendingTeleportTarget;
            var confirmedNodeChange = differentNode && previousTeleportTarget == teleportTarget;
            previousTeleportTarget = teleportTarget;
            if (stable >= 2) viewportNotice = false;
            if (pending is not null)
            {
                absent = observation.Page is not (RealtimePage.Unknown or RealtimePage.TeleportDetail)
                    && !observation.PickupBlocked && key.Length == 0 ? absent + 1 : 0;
                if (confirmedNodeChange || absent >= 2 || actionConfirmed && !SamePrompt(key, pending))
                {
                    if (confirmedNodeChange) context.Log("已选中另一传送点");
                    else context.Log(pending.StartsWith("dialogue:", StringComparison.Ordinal)
                        ? "已观察到剧情画面变化" : pending == "teleport" ? "已离开传送点详情" : "采集提示已变化，继续观察附近采集物");
                    pending = null;
                    timeoutReported = false;
                }
                else if (!timeoutReported && context.Execution.Elapsed - pendingAt >= delays.ResultTimeout)
                {
                    context.Log(pending.StartsWith("dialogue:", StringComparison.Ordinal)
                        ? "剧情按钮仍可见，继续尝试"
                        : pending == "teleport" && teleportAttempts == maxTeleportAttempts
                            ? "传送仍未生效，等待重新选择节点"
                            : "等待操作后的提示更新");
                    timeoutReported = true;
                }
            }
            // Visible story controls may precede their game-side click handlers becoming ready.
            var retryDialogue = observation.Page == RealtimePage.Dialogue && pending is not null
                && pending.StartsWith("dialogue:", StringComparison.Ordinal) && SamePrompt(key, pending);
            var confirming = observation.Page == RealtimePage.Dialogue
                && observation.Action is DialogueAction.ConfirmSummary or DialogueAction.ConfirmPrompt;
            var retryTeleport = pending == "teleport" && key == pending
                && (pendingTeleportTarget is null || pendingTeleportTarget == teleportTarget)
                && teleportAttempts < maxTeleportAttempts && context.Execution.Elapsed - pendingAt >= delays.TeleportRetryInterval;
            if ((pending is null || retryDialogue || retryTeleport) && reminderReady && actionConfirmed
                && (context.Execution.Elapsed >= nextAction || confirming && retryDialogue || retryTeleport))
            {
                try
                {
                    if (observation.Page == RealtimePage.Dialogue && skipDialogue && observation.SkipPoint is { } point)
                    {
                        if (retryDialogue) await context.Input.ClickAsync(frame, point, token);
                        else await context.Input.ClickMenuAsync(frame, point, token);
                        if (!retryDialogue) context.Log(observation.Action switch
                        {
                            DialogueAction.CheckLoginReminder => "已点击「本次登录不再提示」，等待勾选生效",
                            DialogueAction.ConfirmSummary => "已点击剧情梗概的跳过按钮，等待新画面",
                            DialogueAction.ConfirmPrompt => "已点击本段剧情的确认按钮，等待新画面",
                            _ => "已点击剧情跳过箭头，等待新画面"
                        });
                        else if (!dialogueRetryReported)
                        {
                            context.Log("重试剧情按钮");
                            dialogueRetryReported = true;
                        }
                        pending ??= key;
                        if (observation.Action == DialogueAction.CheckLoginReminder)
                            reminderRetryAfter = Now + delays.ConfirmationSettle;
                        else
                            await TrySecondClickAsync(frame, point, observation, generation);
                        if (confirming)
                            skipArrowAllowedAfter = Now + delays.ConfirmationSettle;
                        nextAction = context.Execution.Elapsed + delays.DialogueCooldown;
                        after = Now;
                        ResetObservation();
                    }
                    else if (autoTeleport && observation.Page == RealtimePage.TeleportDetail && observation.TeleportButton is { } teleport)
                    {
                        if (retryTeleport) await context.Input.ClickAsync(frame, teleport, token);
                        else await context.Input.ClickMenuAsync(frame, teleport, token);
                        if (teleportTarget == "tracked-go") trackedConfirmUntil = context.Execution.Elapsed + TimeSpan.FromSeconds(5);
                        teleportAttempts = retryTeleport ? teleportAttempts + 1 : 1;
                        if (!retryTeleport) pendingTeleportTarget = teleportTarget;
                        await TrySecondClickAsync(frame, teleport, observation, generation);
                        context.Log(retryTeleport ? "重试传送" : "点击传送");
                        nextAction = context.Execution.Elapsed + delays.DialogueCooldown;
                        pending = key;
                        after = Now;
                        ResetObservation();
                    }
                    else if (pickup is not null && (pickup.Kind != PickupKind.Gather || recognizer.AllowsPickup(pickup.Name)))
                    {
                        await context.Input.PressKeyAsync(frame, GameKey.Interact, token);
                        context.Log(pickup.Kind == PickupKind.Gather ? $"拾取：{pickup.Name}" : pickup.Name);
                        if (pickup.IsMysteryEgg)
                            await EggPickupReward.DismissAsync(context, frame, recognizer, token);
                        else if (pickup.Kind != PickupKind.Gather)
                        {
                            var finished = await ToolActivity.WaitAsync(context, frame, pickup.Kind, recognizer.IsToolActive, token);
                            context.Log(finished ? "采集动作已结束" : "未看到效率标记，重新确认交互");
                        }
                        pending = null;
                        nextAction = context.Execution.Elapsed + delays.PickupCooldown;
                        after = Now;
                    }
                    if (pending is not null)
                    {
                        if (!retryDialogue)
                        {
                            pendingAt = context.Execution.Elapsed; absent = 0; timeoutReported = false;
                            dialogueRetryReported = false;
                        }
                    }
                    if (inputWaitReason is not null) context.Log("游戏输入条件已恢复，继续实时辅助");
                    inputWaitReason = null;
                }
                catch (InputUnavailableException error)
                {
                    // This exception guarantees that no button or key was pressed.
                    ResetObservation();
                    if (inputWaitReason != error.Message) context.Log("实时辅助等待：" + error.Message);
                    inputWaitReason = error.Message;
                }
            }
            await context.Execution.DelayAsync(delays.PollInterval, token);
        }

        async Task TrySecondClickAsync(FrameSnapshot first, ClientPoint point, RealtimeObservation firstControl, int firstGeneration)
        {
            var released = Now;
            using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
            // A late frame belongs to the next normal observation, not to this double-click.
            check.CancelAfter(TimeSpan.FromMilliseconds(180));
            try
            {
                var fresh = await context.Frames.ReadForInputCheckAsync(released, check.Token);
                if (fresh is null || fresh.Id <= first.Id || fresh.SystemTimestamp <= released || !Fresh(fresh)
                    || !first.SameViewport(fresh) || !context.Execution.IsObservationCurrent(fresh)) return;
                var teleporting = firstControl.Page == RealtimePage.TeleportDetail;
                var next = teleporting
                    ? (firstControl.TeleportTarget == "tracked-confirm" ? recognizer.TrackedTeleportConfirmation(fresh) : null) ?? await recognizer.ObserveAsync(fresh, check.Token, true, readDialogueText: false, readPickup: false)
                    : await recognizer.ObserveDialogueControlAsync(fresh, check.Token);
                var observedPoint = teleporting ? next.TeleportButton : next.SkipPoint;
                if (next.Page != firstControl.Page || next.Action != firstControl.Action || observedPoint is not { } button
                    || teleporting && (firstControl.TeleportTarget is null || firstControl.TeleportTarget != next.TeleportTarget)
                    || firstControl.LoginReminderChecked && !next.LoginReminderChecked
                    || Math.Abs(button.X - point.X) > 6 || Math.Abs(button.Y - point.Y) > 6) return;
                var earliestClick = released + RealtimeTiming.DoubleClickGap;
                // Windows timers can wake slightly early. Verify the gap against the same clock as the captured frames.
                var remaining = earliestClick - Now;
                while (remaining > TimeSpan.Zero)
                {
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), check.Token);
                    remaining = earliestClick - Now;
                }
                check.Token.ThrowIfCancellationRequested();
                if (context.Execution.Generation != firstGeneration || !context.Execution.IsObservationCurrent(fresh)) return;
                // The verification deadline only limits the start. Once pressed, use the normal key-up and cancellation rules.
                await context.Input.ClickAsync(fresh, button, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && check.IsCancellationRequested) { }
            catch (InputUnavailableException error)
            {
                if (inputWaitReason != error.Message) context.Log("第二次点击已跳过：" + error.Message);
            }
        }

        void ResetObservation() { selection?.ResetCandidate(); stable = 0; previousKey = ""; absent = 0; previousTeleportTarget = null; }
    }

    private string ActionKey(RealtimeObservation observation, PickupItem? pickup) => observation.Page switch
    {
        RealtimePage.Dialogue when skipDialogue && observation.SkipPoint is not null => $"dialogue:{observation.Action}:" + observation.DialogueText,
        RealtimePage.TeleportDetail when autoTeleport && observation.TeleportButton is not null => "teleport",
        RealtimePage.World when pickup is not null => $"pickup:{pickup.Key}",
        _ => ""
    };

    private PickupItem? SelectedPickup(RealtimeObservation observation)
    {
        if (observation.Page != RealtimePage.World || observation.PickupBlocked || observation.Pickup is not { } item) return null;
        return item.Kind switch
        {
            PickupKind.Gather when autoPickup => item,
            PickupKind.Mining when autoMining => item,
            PickupKind.Logging when autoLogging => item,
            _ => null
        };
    }

    private static bool SamePrompt(string first, string second)
    {
        if (first == second) return true;
        const string prefix = "dialogue:";
        if (!first.StartsWith(prefix, StringComparison.Ordinal) || !second.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var separator = first.IndexOf(':', prefix.Length);
        var otherSeparator = second.IndexOf(':', prefix.Length);
        if (separator < 0 || otherSeparator < 0 || first[..separator] != second[..otherSeparator]) return false;
        var left = string.Concat(first[(separator + 1)..].Where(char.IsLetterOrDigit));
        var right = string.Concat(second[(otherSeparator + 1)..].Where(char.IsLetterOrDigit));
        if (left == right) return true;
        if (Math.Min(left.Length, right.Length) < 8) return false;
        var allowance = Math.Max(left.Length, right.Length) / 10;
        if (Math.Abs(left.Length - right.Length) > allowance) return false;
        var distances = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var row = 1; row <= left.Length; row++)
        {
            var diagonal = distances[0];
            distances[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var above = distances[column];
                distances[column] = Math.Min(Math.Min(above + 1, distances[column - 1] + 1),
                    diagonal + (left[row - 1] == right[column - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return distances[right.Length] <= allowance;
    }

    private static bool Fresh(FrameSnapshot frame) => Now - frame.SystemTimestamp is var age
        && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1);
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
}
