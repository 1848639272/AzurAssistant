using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class LandingAlignmentException(string message) : NavigationException(message);

internal sealed class RouteMount(TaskContext context, NavigationSession session)
{
    private static readonly TimeSpan TransitionDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WheelTimeout = TimeSpan.FromSeconds(5);
    private readonly MountHud _hud = new();
    private enum WheelRecovery { None, Check, Closing }
    private WheelRecovery _wheelRecovery;

    internal bool Riding(FrameSnapshot frame) => _hud.IsRiding(frame);
    internal bool OnFoot(FrameSnapshot frame) => _hud.IsOnFoot(frame);

    internal Task ConfirmAfterTeleportAsync(RouteAction? expected, CancellationToken token)
        => ConfirmMountAsync(expected, "传送", token);

    internal async Task<bool> RestoreAfterPauseAsync(RouteAction? expected, string map, CancellationToken token)
    {
        await ConfirmMountAsync(null, "暂停", token);
        if (expected is null)
        {
            if (session.Mounted) throw new NavigationException("路线当前需要步行，请下坐骑后继续。");
            return false;
        }
        if (session.Mounted)
        {
            if (session.Flying != (expected.MountType == "flying"))
                throw new NavigationException("暂停后坐骑类型不符，无法安全继续。");
            return false;
        }
        var world = await session.PrepareRouteAsync(token, map, recoveringStep: true);
        context.Log($"暂停后确认已下坐骑，重新选择路线的 {expected.Slot} 号坐骑");
        await ExecuteAsync(expected, map, token, world, mountSelected: true);
        await ConfirmMountAsync(expected, "补骑", token);
        return true;
    }

    private async Task ConfirmMountAsync(RouteAction? expected, string stage, CancellationToken token)
    {
        MountHud.State? first = null;
        var start = TimeSpan.Zero;
        var generation = context.Execution.Generation;
        await session.WaitAsync(o =>
        {
            if (generation != context.Execution.Generation) throw new ObservationInvalidatedException();
            var state = o.Page == NavigationPage.World && MountHud.CanRead(o.Frame)
                ? _hud.Read(o.Frame) : MountHud.State.Unknown;
            if (state is not (MountHud.State.OnFoot or MountHud.State.Ground or MountHud.State.Flying))
            { first = null; return false; }
            if (first != state) { first = state; start = o.Frame.SystemTimestamp; return false; }
            return o.Frame.SystemTimestamp - start >= TimeSpan.FromMilliseconds(200);
        }, "视口恢复后复核骑乘状态", token, 5, 0, requestFreshFrame: true, observe: session.WorldPageReader);
        if (expected is not null && first != (expected.MountType == "flying" ? MountHud.State.Flying : MountHud.State.Ground))
            throw new TeleportRecoveryException(stage + "后骑乘类型与当前路线不一致，已停止移动。");
        session.SetMount(first != MountHud.State.OnFoot, first == MountHud.State.Flying);
        context.Log($"已复核{stage}后的骑乘状态：" + (session.Flying ? "飞行坐骑" : session.Mounted ? "地面坐骑" : "步行"));
    }

    internal async Task<NavigationObservation> EnsureOnFootAsync(NavigationObservation start, CancellationToken token)
    {
        start = await ResolveHudAsync(start, token, start.Position);
        if (!Riding(start.Frame)) return start;
        context.Log("路线开始时角色已骑乘，先下坐骑再定位");
        await DismountAsync(start, token);
        return await session.PrepareRouteAsync(token, start.Position!.MapId);
    }

    public async Task ExecuteAsync(RouteAction action, string map, CancellationToken token, NavigationObservation? prepared = null,
        Action<TimeSpan>? liftProgress = null, bool mountSelected = false, Action? selected = null,
        (MapPosition Target, double Radius, MapPosition? Ground)? landing = null)
    {
        var recovering = action.Kind == "mount" && _wheelRecovery != WheelRecovery.None;
        if (recovering)
        {
            await RecoverWheelAsync(token);
            prepared = null;
        }
        var world = prepared ?? await session.PrepareRouteAsync(token, map);
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(18 + (action.Seconds ?? 0)) + (action.Kind is "mount" or "dismount" ? 2 * TransitionDelay : TimeSpan.Zero));
        var ct = budget.Token;
        if (action.Kind == "dismount")
        {
            await DismountAsync(world, ct, landing);
            return;
        }
        if (action.Kind == "mount") await context.Execution.DelayAsync(TransitionDelay, ct);
        var fresh = await session.WorldForInputAsync(world.Frame, ct);
        var frame = (await ResolveHudAsync(fresh, ct)).Frame;
        if (action.Kind == "mount")
        {
            var flying = action.MountType == "flying";
            bool IsExpectedMount(FrameSnapshot sample) => _hud.Read(sample) ==
                (flying ? MountHud.State.Flying : MountHud.State.Ground);
            if ((mountSelected || recovering) && IsExpectedMount(frame))
            {
                _wheelRecovery = WheelRecovery.None;
                session.SetMount(true, flying);
                return;
            }
            if ((mountSelected || recovering) && !OnFoot(frame)) throw new NavigationException("未确认上次选定的坐骑或步行状态。");
            if (Riding(frame)) throw new NavigationException("角色已处于骑乘状态，请从步行状态执行骑乘步骤。");
            using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Mount, ct))
            {
                _wheelRecovery = WheelRecovery.Check;
                var (wheelFrame, point) = await WaitForSlotAsync(hold, frame, action.Slot!.Value, ct);
                await context.Input.ClickAsync(wheelFrame, point, ct);
                selected?.Invoke();
            }
            await context.Execution.DelayAsync(TransitionDelay, ct);
            await session.WaitAsync(o => o.Page == NavigationPage.World && IsExpectedMount(o.Frame),
                "确认骑乘及坐骑类型", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            _wheelRecovery = WheelRecovery.None;
            session.SetMount(true, flying);
        }
        else
        {
            if (!session.Mounted || !_hud.IsFlying(frame)) throw new NavigationException("未确认飞行坐骑。");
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
                    if (_hud.Read(frame) is MountHud.State.Conflict or MountHud.State.Wheel or MountHud.State.Ground or MountHud.State.OnFoot)
                        throw new NavigationException("升降期间骑乘状态发生变化，已松键。");
                }
            }
            finally { liftProgress?.Invoke(context.Execution.Elapsed - start); }
        }
    }

    internal async Task<bool> ResetFlightHeightAsync(string mapId, CancellationToken token, RouteAction? activeMount = null)
    {
        // Reuse the selected route slot and the normal mount wheel checks. A missing HUD cannot authorize a toggle.
        if (activeMount is not { Kind: "mount", MountType: "flying", Slot: not null }) return false;
        using var suspended = session.SuspendAmbientInput is { } suspend ? await suspend(token) : null;
        using var budget = context.Execution.CreateDeadline(token);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = budget.Token;
        try
        {
            var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
            var now = await ResolveHudAsync(await session.WorldForInputAsync(world.Frame, ct), ct);
            switch (_hud.Read(now.Frame))
            {
                case MountHud.State.Flying:
                case MountHud.State.Ground:
                    context.Log("已确认离开障碍，切换为步行以重置飞行高度");
                    await DismountAsync(now, ct);
                    break;
                case MountHud.State.OnFoot:
                    session.SetMount(false);
                    break;
                default:
                    context.Log("未确认骑乘状态，跳过高度重置。");
                    return false;
            }
            await ExecuteAsync(activeMount, mapId, ct);
            return session.Flying;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("飞行高度重置超时，已释放按键。");
            return false;
        }
        catch (Exception e) when (e is NavigationException or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("未能确认飞行高度重置：" + e.Message);
            return false;
        }
        finally { context.Input.ReleaseAll(); }
    }

    private async Task RecoverWheelAsync(CancellationToken token)
    {
        // 只有本次上骑曾按住 T 且未完成，才允许处理遗留轮盘。
        if (_wheelRecovery == WheelRecovery.Check)
        {
            var first = await session.WaitAsync(o => o.Page == NavigationPage.World, "恢复时检查骑乘轮盘", token,
                3, 0, NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
            var wheel = _hud.ReadWheel(first.Frame);
            if (!wheel.Open) return;

            var current = await session.WorldForInputAsync(first.Frame, token);
            var next = _hud.ReadWheel(current.Frame);
            if (!next.Open) return;
            if (wheel.Tab == MountHud.WheelTab.Unknown || next.Tab != wheel.Tab
                || wheel.Center is not { } center || next.Center is not { } latest
                || Math.Abs(center.X - latest.X) > 3 || Math.Abs(center.Y - latest.Y) > 3)
                throw new NavigationException($"骑乘轮盘状态不稳定，未发送退出操作。{wheel.Diagnostic} → {next.Diagnostic}");

            // 退出结果不明时只复核画面，避免重复 Esc 打开菜单。
            _wheelRecovery = WheelRecovery.Closing;
            await context.Input.PressKeyAsync(current.Frame, GameKey.Escape, token);
            context.Log("恢复上骑前已尝试收起轮盘，重新确认骑乘状态");
        }

        await session.WaitAsync(o => o.Page == NavigationPage.World && !_hud.IsWheelOpen(o.Frame)
            && (OnFoot(o.Frame) || Riding(o.Frame)), "确认轮盘已收起", token, 3, 180,
            NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
    }

    private async Task<NavigationObservation> ResolveHudAsync(NavigationObservation initial, CancellationToken token,
        MapPosition? routeStart = null)
    {
        var state = _hud.Read(initial.Frame);
        if (state is not (MountHud.State.Wheel or MountHud.State.Conflict or MountHud.State.Riding)) return initial;
        var reason = state switch
        {
            MountHud.State.Wheel => "骑乘轮盘仍处于打开状态",
            MountHud.State.Conflict => "坐骑类型标识冲突",
            _ => "未确认坐骑类型"
        };
        // A world-page check alone does not carry the coordinates needed by the route start.
        return await session.WaitAsync(o => o.Page == NavigationPage.World &&
            (routeStart is null || o.Position is { } fix && fix.SameMap(routeStart)) &&
            _hud.Read(o.Frame) is MountHud.State.OnFoot or MountHud.State.Flying or MountHud.State.Ground,
            reason + "，等待新画面", token, 3, 180, NavigationStability.Page,
            requestFreshFrame: true, observe: routeStart is null ? session.WorldPageReader : session.MinimapReader);
    }

    private async Task<(FrameSnapshot Frame, ClientPoint Point)> WaitForSlotAsync(
        IContinuousKeyHold hold, FrameSnapshot frame, int slot, CancellationToken token)
    {
        using var deadline = context.Execution.CreateDeadline(token);
        deadline.CancelAfter(WheelTimeout);
        var start = context.Execution.Elapsed;
        var generation = context.Execution.Generation;
        ClientPoint? previous = null;
        var reason = "未取得新的轮盘画面";
        try
        {
            while (true)
            {
                var next = await RenewAsync(hold, frame, deadline.Token);
                if (generation != context.Execution.Generation || next.SystemTimestamp <= frame.SystemTimestamp
                    || !context.Execution.IsObservationCurrent(next) || !NavigationSession.Fresh(next))
                    throw new ObservationInvalidatedException();
                frame = next;
                if (context.Execution.Elapsed - start < TimeSpan.FromSeconds(2)) continue;
                var wheel = _hud.ReadWheel(frame);
                if (wheel.Tab == MountHud.WheelTab.Vehicle)
                    throw new NavigationException("骑乘轮盘当前为载具页，未点击栏位。请切换到坐骑页。");
                var point = wheel.MountSlot(slot);
                if (point is { } current && previous is { } last
                    && Math.Abs(last.X - current.X) <= 3 && Math.Abs(last.Y - current.Y) <= 3)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return (frame, current);
                }
                previous = point;
                reason = wheel.Center is null ? $"未识别到编辑轮盘提示，匹配分数 {wheel.Score:F3}"
                    : point is null ? $"未确认坐骑页选中（{wheel.Diagnostic}）" : "轮盘位置尚未稳定";
            }
        }
        catch (OperationCanceledException) when (deadline.Token.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new NavigationException($"骑乘轮盘识别超时（{WheelTimeout.TotalSeconds:g} 秒，栏位 {slot}）：{reason}，未点击。");
        }
    }

    // A flight waypoint can be reached on the near edge of its cruise radius. Before releasing
    // the mount over a narrow platform, measure the remaining displacement while hovering.
    private async Task<FrameSnapshot> CenterLandingAsync(MapPosition target, double radius, MapPosition? ground,
        FrameSnapshot reference, CancellationToken token)
    {
        var generation = context.Execution.Generation;
        var after = reference.SystemTimestamp;
        // WASD follows the camera. A pulse turns the mount independently of the camera.
        double? camera = null;
        double? lastHeading = null;
        double? lastCommand = null;
        int turningSamples = 0;
        var best = double.PositiveInfinity;
        var stalls = 0;
        for (var step = 0; ; step++)
        {
            var pose = await session.WaitAsync(o => o.Page == NavigationPage.World &&
                !o.IsAnchorRelative && !o.HasPendingPosition && o.Position is { } p && p.SameMap(target) &&
                (o.FacingDegrees.HasValue || p.DistanceTo(target) <= radius) && _hud.IsFlying(o.Frame), "下骑前复核悬停落点", token,
                3, 350, NavigationStability.Stationary, minimapOnly: true, requestFreshFrame: true, capturedAfter: after);
            var fix = pose.Position!;
            var distance = fix.DistanceTo(target);
            var frame = await session.ShortStepFrameAsync(pose, token);
            if (context.Execution.Generation != generation || !frame.SameViewport(reference) ||
                !_hud.IsFlying(frame) || !context.Execution.IsObservationCurrent(frame))
                throw new ObservationInvalidatedException();
            // Missing heading may not authorize movement. A centered, stationary mount needs no pulse.
            if (pose.FacingDegrees is not { } arrow)
            {
                if (distance > radius) throw new ObservationInvalidatedException();
                context.Log($"悬停落点已停稳，距目标 {distance:F1} 像素，未读取到朝向，不再微调");
                return frame;
            }
            var heading = arrow - 90;
            var origin = fix;
            var aim = target;
            if (distance <= radius && ground is not null && target.DistanceTo(ground) <= radius)
            {
                // Dismounting carries the rider forward. Only use this estimate to decide whether
                // another hover adjustment is needed. The ground waypoint still requires a fresh fix.
                const double forward = 1.8;
                var radians = heading * Math.PI / 180;
                origin = fix with { X = fix.X + forward * Math.Cos(radians), Y = fix.Y + forward * Math.Sin(radians) };
                aim = ground;
                distance = origin.DistanceTo(aim);
            }
            context.Log($"悬停落点复核 ({fix.X:F1}, {fix.Y:F1})，悬停偏差 {fix.DistanceTo(target):F1}，复核偏差 {distance:F1} 像素，朝向 {heading:F0}°");
            if (distance <= radius) return frame;
            camera ??= heading;
            var turnImproved = lastCommand is { } command && lastHeading is { } prior &&
                Math.Abs(CameraSteering.Difference(command, heading)) + 15 < Math.Abs(CameraSteering.Difference(command, prior));
            // The first pulses can rotate a mount through the opposite heading before it translates.
            // Give only measurable turns a bounded allowance. Keep the absolute platform limit.
            var approaching = distance < best - .4;
            if (approaching) turningSamples = 0;
            var turning = turnImproved && distance < best + 2.5 && turningSamples < 4;
            if (turning) turningSamples++;
            stalls = approaching || turning ? 0 : stalls + 1;
            if (distance > 12 || step >= 10 || stalls >= 2)
                throw new LandingAlignmentException("未能在平台落点范围内停稳，已停止下骑。");
            best = Math.Min(best, distance);
            var bearing = CameraSteering.Bearing(origin, aim);
            var angle = CameraSteering.Difference(bearing, camera.Value);
            var (key, offset) = Math.Abs(angle) <= 45 ? (GameKey.Forward, 0) : Math.Abs(angle) >= 135
                ? (GameKey.Backward, 180) : angle > 0 ? (GameKey.Right, 90) : (GameKey.Left, -90);
            // At a near reversal the mount can swing through either side. Start the
            // turn on the target side before committing to a backward pulse.
            var reverse = step == 0 && key == GameKey.Backward && Math.Abs(angle) >= 135;
            if (reverse)
            {
                key = angle > 0 ? GameKey.Right : GameKey.Left;
                offset = angle > 0 ? 90 : -90;
            }
            lastCommand = camera.Value + offset;
            lastHeading = heading;
            var turn = Math.Abs(CameraSteering.Difference(lastCommand.Value, heading));
            var along = distance * Math.Cos((angle - offset) * Math.PI / 180);
            var ms = (int)Math.Clamp(110 + along * 15 + turn * 1.1, 125, 315);
            if (reverse) ms = 200;
            else if (turn >= 55) ms = Math.Min(ms, 215);
            context.Log($"悬停微调 {step + 1}，{key} {ms}ms，待转 {turn:F0}°");
            await context.Input.HoldKeyAsync(frame, key, TimeSpan.FromMilliseconds(ms), token);
            after = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        }
    }

    internal async Task DismountAsync(NavigationObservation world, CancellationToken token,
        (MapPosition Target, double Radius, MapPosition? Ground)? landing = null)
    {
        await context.Execution.DelayAsync(TransitionDelay, token);
        var fresh = await session.WorldForInputAsync(world.Frame, token);
        var frame = (await ResolveHudAsync(fresh, token)).Frame;
        if (!Riding(frame))
        {
            if (!OnFoot(frame)) throw new NavigationException("未确认当前骑乘状态，已停步。");
            session.SetMount(false);
            return;
        }
        if (landing is { } site)
            frame = await CenterLandingAsync(site.Target, site.Radius, site.Ground, frame, token);
        await context.Input.PressKeyAsync(frame, GameKey.Mount, token);
        await context.Execution.DelayAsync(TransitionDelay, token);
        await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.ConfirmDismount(o.Frame),
            "确认结束骑乘", token, 7, 200, NavigationStability.Page, observationOnly: true, requestFreshFrame: true);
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
