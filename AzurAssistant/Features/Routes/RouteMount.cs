using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteMount(TaskContext context, NavigationSession session)
{
    private static readonly TimeSpan TransitionDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WheelTimeout = TimeSpan.FromSeconds(5);
    /// <summary>长按跳跃启动坐骑的最长按住时间，期间轮询画面直到读到骑乘状态。</summary>
    private static readonly TimeSpan JumpHoldTimeout = TimeSpan.FromSeconds(5);
    /// <summary>无法起飞（被树冠/障碍遮挡）时步行离开遮挡处的时长。</summary>
    private static readonly TimeSpan WalkBeforeRetry = TimeSpan.FromSeconds(5);
    /// <summary>步行卡墙探测：每走这么久核对一次小地图坐标，挪动不足 <see cref="WalkMovedPixels"/> 判卡墙，改斜走另一侧。</summary>
    private static readonly TimeSpan WalkProbe = TimeSpan.FromMilliseconds(1500);
    /// <summary>一次探测中小地图位移不足 3px 视为受阻。</summary>
    private const double WalkMovedPixels = 3;
    /// <summary>两侧斜走都不动时按 S 后退离开墙角的时长。</summary>
    private static readonly TimeSpan WalkBackoff = TimeSpan.FromSeconds(2);
    /// <summary>无法起飞时最多尝试几次召唤（首试 + 2 次步行 5 秒后重试）。</summary>
    private const int TakeOffAttempts = 3;
    /// <summary>落地后双击空格的两次按键间隔（与游戏内提示「双击空格 起飞」一致，同 BossFlyMover.SpaceGap）。</summary>
    private static readonly TimeSpan SpaceDoubleTapGap = TimeSpan.FromMilliseconds(400);
    private readonly MountHud _hud = new();
    private enum WheelRecovery { None, Check, Closing }
    private WheelRecovery _wheelRecovery;

    internal bool Riding(FrameSnapshot frame) => _hud.IsRiding(frame);
    internal bool Flying(FrameSnapshot frame) => _hud.IsFlying(frame);
    internal bool OnFoot(FrameSnapshot frame) => _hud.IsOnFoot(frame);

    internal async Task<NavigationObservation> EnsureOnFootAsync(NavigationObservation start, CancellationToken token)
    {
        start = await ResolveHudAsync(start, token, start.Position);
        if (!Riding(start.Frame)) return start;
        context.Log("路线开始时角色已骑乘，先下坐骑再定位");
        await DismountAsync(start, token);
        return await session.PrepareRouteAsync(token, start.Position!.MapId);
    }

    public async Task ExecuteAsync(RouteAction action, string map, CancellationToken token, NavigationObservation? prepared = null,
        Action<TimeSpan>? liftProgress = null, bool mountSelected = false, Action? selected = null)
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
            await DismountAsync(world, ct);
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
            if (!session.Mounted || !_hud.IsFlying(frame))
            {
                frame = (await TakeOffAsync(frame, ct)).Frame;
                session.SetMount(true, true);
            }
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
                    if (action.Kind == "descend" && _hud.Read(frame) == MountHud.State.Ground) break;
                    if (_hud.Read(frame) is MountHud.State.Conflict or MountHud.State.Wheel or MountHud.State.Ground or MountHud.State.OnFoot)
                        throw new NavigationException("升降期间骑乘状态发生变化，已松键。");
                }
            }
            finally { liftProgress?.Invoke(context.Execution.Elapsed - start); }
        }
    }

    /// <summary>恢复飞行坐骑（非战斗通用）：读当前画面，不是飞行就起飞（落在地面双击空格 / 步行长按跳跃）直到 HUD 读回 Flying。</summary>
    internal async Task<bool> TryRestoreFlightAsync(string mapId, CancellationToken token)
    {
        try
        {
            using var budget = context.Execution.CreateDeadline(token);
            // 3 次尝试（每次长按最多 5 秒 + 确认最多 7 秒）外加两次步行 5 秒，给足 55 秒。
            budget.CancelAfter(TimeSpan.FromSeconds(55));
            var ct = budget.Token;
            var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
            var fresh = await session.WorldForInputAsync(world.Frame, ct);
            var state = _hud.Read(fresh.Frame);
            if (state is MountHud.State.Wheel or MountHud.State.Conflict)
            {
                fresh = await ResolveHudAsync(fresh, ct);
                state = _hud.Read(fresh.Frame);
            }
            if (state == MountHud.State.Flying)
            {
                session.SetMount(true, true);
                return true;
            }
            context.Log($"当前未处于飞行状态（{state}），恢复飞行");
            await TakeOffAsync(fresh.Frame, ct);
            session.SetMount(true, true);
            context.Log("已恢复飞行坐骑");
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("恢复飞行超时，已松开按键");
            return false;
        }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("未能恢复飞行：" + ex.Message);
            return false;
        }
        catch (OperationCanceledException) { throw; }
    }

    /// <summary>
    /// 卡墙脱离后且累计上升超过阈值（~3 次 5 秒抬升）时的高度重置（坐骑三态分开处理，不能混）：
    /// · 空中（Flying）：按坐骑键下坐骑，角色落地变步行（OnFoot），高度归零；
    /// · 陆地（Ground）：坐骑已在地面，高度已是地面，不按坐骑键（避免多余下坐骑），直接双击空格起飞；
    /// · 下坐骑（OnFoot）：人已在地面，不做下坐骑，直接长按跳跃召唤坐骑。
    /// 处理后统一走 TryRestoreFlightAsync 回到 Flying；被树冠/障碍遮挡召唤不起来时按 W 步行 5 秒再重试。
    /// </summary>
    internal async Task<bool> ResetFlightHeightAsync(string mapId, CancellationToken token)
    {
        try
        {
            using var budget = context.Execution.CreateDeadline(token);
            // 下坐骑/确认最多 ~13 秒 + 恢复飞行（含无法起飞时步行 5 秒重试）55 秒。
            budget.CancelAfter(TimeSpan.FromSeconds(75));
            var ct = budget.Token;
            var world = await session.PrepareRouteAsync(ct, mapId, recoveringStep: true);
            var fresh = await session.WorldForInputAsync(world.Frame, ct);
            var state = _hud.Read(fresh.Frame);
            if (state is MountHud.State.Wheel or MountHud.State.Conflict)
            {
                fresh = await ResolveHudAsync(fresh, ct);
                state = _hud.Read(fresh.Frame);
            }
            switch (state)
            {
                case MountHud.State.Flying:
                    context.Log("坐骑在空中（Flying）：按坐骑键下坐骑，落地重置高度");
                    await DismountAsync(fresh, ct);
                    break;
                case MountHud.State.Ground:
                    context.Log("坐骑在陆地（Ground）：高度已在地面，不下坐骑，直接双击空格起飞");
                    session.SetMount(true, false);
                    break;
                case MountHud.State.OnFoot:
                    context.Log("当前已下坐骑（OnFoot）：高度已在地面，直接长按跳跃召唤坐骑");
                    session.SetMount(false);
                    break;
                default:
                    context.Log($"骑乘状态未确认（{state}）：按骑乘先退出坐骑");
                    await DismountAsync(fresh, ct);
                    break;
            }
            return await TryRestoreFlightAsync(mapId, ct);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            context.Log("重置飞行高度超时，已松开按键");
            return false;
        }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("重置飞行高度失败：" + ex.Message);
            return false;
        }
        catch (OperationCanceledException) { throw; }
    }

    /// <summary>
    /// 起飞 / 落地后恢复飞行：
    /// ① 已在飞行坐骑上但落在地面（HUD=Ground）：游戏右下角提示「双击空格 起飞」，必须短按空格两次——
    ///    长按空格只会一直压在地上（真机 15:57:48 长按 5 秒两次均未起飞，第三次才侥幸成功）；
    /// ② 步行（OnFoot）：长按空格召唤坐骑（真机多轮验证可用）。
    /// 成功后确认一帧飞行画面。
    /// </summary>
    private async Task<NavigationObservation> TakeOffAsync(FrameSnapshot frame, CancellationToken ct)
    {
        if (_hud.Read(frame) == MountHud.State.Ground)
        {
            context.Log("坐骑已落地（Ground）：双击空格起飞");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                frame = (await session.WaitAsync(o => o.Page == NavigationPage.World, "双击空格起飞前确认画面",
                    ct, 2.5, 0, minimapOnly: true, requestFreshFrame: true, observe: session.WorldPageReader)).Frame;
                await context.Input.PressKeyAsync(frame, GameKey.Jump, ct);
                await context.Execution.DelayAsync(SpaceDoubleTapGap, ct);
                frame = (await session.WaitAsync(o => o.Page == NavigationPage.World, "双击空格第二次按键前确认画面",
                    ct, 2.5, 0, minimapOnly: true, requestFreshFrame: true, observe: session.WorldPageReader)).Frame;
                await context.Input.PressKeyAsync(frame, GameKey.Jump, ct);
                try
                {
                    return await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.Read(o.Frame) == MountHud.State.Flying,
                        "确认恢复飞行坐骑", ct, 3, 200, NavigationStability.Page, observationOnly: true);
                }
                catch (NavigationWaitTimeoutException) when (attempt == 0)
                {
                    context.Log("双击空格后未读到飞行状态，再双击一次");
                }
            }
            throw new NavigationException("双击空格两次后仍未恢复飞行坐骑（未读到飞行状态）。");
        }
        // 步行（OnFoot）：长按跳跃召唤飞行坐骑；被树冠/障碍遮挡时 5 秒召唤不起来，
        // 就按 W 步行 5 秒离开遮挡处再试，最多 TakeOffAttempts 次（用户口径：无法起飞步行 5 秒重试）。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // 长按开始前必须拿一帧新画面：上一次长按/步行结束时的帧早已超过 600ms 帧龄上限
                // （FrameSnapshot.NavigationInputMaxAge），直接拿它 BeginKeyHoldAsync 会抛「行动前画面过期」。
                frame = (await session.WorldForInputAsync(frame, ct)).Frame;
                using (var hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Jump, ct))
                {
                    var started = context.Execution.Elapsed;
                    var flying = false;
                    while (context.Execution.Elapsed - started < JumpHoldTimeout)
                    {
                        frame = await RenewAsync(hold, frame, ct);
                        if (_hud.Read(frame) == MountHud.State.Flying)
                        {
                            flying = true;
                            break;
                        }
                    }
                    if (!flying)
                        throw new NavigationException($"长按跳跃 {JumpHoldTimeout.TotalSeconds:g} 秒未恢复飞行坐骑（未读到飞行状态），已松开按键。");
                }
                return await session.WaitAsync(o => o.Page == NavigationPage.World && _hud.Read(o.Frame) == MountHud.State.Flying,
                    "确认恢复飞行坐骑", ct, 7, 200, NavigationStability.Page, observationOnly: true);
            }
            catch (Exception ex) when ((ex is NavigationException or ObservationInvalidatedException) && attempt < TakeOffAttempts)
            {
                context.Log($"无法起飞（{ex.Message}）：斜走（W+A/W+D）{WalkBeforeRetry.TotalSeconds:g} 秒离开遮挡处后重试（第 {attempt + 1}/{TakeOffAttempts} 次）");
                frame = await WalkAsync(frame, ct, WalkBeforeRetry, attempt);
            }
        }
    }

    /// <summary>
    /// 无法起飞时步行一会儿（离开树冠/障碍遮挡处），返回步行后的新画面。
    /// 正面按 W 撞墙是走不动的：卡墙时只要斜走（W+A / W+D）就能沿墙滑动，所以这里直接斜走；
    /// 每走 <see cref="WalkProbe"/> 核对一次小地图坐标，一个时段内没挪动就换另一侧斜走，
    /// 两侧都走不动（<see cref="WalkBackoff"/>）再按 S 后退脱离墙角。
    /// 时长只按「按键斜走的累计时间」算，探测定位的耗时不计入；返回前刷新帧，
    /// 否则返回的帧早已过期，TakeOffAsync 下一轮 BeginKeyHoldAsync 必抛「行动前画面过期」。
    /// </summary>
    private async Task<FrameSnapshot> WalkAsync(FrameSnapshot frame, CancellationToken ct, TimeSpan duration, int attempt = 1)
    {
        var fresh = await session.WorldForInputAsync(frame, ct);
        var current = fresh.Frame;
        // 第 1/3 次往左斜走、第 2 次往右斜走，别一直撞同一侧。
        var side = attempt % 2 == 0 ? GameKey.Right : GameKey.Left;
        var walked = TimeSpan.Zero;
        var stuck = 0;
        context.Log($"无法起飞后步行离开遮挡处：斜走 W+{(side == GameKey.Left ? "A" : "D")} {duration.TotalSeconds:g} 秒");
        while (walked < duration)
        {
            var slice = duration - walked;
            if (slice > WalkProbe) slice = WalkProbe;
            if (slice <= TimeSpan.Zero) break;
            var before = await TryReadWalkPositionAsync(ct);
            current = (await session.WorldForInputAsync(current, ct)).Frame;
            // 注意：长按期间 renew 只读新帧，不能在这里调 hold.RefreshAsync ——
            // ContinuousLease.LongPressAsync 整个执行期都占着输入协调器的 action 信号量，再经包装的 hold 走一遍 ActAsync
            // 会自锁（真机 21:33:51 起 WalkAsync 卡 49 秒直到 55 秒预算超时、角色完全不动）。后端每次 renew 后会自己 RefreshAsync。
            using (var hold = await context.Input.BeginKeyHoldAsync(current, GameKey.Forward, ct))
            {
                await hold.LongPressAsync(current, side, slice,
                    (previous, token) => NextHoldFrameAsync(previous, token), ct);
            }
            walked += slice;
            if (before is not { } origin) continue;
            if (await TryReadWalkPositionAsync(ct) is not { } now || !now.SameMap(origin)) continue;
            var movedMeters = now.DistanceTo(origin);
            if (movedMeters >= WalkMovedPixels)
            {
                stuck = 0;
                continue;
            }
            stuck++;
            if (stuck >= 2)
            {
                // 两侧斜走都走不动 → 按 S 后退离开墙角（同样用只读帧的 renew，避免重入输入锁）。
                context.Log($"步行两侧斜走（W+A/W+D）都没走动：按 S 后退 {WalkBackoff.TotalSeconds:g} 秒离开墙角");
                current = (await session.WorldForInputAsync(current, ct)).Frame;
                using (var back = await context.Input.BeginKeyHoldAsync(current, GameKey.Forward, ct))
                {
                    await back.BackpedalAsync(current, WalkBackoff,
                        (previous, token) => NextHoldFrameAsync(previous, token), ct);
                }
                walked += WalkBackoff;
                stuck = 0;
            }
            var other = side == GameKey.Left ? GameKey.Right : GameKey.Left;
            context.Log($"步行卡墙：斜走 W+{(side == GameKey.Left ? "A" : "D")} {slice.TotalSeconds:0.#} 秒位置只挪了 {movedMeters:0.#} px（< {WalkMovedPixels:0.#} px），改 W+{(other == GameKey.Left ? "A" : "D")} 再走");
            side = other;
        }
        context.Log($"步行离开遮挡处结束（斜走累计 {walked.TotalSeconds:0.#} 秒）");
        return (await session.WorldForInputAsync(current, ct)).Frame;
    }

    /// <summary>长按期间续期用的新帧：只等 60 ms 取一帧新画面并核对同视口，不调用包装的 hold.RefreshAsync（会重入输入锁自锁）。</summary>
    private async Task<FrameSnapshot> NextHoldFrameAsync(FrameSnapshot previous, CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
        var next = await context.Frames.ReadForInputCheckAsync(previous.SystemTimestamp, token);
        if (next is null || next.Id <= previous.Id || !previous.SameViewport(next)) throw new ObservationInvalidatedException();
        return next;
    }

    /// <summary>读一次当前小地图坐标（步行卡墙检测用）；1 秒内读不到返回 null，不打断步行，也不计入 5 秒斜走预算。</summary>
    private async Task<MapPosition?> TryReadWalkPositionAsync(CancellationToken ct)
    {
        using var budget = context.Execution.CreateDeadline(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(1));
        try { return (await session.LocateMinimapAsync("步行时核对位置", budget.Token, observationOnly: true)).Position; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (NavigationException) { return null; }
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
                throw new NavigationException("骑乘轮盘状态不稳定，未发送退出操作。");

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
                    : point is null ? "未确认坐骑页选中" : "轮盘位置尚未稳定";
            }
        }
        catch (OperationCanceledException) when (deadline.Token.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new NavigationException($"骑乘轮盘识别超时（{WheelTimeout.TotalSeconds:g} 秒，栏位 {slot}）：{reason}，未点击。");
        }
    }

    internal async Task DismountAsync(NavigationObservation world, CancellationToken token)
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
