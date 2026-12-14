using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.BossFarm;

/// <summary>
/// 飞行坐骑走位，按用户给的时序：
/// <list type="number">
/// <item>短按 T → <b>2.5 秒</b> → 空格 → <b>0.4 秒</b> → 空格 → <b>长按空格 3 秒</b>（爬升）；</item>
/// <item><b>一定要先对准</b>：转视角 + 飞一小步，用**两次坐标差算出的真实前进方向**和目标方位比，
///       差多少转多少，反复直到偏差 ≤8°。**不以小地图箭头为准**——悬停时转镜头角色不转身，
///       箭头数值不变，用它当基准会永远收敛不了（这就是之前"怎么都对不准"的根因）；</item>
/// <item>对准后按住 W 前进，**每 6.5 秒补按一次 Shift**（离目标 30 以内不按）；
///       途中仍用实测位移方向做小幅修正；</item>
/// <item>连续 3 秒没靠近 → 长按空格 1 秒抬升，继续；</item>
/// <item>距目标 ≤10 → 松开 W → 短按 T 降落。</item>
/// </list>
/// </summary>
public sealed class BossFlyMover(TaskContext context, INavigationRecognizer recognizer, double takeOffSeconds = 6,
    PpOcrReader? ocr = null)
{
    /// <summary>骑乘/飞行状态：模板识别（<see cref="MountHud"/>）在飞行坐骑 HUD 上不可靠，改用提示文字兜底。</summary>
    private enum MountState { Unknown, OnFoot, Mounted, Flying }
    /// <summary>离目标多近算「已经在点位上」（对准阶段用）。</summary>
    public const double ArrivalRadius = 10;
    /// <summary>
    /// 离目标这个距离就收工落地：**松 W → 按 S 刹住 → 降高度 → 下坐骑 → 走路补最后一段**。
    /// 60 米（实测：贴着点位悬停反而容易冲过头再来回纠，落地走路每次都稳）。
    /// </summary>
    public const double DismountDistance = 60;
    /// <summary>进入精细靠近的距离（从这开始改短脉冲，速度压到 ~20px/s）。</summary>
    /// <summary>精细靠近时，剩这么点就直接落地走路。</summary>
    /// <summary>精细靠近时被推远这么多就退回连续飞行。</summary>
    /// <summary>精细靠近的单次前进脉冲时长（现在按距离算，300~700ms）。</summary>
    /// <summary>精细靠近最多打多少个脉冲，超过就就地落地交给走路。</summary>
    /// <summary>精细靠近冲过头时，按 S 倒退一次的时长。</summary>
    /// <summary>精细靠近掉头时允许的最大鼠标位移（≈190°）。</summary>
    /// <summary>
    /// 预测刹车余量（秒）：松手时还没真正停下，惯性 + 定位延迟会再往前滑一段。
    /// 实测：0.45 秒 × 速度在低速时刚好，但加速飞时（70~80px/s）会冲过头（音霸蛙就是这么飞过点位的）；
    /// 1.2 秒又太保守（提前 69 松手，落点还差 68）。取 0.5 秒并保证至少 DismountDistance。
    /// </summary>
    private const double BrakeLeadSeconds = 1.6;
    /// <summary>右侧操作提示文字区域（含「提升高度/退出骑乘」与「唤回奇波」两套），用来判断骑乘状态。</summary>
    private static readonly PixelRegion HintRegion = new(1640, 550, 280, 330);
    /// <summary>离目标多近不再按 Shift（40 米内不再加速，避免冲过头）。</summary>
    public const double BoostStopDistance = 40;
    /// <summary>对准容差（度）。</summary>
    private const double AlignTolerance = 12;
    /// <summary>鼠标灵敏度（度/像素）：实测约 480 像素 ≈ 44°，对准循环会自己纠正。</summary>
    private double _gain = .09;
    /// <summary>两次定位之间的位移小于它就当"没在动"，不拿这点位移算方向。</summary>
    private const double MotionNoiseFloor = 10;
    /// <summary>飞行中单次转向的最大鼠标位移（像素）；原来 120 像素只有 11°，偏差 90° 时永远修不回来。</summary>
    private const int CorrectionMaxPixels = 400;

    private static readonly TimeSpan MountSettle = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SpaceGap = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ClimbAfterTakeOff = TimeSpan.FromSeconds(6); // 默认值，实际用 takeOffSeconds
    /// <summary>找方向用的探测步：短按，快。</summary>
    private static readonly TimeSpan ProbeStep = TimeSpan.FromMilliseconds(700);
    /// <summary>短按探测位移太小、测不准时的兜底探测时长。</summary>
    private static readonly TimeSpan ProbeStepLong = TimeSpan.FromMilliseconds(1200);
    /// <summary>巡航时每段前进时长：700ms（仍低于长按 800ms 上限，但比 400ms 少 40% 的抓帧/识别次数）。</summary>
    private static readonly TimeSpan ForwardSegment = TimeSpan.FromMilliseconds(780);
    private static readonly TimeSpan BoostInterval = TimeSpan.FromSeconds(6.5);
    /// <summary>刚重新按住 W 之后多久内不许按 Shift（镜头会被冲歪）。</summary>
    private static readonly TimeSpan BoostAfterRestart = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BoostHold = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan ClimbHold = TimeSpan.FromSeconds(3);
    /// <summary>连着撞山时逐级加长的抬升时长。</summary>
    private static readonly TimeSpan MidClimbHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongClimbHold = TimeSpan.FromSeconds(8);
    /// <summary>连抬 3 次没进展时的后退时长（按住 S）。</summary>
    private static readonly TimeSpan RetreatHold = TimeSpan.FromSeconds(5);
    /// <summary>下坐骑前原地悬停的时长（按用户要求：不降高度，停 1 秒直接下）。</summary>
    private static readonly TimeSpan HoverBeforeDismount = TimeSpan.FromMilliseconds(1000);
    /// <summary>定位黑掉时，按推算距离落地的放宽倍数（推算有误差，宁可早落靠走路补）。</summary>
    private const double BlindLandFactor = 1.5;
    /// <summary>连续认不出地形超过这个秒数就落地（后面靠走路），绝不盲飞更久。</summary>
    private const double BlindMaxSeconds = 10;
    /// <summary>用大地图定位的冷却时间（开图/关图各一次，约 6~8 秒，别反复开）。</summary>
    private static readonly TimeSpan MapFixCooldown = TimeSpan.FromSeconds(5);
    /// <summary>降落时按 T 的时长：**0.1 秒**。长按会开骑乘轮盘（下不来），太短游戏又读不到。</summary>
    /// <summary>
    /// 按 T 的按住时长。**100 毫秒在云游戏里也会送不到**（21:04 蓝晶刺：第 1 次 T 只有 106 毫秒，
    /// 键确实发出去了但游戏没反应，白等 15 秒落地窗口，第 2 次才生效）→ 加到 150 毫秒。
    /// 上限不能过 200：长按 T（约 300 毫秒）会打开骑乘轮盘，人反而下不来。
    /// </summary>
    private static readonly TimeSpan MountPressHold = TimeSpan.FromMilliseconds(150);
    /// <summary>降落时按 S 抵消前进的时长。</summary>
    private static readonly TimeSpan ReverseTap = TimeSpan.FromMilliseconds(500);
    /// <summary>后退后再爬升的时长。</summary>
    private static readonly TimeSpan RetreatClimb = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromSeconds(3);
    /// <summary>
    /// **撞不过去就别再撞**：连续这么久没有"靠近 3 米以上"的进展（摆头/抬升都试过了），
    /// 就松手落地，剩下的走路补（用户在 20:19 火岩卫上实测：磨了一分多钟还蹭到地图外）。
    /// </summary>
    private static readonly TimeSpan StuckGiveUpAfter = TimeSpan.FromSeconds(35);
    /// <summary>卡住时左右摆头：每次 A/D 按住时长、两次之间的间隔、一共几下。</summary>
    private static readonly TimeSpan WiggleTap = TimeSpan.FromMilliseconds(130);
    private static readonly TimeSpan WiggleGap = TimeSpan.FromMilliseconds(60);
    private const int WiggleTaps = 6;
    /// <summary>摆头期间一直按住空格的时长（覆盖一整轮摆头）。</summary>
    private static readonly TimeSpan WiggleClimbHold = TimeSpan.FromMilliseconds(2000);
    /// <summary>对准最多试多少次（到上限不放弃点位，只按当前朝向起飞，巡航里继续修）。</summary>
    private const int AlignMaxAttempts = 24;
    /// <summary>
    /// **单段飞行**（一次巡航：起飞点→中转点，或中转点→Boss）的时长上限：到了就地降落按当前位置处理，
    /// **不放弃点位**。正常一段只要 10~60 秒，所以这只是"绝不允许无限悬空飞"的兜底。
    /// 用户 12-14：12 分钟太长（出问题时会白看它转 12 分钟），改成 **4 分钟**。
    /// </summary>
    private static readonly TimeSpan CruiseLimit = TimeSpan.FromMinutes(4);
    /// <summary>降落之后走最后一段：目标半径、单步探测时长、总时限、最多几轮。</summary>
    public const double FinalRadius = 12;
    private static readonly TimeSpan FootProbe = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan FootJump = TimeSpan.FromMilliseconds(300);
    /// <summary>最后一段认不出位置时，朝当前朝向盲走的单步时长与最多步数。</summary>
    private static readonly TimeSpan BlindWalkStep = TimeSpan.FromMilliseconds(600);
    /// <summary>
    /// 盲走 3 步之后**停下来看多久**（用户 12-14 的循环：盲走 3 步 → 等 5 秒 → 还没进战斗就
    /// 开大地图校准 → 再盲走 3 步）。这 5 秒里只要屏幕上出现 Boss 血条就算到点位。
    /// </summary>
    private static readonly TimeSpan FootHoldAfterFix = TimeSpan.FromSeconds(5);
    private const int MaxBlindWalkSteps = 10;
    /// <summary>
    /// **击杀之后走回中心时**，读不到坐标最多盲走几次就放弃（用户 12-14：连续 3 次读不到坐标就重新飞这个点位）。
    /// 以前用同一个 10 步上限：读不到位置时它就一直朝前盲走，人反而离 Boss 点位越来越远。
    /// </summary>
    private const int KillBackBlindLimit = 3;
    /// <summary>离目标这么近就不允许再起飞重找落点（否则会绕着点位飞走）。</summary>
    private const double NoRemountRadius = 40;
    /// <summary>大地图确认的真实距离小于它就落地（用户定 30 米，避免落在水面/死角）。</summary>
    private const double MapLandRadius = 25;
    /// <summary>
    /// **小地图一直认不出地形时**的落地半径（大地图真实坐标）：放宽到 80 米。
    /// 理由：那种地面上每轮循环只飞得动 0.8 秒（W 会被自动松开），死等 25 米的结果是在 Boss 上空来回打转、
    /// 永远不落地（19:38 菇噜噜实测 36~61 米晃了 1 分多钟）。落到 80 米内再走过去，比在上面转圈强。
    /// </summary>
    private const double BlindLandRadius = 80;
    /// <summary>
    /// 小地图一直读不到位置时：**连续几次开大地图都没有靠近 10 米以上**，就判定"在上面兜圈"，
    /// 立刻按当前真实坐标落地走过去（前提是离目标 ≤ <see cref="BlindWalkRadius"/>，走路还得及）。
    /// 19:52 菇噜噜实测：位置全程读不到，靠大地图每 5 秒一次读数，距离在 147→199→185→178 打转。
    /// </summary>
    private const int BlindStallFixes = 2;
    /// <summary>盲飞"不再兜圈、落地走过去"能接受的最大剩余距离（走路速度约 5 米/秒，且走路有 120 秒时限）。</summary>
    private const double BlindWalkRadius = 400;
    /// <summary>最后一段离目标超过这个距离时，走不动才跳一下（近处平坦不跳）。</summary>
    private const double JumpWalkRadius = 30;
    /// <summary>
    /// 最后一段走路的时限。**跟着 <see cref="MaxBlockDetours"/> 一起放宽**（用户 12-14：
    /// "容错能不能高一点"）：10 次绕路每次约 3~4 秒，加上正常走路，给到 2 分钟。
    /// 反正超时也只是"没走到战位"→ 上层重新传送这个点位，不会乱跑。
    /// </summary>
    private static readonly TimeSpan FinalApproachLimit = TimeSpan.FromSeconds(135);
    private const int FinalApproachRounds = 60;   // 定位/开图失败时每轮要 3~6 秒，24 轮会被吃光（23:18 阿玛尔蒂亚）
    private const int SmoothPacket = 80;
    private static readonly TimeSpan SmoothGap = TimeSpan.FromMilliseconds(25);
    /// <summary>
    /// 巡航中"用实测位移方向纠正镜头"的三个门槛（用户 12-14：明明对准了还在修）：
    /// 位移太小（&lt;60px）时算出来的方向全是噪声，直接不修；偏差 &gt;25° 才算真偏；
    /// 两次修正至少间隔 3 秒（原来是 1 秒，噪声一起就来回甩）。
    /// </summary>
    /// <summary>
    /// 方向修正的门槛（用户 12-14 调参：10px→60px 那一步太大，60px 直接让修正不触发）。
    /// 现在噪声靠"长基线"压（两个坐标至少隔 <see cref="CorrectionBaselineGap"/>），
    /// 所以门槛只要 30px 就够，阈值 18°，两次修正至少隔 2 秒。
    /// </summary>
    private const double CorrectionNoiseFloor = 30;
    private const double CorrectionThreshold = 18;
    private static readonly TimeSpan CorrectionMinGap = TimeSpan.FromSeconds(2);
    /// <summary>方向修正用的"长基线"：至少隔这么久、位移 ≥ 30px 才拿两个坐标算方向（噪声远小于单帧）。</summary>
    private static readonly TimeSpan CorrectionBaselineGap = TimeSpan.FromMilliseconds(1200);
    /// <summary>连续这么久没有靠近、但位移又很大 → 不是撞墙而是**飞偏/飞过头**（要转镜头，不是摆头爬升）。</summary>
    private const double WrongWayTravel = 40;
    /// <summary>走位阶段"两次大地图校准之间走的方向"偏多少度才转镜头（走路方向是真实坐标算的，噪声小）。</summary>
    private const double FinalWalkCorrectionThreshold = 20;

    /// <summary>
    /// **两次按 T 之间至少隔这么久**（用户要求："可以慢一些，但是别犯错"，并提议给 T 加最小间隔）。
    /// 云游戏里 T 的判定、OCR 的骑乘状态都可能延迟/读错，连着按就会变成"招出来→下去→再招出来"，
    /// 用户看到的就是"落地之后反复骑坐骑"。宁可多等几秒，也不许连着按。
    /// </summary>
    private static readonly TimeSpan MountKeyCooldown = TimeSpan.FromSeconds(6);
    /// <summary>一个点位走位里最多按几次 T（正常：上坐骑 1 次 + 降落 2 次）。超了就一次都不再按。</summary>
    /// <summary>
    /// 最后一段连续被挡时最多绕几次路（只绕路，**绝不重新起飞**）。
    /// 用户 12-14：4 次太少，"一次被挡检测才几秒，你多设计几次不行吗" → 10 次。
    /// </summary>
    private const int MaxBlockDetours = 15;
    /// <summary>
    /// 离 Boss 多远算"已经进了 Boss 场景"：**这个圈里只允许 WASD 走路，不许跳跃、不许骑乘**。
    /// （按用户 12-14 的规则：Boss 附近 25 米内乱按空格/T 就是"乱飞"的唯一来源。）
    /// </summary>
    public const double BossZoneRadius = 25;
    /// <summary>
    /// 离起飞点（传送落点）多远算"还在起点附近"：**这个圈里按空格不设限**，
    /// 保证"掉进水里/踩空"时一定能重新起飞（起飞点附近起飞本来就是正常动作）。
    /// </summary>
    public const double StartZoneRadius = 25;
    /// <summary>最后一段结束时离目标还超过这个距离，就认为"被挡住了、没走到战位" → 上层重新传送这个点位。</summary>
    public const double BlockedWalkRadius = 30;

    private readonly MountHud _hud = new();

    /// <summary>这一趟走位里**有没有看到过 Boss 血条**（看到了就是"已经到点位"的硬证据）。</summary>
    private bool _barSeen;

    /// <summary>**已经在 Boss 点位落过地**（用户铁律：落地之后不再骑坐骑 → 再也不按 T）。</summary>
    private bool _landedAtBoss;

    /// <summary>
    /// **落地的时刻**（和 <c>BossFarmTask.Now</c> 同一时钟）。上层拿它做"落地后 30 秒内不判失败"的把关。
    /// 必须在这里记而不是等整趟走位返回：异常常常发生在走位**内部**（最后一段转镜头），
    /// 那时上层那行赋值根本没执行，30 秒保护就完全失效（21:40 铁鬓霸主就是这样被重传的）。
    /// </summary>
    public TimeSpan? LandedAt { get; private set; }

    /// <summary>这一趟起飞时的位置（用来判断"还在起点附近"）。</summary>
    private MapPosition? _routeStart;

    /// <summary>
    /// 按完 T 之后**最多等这么久**再看状态：飞行中按 T 是先俯冲落地，落地后人还可能自己就下来了。
    /// 以前只等 1.6 秒就读一次，读到"还在 Flying"就又按 T → 对着已经站在地上的人又招出坐骑
    /// （19:30 音霸蛙"下来之后又骑了一次"）。
    /// 用户 12-14：**飞行坐骑速度快的话（800+）落地要 6 秒甚至 10 秒**，所以窗口给到 15 秒；
    /// 而且**"还在 Flying"绝不提前结束等待**，只有"I'm on foot / 落在地上了"才提前收工。
    /// </summary>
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
        var session = new NavigationSession(context, recognizer);
        // 刚确认传送后游戏还在读条，这时候要坐标经常只能读到"Unknown"（加载画面）→ 直接判失败。
        // 这里给最多 6 次、每次间隔 1.5 秒的重试，等大世界真的出来。
        NavigationObservation? world = null;
        for (var attempt = 1; ; attempt++)
        {
            try { world = await session.PrepareRouteAsync(token, mapId); break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= 6) throw;
                context.Log($"传送后大世界还没就绪（第 {attempt} 次）：{ex.Message}；1.5 秒后重试");
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1500), token);
            }
        }
        if (world.Position is not { } start) throw new NavigationException("没能读出当前位置，无法开始飞行。");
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
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            if (targets.Count > 1)
                context.Log(index == targets.Count - 1
                    ? "飞向最后一段：Boss 所在位置"
                    : $"飞向第 {index + 1}/{targets.Count} 站中转点 ({target.X:0}, {target.Y:0})");
            // 对准/巡航阶段同样：画面短暂失效就地重试，不把整段作废。
            for (var leg = 1; ; leg++)
            {
                try
                {
                    await AlignByMotionAsync(session, mapId, target, token);
                    // 对准阶段已经看到血条 = 已经在点位上 → 不用再巡航，直接去降落。
                    if (_barSeen)
                    {
                        context.Log("已经看到 Boss 血条，跳过巡航，直接降落");
                        break;
                    }
                    await CruiseAsync(session, mapId, target, token);
                    break;
                }
                catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException
                    or NavigationWaitTimeoutException && leg < 8)
                {
                    context.Log($"飞行中画面失效（第 {leg} 次）：{ex.Message}；等 2 秒后从当前位置重新对准");
                    await context.Execution.DelayAsync(TimeSpan.FromSeconds(2), token);
                }
            }
        }
        await DismountAsync(session, mapId, token);
        // 飞行落点总会差 20~40 单位，而 Boss 血条要贴近才出现（实测落在 27~35 时屏幕上看不到血条，
        // 手动往前挪十几米就出来了）。所以最后几十米用走的补上。
        var walkBlocked = await FinalApproachAsync(session, mapId, targets[^1], token);
        return new FlyOutcome(_barSeen, walkBlocked);
    }

    /// <summary>
    /// 降落之后走最后一段：短按 W 探测方向 → 修正镜头 → 走到 <see cref="FinalRadius"/> 以内。
    /// 返回值：**没走到战位就被挡住了**（上层据此"重新传送这个点位再来一次"，见 <see cref="BlockedWalkRadius"/>）。
    /// </summary>
    /// <summary>
    /// **步行回到 Boss 点位中心**（用户 12-14 要求）：击杀之后不再开坐骑、不再起飞乱跑，
    /// 就靠走路 + 大地图校准走回中心；离中心 <paramref name="radius"/> 米就原地站住不再移动。
    /// 中途会开大地图读真实坐标（<see cref="LocateViaMapAsync"/> 自己会关图）。
    /// </summary>
    public async Task<bool> WalkBackToCentreAsync(string mapId, MapPosition target, double radius, CancellationToken token,
        int blindWalkLimit = KillBackBlindLimit)
    {
        var session = new NavigationSession(context, recognizer);
        return await FinalApproachAsync(session, mapId, target, token, radius, blindWalkLimit);
    }

    private async Task<bool> FinalApproachAsync(NavigationSession session, string mapId, MapPosition target,
        CancellationToken token, double stopRadius = FinalRadius, int blindWalkLimit = MaxBlindWalkSteps)
    {
        // **落地保险**：万一刚才那次降落被误判（"已不在骑乘状态"其实人还悬在天上），
        // 走路这一段永远走不到 Boss 身边、也永远看不到血条。所以走路前再读一次骑乘状态，
        // 还在骑着就再降一次（只有一次机会，不来回折腾）。
        try
        {
            var mountNow = await MountStateAsync(await FreshFrameAsync(session, token), token);
            // **只在"还在飞"的情况下才再降一次**（用户铁律：Boss 点位落地后不再骑坐骑）。
            // 读到 Mounted 说明人已经在地面上，这里绝不再去按 T（按了就是把坐骑又招出来）。
            if (mountNow is MountState.Flying)
            {
                context.Log($"准备走最后一段时发现还在天上飞（{mountNow}）→ 再降一次");
                await DismountAsync(session, mapId, token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Log("走路前复核骑乘状态失败（忽略）：" + ex.Message);
        }
        var clock = Stopwatch.StartNew();
        var blocked = 0;
        var detours = 0;
        var walkBlindRounds = 0;
        var lastMapFix = TimeSpan.FromSeconds(-120);
        var stepsAfterFix = 0;
        // 走位阶段上一次大地图校准得到的真实坐标（用来算"这 3 步走的方向对不对"）。
        MapPosition? lastCalibration = null;
        for (var round = 1; round <= FinalApproachRounds; round++)
        {
            token.ThrowIfCancellationRequested();
            // **先看 Boss 血条**：屏幕上出现正上方那条 Boss 血条，就说明人已经在点位上，
            // 比认位置更直接（实测血条都出来了，日志还在死磕"读不到位置"）。
            if (await BossBarShowingAsync(session, token))
            {
                context.Log("屏幕上已经出现 Boss 血条 → 到点位了");
                return false;
            }
            // **走路途中每 5 轮复查一次骑乘状态**：万一刚才那次"降落完成"是 OCR 读错（把"退出骑乘"读成
            // "退出跨乘"之类），人其实还在天上，那整段走路都是白做——用户看到的是"在 Boss 头顶原地摇摆、不下坐骑"。
            if (round % 5 == 0)
            {
                try
                {
                    if (await MountStateAsync(await FreshFrameAsync(session, token), token) is MountState.Flying)
                    {
                        context.Log("走路途中发现人还在天上飞 → 再降一次");
                        await DismountAsync(session, mapId, token);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    context.Log("走路途中复查骑乘状态失败（忽略）：" + ex.Message);
                }
            }
            // 刚用地图拿到过位置：先照着那个方向连走几步，别每一步都去开地图（开一次要 12 秒）。
            if (stepsAfterFix > 0)
            {
                stepsAfterFix--;
                await PressForAsync(session, mapId, GameKey.Forward, BlindWalkStep, token);
                if (stepsAfterFix == 0)
                {
                    // **盲走 3 步之后停 5 秒看看到没到**（用户 12-14 定的循环：
                    // 盲走 3 步 → 等 5 秒 → 还没进战斗就开大地图校准 → 再盲走 3 步，如此循环）。
                    // 走太远/走偏的风险都靠这个"停一下 + 强制校准"压住。
                    context.Log($"盲走 3 步走完，停 {FootHoldAfterFix.TotalSeconds:0} 秒看有没有进战斗");
                    if (await WaitForBossBarAsync(session, token, FootHoldAfterFix))
                    {
                        context.Log("屏幕上已经出现 Boss 血条 → 到点位了");
                        return false;
                    }
                    lastMapFix = clock.Elapsed;
                    if (await LocateViaMapAsync(session, token) is { } calibrated)
                    {
                        var calibratedDistance = calibrated.DistanceTo(target);
                        context.Log($"盲走 3 步后的校准：({calibrated.X:0}, {calibrated.Y:0})，距目标 {calibratedDistance:F0}");
                        // **校准之后必须按"两次校准之间的真实位移"修镜头方向**：这 3 步到底走的是不是朝目标，
                        // 只有比较两次真实坐标才知道。以前只比距离、不修方向，于是镜头偏 90° 就一路"保持错误方向"
                        // 盲走下去（20:36 菇噜噜：72 → 75 → 88 → 105，一直朝错的方向走）。
                        if (lastCalibration is { } previousCalibration)
                        {
                            var walked = previousCalibration.DistanceTo(calibrated);
                            if (walked >= 6)
                            {
                                var walkedBearing = CameraSteering.Bearing(previousCalibration, calibrated);
                                var wantedBearing = CameraSteering.Bearing(calibrated, target);
                                var walkError = CameraSteering.Difference(wantedBearing, walkedBearing);
                                if (Math.Abs(walkError) > FinalWalkCorrectionThreshold)
                                {
                                    var turn = Math.Clamp((int)Math.Round(walkError / _gain * .6),
                                        -CorrectionMaxPixels, CorrectionMaxPixels);
                                    context.Log($"走位方向偏了 {walkError:F0}°（这 3 步走了 {walked:F0}，方向 {walkedBearing:F0}°，"
                                        + $"到目标 {wantedBearing:F0}°）→ 转镜头 {turn} 像素");
                                    try { await RotateAsync(session, await FreshFrameAsync(session, token), turn, token); }
                                    catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
                                }
                            }
                        }
                        lastCalibration = calibrated;
                        if (calibratedDistance <= stopRadius)
                        {
                            context.Log("校准后确认已到战位");
                            return false;
                        }
                        stepsAfterFix = 3;
                    }
                }
                continue;
            }
            var now = await TryLocateAsync(session, mapId, token);
            if (now?.Position is not { } here)
            {
                walkBlindRounds++;
                // 走路阶段认不出位置也一样：**开大地图读一次自己的位置**（冷却 12 秒）。
                if (clock.Elapsed - lastMapFix >= MapFixCooldown)
                {
                    lastMapFix = clock.Elapsed;
                    if (await LocateViaMapAsync(session, token) is { } walkFix)
                    {
                        context.Log($"走位阶段地图读到位置 ({walkFix.X:0}, {walkFix.Y:0})，距目标 {walkFix.DistanceTo(target):F0}");
                        // **拿到真实坐标后只盲走 3 步**（以前是 10 步 = 6 秒不看方向 ≈ 30 米）：
                        // 20:17 火岩卫的镜头刚被"地块位移修正"甩到反方向，接着盲走 10 步就 79→113 米（走反）。
                        // 3 步大约 10~15 米，之后必须重新探测方向/转镜头，走错也丢不了多远。
                        stepsAfterFix = 3;
                        // 这次校准也记进"上一次校准"锚点：下一轮校准才能拿两次真实坐标的位移算方向
                        // （不记的话这条路径走完 3 步后又变成"只看距离不看方向"的盲走）。
                        lastCalibration = walkFix;
                        continue;
                    }
                }
                // **开图失败之后先看一眼血条**：23:18 阿玛尔蒂亚就是"地图打不开"的诊断里明明写着
                // "此刻 Boss 血条：有"，但代码照样继续盲走，最后把 24 轮预算耗光、被判"走不到战位"重传。
                if (await BossBarShowingAsync(session, token))
                {
                    context.Log("屏幕上已经出现 Boss 血条 → 到点位了");
                    return false;
                }
                context.Log($"最后一段第 {walkBlindRounds} 次认不出位置：朝目标方向盲走一小步");
                await PressForAsync(session, mapId, GameKey.Forward, BlindWalkStep, token);
                if (walkBlindRounds >= blindWalkLimit)
                {
                    context.Log($"盲走 {walkBlindRounds} 步仍认不出位置，先按当前站位处理");
                    return true;
                }
                continue;
            }
            walkBlindRounds = 0;
            var distance = here.DistanceTo(target);
            if (distance <= stopRadius)
            {
                context.Log($"已走到战位（剩 {distance:F0}）");
                return distance > BlockedWalkRadius;
            }
            if (clock.Elapsed > FinalApproachLimit)
            {
                context.Log($"走最后一段超时（{FinalApproachLimit.TotalSeconds:0} 秒，仍剩 {distance:F0}），先用当前站位");
                return true;
            }
            await PressForAsync(session, mapId, GameKey.Forward, FootProbe, token);
            var after = await TryLocateAsync(session, mapId, token);
            if (after?.Position is not { } moved) continue;
            var travelled = here.DistanceTo(moved);
            if (travelled < 3)
            {
                // 落到树上/卡在石头边：**不能就停在这里认输**。先跳一下（矮坎、树杈都能跳过），
                // 再左右换个方向重试；实在不行就重新骑上飞一段再落。
                blocked++;
                context.Log($"最后一段走不动（剩 {distance:F0}，第 {blocked} 次）：换方向重试");
                // 跳一下只在"允许跳"时做（分区规则见 JumpAllowedAsync）：**Boss 25 米内一律不跳**，
                // 起点 25 米内一律可跳（保证踩空/落水后一定能起飞），中间地带要 OCR 确认站在地上
                // （招出了飞行坐骑时按空格等于起飞——19:07 音霸蛙就是这样又飞起来的）。
                if (distance > JumpWalkRadius && await JumpAllowedAsync(session, here, target, token))
                    await PressForAsync(session, mapId, GameKey.Jump, FootJump, token);
                var turn = (blocked % 2 == 0 ? 1 : -1) * (int)Math.Round(50 / _gain);
                try { await RotateAsync(session, after.Frame, Math.Clamp(turn, -CorrectionMaxPixels, CorrectionMaxPixels), token); }
                catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
                if (blocked >= 3)
                {
                    blocked = 0;
                    // **远端连续被挡也不再重新起飞**：以前这里会重新骑上飞一小段换个落点，实测一骑上去
                    // 就再也落不利索（音霸蛙整段又飞起来了），而且"起飞爬升秒数"是按从传送点起飞定的，
                    // 不是给中途换落点用的。用户要求"可以慢一些，但别犯错" → 这里只绕路继续走。
                    // **也不再有"40 米内被挡 3 次就收工"这条早退**：那是给旧版"被挡就重新起飞"兜底的，
                    // 现在不会重飞，早退只会把 10 次绕路机会浪费掉（20:07 火岩卫在 29 米被挡 3 次就收工 →
                    // 触发整点重传，白白多飞 1200 米）。
                    detours++;
                    if (detours > MaxBlockDetours)
                    {
                        context.Log($"最后一段绕路 {MaxBlockDetours} 次还是走不动（剩 {distance:F0}），按当前站位收工，不再重飞");
                        return true;
                    }
                    context.Log($"最后一段连续被挡（剩 {distance:F0}）：不重飞，绕第 {detours}/{MaxBlockDetours} 次继续走");
                }
                continue;
            }
            var heading = CameraSteering.Bearing(here, moved);
            var wanted = CameraSteering.Bearing(moved, target);
            var error = CameraSteering.Difference(wanted, heading);
            if (Math.Abs(error) <= AlignTolerance) continue;
            var dx = Math.Clamp((int)Math.Round(error / _gain * .8), -CorrectionMaxPixels, CorrectionMaxPixels);
            context.Log($"最后一段修正方向：偏差 {error:F0}°，鼠标 {dx} 像素（剩 {moved.DistanceTo(target):F0}）");
            try { await RotateAsync(session, after.Frame, dx, token); }
            catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
        }
        // **预算耗尽退出前，最后确认一次血条**（血条优先于一切定位）：血条在 = 已经在点位上，
        // 绝不能再因为"走不到战位"去重传这个点位。
        if (await BossBarShowingAsync(session, token))
        {
            context.Log("走位预算用完，但屏幕上已经出现 Boss 血条 → 到点位了");
            return false;
        }
        context.Log($"最后一段 {FinalApproachRounds} 轮走完还没到战位，按当前站位处理");
        return true;
    }
    // ───────────── 起飞：短按 T → 2.5s → 空格 → 0.4s → 空格 → 长按空格 3s ─────────────

    private async Task MountAndTakeOffAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        // 定位可能返回 null（云端小地图经常认不出地形）：所有取值都必须空值安全，否则就是 NullReferenceException。
        var world = await TryLocateAsync(session, mapId, token);
        var state = world is { } w0 ? await MountStateAsync(w0.Frame, token) : MountState.Unknown;
        var alreadyFlying = state is MountState.Flying;
        if (alreadyFlying)
        {
            context.Log("已经是飞行状态，跳过上坐骑和起飞按键");
            session.SetMount(true, true);
        }
        else if (state is MountState.Mounted || (world is { } w1 && _hud.IsRiding(w1.Frame)))
        {
            context.Log("已经在骑乘状态，跳过上坐骑");
            session.SetMount(true, world is { } w2 && _hud.IsFlying(w2.Frame));
        }
        else
        {
            context.Log("短按一次 T 上坐骑");
            // 同样走 PressMountKeyAsync（冷却 + 次数上限），不许在刚按过 T 之后马上再按。
            await PressMountKeyAsync(session, token);
            await context.Execution.DelayAsync(MountSettle, token);
            var after = await TryLocateAsync(session, mapId, token);
            var afterState = after is { } a0 ? await MountStateAsync(a0.Frame, token) : MountState.Unknown;
            var riding = afterState is MountState.Mounted or MountState.Flying || (after is { } a1 && _hud.IsRiding(a1.Frame));
            session.SetMount(riding, after is { } a2 && _hud.IsFlying(a2.Frame));
            context.Log(riding ? "已确认骑乘状态" : "没确认到骑乘状态，仍然继续起飞流程");
        }
        if (!alreadyFlying)
        {
            context.Log("按一次空格");
            await context.Input.PressKeyAsync(await FreshFrameAsync(session, token), GameKey.Jump, token);
            await context.Execution.DelayAsync(SpaceGap, token);
            context.Log("0.4 秒后再按一次空格");
            await context.Input.PressKeyAsync(await FreshFrameAsync(session, token), GameKey.Jump, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(600), token);
        }
        var check = await TryLocateAsync(session, mapId, token);
        var checkState = check is { } c0 ? await MountStateAsync(c0.Frame, token) : MountState.Unknown;
        var flyingNow = alreadyFlying || checkState is MountState.Flying || (check is { } c1 && _hud.IsFlying(c1.Frame));
        context.Log(flyingNow
            ? $"已进入飞行状态，长按空格 {takeOffSeconds:0.#} 秒爬升"
            : $"还没起飞：长按空格 {takeOffSeconds:0.#} 秒爬升");
        await PressForAsync(session, mapId, GameKey.Jump, TimeSpan.FromSeconds(takeOffSeconds), token);
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), token);
        var flying = await TryLocateAsync(session, mapId, token);
        var flyingState = flying is { } f0 ? await MountStateAsync(f0.Frame, token) : MountState.Unknown;
        var flyingByHud = flying is { } f1 && _hud.IsFlying(f1.Frame);
        session.SetMount(true, flyingByHud);
        context.Log(flyingState is MountState.Flying || flyingByHud
            ? "已进入飞行状态"
            : "没读到飞行状态，仍按飞行方式走");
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

    /// <summary>
    /// 提示文字 → 骑乘状态。**飞在天上那组提示里有一行「开启骑乘轮盘 长按 T」，它本身就含「骑乘」两个字**：
    /// OCR 只要漏掉「退出骑乘」那一行，旧写法（只判断"有没有出现 骑乘"）就会把"还在天上"读成"站在地上"。
    /// 12-14 18:51 黄羽阿尔比就是这样：人还悬在 Boss 正上方，日志却写"已不在骑乘状态，降落完成"，
    /// 于是没下坐骑、也没再按 T，最后因为高度太高看不到血条被判成"到达即完成"。
    /// 所以：只要读到**只有骑着才会出现**的行（退出骑乘 / 开启骑乘轮盘），就先判成还骑着。
    /// 「提升高度/降低高度」不能当判据——站在地上只要附近能召唤飞行坐骑也会出现。
    /// 反过来，**真正站在地上时提示里根本没有「骑乘」两个字**（19:05 实测：「起飞双击Space / 星结奇波 G /
    /// 动作表情 U / 唤回奇波」），只有「唤回奇波」可认；所以用「唤」当"没骑着"的正向证据，
    /// 以前认不出就返回 Unknown → 第 1 轮一律当"还骑着" → 对着站着的人狂按 T，把坐骑招出来再下来，
    /// 用户看到的就是"落地之后反复骑坐骑"。
    /// </summary>
    private static MountState ClassifyMountHints(string joined)
    {
        if (joined.Length == 0) return MountState.Unknown;
        // 用户 12-14 实测的三条游戏 HUD 事实（判断全靠它们）：
        // ① **站在地上时也会冒出「提升高度 Space / 降低高度 Ctrl」，但那时没有「退出骑乘 T」**（游戏小 bug）
        //    → 「提升高度/降低高度」**绝不能单独**当作"在天上"的判据，「退出骑乘」才是关键。
        // ② **「起飞双击 Space」一定在地面**（这时是骑乘的"爬行/待命"态，不是在天上）。
        // ③ 有些坐骑**没有爬行中间态**：按 T 直接起飞、落地直接变站地 —— 两种都要认。
        // **只有「退出骑乘」才是"正在骑"的标志**：用户 12-14 实测，站在地上（没骑坐骑）时
        // 屏幕上照样有「骑乘 T」和「开启骑乘轮盘 长按 T」——把「开启骑乘轮盘」当证据就会误判成
        // "已经在骑乘" → 跳过按 T 上坐骑 → 人一直步行到 Boss（21:40 铁鬓霸主就是这样）。
        // **OCR 会把「退出骑乘」读错**（实测 22:05 读成「退出發乘」「退出跨乘」「退出騎乖」），
        // 于是 exitHint 为 false → 被当成"站在地上" → 判成已落地，人其实还在天上（之后整段走路都在空中做，
        // 用户看到的就是"在 Boss 头顶左右摇摆、不下坐骑"）。所以只要「退出」+「乘」同时出现就算。
        var exitHint = joined.Contains("退出骑乘")
            || (joined.Contains("退出") && joined.Contains("乘"));
        var groundTakeOff = joined.Contains("起飞双击");
        var airborneHint = joined.Contains("提升高度") || joined.Contains("降低高度");
        if (exitHint)
            return groundTakeOff ? MountState.Mounted : airborneHint ? MountState.Flying : MountState.Mounted;
        // 没有骑乘提示、但看到「起飞双击」= 在地面（站地/坐着爬行，后续动作都一样：不按 T、直接走）。
        if (groundTakeOff) return MountState.OnFoot;
        // 地上：「骑乘 T」（旧版本 HUD）。
        if (joined.Contains("骑乘")) return MountState.OnFoot;
        // 地上：「唤回奇波」（实测 12-14 19:05；OCR 常把「回」读成「目/日」，所以只认「唤」）。
        if (joined.Contains("唤")) return MountState.OnFoot;
        return MountState.Unknown;
    }

    /// <summary>
    /// **唯一允许按 T 的地方**：上坐骑和下坐骑都走这里，硬约束只有一条——
    /// **两次按 T 之间至少隔 <see cref="MountKeyCooldown"/>（6 秒）**，不够就先等。
    /// （用户 12-14：次数上限"没什么实际意义"，关键是别连着按；落地之后本来就不该再起飞。）
    /// 按法固定是「长按 + <see cref="MountPressHold"/> 后立刻松开」（短按 60ms 常常读不到，
    /// 长按 T 又会打开骑乘轮盘，人下不来）。返回 false = 这次根本没按。
    /// </summary>
    private async Task<bool> PressMountKeyAsync(NavigationSession session, CancellationToken token)
    {
        // **硬闸门**：一旦在 Boss 点位落过地，就再也不许按 T（用户反复强调的铁律：
        // 落地之后不骑坐骑）。任何未来新增的路径都不可能再把坐骑招出来。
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
        var press = await context.Input.BeginKeyHoldAsync(frame, GameKey.Mount, token);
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

    /// <summary>
    /// 最后一段**能不能按空格（跳跃）**，按用户 12-14 的分区规则：
    /// 1. 离 Boss ≤ <see cref="BossZoneRadius"/>（25 米）→ **一律不许**：Boss 场景乱按空格就是"乱飞"的来源；
    /// 2. 离起飞点 ≤ <see cref="StartZoneRadius"/>（25 米）→ **一律允许**，不读骑乘状态，保证踩空/落水后一定能起飞；
    /// 3. 中间地带 → 必须 OCR 明确读到"站在地上"才跳，读不出来就不跳。
    /// </summary>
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

    /// <summary>
    /// 按完 T 之后**等落地这件事真的结束**：每隔 <see cref="MountKeySettleStep"/> 读一次骑乘状态，
    /// 最多等 <see cref="MountKeySettleWindow"/>（15 秒）。
    /// **提前收工的条件只有两个**：连续两次读到 OnFoot（人下来了）、或连续两次读到 Mounted（落在地上了还骑着）。
    /// **读到 Flying 一律继续等**（坐骑快的时候俯冲落地要 6~10 秒），等满窗口还是 Flying 才认为这记 T 没生效。
    /// </summary>
    private async Task<MountState> WaitLandingSettledAsync(NavigationSession session, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var deadline = MountKeySettleWindow;
        var onFoot = 0;
        var mounted = 0;
        var last = MountState.Unknown;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var frame = await FreshFrameAsync(session, token);
            last = await MountStateAsync(frame, token);
            onFoot = last is MountState.OnFoot ? onFoot + 1 : 0;
            mounted = last is MountState.Mounted ? mounted + 1 : 0;
            if (onFoot >= 2)
            {
                context.Log($"落地等待 {clock.Elapsed.TotalSeconds:F1} 秒后确认站在地上（连续两次 OnFoot）");
                return MountState.OnFoot;
            }
            if (mounted >= 2)
            {
                context.Log($"落地等待 {clock.Elapsed.TotalSeconds:F1} 秒后确认落在地上了但还骑着（连续两次 Mounted）");
                return MountState.Mounted;
            }
            if (clock.Elapsed >= deadline)
            {
                context.Log($"等了 {MountKeySettleWindow.TotalSeconds:0} 秒还是 {last}（没等到落地完成）");
                return last;
            }
            await context.Execution.DelayAsync(MountKeySettleStep, token);
        }
    }

    /// <summary>
    /// 再取一帧新鲜画面复核"确实站在地上"：**两次独立读帧都判 OnFoot 才相信**。
    /// 云游戏画面一糊，OCR 就可能漏掉「退出骑乘」那行，单次读帧不足以下结论。
    /// </summary>
    private async Task<bool> ConfirmOnFootAsync(NavigationSession session, CancellationToken token)
    {
        var frame = await FreshFrameAsync(session, token);
        var state = await MountStateAsync(frame, token);
        if (state is MountState.OnFoot) return true;
        context.Log(state is MountState.Unknown
            ? "复核骑乘状态没读到，按还骑着处理（宁可多点一次 T，也不悬在天上）"
            : $"复核骑乘状态是 {state}，刚才那次 OnFoot 是误判 → 按还骑着处理");
        return false;
    }

    // ───────────── 对准：以实测位移方向为准（关键） ─────────────

    /// <summary>
    /// 找方向：**短按探测**（400ms）量实测前进方向，修完再量一次确认；
    /// **连续两次偏差都在容差内才算对准**，避免被一次噪声骗过去。
    /// </summary>
    private async Task AlignByMotionAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        double? lastError = null;
        int? lastTurn = null;
        var gainUpdates = 0;
        for (var attempt = 1; attempt <= AlignMaxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // **对准阶段也要看 Boss 血条**（用户铁律：血条优先于一切定位）。
            // 以前这里不看，血条亮了还要把剩下的对准做完才落到巡航里去发现——
            // 21:52 炎鬃霸主就是这样白等 6 秒。
            if (await BossBarShowingAsync(session, token))
            {
                context.Log("对准阶段屏幕上已经出现 Boss 血条 → 到点位了，不用再对准");
                return;
            }
            var before = await TryLocateAsync(session, mapId, token);
            if (before?.Position is not { } from) continue;
            if (from.DistanceTo(target) <= ArrivalRadius) return;

            // 先短按探测；位移太小（可能被地形挡住）就用长一点的探测再量一次。
            // 探测步要够长：400ms 只飞 8px，坐标量化噪声就有 ±2px（≈±14°），
            // 拿这种方向去修镜头只会来回甩（实测偏差 110°→147°→-135° 这么跳）。
            await PressForAsync(session, mapId, GameKey.Forward, ProbeStep, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
            var after = await TryLocateAsync(session, mapId, token);
            if (after?.Position is not { } to) continue;
            var moved = from.DistanceTo(to);
            if (moved < 6)
            {
                context.Log($"对准第 {attempt} 次：短按只移动 {moved:F1}px，用长一点的探测再量");
                await PressForAsync(session, mapId, GameKey.Forward, ProbeStepLong, token);
                await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(150), token);
                var after2 = await TryLocateAsync(session, mapId, token);
                if (after2?.Position is not { } to2) continue;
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
            var actualHeading = CameraSteering.Bearing(from, to);
            var wanted = CameraSteering.Bearing(to, target);
            var error = CameraSteering.Difference(wanted, actualHeading);
            context.Log($"对准第 {attempt} 次：位移 {moved:F1}px，实测前进方向 {actualHeading:F0}°，目标方位 {wanted:F0}°，偏差 {error:F0}°");
            // 用「上一轮转了多少、偏差实际降了多少」在线标定鼠标灵敏度，
            // 但只在**信号明显大于噪声**时才学：位移只有 8~19px、角度噪声就 ±10°，
            // 拿噪声去学最会把灵敏度越学越小（实测掉到 0.028°/px，于是每次都转过量、来回摆）。
            if (gainUpdates < 2 && lastError is { } lastErr && lastTurn is { } lastPixels
                && Math.Abs(lastPixels) >= 150 && Math.Abs(lastErr) >= 30 && Math.Sign(lastErr) == Math.Sign(error))
            {
                var achieved = Math.Abs(lastErr) - Math.Abs(error);
                if (achieved >= 15)
                {
                    var measured = _gain * achieved / Math.Abs(lastErr);
                    if (measured is > .04 and < .16)
                    {
                        _gain = .5 * _gain + .5 * measured;
                        gainUpdates++;
                    }
                }
            }
            if (Math.Abs(error) <= AlignTolerance)
            {
                // 二次确认：连续两次都在容差内才算真的对准。
                if (lastError is { } previous && Math.Abs(previous) <= AlignTolerance)
                {
                    context.Log($"已对准并二次确认（上一次 {previous:F0}°，这次 {error:F0}°），开始长按飞行");
                    return;
                }
                lastError = error;
                lastTurn = null;
                context.Log("  这一轮已在容差内，再量一次确认");
                continue;
            }
            lastError = error;
            var dx = Math.Clamp((int)Math.Round(error / _gain * .8), -CorrectionMaxPixels, CorrectionMaxPixels);
            lastTurn = dx;
            context.Log($"  转视角：鼠标 {dx} 像素（当前灵敏度 {_gain:F3}°/px）");
            await RotateAsync(session, after.Frame, dx, token);
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(180), token);
        }
        // **不再因为"没对准"放弃点位**：走到这一步说明方向已经大致对了，
        // 后面巡航里的位移采样会继续修（实测 12 次卡在 ±10° 就整只 Boss 被跳过）。
        context.Log($"对准 {AlignMaxAttempts} 次仍在 ±{AlignTolerance:0}° 边界徘徊（最后偏差 {lastError:F0}°），先按当前朝向起飞，巡航中继续修方向");
    }

    // ───────────── 前进：按住 W + 每 6.5 秒 Shift + 卡住抬升 ─────────────

    /// <summary>
    /// 巡航：**按住 W 不再松手**（真正连续飞行）。
    /// 续期用"廉价帧"（不触发识别，每 150ms 一次），完整定位降到 1.2 秒一次；
    /// 续期失败就用最新帧重建长按——这样既连续又不会被 800ms 续期规则踢掉。
    /// </summary>
    private async Task CruiseAsync(NavigationSession session, string mapId, MapPosition target, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var world = await TryLocateAsync(session, mapId, token);
        // 拿不到起点坐标时不能当成"已在目标点"（否则距离=0 会立刻判定到达）。
        var positionKnown = world?.Position is not null;
        var position = world?.Position ?? target;
        if (!positionKnown) context.Log("巡航起点没有坐标：先按当前方向直飞，靠大地图定位确认位置");
        var motionHeading = double.NaN;
        var best = positionKnown ? position.DistanceTo(target) : double.MaxValue;
        var lastBoost = TimeSpan.Zero;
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
        var blind = 0;
        // **小地图这段时间一直认不出地形**：和 blind 不同，大地图定位成功不会把它清掉
        // （大地图只能救位置，救不了小地图识别）。用它来决定"要不要走短定位等待"，
        // 否则每次开完图 blind 归零 → 下一轮又去等 2 秒 + 完整识别 1.5 秒 → W 被松开 → 只飞 1.8 秒。
        var minimapDead = false;
        // 大地图连续打不开的次数（小地图也瞎的时候，这是最后一个"能不能落地"的兜底）。
        var mapFixFailures = 0;
        // 连续几次开大地图都没靠近（盲飞兜圈的判据，见 BlindStallFixes）。
        var stalledFixes = 0;
        var focusLosses = 0;
        // 推算用的锚点：最后一次可信坐标的时间，和最近一次有效的实际前进方向。
        var lastFixAt = clock.Elapsed;
        var lastMapFixAt = TimeSpan.FromSeconds(-120);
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
        var hold = await context.Input.BeginKeyHoldAsync(renewed, GameKey.Forward, token);
        // 刚重新按住 W 的时刻：**前 2 秒内不许按 Shift**（用户实测：撞障碍后恢复前进时，
        // 一上来就 Shift 加速会把镜头冲歪，方向跟着废掉）。每次重建长按都重新计时。
        var wSince = clock.Elapsed;
        context.Log("开始按住 W 连续飞行");

        /// **保证"一直按住 W"**：输入层会因为"一段时间没收到新定位"自动松开 W（日志
        /// 「持续移动未收到新定位，已自动松开W」），所以每次盲飞分支走完都来这里补一次。
        async Task EnsureForwardHoldAsync()
        {
            var fresh = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
            if (fresh is null || fresh.Id <= renewed.Id || !renewed.SameViewport(fresh)) return;
            try { await hold.RefreshAsync(fresh, token); renewed = fresh; return; }
            catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException
                or InvalidOperationException)
            {
                try { hold.Dispose(); } catch (InvalidOperationException) { }
                var frame = (await session.WorldForInputAsync(fresh, token)).Frame;
                hold = await context.Input.BeginKeyHoldAsync(frame, GameKey.Forward, token);
                renewed = frame;
                wSince = clock.Elapsed;
                context.Log("W 被自动松开了，重新按住继续飞");
            }
        }

        /// 卡住时的「左右摆头」：**不松 W**，快速交替补按 A / D，靠来回蹭把负角度的墙面爬上去。
        /// 不动鼠标 → 镜头方向不变，所以不会把已经对准的方向搞废。
        async Task WiggleAsync(int taps)
        {
            for (var i = 0; i < taps; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = i % 2 == 0 ? GameKey.Left : GameKey.Right;
                var fresh = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                if (fresh is not null && fresh.Id > renewed.Id && renewed.SameViewport(fresh))
                {
                    try { await hold.RefreshAsync(fresh, token); renewed = fresh; }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
                    {
                        context.Log("摆头续期失败：" + ex.Message);
                        return;
                    }
                }
                try { await hold.TapAsync(renewed, key, token, WiggleTap); }
                catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                {
                    context.Log($"摆头按 {key} 没成功：{ex.Message}");
                }
                await context.Execution.DelayAsync(WiggleGap, token);
            }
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
                    context.Log($"这一段飞了 {CruiseLimit.TotalMinutes:0} 分钟仍没到（剩 {best:F0}），先就地降落按当前位置处理");
                    return;
                }
                // ① 廉价续期：只读画面，不做识别。精细靠近时不用长按，所以跳过。
                if (!crawling)
                {
                    var next = await context.Frames.ReadForInputCheckAsync(renewed.SystemTimestamp, token);
                    if (next is not null && next.Id > renewed.Id && renewed.SameViewport(next))
                    {
                        try { await hold.RefreshAsync(next, token); renewed = next; }
                        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
                        {
                            // 续不上就重建长按，保持"一直按住 W"。
                            try { hold.Dispose(); } catch (InvalidOperationException) { }
                            var fresh = (await session.WorldForInputAsync(next, token)).Frame;
                            hold = await context.Input.BeginKeyHoldAsync(fresh, GameKey.Forward, token);
                            renewed = fresh;
                            wSince = clock.Elapsed;
                        }
                    }
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(120), token);
                }
                // ② 完整定位：远距离 1.2 秒一次；进入 250 以内加密到 350ms；
                // 精细靠近时定位一有结果就马上再看，保证每个脉冲都能及时刹车。
                var locateInterval = crawling ? TimeSpan.Zero
                    : best < 250 ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(1.2);
                if (clock.Elapsed - lastLocate < locateInterval) continue;
                lastLocate = clock.Elapsed;
                // **盲飞阶段必须用很短的定位等待**（0.6 秒、不做完整识别兜底）：
                // 小地图认不出地形时，一次定位要等 3 秒、再加完整识别 3 秒 = 6 秒；
                // 而"按住 W"要求 800 毫秒内必须有新帧续期，于是每轮循环只能飞 0.8 秒就被自动松键
                // （19:37~19:39 菇噜噜：日志里"持续移动未收到新定位，已自动松开W"每分钟 5~6 次，
                // 人物就在 Boss 上空 20 米蠕动 + 每 10 秒开一次地图）。
                // 盲飞阶段本来也不指望小地图了，位置靠大地图（每 10 秒一次真实坐标）校正。
                // 盲飞时定位只等 0.25 秒：整轮迭代必须短于"按住 W"的 800ms 续期期限，
                // 否则每轮都会被自动松键（19:52 菇噜噜：0.6 秒 + 取帧 = 0.9 秒，W 每轮都掉）。
                var now = minimapDead
                    ? await TryLocateAsync(session, mapId, token, allowFullFallback: false, timeoutSeconds: 0.25)
                    : await TryLocateAsync(session, mapId, token, allowFullFallback: true, timeoutSeconds: 2, fallbackSeconds: 1.5);
                if (now?.Position is not { } moved)
                {
                    // **读不到坐标也照样按住 W 飞**（用户要求：第一次定位成功后，就按 W 一直前进）。
                    // 小地图在水面/空旷地带没有地形特征，会连续认不出来——这时候停下等定位
                    // 只会让飞行变成"走两步停三秒"。改成按「上次可信坐标 + 朝向 × 速度 × 时间」推算距离，
                    // 定位一恢复立刻用真实坐标校正。
                    blind++;
                    // 小地图这一轮又没认出来：从现在起一直走"短等待"（大地图定位成功也不解除）。
                    minimapDead = true;
                    var since = (clock.Elapsed - lastFixAt).TotalSeconds;
                    // 沿"最后一段可信方向"把距离线性缩短：比二维外推稳得多
                    // （二维外推在飞过目标后会算出"越来越远"这种离谱数字，日志里出现过 994）。
                    var estimate = Math.Max(0, lastFixDistance - Math.Max(0, speed) * since);
                    if (blind == 1 || blind % 5 == 0)
                        context.Log($"小地图认不出地形（连续第 {blind} 次），继续按住 W 飞：{speed:F0}px/s，距目标约 {estimate:F0}");
                    if (blind == 3)
                    {
                        // 连丢 3 次：存一张当时的画面（水面/空旷地带就是这样），方便判断是不是定位策略要改。
                        try
                        {
                            if (await context.Frames.ReadForInputCheckAsync(
                                    Stopwatch.GetElapsedTime(0) - TimeSpan.FromMilliseconds(300), token) is { } shot)
                            {
                                var saved = DiagnosticScreenshotStore.TrySave(
                                    Path.Combine(AppContext.BaseDirectory, "logs"), shot,
                                    "boss-fly", mapId, "locate-blackout", out var saveError);
                                context.Log(saved is null ? "诊断截图没存下来：" + saveError : "诊断截图已保存：" + saved);
                            }
                        }
                        catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException)
                        {
                            context.Log("存诊断截图时没拿到画面：" + ex.Message);
                        }
                    }
                    // **Boss 血条优先，且不受任何冷却/优先级限制**（用户反复强调：看见血条 = 已经在点位上）。
                    // 以前这一支被塞在下面"开大地图"的冷却分支里，于是"刚开过图就不能看血条"，
                    // 人就在 Boss 上空却只能接着盲飞（19:38 菇噜噜就是这么绕了 1 分多钟）。
                    if (await BossBarShowingAsync(session, token))
                    {
                        context.Log("屏幕上已经出现 Boss 血条 → 直接落地");
                        try { hold.Dispose(); } catch (InvalidOperationException) { }
                        return;
                    }
                    // **一黑掉就用大地图定位**（不再先猜推算：推算不准就会"落早了走不到/落晚了飞过头"，
                    // 而且用户明确要求走地图这条路）。离目标还远时才值得开图，冷却避免反复开图。
                    if (blind >= 1 && clock.Elapsed - lastMapFixAt >= MapFixCooldown)
                    {
                        try { hold.Dispose(); } catch (InvalidOperationException) { }
                        lastMapFixAt = clock.Elapsed;
                        if (await LocateViaMapAsync(session, token) is { } fix)
                        {
                            var previousFix = position;
                            var previousBest = best;
                            position = fix;
                            best = fix.DistanceTo(target);
                            lastFixDistance = best;
                            lastFixAt = clock.Elapsed;
                            blind = 0;
                            try
                            {
                                var resumeFrame = await FreshFrameAsync(session, token);
                                hold = await context.Input.BeginKeyHoldAsync(resumeFrame, GameKey.Forward, token);
                                renewed = resumeFrame;
                                wSince = clock.Elapsed;
                                lastGainAt = clock.Elapsed;
                                context.Log($"地图定位成功，距目标 {best:F0}");
                                // **盲飞时用"大地图位移"来修方向**：平时的方向修正靠小地图位移，
                                // 小地图认不出地形时一次都修不了 → 一路直线飞过头（19:52 菇噜噜在 180 米兜圈）。
                                // 两次开图之间的位移是真实位移，够大，不像小位移那样全是噪声。
                                var mapMoved = previousFix.DistanceTo(fix);
                                if (mapMoved >= CorrectionNoiseFloor)
                                {
                                    var error = CameraSteering.Difference(
                                        CameraSteering.Bearing(fix, target), CameraSteering.Bearing(previousFix, fix));
                                    if (Math.Abs(error) > CorrectionThreshold)
                                    {
                                        var dx = Math.Clamp((int)Math.Round(error / _gain * .5),
                                            -CorrectionMaxPixels, CorrectionMaxPixels);
                                        context.Log($"按大地图位移修正方向：偏差 {error:F0}°，鼠标 {dx} 像素（两次开图之间位移 {mapMoved:F0}）");
                                        try { await RotateAsync(session, resumeFrame, dx, token); }
                                        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException) { }
                                    }
                                }
                                // 连续开图都没靠近（差不动 10 米以上）也不能在上面一直绕：
                                // 已经有真实坐标，就地落地走过去（用户原则：宁可慢，别犯错）。
                                stalledFixes = best < previousBest - 10 ? 0 : stalledFixes + 1;
                                if (stalledFixes >= BlindStallFixes && best <= BlindWalkRadius)
                                {
                                    context.Log($"连续 {stalledFixes} 次开图都没靠近（剩 {best:F0} 米）→ 不再兜圈，就地落地走过去");
                                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                                    return;
                                }
                                // **注意用 minimapDead，不能用 blind**：上面刚把 blind 清成 0（它只表示"这一轮没读出位置"），
                                // 用 blind 的话这个"小地图一直盲"的落地放宽恒为 false（19:47 菇噜噜 64 米就是不落地）。
                                if (best <= MapLandRadius || (minimapDead && best <= BlindLandRadius))
                                {
                                    // **真实坐标确认过才落地**（防掉海里/犄角旮旯）。
                                    // 正常有定位时要求 ≤25 米（MapLandRadius）；**小地图一直认不出地形**时放宽到
                                    // ≤80 米（BlindLandRadius）：19:38 菇噜噜就是死等 25 米，结果每轮只飞 0.8 秒、
                                    // 距离在 36~61 米来回打转，人在 Boss 上空 20 米却永远不落地。
                                    context.Log(best <= MapLandRadius
                                        ? $"真实坐标显示只剩 {best:F0} 米 → 松手落地"
                                        : $"小地图一直认不出地形，真实坐标剩 {best:F0} 米（≤{BlindLandRadius:F0}）→ 直接落地，剩下的走路");
                                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                                    return;
                                }
                                context.Log("继续按住 W 飞");
                                await EnsureForwardHoldAsync();
                                continue;
                            }
                            catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                                or NavigationWaitTimeoutException)
                            {
                                context.Log("地图定位后没能恢复飞行：" + ex.Message);
                            }
                        }
                        context.Log("地图也没读到位置，退回推算");
                        // **大地图也打不开时不能一直悬着**：小地图读不到、大地图也读不到，
                        // 而"没确认位置不落地"这条会把落地堵死（20:43 菇噜噜悬在 Boss 正上方 1 分多钟）。
                        // 只要最后一次可信距离还在 160 米内、推算也已经到位，就落下去（Boss 点位是陆地）。
                        mapFixFailures++;
                    }
                    // 推算已经到点位附近：**立刻落地**（不再等 blind>=2）。
                    // 实测菇噜噜就是这样飞过去的：定位黑掉时推算已经剩 0，但当时要求"连续 2 次"，
                    // 于是又按住 W 飞了十几秒，直接飞过点位。
                    // 阈值放宽到正常收工距离的 1.5 倍（约 90 米）：推算有误差，宁可早落一点靠走路补，
                    // 也绝不再盲飞过头——**这条只影响"定位黑掉"的分支，正常有定位时仍按 60 米收工，不动别的点位**。
                    var deadBrake = Math.Max(DismountDistance, speed * BrakeLeadSeconds) * BlindLandFactor;
                    // 另一个兜底：**盲飞超过 BlindMaxSeconds 秒就落地**。推算用的速度可能是旧的，
                    // 万一估得太小，光靠"推算到位"会一直盲飞下去（实测有过连续 40 秒认不出地形还在飞）。
                    // 只有在"最后一次可信距离还不算远"时才允许因为黑太久而落地：
                    // 否则人可能在湖/海面上空，落下去就掉进水里（实测云端飞越湖面时就是这么掉海里的）。
                    // **没确认位置就不落地**：只有"刚黑掉第 1 次、推算还在刹车范围内"才允许落地；
                    // 之后就靠大地图定位恢复（真实坐标换算距离），确认已到 60 米内才落地。
                    // 这样不会再在湖/海面上空把马停掉（400 米那种门槛没有区分力）。
                    var lastFixNear = lastFixDistance <= BlindLandRadius * 2;
                    if (estimate <= deadBrake && (blind <= 1 || (mapFixFailures >= 2 && lastFixNear)))
                    {
                        context.Log(blind > 1
                            ? $"小地图认不出地形、大地图连着 {mapFixFailures} 次也打不开（推算约剩 {estimate:F0}，上次可信距离 {lastFixDistance:F0}）→ 直接落地，剩下的走路"
                            : $"定位黑掉 {since:F0} 秒（推算约剩 {estimate:F0}）→ 松手落地，剩下的走路");
                        try { hold.Dispose(); } catch (InvalidOperationException) { }
                        return;
                    }
                    // 这一轮没开图（冷却里）也不能让 W 掉了：补一次续期再继续飞。
                    await EnsureForwardHoldAsync();
                    continue;
                }
                // **看到 Boss 血条且还在天上飞 → 立刻停下落地**（用户要求）：
                // 否则会出现"已经在点位正上方、却一直兜圈子飞"的死循环。
                if (await BossBarShowingAsync(session, token))
                {
                    context.Log("飞行中已经看到 Boss 血条 → 停止飞行，落地");
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    return;
                }
                blind = 0;
                minimapDead = false;   // 小地图又能认出地形了，回到正常节奏
                lastFixAt = clock.Elapsed;
                // ⭐ 血条第一优先级：屏幕上出现 Boss 血条 → 直接判定"已到点位"，停止飞行。
                if (await BossBarShowingAsync(session, token))
                {
                    context.Log("屏幕上已出现 Boss 血条 → 判定已到点位，停止飞行");
                    return;
                }
                var travelled = position.DistanceTo(moved);
                var distance = moved.DistanceTo(target);
                var dt = Math.Max(.15, (clock.Elapsed - (lastSpeedAt == TimeSpan.Zero ? TimeSpan.Zero : lastSpeedAt)).TotalSeconds);
                // 速度取「这次实测」和「上次的 70%」中较大者：既不错过突然加速，也会自然衰减，
                // 否则一旦加速到 80px/s，后面慢下来还按 80 算刹车余量，会提前太多松手。
                // 速度取「这次实测」和「上次的 70%」中较大者：既不错过突然加速，也会自然衰减；
                // 上限 140：定位空窗结束后的第一帧位移会很大（日志里出现过"1.2 秒前进 210"），
                // 不封顶就会把刹车余量算成 100+ 直接飞过头。
                if (travelled >= 1.2) speed = Math.Min(140, Math.Max(travelled / dt, speed * .7));
                lastFixDistance = distance;
                // 方向只在「真的在动」时才算：位移太小时两点之间的方位全是噪声，
                // 之前就是拿这种噪声去甩镜头，导致偏差一会儿 +90° 一会儿 -44°，越修越偏。
                motionHeading = travelled >= MotionNoiseFloor ? CameraSteering.Bearing(position, moved) : double.NaN;
                if (!double.IsNaN(motionHeading)) flyingHeading = motionHeading;
                lastSpeedAt = clock.Elapsed;
                position = moved;
                // ── 到位就落地：剩下的距离交给走路。
                // 实测贴着点位悬停不可靠（定位有 0.5 秒延迟、坐骑又有惯性，越近越容易冲过头再往回纠），
                // 而"落地 + 走路"每次都能稳稳走到点位（血条必现）。所以这里放宽到 60 米就收工。
                var brake = Math.Max(DismountDistance, speed * BrakeLeadSeconds);
                if (distance <= brake)
                {
                    context.Log($"到点位附近了（剩 {distance:F1}，速度 {speed:F0}px/s，提前 {brake:F0} 收工）→ 落地走过去");
                    // 按 S 之前必须先松开 W 的长按（输入层不允许长按期间补按其它键）。
                    try { hold.Dispose(); } catch (InvalidOperationException) { }
                    return;
                }
                // 冲过头兜底：最近进过 220 以内、现在反而更远 → 就地降落，别再往前飞。
                if (best < 220 && distance > best + 15)
                {
                    context.Log($"已经飞过目标（最近 {best:F0}，现在 {distance:F0}），就地降落，剩下走路");
                    return;
                }
                if (distance < best - 1.5)
                {
                    best = distance;
                    lastGainAt = clock.Elapsed;
                    lastGainPosition = position;
                    climbs = 0;
                    if (distance < 120) continue; // 接近时不再加速，专心降落
                    if (Math.Round(clock.Elapsed.TotalSeconds) % 5 == 0)
                        context.Log($"飞行中：({position.X:0}, {position.Y:0})，距目标 {distance:F0}");
                }
                // 每 6.5 秒按一次 Shift 加速；**离目标 40 以内、或已经进入刹车余量的两倍范围内都不按**
                // （实测：上一次采样 41 米时按了 Shift，下一秒就冲到 87 米，直接飞过头）。
                // 刚按住 W 的前 2 秒内也不按（撞障碍恢复前进时立刻加速会把镜头冲歪）。
                var boostFloor = Math.Max(BoostStopDistance, brake * 2);
                if (distance > boostFloor && clock.Elapsed - lastBoost >= BoostInterval
                    && clock.Elapsed - wSince >= BoostAfterRestart)
                {
                    lastBoost = clock.Elapsed;
                    try
                    {
                        await hold.TapAsync(renewed, GameKey.Sprint, token, BoostHold);
                        context.Log($"按一次 Shift 加速（距目标 {distance:F0}）");
                    }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                    {
                        context.Log("这次 Shift 没按下去：" + ex.Message);
                    }
                }
                // 途中偏了：用实测位移方向算偏差。**连续两次同号才修**，单次噪声会让镜头来回甩。
                // **必须用"长基线"位移**（最近 1.5~2 秒前的坐标 → 现在）：单帧位移在近处只有 14~25px
                // （0.35 秒一帧 × 40px/s），方向噪声 ±15~20°；但把门槛直接提到 60px 又会让修正
                // **永远不触发**（20:24 森境鹿就是这么一路飞偏、一次都没修，371→650）。
                // 所以：位移用长基线算（噪声小），门槛仍是 60px，但这里比的是基线位移而不是单帧位移。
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
                // 连续 3 秒没靠近：**按住 W 快速交替点 A/D 左右摆头**（用户要求）——
                // 这样负角度的墙面也能蹭上去，而且不用动鼠标，镜头方向不会变。
                // 摆头还没进展时才额外长按空格抬升（撞的是一整片山壁时只摆头上不去）。
                if (clock.Elapsed - lastGainAt >= StuckWindow)
                {
                    // **先分清"撞墙"还是"飞偏"**：这段时间位移很大（≥40）却没靠近 → 是在往反方向飞，
                    // 该转镜头；只有位移很小才是真的撞在墙上（摆头+爬升）。
                    // 20:24 森境鹿就是一路飞偏 371→650，却每 3 秒做一次摆头爬升，越折腾越远。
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
                    // 摆头的同时**一直按住空格爬升**（不是先摆头、失败了再抬）。
                    // 空格按下后不 await，让它和 A/D 交替同时进行；松手由 TapAsync 自己按预计时长处理。
                    Task climbWhileWiggle;
                    try { climbWhileWiggle = hold.TapAsync(renewed, GameKey.Jump, token, WiggleClimbHold); }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                    {
                        context.Log("摆头时按空格没成功：" + ex.Message);
                        climbWhileWiggle = Task.CompletedTask;
                    }
                    await WiggleAsync(WiggleTaps);
                    try { await climbWhileWiggle; }
                    catch (Exception ex) when (ex is ObservationInvalidatedException or InvalidOperationException or NotSupportedException)
                    {
                        context.Log("摆头时空格松手异常：" + ex.Message);
                    }
                    var afterWiggle = await TryLocateAsync(session, mapId, token);
                    var progressed = afterWiggle?.Position is { } moved2 && moved2.DistanceTo(target) < distance - 3;
                    // **卡死上限**：连续 35 秒左右都没法靠近，就说明撞不过去（山壁/地图边界）。
                    // 以前这里会一直摆头+抬升磨下去，实测 20:19 火岩卫磨了 1 分多钟只前进 30 米，
                    // 还一路蹭到地图外。用户原则：宁可慢别犯错 → 到点就松手落地，剩下的交给走路。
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
                        hold = await context.Input.BeginKeyHoldAsync(again, GameKey.Forward, token);
                        renewed = again;
                        wSince = clock.Elapsed;
                    }
                    else if (progressed) climbs = 0;
                    else lastGainAt = clock.Elapsed;
                }
                }
                catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException
                    or NavigationWaitTimeoutException or NavigationException)
                {
                    // 游戏窗口被别的程序抢了前台（实测浏览器/QQ 一抢，输入层就拒绝按键），
                    // **不能因此把这一段飞行作废**：松开 W，等游戏回到前台，再接着飞。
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
                            hold = await context.Input.BeginKeyHoldAsync(resume, GameKey.Forward, token);
                            renewed = resume;
                            wSince = clock.Elapsed;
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

    /// <summary>
    /// 降落。**T 必须短点**：HUD 上「T = 退出骑乘」「长按 T = 开启骑乘轮盘」，
    /// 之前按住 T 300 毫秒正好落进"长按"，游戏弹出骑乘轮盘，人根本没下来
    /// （日志里 3 轮都显示还在 Flying 就是这个原因；手动 90 毫秒点一下立刻就下来了）。
    /// 点完等 0.5 秒再按 S 0.5 秒，把可能残留的"前进状态"抵消掉。
    /// </summary>
    private async Task DismountAsync(NavigationSession session, string mapId, CancellationToken token)
    {
        context.Input.ReleaseAll();
        await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
        // **落地前不再按 S 刹车**（用户 12-14 要求关掉这个设计：松手直接落地就行）。
        // 以前"松手前先按 0.5 秒 S 刹住前进"这一步（以及巡航各种落地分支里的那一下）已经删掉；
        // 只剩"下坐骑之后按 0.5 秒 S 抵消前进"那一处保留。
        // 按用户要求：**不降高度，原地停 1 秒直接下坐骑**（Ctrl 降高度的 3 次步骤删掉）。
        context.Log($"原地停 {HoverBeforeDismount.TotalSeconds:0.#} 秒，然后直接下坐骑");
        await context.Execution.DelayAsync(HoverBeforeDismount, token);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // **下坐骑不需要坐标**，只要一帧新鲜画面：以前这里调非安静定位，
            // 一旦小地图认不出地形（水面/空旷地）就抛"识别后画面过期"，整个点位被判死。
            var frame = await FreshFrameAsync(session, token);
            var byOcr = await MountStateAsync(frame, token);
            // OCR 认得出来就以 OCR 为准；认不出来时才退回模板。**刚飞完这一趟，
            // 认不出来也必须当"还骑着"**——之前就是模板读不到 → 误判"已不在骑乘状态"，
            // 人其实还悬在空中，点位却当成走完了。
            var riding = byOcr switch
            {
                // **只有"还在飞"才按 T**（用户 12-14 铁律：Boss 点位落地之后不许再骑坐骑）。
                // 读到 Mounted = 人已经站在地上（只是还没下坐骑）→ **一次都不再按 T**，骑着也能走路；
                // 以前这里把 Mounted 也当"还骑着"去按 T，结果对着已经站在地上的人把坐骑又招出来，
                // 20:05 菇噜噜就这么按了 6 次（日志里「松开 KeyT」6 条、状态一直是 Mounted）。
                MountState.Flying => true,
                // **"站在地上"必须有两次独立读帧都这么说**才认：单次读到「骑乘」就收工，
                // 一旦那帧 OCR 漏了「退出骑乘」那一行（云游戏画面糊一点就会漏），
                // 人还在天上却被当成已经落地 → 悬在 Boss 正上方不下来，也永远看不到血条。
                MountState.OnFoot => !await ConfirmOnFootAsync(session, token),
                MountState.Mounted => false,
                _ => attempt == 1 || _hud.IsRiding(frame) || _hud.IsFlying(frame),
            };
            if (!riding)
            {
                context.Log(byOcr is MountState.Mounted
                    ? "人已经在地上（还骑着，按规则落地后不再按 T）→ 就这样走路"
                    : "已不在骑乘状态，降落完成");
                _landedAtBoss = true;
                LandedAt = Stopwatch.GetElapsedTime(0);
                session.SetMount(false);
                return;
            }
            context.Log($"短按 0.1 秒 T 下坐骑（第 {attempt} 次，状态 {byOcr}）");
            // 按 T 一律走 PressMountKeyAsync：带 6 秒冷却 + 单点位 5 次上限，
            // 不允许"连着按 T"（连着按就是招出来→下去→再招出来，用户看到的是反复骑坐骑）。
            if (!await PressMountKeyAsync(session, token))
            {
                context.Log("T 的冷却/次数上限触发了，这轮不按了，按当前站位继续");
                session.SetMount(false);
                return;
            }
            // T 之后等 0.5 秒，再按 0.5 秒 S：把可能残留的"前进状态"抵消掉，人不会继续往前飘。
            // （用户 12-14：只关掉"落地**前**按 S"那一下；下坐骑之后这一下保留。）
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(500), token);
            context.Log("按 0.5 秒 S 抵消前进");
            await PressForAsync(session, mapId, GameKey.Backward, ReverseTap, token);

            // **按完 T 一定要等到真的落地**（最长 15 秒）：飞行中按 T 是先俯冲落地，
            // 飞得快的坐骑要 6~10 秒，落地后人还可能自己就下来了。只等 1.6 秒就判断会误认为
            // "T 没生效" → 再按一次 T → 对着已经站在地上的人把坐骑又招出来
            // （19:30 音霸蛙"下来之后又骑了一次"）。
            var settled = await WaitLandingSettledAsync(session, token);
            var after = await FreshFrameAsync(session, token);
            // **落地了就算完事**（OnFoot = 下来了；Mounted = 已在地面但还骑着）：
            // 用户规则——Boss 点位落地后不再骑坐骑，所以这里绝不再按第二次 T。
            if (settled is MountState.OnFoot or MountState.Mounted
                || (settled is MountState.Unknown && !_hud.IsRiding(after) && !_hud.IsFlying(after)))
            {
                context.Log(settled is MountState.Mounted
                    ? $"已经落到地面（第 {attempt} 次 T 后状态 Mounted），按规则不再按 T，就这样走路"
                    : $"降落完成（第 {attempt} 次后状态 {settled}）");
                _landedAtBoss = true;
                LandedAt = Stopwatch.GetElapsedTime(0);
                session.SetMount(false);
                return;
            }
            context.Log($"还在飞（状态 {settled}），再来一轮");
        }
        context.Log("按了 3 轮 T 仍显示在骑乘状态，继续后面的流程（可能是识别误判）");
        session.SetMount(false);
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

    /// <summary>
    /// 如果现在停在游戏的暂停菜单（ESC 菜单）里，就按一次 ESC 回到大世界，
    /// 并且**等到确认菜单关掉了**才返回（用户 12-14：考虑云游戏延迟，按完等 1 秒确认，
    /// 防止连续按 ESC 一开一关）。两次按 ESC 之间还有 6 秒冷却。
    /// 返回 true = 确实处理了一次（调用方可以重试取帧）。只在取帧失败时调用，正常路径不加开销。
    /// </summary>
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
            await context.Input.PressKeyAsync(probe, GameKey.Escape, token);
            // **按完必须确认菜单真的关掉了再继续飞**（用户 12-14 要求）：等 1 秒起、最多等
            // MenuCloseWindow，读到页面不再是大世界以外的菜单才算关掉；一直没关掉就这一轮不再重复按。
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

    /// <summary>
    /// 停下来等一小会儿，期间反复看屏幕正上方有没有 Boss 血条（有 = 已经到点位 / 进战斗）。
    /// 用在"盲走 3 步之后停 5 秒"那段。
    /// </summary>
    private async Task<bool> WaitForBossBarAsync(NavigationSession session, CancellationToken token, TimeSpan window)
    {
        var deadline = Stopwatch.GetElapsedTime(0) + window;
        var probes = 0;
        while (true)
        {
            probes++;
            if (await BossBarShowingAsync(session, token)) return true;
            if (Stopwatch.GetElapsedTime(0) >= deadline)
            {
                // **记一笔"这轮到底看了几次"**：用户 12-15 问"血条就在上面为什么识别不到"——
                // 有了这行就能区分"根本没查"（查了 0 次）和"查了但当时 Boss 还没刷出来"。
                context.Log($"等血条的 {window.TotalSeconds:0} 秒里查了 {probes} 次，都没看到 Boss 血条");
                return false;
            }
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(400), token);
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
                await context.Input.HoldKeyAsync(frame, key, slice, token);
            }
            else
            {
                using var hold = await context.Input.BeginKeyHoldAsync(frame, key, token);
                await context.Execution.DelayAsync(slice, token);
            }
        }
    }

    private async Task RotateAsync(NavigationSession session, FrameSnapshot basis, int dx, CancellationToken token)
    {
        if (dx == 0) return;
        FrameSnapshot frame;
        try { frame = (await session.WorldForInputAsync(basis, token)).Frame; }
        catch (Exception ex) when (ex is InputUnavailableException or ObservationInvalidatedException or NavigationWaitTimeoutException)
        {
            context.Log("转视角前没拿到可输入画面，这次不转：" + ex.Message);
            return;
        }
        var sent = 0;
        while (sent != dx)
        {
            var packet = Math.Clamp(dx - sent, -SmoothPacket, SmoothPacket);
            // **这里的异常是 InputUnavailableException**（云游戏偶发"观察帧已过期，等待重新观察。"，
            // 来自 CloudGameInput.cs），以前只接了 ObservationInvalidatedException → 异常漏出去 →
            // 上层判"点位没走通 → 整点重传"（21:40 铁鬓霸主血条都亮了 3 秒，就因为转镜头这一步被传走）。
            // 转镜头失败只是"这一步没转成"，绝不能把点位判死。
            try { await context.Input.MovePointerRelativeAsync(frame, packet, 0, token); }
            catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
            {
                context.Log("转视角中途画面失效，剩下的不转了：" + ex.Message);
                break;
            }
            sent += packet;
            await context.Execution.DelayAsync(SmoothGap, token);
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

    /// <summary>
    /// 小地图一直认不出地形时的兜底：**按 M 打开大地图，读地图上自己的箭头位置**（用户提的思路，
    /// 录点位用的就是同一套 map-player-arrow 模板），读完 ESC 关地图回到飞行。
    /// 水面/空旷地带小地图没有地形特征，但大地图永远有——这条路比盲飞可靠。
    /// </summary>
    private async Task<MapPosition?> LocateViaMapAsync(NavigationSession session, CancellationToken token)
    {
        try
        {
            context.Log("小地图认不出地形：打开地图读一次自己的位置");
            // **按 M 可能被吞掉**（20:43 菇噜噜：上一次关图只隔了 2 秒，再按 M 页面还是 World，
            // 白白等 10 秒 ×3 次）。所以：按下 → 等页面出来；没出来就再按一次 M（最多两次）。
            NavigationObservation? observed = null;
            for (var press = 1; press <= 2 && observed is null; press++)
            {
                // 开地图前后世界画面不在，**不能用世界画面校验**，只取新鲜帧。
                var open = await RawFrameAsync(token);
                // **诊断**：M 的短按在输入层不留日志，所以这里自己记一笔，
                // 下次"地图打不开"时才分得清是"按了没反应"还是"根本没按出去"。
                context.Log($"按下 M 打开地图（第 {press} 次）");
                // **M 不能用 60 毫秒短按**：云游戏输入层的短按固定 60ms（CloudGameInput.PressDuration），
                // 实测经常送不到游戏里（20:43 菇噜噜：同一秒内上一次 M 生效、下一次就没反应，用户盯着屏幕确认地图没开）。
                // 和 T 一样改成「长按 120 毫秒再松」。
                await context.Input.PressKeyAsync(open, GameKey.Map, token);   // 只能走短按：云游戏长按只支持 WASD/空格/T/移动模式，M 会抛 ArgumentOutOfRangeException
                try
                {
                    // **分两步**：先等"地图页出现"（这才是"M 有没有生效"的判据），
                    // 再单独去读自己的位置。以前合成一个条件（LocalMap && Position != null），
                    // 于是"地图开着、只是地形对不上读不出位置"会被误报成"地图没打开"。
                    var mapOpen = await session.WaitAsync(
                        o => o.Page == NavigationPage.LocalMap, "地图打开", token,
                        5, 0, NavigationStability.Page, observationOnly: true);
                    if (mapOpen.Position is not null) observed = mapOpen;
                    else
                    {
                        context.Log("地图开了，但读不出自己在地图上的位置（地形对不上）→ 再等一会儿");
                        observed = await session.WaitAsync(
                            o => o.Page == NavigationPage.LocalMap && o.Position is not null, "地图上读自己位置", token,
                            4, 0, NavigationStability.MapPlayer, observationOnly: true);
                    }
                }
                catch (NavigationWaitTimeoutException ex) when (press == 1)
                {
                    context.Log($"地图没打开（{ex.Message}）→ 再按一次 M 试试");
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(800), token);
                }
                catch (NavigationWaitTimeoutException ex)
                {
                    // 诊断：此刻屏幕正上方有没有 Boss 血条？（血条在 = 人已经到点位上空）
                    var barNow = await BossBarShowingAsync(session, token);
                    context.Log($"按了两次 M 地图还是没打开（此刻 Boss 血条：{(barNow ? "有" : "没有")}）：{ex.Message}");
                    throw;
                }
            }
            var position = observed!.Position;
            var close = await RawFrameAsync(token);
            await context.Input.PressKeyAsync(close, GameKey.Escape, token);
            // 关图动画要时间：等久一点，免得下一次按 M 又被吞掉。
            await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1800), token);
            if (position is not null) context.Log($"地图读到位置 ({position.X:0}, {position.Y:0})");
            return position;
        }
        catch (Exception ex) when (ex is NavigationException or NavigationWaitTimeoutException
            or InputUnavailableException or ObservationInvalidatedException)
        {
            context.Log("从地图读位置失败：" + ex.Message);
            // **收尾按 ESC 之前必须先看现在是什么页面**：M 没生效时地图根本没开，
            // 这时按 ESC 会把游戏的暂停菜单按出来，之后所有"取帧检查/输入检查"看到的都是菜单，
            // 整个流程直接卡死（19:58:43 菇噜噜就是这么卡住的）。
            try
            {
                var frame = await RawFrameAsync(token);
                var page = (await recognizer.ObserveWorldPageAsync(frame, token)).Page;
                if (page is NavigationPage.LocalMap or NavigationPage.WorldMap or NavigationPage.OtherMap
                    or NavigationPage.MapFilter)
                {
                    context.Log($"地图确实开着（{page}）→ 按 ESC 关掉");
                    await context.Input.PressKeyAsync(frame, GameKey.Escape, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1200), token);
                }
                else if (page is NavigationPage.MainMenu)
                {
                    // 已经在暂停菜单里（多半是上一次 ESC 按出来的）：再按一次 ESC 回大世界。
                    context.Log("现在停在暂停菜单（ESC 菜单）→ 按一次 ESC 回到大世界");
                    await context.Input.PressKeyAsync(frame, GameKey.Escape, token);
                    await context.Execution.DelayAsync(TimeSpan.FromMilliseconds(1200), token);
                }
                else
                {
                    context.Log($"地图没打开（当前页面 {page}）→ 不按 ESC，免得把暂停菜单按出来");
                }
            }
            catch (Exception again) when (again is NavigationException or InputUnavailableException
                or ObservationInvalidatedException or NavigationWaitTimeoutException)
            {
                context.Log("收地图也没成功：" + again.Message);
            }
            return null;
        }
    }

    /// <summary>飞行中定位：读不到就返回 null（不抛异常），由调用方按"丢一次定位"处理。</summary>
    private async Task<NavigationObservation?> TryLocateAsync(NavigationSession session, string mapId, CancellationToken token,
        bool allowFullFallback = true, double timeoutSeconds = 3, double fallbackSeconds = 3)
    {
        try { return await LocateAsync(session, mapId, token, quiet: true, timeoutSeconds: timeoutSeconds); }
        // **云游戏偶尔抛"观察帧已过期/输入不可用"**：以前这里只接超时，这个异常会一路穿到上层，
        // 被判成"点位没走通 → 整点重传"（21:29 火岩卫刚落地、正要进战斗就被传走）。
        // 定位读不到就是读不到，返回 null 让调用方按"这一轮没位置"处理即可。
        catch (Exception ex) when (ex is ObservationInvalidatedException or InputUnavailableException)
        {
            context.Log("定位时画面失效（当这一轮没读到位置）：" + ex.Message);
            return null;
        }
        catch (NavigationWaitTimeoutException ex)
        {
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
