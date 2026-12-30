using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

public sealed partial class BossFlyMover(TaskContext context, INavigationRecognizer recognizer, double takeOffSeconds = 6,
    PpOcrReader? ocr = null)
{
    internal Action<string>? ReportIssue { get; init; }
    /// <summary>骑乘/飞行状态：模板识别（<see cref="MountHud"/>）在飞行坐骑 HUD 上不可靠，改用提示文字兜底。</summary>
    internal enum MountState { Unknown, OnFoot, Mounted, Flying }
    private readonly int _epoch=context.Execution.Generation;
    private IGameInput CurrentInput => context.Execution.Generation==_epoch ? context.Input :
        throw new NavigationException("暂停后重新确认页面，取消旧走位");
    internal static bool Grounded(MountState a,MountState b) => a==b && a is MountState.OnFoot or MountState.Mounted;
    private async Task<MountState> ReadStateAsync(NavigationSession session,CancellationToken token)
    {
        var f=await FreshFrameAsync(session,token);
        if (_epoch!=context.Execution.Generation) throw new NavigationException("暂停后丢弃骑乘状态");
        if (f.Id<=_lastStateFrame || !context.Execution.IsObservationCurrent(f)) return MountState.Unknown;
        _lastStateFrame=f.Id;
        if (MountHud.CanRead(f))
        {
            if(_hud.IsWheelOpen(f)) return MountState.Unknown;
            if(_hud.IsFlying(f)) return MountState.Flying;
            if(_hud.IsGroundMount(f)) return MountState.Mounted;
            if(_hud.IsOnFoot(f)) return MountState.OnFoot;
        }
        return await MountStateAsync(f,token);
    }

    private async Task<MountState> RequireStateAsync(NavigationSession session,CancellationToken token,
        params MountState[] allowed)
    {
        var last=MountState.Unknown;
        for(int n=0;n<7;n++)
        {
            token.ThrowIfCancellationRequested();
            var state=await ReadStateAsync(session,token);
            if(allowed.Contains(state) && state==last)
            {
                if(_epoch!=context.Execution.Generation) throw new NavigationException("暂停后需重新确认坐骑");
                return state;
            }
            last=state;
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(320),token);
        }
        throw new NavigationException($"无法连续确认骑乘状态（最后为 {last}），停止走位");
    }
    /// <summary>离目标多近算「已经在点位上」（对准阶段用）。</summary>
    public const double ArrivalRadius = 10;
    public const double DismountDistance = 60;
    private const double BrakeLeadSeconds = 1.6;
    /// <summary>右侧操作提示文字区域（含「提升高度/退出骑乘」与「唤回奇波」两套），用来判断骑乘状态。</summary>
    private static readonly PixelRegion HintRegion = new(1640, 550, 280, 330);
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 12;
    private double _gain = .09;
    /// <summary>两次定位之间的位移小于它就当"没在动"，不拿这点位移算方向。</summary>
    private const double MotionNoiseFloor = 10;
    /// <summary>飞行中单次转向允许的最大鼠标位移（像素）。</summary>
    private const int CorrectionMaxPixels = 400;

    private static readonly TimeSpan MountSettle = TimeSpan.FromMilliseconds(2500);
    internal static TimeSpan TakeoffGap(int attempt, TimeSpan elapsed) =>
        TimeSpan.FromMilliseconds(Math.Max(0, (attempt == 1 ? 155 : 195) - elapsed.TotalMilliseconds));
    private static readonly TimeSpan ClimbAfterTakeOff = TimeSpan.FromSeconds(6); // 默认值，实际用 takeOffSeconds
    /// <summary>找方向用的探测步：短按，快。</summary>
    private static readonly TimeSpan ProbeStep = TimeSpan.FromMilliseconds(700);
    /// <summary>短按探测位移太小、测不准时的兜底探测时长。</summary>
    private static readonly TimeSpan ProbeStepLong = TimeSpan.FromMilliseconds(1200);
    /// <summary>巡航时每段前进时长：700ms（仍低于长按 800ms 上限，但比 400ms 少 40% 的抓帧/识别次数）。</summary>
    private static readonly TimeSpan ForwardSegment = TimeSpan.FromMilliseconds(780);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(3);
    /// <summary>连着撞山时逐级加长的抬升时长。</summary>
    private static readonly TimeSpan MidClimbHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongClimbHold = TimeSpan.FromSeconds(8);
    /// <summary>连抬 3 次没进展时的后退时长（按住 S）。</summary>
    private static readonly TimeSpan RetreatHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HoverBeforeDismount = TimeSpan.FromMilliseconds(1000);
    /// <summary>短按 T 以切换骑乘状态，避免长按打开轮盘。</summary>
    private static readonly TimeSpan MountPressHold = TimeSpan.FromMilliseconds(100);
    /// <summary>降落时按 S 抵消前进的时长。</summary>
    private static readonly TimeSpan ReverseTap = TimeSpan.FromMilliseconds(500);
    /// <summary>后退后再爬升的时长。</summary>
    private static readonly TimeSpan RetreatClimb = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StuckGiveUpAfter = TimeSpan.FromSeconds(35);
    /// <summary>卡住时左右摆头：每次 A/D 按住时长、两次之间的间隔、一共几下。</summary>
    private static readonly TimeSpan WiggleTap = TimeSpan.FromMilliseconds(130);
    private static readonly TimeSpan WiggleGap = TimeSpan.FromMilliseconds(60);
    private const int WiggleTaps = 6;
    /// <summary>摆头期间一直按住空格的时长（覆盖一整轮摆头）。</summary>
    private static readonly TimeSpan WiggleClimbHold = TimeSpan.FromMilliseconds(2000);
    /// <summary>对准最多试多少次（到上限不放弃点位，只按当前朝向起飞，巡航里继续修）。</summary>
    private const int AlignMaxAttempts = 24;
    private static readonly TimeSpan CruiseLimit = TimeSpan.FromMinutes(4);
    /// <summary>降落之后走最后一段：目标半径、单步探测时长、总时限、最多几轮。</summary>
    public const double FinalRadius = 12;
    private static readonly TimeSpan FootJump = TimeSpan.FromMilliseconds(300);
    private const int BlindStallFixes = 2;
    /// <summary>最后一段离目标超过这个距离时，走不动才跳一下（近处平坦不跳）。</summary>
    private const double JumpWalkRadius = 30;
    private static readonly TimeSpan FinalApproachLimit = TimeSpan.FromSeconds(120);
    private const int FinalApproachRounds = 60;
    private const int SmoothPacket = 80;
    private static readonly TimeSpan SmoothGap = TimeSpan.FromMilliseconds(25);
    private const double CorrectionNoiseFloor = 30;
    private const double CorrectionThreshold = 18;
    private static readonly TimeSpan CorrectionMinGap = TimeSpan.FromSeconds(2);
    /// <summary>方向修正用的"长基线"：至少隔这么久、位移 ≥ 30px 才拿两个坐标算方向（噪声远小于单帧）。</summary>
    private static readonly TimeSpan CorrectionBaselineGap = TimeSpan.FromMilliseconds(1200);
    /// <summary>连续这么久没有靠近、但位移又很大 → 不是撞墙而是**飞偏/飞过头**（要转镜头，不是摆头爬升）。</summary>
    private const double WrongWayTravel = 40;
    /// <summary>走位阶段"两次大地图校准之间走的方向"偏多少度才转镜头（走路方向是真实坐标算的，噪声小）。</summary>
    private const double FinalWalkCorrectionThreshold = 20;

    private static readonly TimeSpan MountKeyCooldown = TimeSpan.FromSeconds(6);
    private const int MaxBlockDetours = 10;
    public const double BossZoneRadius = 25;
    /// <summary>
    /// 离起飞点（传送落点）多远算"还在起点附近"：**这个圈里按空格不设限**，
    /// 保证"掉进水里/踩空"时一定能重新起飞（起飞点附近起飞本来就是正常动作）。
    /// </summary>
    public const double StartZoneRadius = 25;
    /// <summary>最后一段结束时离目标还超过这个距离，就认为"被挡住了、没走到战位" → 上层重新传送这个点位。</summary>
    public const double BlockedWalkRadius = 30;

    private long _lastStateFrame = -1;
    private readonly MountHud _hud = new();

    /// <summary>这一趟走位里**有没有看到过 Boss 血条**（看到了就是"已经到点位"的硬证据）。</summary>
    private bool _barSeen;

    /// <summary>到达 Boss 点位并下骑后，本段禁止再次骑乘。</summary>
    private bool _landedAtBoss;

    /// <summary>落地时立即记录保护期起点，避免后续调整中断时丢失记录。</summary>
    public TimeSpan? LandedAt { get; private set; }

    /// <summary>这一趟起飞时的位置（用来判断"还在起点附近"）。</summary>
    private MapPosition? _routeStart;

    private static readonly TimeSpan MountKeySettleWindow = TimeSpan.FromSeconds(15);
    /// <summary>等落地稳定时每隔多久读一帧。</summary>
    private static readonly TimeSpan MountKeySettleStep = TimeSpan.FromMilliseconds(800);

    /// <summary>上一次按 T 的时刻（T 的冷却，跨阶段生效）。</summary>
    private TimeSpan _lastMountKeyAt = TimeSpan.FromSeconds(-120);

    /// <summary>走完整条航线的结果：路上是否已经看到 Boss 血条、以及最后一段是否被挡住没走到战位。</summary>
    public readonly record struct FlyOutcome(bool BarSeen, bool Blocked);

    /// <summary>走完整条航线。返回值见 <see cref="FlyOutcome"/>。</summary>
    public async Task<FlyOutcome> FlyRouteAsync(string mapId, IReadOnlyList<MapPosition> targets, CancellationToken token)
    {
        if (targets.Count == 0) return new FlyOutcome(false, false);
        var session = MonitoredSession();
        try
        {
            try { await FlyAsync(session, mapId, targets, token); }
            catch (BarReachedException) { context.Log("已见 Boss 血条，取消航线并确认落地"); }
            var landing = new NavigationSession(context,recognizer)
            {
                ObserveFrame = f => _barSeen |= EnemyHealthBars.BossFrameOnly(f)
            };
            await DismountAsync(landing, mapId, token);
            if (_barSeen) return new(true, false);
            return await FinishLandingAsync(targets[^1], token);
        }
        catch (LostApproachException ex)
        {
            ReportIssue?.Invoke("走位中止，"+ex.Message);
            context.Log($"停止走位：{ex.Message}");
            return new(false, true);
        }
        finally { context.Input.ReleaseAll(); }
    }

    private async Task FlyAsync(NavigationSession session, string mapId, IReadOnlyList<MapPosition> targets, CancellationToken token)
    {
        // 刚确认传送后游戏还在读条，这时候要坐标经常只能读到"Unknown"（加载画面）→ 直接判失败。
        // 这里给最多 6 次、每次间隔 1.5 秒的重试，等大世界真的出来。
        NavigationObservation? world = null;
        for (var attempt = 1; ; attempt++)
        {
            try { world = await session.PrepareRouteAsync(token, mapId); break; }
            catch (Exception ex) when (ex is not (OperationCanceledException or BarReachedException or LostApproachException))
            {
                if (attempt >= 6) throw;
                context.Log($"传送后大世界还没就绪（第 {attempt} 次）：{ex.Message}；1.5 秒后重试");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1500), token);
            }
        }
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行。");
        if (ArrivalGate is { CanUseBar: false } gate)
            gate.ConfirmStart(EnemyHealthBars.BossFrameOnly(world.Frame));
        _routeStart = start;
        context.Log(targets.Count > 1
            ? $"飞行开始（{targets.Count} 站，含 {targets.Count - 1} 个中转点）：从 ({start.X:0}, {start.Y:0}) 到 ({targets[^1].X:0}, {targets[^1].Y:0})，直线 {start.DistanceTo(targets[^1]):0}"
            : $"飞行开始：从 ({start.X:0}, {start.Y:0}) 到 ({targets[0].X:0}, {targets[0].Y:0})，直线 {start.DistanceTo(targets[0]):0}");

        // 云端画面偶尔"观察帧已过期/窗口状态变化"，别把这个当成点位失败（否则整轮重开：开地图→追踪→传送）。
        // 这里在原地等画面恢复后重试起飞，最多 6 次；仍失败才往上抛。
        for (var attempt = 1; ; attempt++)
        {
            try { await MountAndTakeOffAsync(session, mapId, token); break; }
            catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException
                && attempt < 6)
            {
                context.Log($"起飞时画面失效（第 {attempt} 次）：{ex.Message}；等 2 秒重试");
                await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
            }
        }
        try
        {
            for (var index = 0; index < targets.Count; index++)
            {
                var target = targets[index];
                if (targets.Count > 1)
                    context.Log(index == targets.Count - 1
                        ? "飞向最后一段：Boss 所在位置"
                        : $"飞向第 {index + 1}/{targets.Count} 站中转点 ({target.X:0}, {target.Y:0})");
                // 对准/巡航阶段同样：画面短暂失效就地重试，不把整段作废。
                var course = new FlightCourse();
                for (var leg = 1; ; leg++)
                {
                    try
                    {
                        var aligned = await AlignByMotionAsync(session, mapId, target, token);
                        // 对准阶段已经看到血条 = 已经在点位上 → 不用再巡航，直接去降落。
                        if (_barSeen)
                        {
                            context.Log("已经看到 Boss 血条，跳过巡航，直接降落");
                            break;
                        }
                        await CruiseAsync(session, mapId, target, token, course, aligned, index==targets.Count-1);
                        if(index==targets.Count-1 && !_barSeen) await ApproachAboveTargetAsync(session,mapId,target,token);
                        break;
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException
                        or NavigationWaitTimeoutException && leg < 8)
                    {
                        context.Log($"飞行中画面失效（第 {leg} 次）：{ex.Message}；等 2 秒后从当前位置重新对准");
                        await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                    }
                }
                if (_barSeen) break;
            }
        }
        catch (BarReachedException)
        {
            context.Log("已见 Boss 血条，取消航线并确认落地");
        }
    }
    // ───────────── 起飞：短按 T → 2.5s → 空格 → 0.4s → 空格 → 长按空格 3s ─────────────

    private async Task MountAndTakeOffAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        // 定位可能返回 null（云端小地图经常认不出地形）：所有取值都必须空值安全，否则就是 NullReferenceException。
        var state=await RequireStateAsync(session,token,MountState.OnFoot,MountState.Mounted,MountState.Flying);
        for(int attempt=1;state==MountState.OnFoot && attempt<=2;attempt++)
        {
            // 传送刚结束时 T 可能被游戏丢弃。只有冷却后仍连续看到步行才允许补按。
            var wait=MountKeyCooldown-(Stopwatch.GetElapsedTime(0)-_lastMountKeyAt);
            if(wait>TimeSpan.Zero)
            {
                await context.Execution.DelayAsync(wait,token);
                state=await RequireStateAsync(session,token,MountState.OnFoot,MountState.Mounted,MountState.Flying);
                if(state!=MountState.OnFoot) break;
            }
            context.Log($"确认步行，第 {attempt} 次短按 T 上坐骑");
            if(!await PressMountKeyAsync(session,token)) throw new NavigationException("未能上坐骑");
            await context.Execution.DelayAsync(MountSettle,token);
            state=await RequireStateAsync(session,token,MountState.OnFoot,MountState.Mounted,MountState.Flying);
            context.Log($"骑乘后双帧确认 {state}");
        }
        if(state==MountState.OnFoot) throw new NavigationException("两次上坐骑后仍为步行，停止起飞");
        for (int takeoff = 1; state == MountState.Mounted && takeoff <= 2; takeoff++)
        {
            session.SetMount(true,false);
            context.Log($"已确认地面骑乘，第 {takeoff}/2 次双击起飞");
            var first=await FreshFrameAsync(session,token);
            CheckBar(first);
            // Time the pair from key-down, excluding the generic single-key settling delay.
            long started;
            using (await CurrentInput.BeginKeyHoldAsync(first,GameKey.Jump,token))
            {
                started = Stopwatch.GetTimestamp();
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60), token);
            }
            var second=await FreshFrameAsync(session,token);
            var gap = TakeoffGap(takeoff, Stopwatch.GetElapsedTime(started));
            if (gap > TimeSpan.Zero) await context.Execution.DelayAsync(gap,token);
            CheckBar(second);
            if (!first.SameViewport(second) || !context.Execution.IsObservationCurrent(second) ||
                !NavigationSession.Fresh(second) || _epoch != context.Execution.Generation)
                throw new ObservationInvalidatedException();
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed.TotalMilliseconds <= 320)
            {
                using (await CurrentInput.BeginKeyHoldAsync(second,GameKey.Jump,token))
                {
                    elapsed = Stopwatch.GetElapsedTime(started);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(60),token);
                }
                context.Log($"双击起飞 {takeoff}/2，按键确认间隔 {elapsed.TotalMilliseconds:F0}ms");
            }
            else context.Log($"起飞取帧过慢（{elapsed.TotalMilliseconds:F0}ms），取消迟到的第二击，重新确认坐骑");
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1100),token);
            state = await RequireStateAsync(session,token,MountState.Flying,MountState.Mounted);
            context.Log($"起飞后双帧确认 {state}");
        }
        if(state!=MountState.Flying) throw new NavigationException("两次起飞后仍未确认飞行，停止移动");
        session.SetMount(true,true);
        await PressForAsync(session,mapId,GameKey.Jump,TimeSpan.FromSeconds(takeOffSeconds),token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800),token);
        await RequireStateAsync(session,token,MountState.Flying);
    }

    /// <summary>
    /// 用右侧操作提示文字判断骑乘状态：飞在天上时提示是「提升高度 Space / 降低高度 Ctrl / 退出骑乘 T」，
    /// 站在地上时是「骑乘 T / 唤回奇波」。模板识别在这套 HUD 上一直读不到（导致把"还在天上"当成"已经落地"），
    /// 所以这里用 OCR 兜底；OCR 不可用时返回 Unknown，由调用方退回模板判断。
    /// </summary>
    private async Task<MountState> MountStateAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (ocr is null || !MountHud.CanRead(frame)) return MountState.Unknown;
        try
        {
            var texts = await ocr.ReadAsync(frame, token, HintRegion, 2, OcrPreprocessing.WhiteText);
            var joined = string.Concat(texts.Select(t => t.Text));
            var state = ClassifyMountHints(joined);
            if (joined.Length > 0)
                context.Log($"读骑乘状态：提示文字「{joined}」→ {state}");
            return state;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Log("读骑乘状态失败：" + ex.Message);
            return MountState.Unknown;
        }
    }

    internal static MountState ClassifyMountHints(string joined)
    {
        if (joined.Length == 0) return MountState.Unknown;
        var exitHint = joined.Contains("退出骑乘")
            || (joined.Contains("退出") && joined.Contains("乘"));
        var groundTakeOff = joined.Replace(" ","").Contains("起飞双击");
        var airborneHint = joined.Contains("提升高度") || joined.Contains("降低高度");
        if(groundTakeOff) return MountState.Mounted;
        if(exitHint && airborneHint && !groundTakeOff) return MountState.Flying;

        if(!exitHint && (joined.Contains("唤回奇波") || joined.StartsWith("骑乘",StringComparison.Ordinal))) return MountState.OnFoot;
        return MountState.Unknown;
    }

    private async Task<bool> PressMountKeyAsync(NavigationSession session, CancellationToken token)
    {
        // 落地后本段不再发送骑乘键。
        if (_landedAtBoss)
        {
            context.Log("已经落地了，按规则不再按 T（不骑坐骑）");
            return false;
        }
        var since = Stopwatch.GetElapsedTime(0) - _lastMountKeyAt;
        if (since < MountKeyCooldown)
        {
            var wait = MountKeyCooldown - since;
            context.Log($"距上次按 T 才 {since.TotalSeconds:F1} 秒，先等 {wait.TotalSeconds:F1} 秒再按（防止来回骑坐骑）");
            await context.Execution.DelayAsync(wait, token);
        }
        _lastMountKeyAt = Stopwatch.GetElapsedTime(0);
        var frame = await FreshFrameAsync(session, token);
        var press = await CurrentInput.BeginKeyHoldAsync(frame, GameKey.Mount, token);
        try { await context.Execution.DelayAsync(MountPressHold, token); }
        finally { press.Dispose(); }
        return true;
    }

    /// <summary>
    /// 确认现在**确实站在地上**（读不出来一律当"不是"）。
    /// 用途：跳跃（空格）在"招出了飞行坐骑"的情况下等于起飞，宁可少跳一次也不能误起飞。
    /// </summary>
    private async Task<bool> OnFootConfirmedAsync(NavigationSession session, CancellationToken token)
    {
        try
        {
            var frame = await FreshFrameAsync(session, token);
            return await MountStateAsync(frame, token) is MountState.OnFoot;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> JumpAllowedAsync(NavigationSession session, MapPosition? here, MapPosition boss,
        CancellationToken token)
    {
        if (here is { } position)
        {
            if (position.DistanceTo(boss) <= BossZoneRadius) return false;
            if (_routeStart is { } start && position.DistanceTo(start) <= StartZoneRadius) return true;
        }
        return await OnFootConfirmedAsync(session, token);
    }

    internal readonly record struct HeadingProbe(double Heading, double Error, double Moved, double Progress)
    {
        private bool Reliable => Moved is >= MotionNoiseFloor and <= 35;
        private bool Approaching => Reliable && Progress >= Moved * .85;

        // 鼠标指令有阻尼和单次位移上限，只能按实际发出的像素及实测航向变化估算。
        internal double? TurnGain(HeadingProbe next, int pixels)
        {
            if (!Reliable || !next.Reliable || Math.Abs(pixels) < 150 || Math.Abs(Error) < 30 ||
                Error * pixels <= 0 || Error * next.Error <= 0 || Math.Abs(Error) - Math.Abs(next.Error) < 15)
                return null;
            var change = CameraSteering.Difference(next.Heading, Heading);
            var measured = change / pixels;
            return Math.Abs(change) >= 15 && measured is > .04 and < .16 ? measured : null;
        }

        // 三个短步持续接近，中间只有一次轻微偏航，纠偏后必须回到半个容差内。
        internal bool ConfirmsCorrection(HeadingProbe first, HeadingProbe middle)
        {
            if (!first.Approaching || !middle.Approaching || !Approaching ||
                Math.Abs(first.Error) > AlignTolerance || Math.Abs(middle.Error) is <= AlignTolerance or > 25 ||
                Math.Abs(Error) > AlignTolerance / 2) return false;
            var weighted = Math.Abs(first.Error) * first.Moved + Math.Abs(middle.Error) * middle.Moved + Math.Abs(Error) * Moved;
            return weighted <= AlignTolerance * (first.Moved + middle.Moved + Moved);
        }
    }

    private async Task<MapPosition?> AlignByMotionAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        HeadingProbe? earlier = null, previous = null;
        int? lastTurn = null;
        var gainUpdates = 0;

        void ResetProbes()
        {
            earlier = previous = null;
            lastTurn = null;
        }

        void Remember(HeadingProbe probe, int? turn)
        {
            earlier = previous;
            previous = probe;
            lastTurn = turn;
        }

        // 连续无法完成位移测量时，改用大地图短步验证。
        var locateMisses = 0;
        var minimapDead = false;
        var lastKnown = (MapPosition?)null;

        async Task<MapPosition?> ConfirmCourseAsync(string where)
        {
            context.Log($"对准阶段{where}，先开大地图试飞确认航向");
            var fix = await MapFixAsync(session, target, double.PositiveInfinity, token);
            return await VerifyCourseAsync(session, target, fix.Position, token);
        }

        // 一旦在这次对准里丢过定位，后面的定位都改成"短等待、不做完整识别兜底"
        async Task<NavigationObservation?> AlignLocateAsync()
        {
            var observation = minimapDead
                ? await TryLocateAsync(session, mapId, token, allowFullFallback: false, timeoutSeconds: 1)
                : await TryLocateAsync(session, mapId, token);
            if (_epoch != context.Execution.Generation)
                throw new NavigationException("暂停后丢弃起飞测向结果，重新确认位置");
            return observation;
        }

        for (var attempt = 1; attempt <= AlignMaxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // 在对准阶段检测到目标血条时立即结束转向。
            if (await BossBarShowingAsync(session, token))
            {
                context.Log("对准阶段屏幕上已经出现 Boss 血条 → 到点位了，不用再对准");
                return lastKnown;
            }
            var before = await AlignLocateAsync();
            if (before?.Position is not { } from || before.HasPendingPosition || !from.SameMap(target))
            {
                ResetProbes();
                // 丢定位不算"对准了一次"：丢满 2 次就开图，别在这里原地悬停。
                minimapDead = true;
                if (++locateMisses < 2) continue;
                return await ConfirmCourseAsync("出发前");
            }
            lastKnown = from;
            if (from.DistanceTo(target) <= ArrivalRadius) return from;

            await PressForAsync(session, mapId, GameKey.Forward, ProbeStep, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
            var after = await AlignLocateAsync();
            if (after?.Position is not { } to || after.HasPendingPosition || !to.SameMap(target) ||
                !before.Frame.SameViewport(after.Frame))
            {
                ResetProbes();
                minimapDead = true;
                if (++locateMisses < 2) continue;
                return await ConfirmCourseAsync("探测后");
            }
            var moved = from.DistanceTo(to);
            var longProbe = moved < 6;
            if (longProbe)
            {
                ResetProbes();
                context.Log($"对准第 {attempt} 次：短按只移动 {moved:F1}px，用长一点的探测再量");
                await PressForAsync(session, mapId, GameKey.Forward, ProbeStepLong, token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                var after2 = await AlignLocateAsync();
                if (after2?.Position is not { } to2 || after2.HasPendingPosition || !to2.SameMap(target) ||
                    !after.Frame.SameViewport(after2.Frame))
                {
                    minimapDead = true;
                    if (++locateMisses < 2) continue;
                    return await ConfirmCourseAsync("长探测后");
                }
                moved = to.DistanceTo(to2);
                if (moved < 6)
                {
                    context.Log($"对准第 {attempt} 次：还是只移动 {moved:F1}px（被挡住？），按空格抬升 {ClimbHold.TotalSeconds:0} 秒");
                    await PressForAsync(session, mapId, GameKey.Jump, ClimbHold, token);
                    continue;
                }
                from = to;
                to = to2;
                after = after2;
            }
            locateMisses = 0;
            lastKnown = to;
            var actualHeading = CameraSteering.Bearing(from, to);
            var wanted = CameraSteering.Bearing(to, target);
            var error = CameraSteering.Difference(wanted, actualHeading);
            context.Log($"对准第 {attempt} 次：位移 {moved:F1}px，实测前进方向 {actualHeading:F0}°，目标方位 {wanted:F0}°，偏差 {error:F0}°");
            var probe = new HeadingProbe(actualHeading, error, moved, from.DistanceTo(target) - to.DistanceTo(target));
            if (gainUpdates < 2 && previous is { } prior && lastTurn is { } pixels &&
                prior.TurnGain(probe, pixels) is double measured)
            {
                _gain = .5 * (_gain + measured);
                gainUpdates++;
            }
            if (Math.Abs(error) <= AlignTolerance)
            {
                if (previous is { } last && Math.Abs(last.Error) <= AlignTolerance)
                {
                    context.Log($"已对准并二次确认（上一次 {last.Error:F0}°，这次 {error:F0}°），开始长按飞行");
                    return lastKnown;
                }
                if (earlier is { } first && previous is { } middle && lastTurn is not null &&
                    probe.ConfirmsCorrection(first, middle))
                {
                    context.Log($"已对准，连续三步靠近并确认纠偏（{first.Error:F0}°、{middle.Error:F0}°、{error:F0}°），开始长按飞行");
                    return lastKnown;
                }
                if (!longProbe) Remember(probe, null);
                context.Log("  这一轮已在容差内，再量一次确认");
                continue;
            }
            var dx = Math.Clamp((int)Math.Round(error / _gain * .8), -CorrectionMaxPixels, CorrectionMaxPixels);
            context.Log($"  转视角：鼠标 {dx} 像素（当前灵敏度 {_gain:F3}°/px）");
            if (await RotateAsync(session, after.Frame, dx, token) && !longProbe) Remember(probe, dx);
            else ResetProbes();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
        }
        return await ConfirmCourseAsync("多次试飞后仍未确认方向");
    }

    // ───────────── 前进：按住 W，受阻时抬升 ─────────────

    /// <summary>
    /// 远处连续飞行，接近目标时限制带着 W 等待定位的时间，超时先松键再开图。
    /// <paramref name="knownStart"/>：对准阶段已经拿到的坐标（小地图瞎了时是大地图读到的），
    /// 巡航自己的定位读不到时沿用它当起点 —— 否则 best 会退化成 MaxValue，推算和距离全是废数。
    /// </summary>
    private async Task CruiseAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token,
        FlightCourse course, MapPosition? knownStart, bool final)
    {
        var clock = Stopwatch.StartNew();
        _brakePosition = null;
        var world = await TryLocateAsync(session, mapId, token);
        // 拿不到起点坐标时不能当成"已在目标点"（否则距离=0 会立刻判定到达）。
        var positionKnown = world is { Position: not null, HasPendingPosition: false };
        var position = world?.Position ?? target;
        if (!positionKnown && knownStart is { } start)
        {
            positionKnown = true;
            position = start;
            context.Log($"巡航起点小地图读不到，沿用对齐阶段读到的坐标 ({start.X:0}, {start.Y:0})，距目标 {start.DistanceTo(target):0}");
        }
        if (!positionKnown)
        {
            position = (await MapFixAsync(session,target,double.PositiveInfinity,token)).Position;
            positionKnown = true;
        }
        if (!position.SameMap(target) || !double.IsFinite(position.DistanceTo(target)))
            throw new LostApproachException("巡航起点坐标不可信");
        if (position.DistanceTo(target) <= (final ? BossApproach.Brake(0) : DismountDistance))
        {
            _brakePosition = position;
            return;
        }
        var motionHeading = double.NaN;
        var best = positionKnown ? position.DistanceTo(target) : double.MaxValue;
        var lastGainAt = clock.Elapsed;
        // 上一次"靠近"时的坐标：用来区分"撞墙"（位移小）和"飞偏"（位移大却没靠近）。
        var lastGainPosition = position;
        // 卡死救援的计时锚点（见 StuckGiveUpAfter）。
        var lastStuckRescue = TimeSpan.Zero;
        // 方向修正的长基线锚点（见 CorrectionBaselineGap）。
        var directionAnchor = position;
        var directionAnchorAt = clock.Elapsed;
        var climbs = 0;
        var lastCorrection = TimeSpan.Zero;
        var lastLocate = clock.Elapsed;
        var lastSpeedAt = TimeSpan.Zero;
        var speed = 0d;
        var stalledFixes = 0;
        var focusLosses = 0;
        // 推算用的锚点：最后一次可信坐标的时间，和最近一次有效的实际前进方向。
        var lastFixAt = clock.Elapsed;
        var flightDrift = new DistanceGuard();
        var flyingHeading = double.NaN;
        var lastFixDistance = best;
        // 精细靠近模式已取消（见下方"到位就落地"的注释）；保留字段只为兼容旧的续期分支判断。
        var crawling = false;
        // 精细靠近模式：进入最后一两百米就改成"短脉冲前进"，把速度压到 ~20px/s，
        // 让落点能压在十几米内（一直按住 W 时，一次定位+识别就要 0.5 秒以上，
        // 60px/s 的话决策周期内已经飞出去 30 多米，必然冲过头再走回来）。
        double? pendingError = null;
        var stallAnchor = position;
        var renewed = await FreshFrameAsync(session, token);
        var hold = await CurrentInput.BeginKeyHoldAsync(renewed, GameKey.Forward, token);
        context.Log("开始按住 W 连续飞行");

        async Task<bool> RecheckAsync(bool drifting)
        {
            hold.Dispose();
            // Reuse the mandatory map cooldown after a short flight leg. Movement has
            // already stopped. Only two independent local fixes can replace a map check.
            MapPosition? nearby = null;
            if (final && !drifting && lastFixDistance <= 145 && mapClosedAt is { } closed &&
                BossApproach.MapInterval(lastFixDistance, speed) - (context.Execution.Elapsed - closed) >= TimeSpan.FromMilliseconds(900))
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(260), token);
                var sample = await ReadApproachAsync(session, target, position, false, token, pairedOnly: true);
                if (sample is { HasPendingPosition: false, Position: { } point } && point.SameMap(position) &&
                    point.DistanceTo(position) <= 48 && point.DistanceTo(target) < lastFixDistance - 5)
                    nearby = point;
            }
            var fix = nearby ?? (await MapFixAsync(session, target, lastFixDistance, token, speed)).Position;
            var distance = fix.DistanceTo(target);
            var radius = final ? BossApproach.Brake(speed) : DismountDistance;
            context.Log(nearby is null ? $"大地图确认距离 {distance:F1}" : $"松键后小地图双帧确认距离 {distance:F1}");
            if (distance <= radius)
            {
                _brakePosition = fix;
                return true;
            }

            stalledFixes = distance < lastFixDistance - 5 ? 0 : stalledFixes + 1;
            if (drifting || stalledFixes >= BlindStallFixes)
            {
                if (!course.TryRecover())
                    throw new LostApproachException("本航段纠偏后再次偏离，停止飞行");
                context.Log("连续偏离，停步复核航向，本航段仅纠偏一次");
                fix = await VerifyCourseAsync(session, target, fix, token);
                distance = fix.DistanceTo(target);
                if (distance <= radius)
                {
                    _brakePosition = fix;
                    return true;
                }
                stalledFixes = 0;
            }
            else if (position.DistanceTo(fix) >= CorrectionNoiseFloor)
            {
                var error = CameraSteering.Difference(CameraSteering.Bearing(fix,target),
                    CameraSteering.Bearing(position,fix));
                if (Math.Abs(error) > CorrectionThreshold)
                    await TurnStoppedAsync(session, error, token);
            }
            position = lastGainPosition = directionAnchor = fix;
            best = lastFixDistance = distance;
            pendingError = null;
            flightDrift.Reset();
            flightDrift.Receding(distance);
            renewed = await FreshFrameAsync(session,token);
            CheckBar(renewed);
            hold = await CurrentInput.BeginKeyHoldAsync(renewed, GameKey.Forward, token);
            lastSpeedAt = lastGainAt = lastFixAt = directionAnchorAt = clock.Elapsed;
            return false;
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                // 飞太久也不放弃点位（先跑通：宁可慢也不要跳过），只是放开手脚按当前位置降落。
                if (clock.Elapsed > CruiseLimit)
                {
                    throw new LostApproachException("巡航超时，不在未知位置降落");
                }
                // ① 廉价续期：只读画面，不做识别。精细靠近时不用长按，所以跳过。
                if (!crawling)
                {
                    var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                    if (next is not null && next.Id > renewed.Id && renewed.SameViewport(next))
                    {
                    CheckBar(next);
                    try { await hold.RefreshAsync(next, token); renewed = next; }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
                        {
                            // 续不上就重建长按，保持"一直按住 W"。
                            try { hold.Dispose(); } catch (InvalidOperationException) { }
                            var fresh = (await session.WorldForInputAsync(next, token)).Frame;
                            hold = await CurrentInput.BeginKeyHoldAsync(fresh, GameKey.Forward, token);
                            renewed = fresh;
                        }
                    }
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
                }
                // ② 完整定位：远距离 1.2 秒一次；进入 250 以内加密到 350ms；
                // 精细靠近时定位一有结果就马上再看，保证每个脉冲都能及时刹车。
                var locateInterval = crawling ? TimeSpan.Zero : BossApproach.PollInterval(best);
                if (clock.Elapsed - lastLocate < locateInterval) continue;
                lastLocate = clock.Elapsed;
                var budget = FlightCourse.ReadBudget(lastFixDistance, speed, clock.Elapsed - lastFixAt);
                var now = await FlightCourse.ReadMovingAsync(budget, hold,
                    ct => TryLocateAsync(session, mapId, ct, allowFullFallback: lastFixDistance > 320,
                        timeoutSeconds: 2, fallbackSeconds: 1.5), token);
                if (now?.Position is not { } moved || now.HasPendingPosition)
                {
                    hold.Dispose();
                    context.Log($"飞行定位未确认，已松开 W，最近距离 {lastFixDistance:F1}，本次等待上限 {budget.TotalMilliseconds:F0}ms");
                    if (await RecheckAsync(false)) return;
                    continue;
                }
                CheckBar(now.Frame);
                var age = Stopwatch.GetElapsedTime(0) - now.Frame.SystemTimestamp;
                lastFixAt = clock.Elapsed - (age > TimeSpan.Zero ? age : TimeSpan.Zero);
                if (!moved.SameMap(target) || !double.IsFinite(moved.DistanceTo(target)))
                    throw new LostApproachException("巡航坐标异常");
                var travelled = position.DistanceTo(moved);
                var distance = moved.DistanceTo(target);
                var dt = Math.Max(.15, (clock.Elapsed - (lastSpeedAt == TimeSpan.Zero ? TimeSpan.Zero : lastSpeedAt)).TotalSeconds);
                if (travelled >= 1.2) speed = Math.Min(140, Math.Max(travelled / dt, speed * .7));
                lastFixDistance = distance;
                motionHeading = travelled >= MotionNoiseFloor ? CameraSteering.Bearing(position, moved) : double.NaN;
                if (!double.IsNaN(motionHeading)) flyingHeading = motionHeading;
                lastSpeedAt = clock.Elapsed;
                position = moved;
                var brake = final ? BossApproach.Brake(speed) : Math.Max(DismountDistance, speed * BrakeLeadSeconds);
                if (distance <= brake)
                {
                    _brakePosition = moved;
                    context.Log($"到点位附近了（剩 {distance:F1}，速度 {speed:F0}px/s，提前 {brake:F0} 收工）→ 落地走过去");
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    return;
                }
                // 冲过头兜底：最近进过 220 以内、现在反而更远 → 就地降落，别再往前飞。
                if (flightDrift.Receding(distance) || best < 220 && distance > best + 15)
                {
                    if (await RecheckAsync(true)) return;
                    continue;
                }
                if (distance < best - 1.5)
                {
                    stalledFixes = 0;
                    best = distance;
                    lastGainAt = clock.Elapsed;
                    lastGainPosition = position;
                    climbs = 0;
                    if (distance < 120) continue; // 接近时停止航向修正，准备降落
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 5 == 0)
                        context.Log($"飞行中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
                }
                if (!double.IsNaN(motionHeading) && clock.Elapsed - lastCorrection >= CorrectionMinGap
                    && clock.Elapsed - directionAnchorAt >= CorrectionBaselineGap
                    && directionAnchor.DistanceTo(position) >= CorrectionNoiseFloor)
                {
                    var measured = CameraSteering.Bearing(directionAnchor, position);
                    var error = CameraSteering.Difference(CameraSteering.Bearing(position, target), measured);
                    var consistent = pendingError is { } previous && Math.Sign(previous) == Math.Sign(error);
                    pendingError = error;
                    if (Math.Abs(error) > CorrectionThreshold && consistent)
                    {
                        lastCorrection = clock.Elapsed;
                        pendingError = null;
                        var dx = Math.Clamp((int)Math.Round(error / _gain * .55), -CorrectionMaxPixels, CorrectionMaxPixels);
                        context.Log($"飞行中修正方向：偏差 {error:F0}°，鼠标 {dx} 像素（{clock.Elapsed.TotalSeconds - directionAnchorAt.TotalSeconds:F1} 秒前进 {directionAnchor.DistanceTo(position):F0}）");
                        try { await RotateAsync(session, renewed, dx, token); }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
                        motionHeading = double.NaN;
                        directionAnchor = position;
                        directionAnchorAt = clock.Elapsed;
                    }
                }
                // 基线太久没刷新（一直没修/一直在靠近）就跟着走，别拿一个 10 秒前的坐标算方向。
                if (clock.Elapsed - directionAnchorAt >= CorrectionBaselineGap * 2)
                {
                    directionAnchor = position;
                    directionAnchorAt = clock.Elapsed;
                }
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    // 区分偏航与受阻。位移较大但未靠近应修正航向，位移很小时再尝试绕障。
                    var drift = lastGainPosition.DistanceTo(position);
                    if (drift >= WrongWayTravel)
                    {
                        var wrongWay = CameraSteering.Difference(CameraSteering.Bearing(position, target),
                            CameraSteering.Bearing(lastGainPosition, position));
                        context.Log($"最近 {drift:F0} 的位移却没靠近（剩 {distance:F0}），偏差 {wrongWay:F0}° → 不是撞墙，是飞偏了，转镜头");
                        var fixDx = Math.Clamp((int)Math.Round(wrongWay / _gain * .6), -CorrectionMaxPixels, CorrectionMaxPixels);
                        try { await RotateAsync(session, renewed, fixDx, token); }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
                        lastGainAt = clock.Elapsed;
                        lastGainPosition = position;
                        directionAnchor = position;
                        directionAnchorAt = clock.Elapsed;
                        climbs = 0;
                        continue;
                    }
                }
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    climbs++;
                    if (climbs == 1) stallAnchor = position;
                    context.Log($"连续 {StuckWindow.TotalSeconds:0} 秒没靠近（剩 {distance:F0}），按住 W + 按住空格爬升，同时快速左右摆头蹭（第 {climbs} 次）");
                    renewed = await WiggleAsync(hold, renewed, token);
                    var afterWiggle = await TryLocateAsync(session, mapId, token);
                    var progressed = afterWiggle?.Position is { } moved2 && moved2.DistanceTo(target) < distance - 3;
                    if (afterWiggle?.Position is { } stuckAt)
                    {
                        if (lastStuckRescue == TimeSpan.Zero) lastStuckRescue = clock.Elapsed;
                        else if (clock.Elapsed - lastStuckRescue >= StuckGiveUpAfter)
                        {
                            context.Log($"连续 {StuckGiveUpAfter.TotalSeconds:0} 秒都撞不过去（卡在距目标 {stuckAt.DistanceTo(target):F0} 米）→ 不磨了，就地降落走过去");
                            try { hold.Dispose(); } catch (InvalidOperationException) { }
                            return;
                        }
                    }
                    if (progressed) lastStuckRescue = clock.Elapsed;
                    if (!progressed && climbs >= 2)
                    {
                        try { hold.Dispose(); } catch (InvalidOperationException) { }
                        if (climbs >= 5 && position.DistanceTo(stallAnchor) < 5)
                        {
                            context.Log($"摆头 {climbs} 次坐标几乎没变（卡死），按 S 后退 5 秒 + 空格 3 秒，然后继续飞");
                            await PressForAsync(session, mapId, GameKey.Backward, RetreatHold, token);
                            await PressForAsync(session, mapId, GameKey.Jump, RetreatClimb, token);
                            climbs = 0;
                            stallAnchor = (await TryLocateAsync(session, mapId, token))?.Position ?? position;
                        }
                        else
                        {
                            // 撞山多半是高度不够：连着撞就一次爬高一点（3 秒 → 5 秒 → 8 秒）。
                            var climbFor = climbs >= 4 ? LongClimbHold : climbs == 3 ? MidClimbHold : ClimbHold;
                            context.Log($"摆头没进展，再抬升 {climbFor.TotalSeconds:0} 秒（第 {climbs} 次）");
                            await PressForAsync(session, mapId, GameKey.Jump, climbFor, token);
                        }
                        var settled = await TryLocateAsync(session, mapId, token);
                        FrameSnapshot again;
                        try { again = (await session.WorldForInputAsync(settled?.Frame ?? renewed, token)).Frame; }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or NavigationWaitTimeoutException)
                        {
                            // 抬升后拿不到可输入画面：下一轮循环会重新续期，别在这里把点位判死。
                            context.Log("抬升后没拿到可输入画面，继续飞：" + ex.Message);
                            continue;
                        }
                        hold = await CurrentInput.BeginKeyHoldAsync(again, GameKey.Forward, token);
                        renewed = again;
                    }
                    else if (progressed) climbs = 0;
                    else lastGainAt = clock.Elapsed;
                }
                }
                catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                    or NavigationWaitTimeoutException or NavigationException)
                {
                    focusLosses++;
                    // 只在第 1 次和每 5 次记一行，别把日志刷爆（云端抖一次就会连报几十行）。
                    if (focusLosses == 1 || focusLosses % 5 == 0)
                        context.Log($"飞行中输入被拒（画面抖动/失焦，第 {focusLosses} 次）：{ex.Message}");
                    if (focusLosses >= 60)
                    {
                        context.Log($"连续 {focusLosses} 次输入被拒：放弃本段飞行，交给后续流程");
                        return;
                    }
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    await WaitForegroundAsync("巡航", token);
                    try
                    {
                        var resume = await context.Frames.ReadForInputCheckAsync(
                            Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token);
                        if (resume is not null)
                        {
                            hold = await CurrentInput.BeginKeyHoldAsync(resume, GameKey.Forward, token);
                            renewed = resume;
                            lastGainAt = clock.Elapsed;
                            context.Log("已重新按住 W 继续飞");
                        }
                    }
                    catch (Exception again) when (again is InputUnavailableException or ObservationInvalidatedException)
                    {
                        context.Log("还没恢复到可输入状态，下一轮再试：" + again.Message);
                    }
                }
            }
        }
        finally
        {
            try { hold.Dispose(); } catch (InvalidOperationException) { }
        }
    }

    private async Task<FrameSnapshot> WiggleAsync(IContinuousKeyHold hold, FrameSnapshot renewed, CancellationToken token)
    {
        async Task RefreshAsync()
        {
            var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
            if (next is null || next.Id <= renewed.Id || next.SystemTimestamp <= renewed.SystemTimestamp ||
                !renewed.SameViewport(next) || !context.Execution.IsObservationCurrent(next))
                throw new ObservationInvalidatedException();
            CheckBar(next);
            await hold.RefreshAsync(next, token);
            renewed = next;
        }

        // 用同一长按切换到 W + 空格，避免长时间的空格点按占用串行输入通道。
        await RefreshAsync();
        await hold.SetFlightMotionAsync(renewed, FlightMotion.Climb, token);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < WiggleTaps; i++)
        {
            await RefreshAsync();
            if (timer.Elapsed + WiggleTap >= WiggleClimbHold) break;
            await hold.TapAsync(renewed, i % 2 == 0 ? GameKey.Left : GameKey.Right, token, WiggleTap);
            await context.Execution.DelayAsync(WiggleGap, token);
        }
        while (timer.Elapsed < WiggleClimbHold)
        {
            await RefreshAsync();
            var left = WiggleClimbHold - timer.Elapsed;
            if (left > TimeSpan.Zero) await context.Execution.DelayAsync(left < WiggleGap ? left : WiggleGap, token);
        }
        await RefreshAsync();
        await hold.SetFlightMotionAsync(renewed, FlightMotion.Forward, token);
        return renewed;
    }

    private MapPosition? _brakePosition;

    private async Task ApproachAboveTargetAsync(NavigationSession session,string mapId,MapPosition target,CancellationToken token)
    {
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(900),token);
        var from = await ConfirmAirPositionAsync(session, target, _brakePosition, token);
        var corrected=false;
        async Task<MapPosition> RecheckDriftAsync(MapPosition before,double distance)
        {
            if (corrected) throw new LostApproachException("已纠偏一次，停止重复转向");
            corrected=true;
            context.Input.ReleaseAll();
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(700),token);
            var anchor=await MapFixAsync(session,target,distance,token);
            var verified=anchor.Position;
            if(verified.DistanceTo(target)<=55) return verified;
            if(verified.DistanceTo(target)>145 || before.DistanceTo(verified)<5 ||
                before.DistanceTo(verified)>100)
                throw new LostApproachException("惯性位移不可信，禁止继续转向");
            var offset=CameraSteering.Difference(CameraSteering.Bearing(verified,target),
                CameraSteering.Bearing(before,verified));
            context.Log($"复核惯性位移，偏差 {offset:F1}°，只允许一次原地纠偏");
            if (Math.Abs(offset)>12) await TurnStoppedAsync(session,offset,token);
            return verified;
        }
        if (_brakePosition is { } stop && from.DistanceTo(target)>35 && stop.DistanceTo(from)>=6)
        {
            var coast = CameraSteering.Bearing(stop,from);
            var error = CameraSteering.Difference(CameraSteering.Bearing(from,target),coast);
            context.Log($"松键后距离 {stop.DistanceTo(target):F1} → {from.DistanceTo(target):F1}，方向偏差 {error:F0}°");
            if (from.DistanceTo(target) <= 55)
            {
                context.Input.ReleaseAll();
                context.Log("已进入降落范围，停稳后复核位置，避免继续前冲");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(700),token);
                from = (await MapFixAsync(session,target,from.DistanceTo(target),token)).Position;
                if (from.DistanceTo(target)<=55) return;
                if (from.DistanceTo(stop)<5) throw new LostApproachException("停稳后位移不足，无法复核航向");
                error = CameraSteering.Difference(CameraSteering.Bearing(from,target), CameraSteering.Bearing(stop,from));
            }
            if (Math.Abs(error)>90 || from.DistanceTo(target)>stop.DistanceTo(target)+5)
            {
                from=await RecheckDriftAsync(stop,from.DistanceTo(target));
                if (from.DistanceTo(target)<=55) return;
            }
            else if (Math.Abs(error)>15) await TurnStoppedAsync(session,error,token);
        }
        int gains=0;
        var recovery = new LandingStepRecovery();
        var retrying = false;
        var edgeProbe = false;
        TimeSpan? extraStarted = null;
        TimeSpan ExtraTime() => extraStarted is { } start ? context.Execution.Elapsed - start : TimeSpan.Zero;
        for (var step = 0; ; step++)
        {
            var distance = from.DistanceTo(target);
            if (!BossApproach.AllowStep(step, gains, distance, ExtraTime())) break;
            if (step == BossApproach.OriginalStepLimit)
            {
                extraStarted = context.Execution.Elapsed;
                context.Log($"降落前连续靠近，允许继续短步，最多 {BossApproach.AirStepLimit} 步");
            }
            if (distance <= 55) return;
            if (distance > 145) throw new LostApproachException("松键后位置异常，取消降落");
            await RequireStateAsync(session,token,MountState.Flying);
            var frame=await FreshFrameAsync(session,token);
            CheckBar(frame);
            // 没有小地图时保留上次已复核的起点，避免每步重复开图两次。
            if (!BossApproach.AllowStep(step, gains, distance, ExtraTime())) break;
            var duration=edgeProbe ? TimeSpan.FromMilliseconds(180) :
                retrying ? TimeSpan.FromMilliseconds(220) : BossApproach.AirStep(distance);
            if(!retrying && airMapOnly && gains>=2 && distance>=65 && !corrected)
                duration=TimeSpan.FromMilliseconds(Math.Min(400,duration.TotalMilliseconds+90));
            var interrupted = await InterruptedStepAsync(frame, GameKey.Forward, duration, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800),token);
            var to = retrying || interrupted
                ? (await MapFixAsync(session,target,distance,token)).Position
                : await ConfirmAirPositionAsync(session, target, from, token);
            var remaining = to.DistanceTo(target);
            context.Log($"降落前短步 {step+1}，距离 {distance:F1} → {remaining:F1}");
            if (retrying)
            {
                retrying = false;
                if (from.DistanceTo(to) > 48) throw new LostApproachException("补步后坐标跳变，取消降落");
                if (remaining <= 55) return;
                if (!interrupted && remaining is > 55 and <= 58 && remaining <= distance)
                {
                    context.Input.ReleaseAll();
                    var settled=await MapFixAsync(session,target,remaining,token);
                    var finalDistance=settled.Position.DistanceTo(target);
                    context.Log($"临界补步后停稳复核 {remaining:F1} → {finalDistance:F1}");
                    if (!frame.SameViewport(settled.World.Frame))
                        throw new LostApproachException("复核视口变化，取消降落");
                    if (finalDistance <= 55 && settled.Position.DistanceTo(to) <= 5) return;
                    if (BossApproach.StableLandingEdge(distance, remaining, finalDistance, settled.Position.DistanceTo(to)))
                    {
                        context.Log($"临界距离 {finalDistance:F1}，两次大地图定位稳定，落地后重新定位步行");
                        return;
                    }
                    if (!edgeProbe && settled.HasConfirmedHeading &&
                        BossApproach.AllowStep(step+1,gains,finalDistance,ExtraTime()) &&
                        recovery.TryEdgeStep(from,to,settled.Position,target,settled.FacingDegrees))
                    {
                        from=settled.Position;
                        edgeProbe=retrying=true;
                        continue;
                    }
                }
                if (edgeProbe || remaining >= distance - 1)
                    throw new LostApproachException("复核补步后仍未进入降落范围，停止前进");
            }
            if (remaining <= 55 && from.DistanceTo(to) <= 48) return;
            if (remaining >= distance - 1 || from.DistanceTo(to) > 48)
            {
                if (remaining>distance+3)
                {
                    from=await RecheckDriftAsync(from,remaining);
                    if(from.DistanceTo(target)<=55) return;
                    gains=0;
                    continue;
                }
                context.Input.ReleaseAll();
                if (remaining is >= 54 and <= 59 || gains >= 2 && remaining is > 59 and <= 66)
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(500),token);
                var verified = await MapFixAsync(session,target,remaining,token);
                var checkedDistance = verified.Position.DistanceTo(target);
                if (checkedDistance <= 55) return;
                if (interrupted || !frame.SameViewport(verified.World.Frame))
                    throw new LostApproachException("短步中断或复核视口发生变化，取消补步");
                if (!BossApproach.AllowStep(step + 1, gains, checkedDistance, ExtraTime()))
                    throw new LostApproachException("大地图复核仍未靠近，停止前进");
                if (step == 0 && !airMapOnly && !corrected && recovery.TryFirstStep(from, to, verified, target))
                {
                    context.Log($"降落首步接近边界，复核距离 {checkedDistance:F1}，朝向已确认，沿当前方向只补一步");
                }
                else if (recovery.TryDirection(from,to,verified.Position,target,gains) is double offset)
                {
                    context.Log($"降落边界停滞，停稳复核距离 {checkedDistance:F1}，航向偏差 {offset:F1}°，只补一步");
                    if (Math.Abs(offset)>12) await TurnStoppedAsync(session,offset,token);
                }
                else if (!corrected && (airMapOnly || step == 1) &&
                    recovery.TryVerifiedStep(from, to, verified, target, gains, airMapOnly) is double turn)
                {
                    context.Log($"降落短步复核距离 {checkedDistance:F1}，稳定箭头确认朝向，只补一步");
                    if (Math.Abs(turn) > 12) await TurnStoppedAsync(session, turn, token);
                }
                else if (!corrected && recovery.TryEdgeStep(from,to,verified.Position,target,
                    verified.HasConfirmedHeading ? verified.FacingDegrees : null))
                {
                    context.Log("降落边界双重朝向确认，试走 180ms 后重新开图");
                    edgeProbe = true;
                }
                else throw new LostApproachException("大地图复核仍未靠近，停止前进");
                from = verified.Position;
                retrying = true;
                continue;
            }
            recovery.RecordGain(from);
            gains++;
            var error=CameraSteering.Difference(CameraSteering.Bearing(to,target),CameraSteering.Bearing(from,to));
            if (Math.Abs(error)>12) await TurnStoppedAsync(session,error,token);
            from=to;
        }
        if (from.DistanceTo(target)>55) throw new LostApproachException("降落前仍未接近目标");
    }

    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        context.Input.ReleaseAll();
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        context.Log($"原地停 {HoverBeforeDismount.TotalSeconds:0.#} 秒，然后直接下坐骑");
        await context.Execution.DelayAsync(HoverBeforeDismount, token);
        var state=await RequireStateAsync(session,token,MountState.Flying,MountState.OnFoot,MountState.Mounted);
        if(state==MountState.Flying)
        {
            if(!await PressMountKeyAsync(session,token)) throw new NavigationException("无法执行降落");
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800),token);
        }
        var watch=Stopwatch.StartNew();
        var last=MountState.Unknown;
        while(watch.Elapsed<MountKeySettleWindow)
        {
            var next=await ReadStateAsync(session,token);
            if(Grounded(last,next))
            {
                _landedAtBoss=true;
                LandedAt=Stopwatch.GetElapsedTime(0);
                session.SetMount(next==MountState.Mounted,false);
                context.Log($"连续确认落地状态 {next}");
                return;
            }
            last=next;
            await context.Execution.DelayAsync(MountKeySettleStep,token);
        }
        throw new NavigationException("未确认落地，禁止继续走位或开战");
    }

    // ───────────── 小工具 ─────────────

    /// <summary>只取一帧新鲜画面（**不校验是不是大世界**）：开/关地图时世界画面本来就不在。</summary>
    private async Task<FrameSnapshot> RawFrameAsync(CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await context.Frames.ReadForInputCheckAsync(
                    Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token) is { } frame)
                return frame;
            if (attempt >= 6) throw new NavigationException("连续几次都拿不到新画面。");
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(300), token);
        }
    }
    /// <summary>看一眼屏幕正上方有没有 Boss 血条（有就等于"已经在点位上"）。</summary>
    private async Task<bool> BossBarShowingAsync(NavigationSession session, CancellationToken token)
    {
        try
        {
            var frame = await FreshFrameAsync(session, token);
            var visible = EnemyHealthBars.BossFrameOnly(frame);
            if (visible) _barSeen = true;
            return visible;
        }
        catch (Exception ex) when (ex is NavigationException or InputUnavailableException
            or ObservationInvalidatedException or NavigationWaitTimeoutException)
        {
            return false;
        }
    }

    private static readonly TimeSpan MenuCloseWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MenuEscapeCooldown = TimeSpan.FromSeconds(6);
    private TimeSpan _lastMenuEscapeAt = TimeSpan.FromSeconds(-120);

    private async Task<bool> TryLeaveMenuAsync(CancellationToken token)
    {
        try
        {
            // 刚按过 ESC 就别再按（云游戏有延迟，连着判到"还是菜单"就会 ESC 一开一关来回切）。
            if (Stopwatch.GetElapsedTime(0) - _lastMenuEscapeAt < MenuEscapeCooldown) return false;
            if (await context.Frames.ReadForInputCheckAsync(
                    Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(400), token) is not { } probe) return false;
            var page = (await recognizer.ObserveWorldPageAsync(probe, token)).Page;
            if (page is not NavigationPage.MainMenu) return false;
            context.Log("画面停在暂停菜单（ESC 菜单）→ 按一次 ESC 回到大世界");
            _lastMenuEscapeAt = Stopwatch.GetElapsedTime(0);
            await CurrentInput.PressKeyAsync(probe, GameKey.Escape, token);
            var deadline = Stopwatch.GetElapsedTime(0) + MenuCloseWindow;
            while (Stopwatch.GetElapsedTime(0) < deadline)
            {
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1000), token);
                if (await context.Frames.ReadForInputCheckAsync(
                        Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(600), token) is not { } after) continue;
                var now = (await recognizer.ObserveWorldPageAsync(after, token)).Page;
                if (now is not NavigationPage.MainMenu)
                {
                    context.Log($"暂停菜单已关掉（现在页面 {now}），继续飞");
                    return true;
                }
            }
            context.Log($"按了 ESC 之后暂停菜单还在，这一轮不再重复按（等 {MenuEscapeCooldown.TotalSeconds:0} 秒冷却）");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>取一帧"可以发按键"的新鲜画面（**不做坐标识别**，定位黑掉时也能用）。</summary>
    private async Task<FrameSnapshot> FreshFrameAsync(NavigationSession session, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await context.Frames.ReadForInputCheckAsync(
                        Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token) is { } fresh)
                    return (await session.WorldForInputAsync(fresh, token)).Frame;
            }
            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException or NavigationWaitTimeoutException)
            {
                context.Log($"取可输入画面失败（第 {attempt} 次）：{ex.Message}");
                // **误按出来的暂停菜单**会把后面所有"取帧/输入检查"都堵死（页面变成菜单，不是大世界）。
                // 只在出错时才去判页面，所以不会给正常路径加开销。
                if (await TryLeaveMenuAsync(token)) continue;
            }
            if (attempt >= 5) throw new NavigationException("连续 5 次都拿不到可输入的游戏画面。");
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        }
    }

    /// <summary>
    /// 按住某个键总共 <paramref name="duration"/>，但**拆成 ≤400ms 的短段**执行。
    /// 为什么不用一次长按：长按要求 800ms 内必须有"同一视口的新定位帧"续期，云游戏下经常续不上，
    /// 直接被判超时强制松键（日志「持续移动未收到新定位 / 必须由同一视口的新定位帧续期」），
    /// 于是角色一步都没走就抛错。每段 400ms 不需要续期，天然避开这个坑。
    /// </summary>
    private async Task PressForAsync(NavigationSession session, string mapId, GameKey key, TimeSpan duration, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            token.ThrowIfCancellationRequested();
            var slice = TimeSpan.FromMilliseconds(Math.Clamp((duration - clock.Elapsed).TotalMilliseconds, 120, 400));
            // **按键只需要"一帧新鲜画面"，和坐标识别无关。**
            // 以前这里先做一次飞行定位，定位一失败（小地图地形证据不足）按键就抛异常，
            // 整段飞行作废、点位重来——这才是"飞到一半不飞了"的真凶。
            FrameSnapshot frame;
            try
            {
                var fresh = await context.Frames.ReadForInputCheckAsync(
                        Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token)
                    ?? throw new InputUnavailableException("没拿到新画面");
                frame = (await session.WorldForInputAsync(fresh, token)).Frame;
            }
            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException or NavigationWaitTimeoutException)
            {
                context.Log($"按 {key} 前没拿到可输入画面（{ex.Message}），跳过这一小段");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(200), token);
                continue;
            }
            // WASD 一律走已验证的短步原语（自带新鲜帧校验与释放）；空格 / T 这类用短长按。
            if (key is GameKey.Forward or GameKey.Backward or GameKey.Left or GameKey.Right)
            {
                if (await InterruptedStepAsync(frame, key, slice, token))
                    throw new ObservationInvalidatedException(); // abandon all remaining slices, realign from a new fix
            }
            else
            {
                using var hold = await CurrentInput.BeginKeyHoldAsync(frame, key, token);
                await context.Execution.DelayAsync(slice, token);
            }
        }
    }

    // 连续转动按小段发送；余下的转量只适用于同一次、同视口的连续观察。
    internal async Task<bool> RotateAsync(NavigationSession session, FrameSnapshot basis, int dx, CancellationToken token,
        bool stopped = false)
    {
        if (dx == 0) return true;
        var generation = context.Execution.Generation;
        try
        {
            var frame = (await session.WorldForInputAsync(basis, token)).Frame;
            for (var sent = 0; sent != dx;)
            {
                token.ThrowIfCancellationRequested();
                if (sent != 0 && !NavigationSession.Fresh(frame, 350))
                {
                    // 巡航仍受连续前进限制。停步时旧帧仅供核对视口，后续转量必须使用新大世界帧。
                    if (!stopped && !NavigationSession.Fresh(frame)) return false;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(stopped ? 1500 : 200));
                    var next = (await session.WorldForInputAsync(frame, deadline.Token)).Frame;
                    if (next.Id <= frame.Id || next.SystemTimestamp <= frame.SystemTimestamp ||
                        (!stopped && !NavigationSession.Fresh(frame))) return false;
                    if (stopped) CheckBar(next);
                    frame = next;
                }
                if (generation != context.Execution.Generation || !basis.SameViewport(frame) ||
                    !context.Execution.IsObservationCurrent(frame) || !NavigationSession.Fresh(frame)) return false;
                var packet = Math.Clamp(dx - sent, -SmoothPacket, SmoothPacket);
                await CurrentInput.MovePointerRelativeAsync(frame, packet, 0, token);
                sent += packet;
                if (sent != dx) await context.Execution.DelayAsync(SmoothGap, token);
            }
            return true;
        }
        catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
            or NavigationWaitTimeoutException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            context.Log("转向未完成，等待重新测向：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 定位。安静模式（巡航中的采样）**不强制抓新帧**，直接用最新画面，
    /// 省掉一次抓帧 + 识别——这是降低游戏卡顿最直接的一环。
    /// </summary>
    private Task<NavigationObservation> LocateAsync(NavigationSession session, string mapId, CancellationToken token,
        bool quiet = false, double timeoutSeconds = 3) =>
        session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
            quiet ? "飞行中定位" : "飞行前定位", token, timeoutSeconds, 0, NavigationStability.Position,
            // observationOnly：飞行中定位只用来算距离/方向，不喂输入。飞行快、画面有动态模糊时
            // 小地图识别偶尔要 1 秒以上，按"输入级新鲜度"（600ms）卡会把有效结果全丢掉，
            // 表现就是飞着飞着突然「1.5 秒内未确认」，整个点位被跳过。
            minimapOnly: true, observationOnly: quiet, requestFreshFrame: !quiet);

    /// <summary>游戏窗口被别人抢前台时，等它回到前台（输入层只对前台窗口发按键）。</summary>
    private async Task WaitForegroundAsync(string where, CancellationToken token)
    {
        for (var i = 1; i <= 20; i++)
        {
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(700), token);
            try
            {
                if (await context.Frames.ReadForInputCheckAsync(
                        Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token) is not null)
                {
                    context.Log($"{where}：游戏窗口已回到前台（等了 {i * 0.7:0.0} 秒），继续");
                    return;
                }
            }
            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException)
            {
                // 还在失焦，继续等。
            }
        }
        context.Log($"{where}：等了 14 秒游戏还不在前台，继续尝试（不放弃这个点位）");
    }

    /// <summary>飞行中定位：读不到就返回 null（不抛异常），由调用方按"丢一次定位"处理。</summary>
    private async Task<NavigationObservation?> TryLocateAsync(NavigationSession session, string mapId, CancellationToken token,
        bool allowFullFallback = true, double timeoutSeconds = 3, double fallbackSeconds = 3)
    {
        try { return await LocateAsync(session, mapId, token, quiet: true, timeoutSeconds: timeoutSeconds); }
        // 过期画面与输入暂不可用均按本次未能定位处理。
        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
        {
            context.Log("定位时画面失效（当这一轮没读到位置）：" + ex.Message);
            return null;
        }
        catch (NavigationWaitTimeoutException ex)
        {
            ReportIssue?.Invoke("飞行中定位超时");
            context.Log("飞行中定位超时：" + ex.Message);
            if (!allowFullFallback) return null;
            // 小地图认不出地形（贴墙、跑出地形边缘、游戏卡顿掉帧）时，退回完整识别再试一次。
            try
            {
                return await session.WaitAsync(o => o.Page == NavigationPage.World && o.Position is not null,
                    "飞行中定位（完整识别）", token, fallbackSeconds, 0, NavigationStability.Position, observationOnly: true);
            }
            catch (NavigationWaitTimeoutException again)
            {
                context.Log("完整识别也没拿到坐标：" + again.Message);
                return null;
            }
        }
    }
}
