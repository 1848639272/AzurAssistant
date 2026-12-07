using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteMount(TaskContext context, NavigationSession session)
{
    private static readonly TimeSpan TransitionDelay = TimeSpan.FromSeconds(3);
    private readonly TemplateCatalog _icons = new(Path.Combine(AppContext.BaseDirectory, "assets", "route-actions"));
    internal bool Riding(FrameSnapshot frame) => _icons.Match(frame, "leave-mount") is not null || _icons.Match(frame, "flying") is not null || _icons.Match(frame, "ground") is not null;

    internal bool OnFoot(FrameSnapshot frame) => _icons.Match(frame, "on-foot") is not null
        && !Riding(frame) && _icons.Match(frame, "wheel") is null;

    internal async Task<NavigationObservation> EnsureOnFootAsync(NavigationObservation start, CancellationToken token)
    {
        if (!Riding(start.Frame)) return start;
        context.Log("路线开始时角色已骑乘，先下坐骑再定位");
        await DismountAsync(start, token);
        return await session.PrepareRouteAsync(token, start.Position!.MapId);
    }

    public async Task ExecuteAsync(RouteAction action, string map, CancellationToken token, NavigationObservation? prepared = null,
        Action<TimeSpan>? liftProgress = null, bool mountSelected = false, Action? selected = null)
    {
        var world = prepared ?? await session.PrepareRouteAsync(token, map);
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(18 + (action.Seconds ?? 0)) + (action.Kind is "mount" or "dismount" ? 2 * TransitionDelay : TimeSpan.Zero));
        var ct = budget.Token;
        if (action.Kind == "dismount")
        {
            await DismountAsync(world, ct);
            return;
        }
        if (action.Kind == "mount") await context.Execution.DelayAsync(TransitionDelay, ct);
        var frame = (await session.WorldForInputAsync(world.Frame, ct)).Frame;
        if (action.Kind == "mount")
        {
            var expected = action.MountType == "flying" ? "flying" : "ground";
            if (mountSelected && _icons.Match(frame, expected) is not null)
            {
                session.SetMount(true, expected == "flying");
                return;
            }
            if (mountSelected && !OnFoot(frame)) throw new NavigationException("未确认上次选定的坐骑或步行状态。");
            if (Riding(frame)) throw new NavigationException("角色已处于骑乘状态，请从步行状态执行骑乘步骤。");
            using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Mount, ct))
            {
                var start = context.Execution.Elapsed;
                do
                {
                    frame = await RenewAsync(hold, frame, ct);
                } while (context.Execution.Elapsed - start < TimeSpan.FromSeconds(2) || _icons.Match(frame, "wheel") is null);
                var angle = (action.Slot!.Value - 1) * Math.PI / 4;
                var point = new ClientPoint(960 + (int)Math.Round(222 * Math.Sin(angle)), 512 - (int)Math.Round(222 * Math.Cos(angle)));
                await context.Input.ClickAsync(frame, point, ct);
                selected?.Invoke();
            }
            await context.Execution.DelayAsync(TransitionDelay, ct);
            await session.WaitAsync(o => o.Page == NavigationPage.World && _icons.Match(o.Frame, expected) is not null,
                "确认骑乘及坐骑类型", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            session.SetMount(true, expected == "flying");
        }
        else
        {
            if (!session.Mounted || _icons.Match(frame, "flying") is null) throw new NavigationException("未确认飞行坐骑。");
            var duration = TimeSpan.FromSeconds(action.Seconds!.Value);
            using var hold = await context.Input.BeginKeyHoldAsync(frame, action.Kind == "ascend" ? GameKey.Jump : GameKey.MovementMode, ct);
            var start = context.Execution.Elapsed;
            var stop = start + duration;
            try
            {
                while (context.Execution.Elapsed < stop)
                {
                    var left = stop - context.Execution.Elapsed;
                    if (left <= TimeSpan.FromMilliseconds(120)) { await context.Execution.DelayAsync(left, ct); break; }
                    frame = await RenewAsync(hold, frame, ct);
                }
            }
            finally { liftProgress?.Invoke(context.Execution.Elapsed - start); }
        }
    }

    internal async Task DismountAsync(NavigationObservation world, CancellationToken token)
    {
        await context.Execution.DelayAsync(TransitionDelay, token);
        var frame = (await session.WorldForInputAsync(world.Frame, token)).Frame;
        if (!Riding(frame))
        {
            if (!OnFoot(frame)) throw new NavigationException("未确认当前骑乘状态，已停步。");
            session.SetMount(false);
            return;
        }
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TransitionDelay, token);
        await session.WaitAsync(o => o.Page == NavigationPage.World && OnFoot(o.Frame),
            "确认结束骑乘", token, 7, 200, NavigationStability.Page, observationOnly: true);
        session.SetMount(false);
    }

    private async Task<FrameSnapshot> RenewAsync(IContinuousKeyHold hold, FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        await hold.RefreshAsync(next, token);
        return next;
    }
}
