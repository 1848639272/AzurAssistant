using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Game.Ui;

/// <summary>Observes a short-lived refusal immediately after a menu input and retries only that entrance after a verified teleport.</summary>
public sealed class CombatMenuRecovery(Func<FrameSnapshot, CancellationToken, Task<string?>> readRestriction,
    Func<TaskContext, CancellationToken, Task> returnToVillage)
{
    private sealed class Restricted(string text) : Exception(text);

    internal static CombatMenuRecovery ForVillage(CombatRestrictionReader reader, IDailyUiRecognizer daily,
        DailyUiTiming timing, Func<INavigationRecognizer> navigation) => new(reader.ReadAsync, async (context, token) =>
    {
        var ui = new UiNavigator(context, daily, timing);
        var current = await ui.WaitAsync("确认战斗限制后的所在页面", token, null, DailyPage.Menu, DailyPage.World);
        if (current.Ui.Page == DailyPage.Menu)
            await ui.TransitionAsync(current, null, "关闭主菜单准备回村", token, pages: [DailyPage.World]);
        await new NavigationSession(context, navigation()).TeleportAsync("200000", "village-star-node", token);
    });

    internal async Task CheckFrameAsync(TaskContext context, FrameSnapshot frame, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var text = await readRestriction(frame, token);
        await context.Execution.WaitAsync(token);
        if (text is not null && generation == context.Execution.Generation && context.Execution.IsObservationCurrent(frame))
            throw new Restricted(text);
    }

    internal async Task<T> EnterAsync<T>(TaskContext context, Func<Task<T>> enter, CancellationToken token)
    {
        try { return await enter(); }
        catch (Restricted warning)
        {
            context.Log($"游戏提示「{warning.Message}」，前往夏露露村·星脉节点");
        }
        await context.Execution.WaitAsync(token);
        context.Input.ReleaseAll();
        try { await returnToVillage(context, token); }
        catch (UiStepException error)
        {
            throw new NavigationException($"回村前未能确认大世界，已停止：{error.Message}");
        }
        await context.Execution.WaitAsync(token);
        context.Log("已确认夏露露村落点，重新进入当前任务");
        try { return await enter(); }
        catch (Restricted warning)
        {
            throw new InvalidOperationException($"回村后游戏仍提示「{warning.Message}」，当前任务已停止。");
        }
    }

    internal async Task ObserveAfterInputAsync(TaskContext context, FrameSnapshot origin, TimeSpan settle, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var after = Stopwatch.GetElapsedTime(0);
        var lastId = origin.Id;
        using var deadline = context.Execution.CreateDeadline(token);
        // Use the existing settling interval to inspect new frames while the message is still visible.
        deadline.CancelAfter(settle > TimeSpan.Zero ? settle : TimeSpan.FromMilliseconds(1));
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(deadline.Token);
                if (context.Execution.Generation != generation) return;
                var frame = await context.Frames.ReadForInputCheckAsync(after, deadline.Token);
                if (frame is not null && frame.Id > lastId && frame.SystemTimestamp > after)
                {
                    if (!frame.SameViewport(origin) || !context.Execution.IsObservationCurrent(frame)) return;
                    after = frame.SystemTimestamp;
                    lastId = frame.Id;
                    await CheckFrameAsync(context, frame, token);
                }
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.Token.IsCancellationRequested) { }
    }
}
