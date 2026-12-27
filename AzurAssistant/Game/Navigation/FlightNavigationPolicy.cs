namespace AzurAssistant.Game.Navigation;

/// <summary>按完整避障动作计数，时间仍单独累计供高度估算。</summary>
public sealed class FlightHeightBudget
{
    public int ObstacleLifts { get; private set; }
    internal void CompletedLift() => ObstacleLifts++;
    public double ClimbSeconds { get; private set; }
    public bool ShouldReset => ObstacleLifts >= 1;
    public void AddClimb(TimeSpan duration) => ClimbSeconds += Math.Max(0, duration.TotalSeconds);
    private MapPosition? _obstacleTarget, _legTarget, _frontier, _last;
    private TimeSpan _stamp;
    private double _ux, _uy;
    public bool PendingReset => _obstacleTarget is not null;
    internal double AdvanceMeters { get; private set; }

    public void Reset()
    {
        ClimbSeconds = 0;
        ObstacleLifts = 0;
        _obstacleTarget = _legTarget = _frontier = _last = null;
        AdvanceMeters = 0;
    }

    internal void BeginObstacle(NavigationObservation blocked, MapPosition target)
    {
        _obstacleTarget = target;
        _legTarget = _frontier = _last = null;
        AdvanceMeters = 0;
        Observe(blocked, target);
    }

    // 失锁、切代或大图重定位后，保留里程和前沿，禁止跨空白段补算位移。
    internal void BreakTrack() => _last = null;

    private void BeginLeg(MapPosition start, MapPosition target)
    {
        _legTarget = target;
        _frontier = start;
        var length = start.DistanceTo(target);
        _ux = length > .001 ? (target.X - start.X) / length : 0;
        _uy = length > .001 ? (target.Y - start.Y) / length : 0;
    }

    internal bool Observe(NavigationObservation sample, MapPosition target)
    {
        if (_obstacleTarget is null) return false;
        if (sample.Page != NavigationPage.World || sample.IsAnchorRelative || sample.HasPendingPosition
            || sample.Position is not { } fix || !fix.SameMap(target) || !fix.SameMap(_obstacleTarget)
            || sample.DisplayedMapId is { } map && map != fix.MapId
            || !double.IsFinite(fix.X) || !double.IsFinite(fix.Y))
        {
            BreakTrack();
            return false;
        }
        var stamp = sample.Frame.SystemTimestamp;
        var previous = _last;
        if (previous is not null && stamp <= _stamp) return false;
        var seconds = stamp.TotalSeconds - _stamp.TotalSeconds;
        var continuous = previous is not null && seconds * 1000 <= CoordinateMover.FlightFixGapMilliseconds;
        if (continuous && !CoordinateMover.FlightDisplacementPlausible(previous!.DistanceTo(fix), seconds))
        {
            BreakTrack();
            return false;
        }
        _last = fix;
        _stamp = stamp;
        if (target != _legTarget) BeginLeg(continuous ? previous! : fix, target);

        // 每段方向固定。只记超过历史最远投影的增量，退回再飞、横移和原地振荡均不累加。
        var frontier = _frontier!;
        var forward = (fix.X - frontier.X) * _ux + (fix.Y - frontier.Y) * _uy;
        if (!continuous)
        {
            if (forward > 0) _frontier = fix;
            return false;
        }
        var meters = forward * CoordinateMover.MetersPerPixel(fix);
        if (forward >= CoordinateMover.SideSampleNoise || forward > 0 && AdvanceMeters + meters >= CoordinateMover.ObstacleAdvanceMeters - 1e-8)
        {
            AdvanceMeters += meters;
            _frontier = fix;
        }
        return AdvanceMeters >= CoordinateMover.ObstacleAdvanceMeters - 1e-8;
    }
}

/// <summary>卡墙进度记忆（点位级）：由路线任务持有，跨 RunPointAsync 重入 / mover 重建（3 分钟超时恢复、
/// 重置高度后重建）沿用「卡的是哪个点位、最后受阻点、下一步该走第几步、脱离判定起点」。
/// 之前这些只在单次 MoveAsync 的 ObstacleAttempts 里，重建即清零 → 又回第 1 步抬升（真机 20:51 循环）。</summary>
public sealed class FlightObstacleMemo
{
    private string? _key;
    public MapPosition? Target { get; private set; }
    public MapPosition? BlockedAt { get; private set; }
    /// <summary>下一步受阻动作步号（从 0 起，0–3 抬升、4 起侧偏）；-1 = 还没有进度。</summary>
    public int Step { get; private set; } = -1;
    public MapPosition? EscapeFrom { get; private set; }
    public double? EscapeDistance { get; private set; }
    /// <summary>抬升累计到阈值触发了「下坐骑落地重置高度」：抬升已确认没用，重飞后不能又朝目标直飞撞同一堵墙，
    /// 必须接着上次的方向继续侧偏（卡墙状态跨落地保留）。</summary>
    public bool PendingSide { get; private set; }
    /// <summary>落地后要接着偏的方向：+1 右（D）、-1 左（A）。</summary>
    public int PendingSideDirection { get; private set; }
    /// <summary>本次卡墙事件内连续后退+抬升次数（跨 mover 重建保留）：到 ObstacleAttempts.FlightLiftAttempts 判卡墙。
    /// 换点位 / 确认脱离 / 落地重置时清零，不跨卡墙事件累计（用户口径「计数不能一直累计」）。</summary>
    public int LiftAttempts { get; private set; }
    public void NoteLift() => LiftAttempts++;
    public void ResetFlightLift() => LiftAttempts = 0;

    private (MapPosition Origin, int Step, TimeSpan Stamp)? _pendingCruise;

    internal void CancelPendingCruise() => _pendingCruise = null;

    internal void AwaitCruiseProgress(MapPosition origin, int step, TimeSpan stamp)
        => _pendingCruise = (origin, step, stamp);

    internal int? ConfirmCruiseProgress(NavigationObservation sample, MapPosition target)
    {
        if (_pendingCruise is not { } pending || target != Target || sample.Frame.SystemTimestamp <= pending.Stamp
            || sample is not { Page: NavigationPage.World, IsAnchorRelative:false, HasPendingPosition:false, Position:{ } fix }
            || sample.DisplayedMapId is { } id && id != target.MapId
            || !CoordinateMover.ClearedCruiseObstacle(pending.Origin,target,fix,out _)) return null;
        _pendingCruise = null;
        ResetFlightLift();
        ClearEscape();
        ResetStep(0);
        return pending.Step;
    }

    private readonly List<MapPosition> _walls = new();
    /// <summary>轨迹判墙：卡墙时坐标不动的位置（受阻点）与侧偏途中卡住的位置，按地图累计记下来。
    /// 不随点位切换/到达清空：本次路线运行内一直有效，用来判断「当前位置→目标」直线会不会穿过墙。</summary>
    public void RecordWall(MapPosition at)
    {
        var mpp = CoordinateMover.MetersPerPixel(at);
        lock (_walls)
        {
            foreach (var wall in _walls)
                if (wall.SameMap(at) && wall.DistanceTo(at) * mpp <= CoordinateMover.WallDedupeMeters) return;
            if (_walls.Count >= 200) _walls.RemoveAt(0);
            _walls.Add(at);
        }
    }
    public MapPosition[] WallSnapshot() { lock (_walls) return _walls.ToArray(); }

    /// <summary>绑定本次移动的点位（路线名 + 点位下标）：换了点位就清空旧进度；同一点位跨 mover 重建沿用。</summary>
    public void Bind(string key, MapPosition target)
    {
        Target = target;
        if (_key == key) return;
        _key = key;
        _pendingCruise = null;
        BlockedAt = null; Step = -1; EscapeFrom = null; EscapeDistance = null;
        PendingSide = false; PendingSideDirection = 0;
        LiftAttempts = 0;
    }
    public void RecordBlocked(MapPosition at, int step)
    {
        _pendingCruise = null;
        BlockedAt = at; Step = step;
        PendingSide = false; PendingSideDirection = 0;
    }
    public void ResetStep(int step) => Step = step;
    public void RecordEscape(MapPosition at, double distance) { EscapeFrom = at; EscapeDistance = distance; }
    public void ClearEscape() { EscapeFrom = null; EscapeDistance = null; }
    /// <summary>记下「落地重置高度后要接着侧偏」：方向与受阻点，同时保证步号至少是侧偏步（4），重飞后不再回抬升步。</summary>
    public void SetPendingSide(int side, MapPosition blockedAt)
    {
        BlockedAt = blockedAt;
        Step = Math.Max(Step, 4);
        PendingSide = true;
        PendingSideDirection = side >= 0 ? 1 : -1;
    }
    public void ClearPendingSide() { PendingSide = false; PendingSideDirection = 0; }
    public void Clear()
    {
        _pendingCruise = null;
        _key = null; Target = null; BlockedAt = null; Step = -1; EscapeFrom = null; EscapeDistance = null;
        PendingSide = false; PendingSideDirection = 0;
        LiftAttempts = 0;
    }
}

public sealed partial class CoordinateMover
{
    /// <summary>长按前进键进入游戏自动巡航的蓄力时长（秒，用户口径 4 秒）。</summary>
    internal const double FlightCruiseHoldSeconds = 4;
    /// <summary>巡航位移看门狗：这么多秒内小地图坐标位移不到 <see cref="FlightCruiseStallPixels"/> 判停滞（撞墙/被挡时巡航不会自行停止）。</summary>
    internal const double FlightCruiseStallSeconds = 2;
    internal const double FlightCruiseStallPixels = 6;
    /// <summary>巡航转向单次鼠标包上限（与飞行转向分段一致，后端单包上限 240）。</summary>
    internal const int FlightCruiseMaxPacket = 192;

    /// <summary>巡航到点半径（用户口径 2026-12-22「修正的目标距离太近，改远点」）：飞行默认 15px 时，
    /// 转向追不上会在 17–22px 处环绕且永远判不到到达（17:05 真机绕圈实锤），改 30px 提前判到、直接飞向下一个点。</summary>
    internal const double FlightCruiseArrivalRadius = 30;

    /// <summary>巡航转向死区（度）：偏差小于该值不发转向包。12° 时识别噪声（±10°）就会引起 S 形摆动。</summary>
    internal const double FlightCruiseSteerDeadband = 18;

    internal static bool FlightCruiseReached(double distance, double radius) => distance <= radius;
    internal static bool FlightCruiseStalled(TimeSpan elapsed, double movedPixels) =>
        elapsed.TotalSeconds >= FlightCruiseStallSeconds && movedPixels < FlightCruiseStallPixels;
    internal static int FlightCruisePacket(int dx) => Math.Clamp(dx, -FlightCruiseMaxPacket, FlightCruiseMaxPacket);

    internal sealed class ObstacleAttempts
    {
        /// <summary>用户口径（2026-12-21）：同一处后退+抬升重试这么多次后仍在原地，才判定卡墙停下记断点（不再侧偏救）。</summary>
        internal const int FlightLiftAttempts = 3;
        /// <summary>连续后退+抬升次数（无 memo 时的本地兜底，如地图辅助移动/探针）。路线任务传了 <see cref="FlightObstacleMemo"/> 时以 memo 为准。</summary>
        private int _liftAttempts;
        private readonly FlightObstacleMemo? _memo;
        /// <summary>当前卡墙事件内已连续抬升次数（跨 mover 重建保留）：有 memo 时读写 memo，否则用本地计数。</summary>
        public int LiftAttempts => _memo?.LiftAttempts ?? _liftAttempts;
        /// <summary>仅「后退+抬升」卡墙重试调用：记一次连续抬升。近点越障/步行跳不走这里，不污染卡墙计数。</summary>
        public void NoteLift() { if (_memo is not null) _memo.NoteLift(); else _liftAttempts++; }
        /// <summary>确认脱离卡墙或换点位：本次卡墙事件结束，连续抬升计数归零；下次再受阻是全新一次，重新有 3 次机会。</summary>
        public void ResetFlightLift() { _memo?.ResetFlightLift(); _liftAttempts = 0; _lastBlockedAt = null; }
        /// <summary>自动修正：上次在这个点位脱离成功用的是第几步（-1 = 没有记录）；有了它直接从该步开始，跳过之前失败的步骤。</summary>
        private readonly int _preferredStep;
        private MapPosition? _target;
        private double _bestDistance = double.PositiveInfinity;
        private int _count;
        private int _lastStep = -1;
        /// <summary>上一次受阻时的坐标：连续两次受阻都在同一处（±15px）说明上一步动作（抬升）完全没让角色离开原地。</summary>
        private MapPosition? _lastBlockedAt;
        /// <summary>路线在本点的曲折方向：+1 / -1 为转弯侧（与侧向偏离 Side 同一符号），0 = 直线或无法判断。</summary>
        private readonly int _bendSide;

        /// <summary>startStep 由调用方按 max(自动修正步, 卡墙进度记忆步) 算好，初始化时直接生效，
        /// 不再依赖首次 NextIsDouble 的「换目标」分支赋值（之前 Restore 预置 _target 导致首次受阻把计数清零，自动修正失效）。</summary>
        public ObstacleAttempts(int bendSide = 0, int preferredStep = -1, int startStep = -1, FlightObstacleMemo? memo = null)
        {
            _bendSide = bendSide;
            _memo = memo;
            _preferredStep = preferredStep is >= 0 and < 12 ? preferredStep : 0;
            _count = startStep is >= 0 and < 12 ? Math.Max(startStep, _preferredStep) : _preferredStep;
        }

        /// <summary>最近一次执行的受阻动作步号（成功脱离时由上层读取做自动修正）。</summary>
        public int LastStep => _lastStep;

        /// <summary>下一步的受阻动作步号（写入卡墙进度记忆用；0–3 抬升，4 起侧偏）。</summary>
        public int NextStep => _count;

        /// <summary>跨 mover 重建恢复点位级卡墙进度：上次的受阻点、脱离判定起点。计数已由构造函数传入，这里不再动 _count / _target。</summary>
        public void Restore(FlightObstacleMemo memo)
        {
            if (memo.Target is { } target) _target = target;
            if (memo.BlockedAt is { } blocked) _lastBlockedAt = blocked;
            if (memo.EscapeFrom is { } escaped)
            {
                EscapeFrom = escaped;
                EscapeDistance = memo.EscapeDistance;
                if (memo.Step > 0) _lastStep = memo.Step - 1;
            }
        }

        /// <summary>记下最近一次执行的受阻动作步号（重置高度后落地继续侧偏时写回，脱离成功时上层据此做自动修正）。</summary>
        public void NoteStep(int step) => _lastStep = step;

        /// <summary>飞行受阻点：离开它超过 <see cref="CoordinateMover.EscapeConfirmPixels"/> 且朝目标有净前进才算已脱离卡墙。</summary>
        public MapPosition? EscapeFrom { get; private set; }
        /// <summary>受阻瞬间到路线目标的距离（px）：脱离要求之后比这个值更近 <see cref="CoordinateMover.EscapeProgressPixels"/>。</summary>
        public double? EscapeDistance { get; private set; }
        public void MarkFlightEscape(MapPosition at)
        {
            EscapeFrom = at;
            EscapeDistance = _target is { } goal ? at.DistanceTo(goal) : null;
        }
        public void ClearFlightEscape()
        {
            EscapeFrom = null;
            EscapeDistance = null;
        }

        public bool NextIsDouble(MapPosition position, MapPosition target, bool flying = false)
        {
            // Progress or a distinct location starts a new obstacle. Require actual positions
            // before escalating, even when navigation switches from the minimap to the region map.
            // 只有换目标才重新计数：之前「向目标靠近 6px 以上」也重置计数，真机 19:30 在 (1610, 3186) 同一堵墙前
            // 抬升后飞回下一点距目标近了 6px → 计数清零 → 又回到第 1 步抬升，连抬 4 次永远走不到侧偏步（日志后退时长
            // 反复 1.2/1.2/1.5/1.5/2.0 从头开始）。同一目标下计数只增不减，才会推进到侧偏、最后 12 步抛错。
            var goal = target;
            var distance = position.DistanceTo(goal);
            if (_target is null)
            {
                _target = goal;
                _bestDistance = distance;
            }
            else if (!_target.SameMap(goal) || _target.DistanceTo(goal) >= 0.5)
            {
                // 换到新点位 = 新的卡墙事件：清脱离标记 + 连续抬升计数归零。
                ResetFlightLift();
                ClearFlightEscape();
                _target = goal;
                _bestDistance = distance;
                // 自动修正：这个点位学过「有效步骤」时，新一次受阻直接从那一步开始，不再重跑之前失败的步骤。
                _count = _preferredStep;
            }
            else if (distance < _bestDistance) _bestDistance = distance;
            // 用户口径（2026-12-21）：卡墙判定 = 本次卡墙事件内连续后退+抬升 3 次后仍在原地才判卡墙；不再侧偏救。
            // _liftAttempts 只在本事件内累加（Record），一旦确认脱离就 ResetFlightLift 清零 → 下次卡墙重新有 3 次机会。
            // 旧逻辑「同点 ±15px 就跳到侧偏步 4」已删（用户明确去掉确认卡墙后用来救的偏移）。
            if (flying && LiftAttempts >= FlightLiftAttempts)
                throw new WallStuckException(
                    $"同一处连续 {FlightLiftAttempts} 次避障仍未脱困，停在此处记断点。");
            _lastBlockedAt = position;
            if (_count >= 2 && !flying)
                throw new NavigationException("同一障碍连续两次越障后仍未接近目标，建议在通行处补录点位。");
            return !flying && _count == 1;
        }

        /// <summary>侧偏方向：一律按路线拐弯方向走（路线下一个转角右拐就右偏、左拐就左偏，直线段由上层向后找下一个转角）；
        /// 只有整条路线找不到任何转角（纯直线 / 无法判断）才按受阻次数奇偶左右交替。</summary>
        private int BendSide() => _bendSide != 0 ? _bendSide : (_count % 2 == 0 ? +1 : -1);

        /// <summary>抬升步（0–3）触发落地重置后要接着走的方向：与第 5 步（_count=4）侧偏会用到的方向一致（直线无转角时偶数为右）。</summary>
        public int PlannedSide => _bendSide != 0 ? _bendSide : +1;

        /// <summary>飞行受阻动作：一律先松开 W 按 S 后退退出拐角（真机在拐角原地侧移/抬升都被顶住），
        /// 然后保持 W 长按跳跃抬升 5 秒。用户口径（2026-12-21）：卡墙只做「后退+抬升」重试，
        /// 3 次仍在原地即判卡墙停，不再做侧向偏离（确认卡墙后用来救的偏移已去掉）。Side 字段保留兼容，恒为 0。</summary>
        /// <param name="Backpedal">后退（松开 W 按 S）时长。</param>
        /// <param name="Lift">后退后长按跳跃抬升时长。</param>
        /// <param name="Side">恒为 0（侧偏已去掉）。</param>
        /// <param name="SideSeconds">恒为 0。</param>
        internal readonly record struct FlightAction(TimeSpan Backpedal, TimeSpan Lift, int Side, TimeSpan SideSeconds);

        public FlightAction NextFlightManeuver()
        {
            _lastStep = _count;
            var back = TimeSpan.FromSeconds(_count switch
            {
                0 => 2.4,
                1 => 3.0,
                _ => 3.6,
            });
            return new(back, TimeSpan.FromSeconds(5), 0, TimeSpan.Zero);
        }

        /// <summary>飞行受阻时下一次长按跳跃抬升的时长：统一 5 秒（用户口径；3 秒太短、6 秒到顶）。</summary>
        public TimeSpan NextLift()
        {
            _lastStep = _count;
            return TimeSpan.FromSeconds(5);
        }

        public void Record(MapPosition takeoff) => _count++;
    }
}


// A window covers one continuous hold in one movement mode, using validated minimap positions only.
internal sealed class ForwardProgress(TimeSpan start, double initialDistance, double? measuredSpeed = null)
{
    private TimeSpan _lastGain = start, _windowStart = start;
    private double _best = initialDistance, _windowDistance = initialDistance;
    private double _normalSpeed = measuredSpeed ?? 0, _previousSpeed = measuredSpeed ?? 0;
    private int _slowWindows;
    private TimeSpan? _flightSlowSince;
    private MapPosition? _flightAnchor;
    private TimeSpan _flightAnchorAt = start;
    /// <summary>卡墙判定：小地图坐标在这个时长内位移不到 <see cref="WallStuckPixels"/> 单位就判定顶住了墙/空气墙
    /// （飞行实测约 37 单位/秒，2 秒正常位移 70+ 单位；定位抖动只有 2~4 单位）。</summary>
    internal const double WallStuckSeconds = 2;
    internal const double WallStuckPixels = 6;

    internal bool WatchingSlowFlight => _flightSlowSince.HasValue;
    /// <summary>最近一次受阻判定是否来自「小地图坐标几乎没动」（卡墙），而不是接近速度偏低。</summary>
    internal bool FlightStuckInPlace { get; private set; }

    internal bool ObserveFlight(TimeSpan now, double distance, MapPosition? position = null)
    {
        FlightStuckInPlace = false;
        // 用户口径：直接看小地图坐标判断是不是卡墙——2 秒内坐标几乎没动就是卡住了。
        if (position is { } fix)
        {
            if (_flightAnchor is null || !_flightAnchor.SameMap(fix) || _flightAnchor.DistanceTo(fix) >= WallStuckPixels)
            {
                _flightAnchor = fix;
                _flightAnchorAt = now;
            }
            else if ((now - _flightAnchorAt).TotalSeconds >= WallStuckSeconds)
            {
                FlightStuckInPlace = true;
                return true;
            }
        }
        if (_flightSlowSince is not { } since)
        {
            if (Observe(now, distance))
            {
                _flightSlowSince = _windowStart = now;
                _windowDistance = distance;
            }
            return false;
        }

        // A slide along an obstacle can still carry the mount towards the waypoint.
        // Keep the normal-speed reference fixed while checking the recent approach.
        var seconds = (now - _windowStart).TotalSeconds;
        var gain = _windowDistance - distance;
        if (seconds > 0 && gain > Math.Max(.8, Math.Max(4, _normalSpeed) * .5 * seconds))
        {
            _flightSlowSince = null;
            _windowStart = _lastGain = now;
            _windowDistance = _best = distance;
            _slowWindows = 0;
            return false;
        }
        if (seconds >= 1)
        {
            _windowStart = now;
            _windowDistance = distance;
        }
        // 实测撞树卡住时 5 秒才开始抬升，用户等不及就手动了；缩短到 2 秒立即抬升脱离。
        return (now - since).TotalSeconds >= 2;
    }

    public bool Observe(TimeSpan now, double distance)
    {
        if (distance < _best - .8) { _best = distance; _lastGain = now; }
        if ((now - _lastGain).TotalSeconds >= 1.8) return true;
        var seconds = (now - _windowStart).TotalSeconds;
        if (seconds < 1) return false;
        var speed = Math.Max(0, (_windowDistance - distance) / seconds);
        _windowStart = now;
        _windowDistance = distance;
        if (_normalSpeed >= 4 && speed <= _normalSpeed * .5)
            return ++_slowWindows >= 2;
        _slowWindows = 0;
        // Learn from two consecutive windows, so one noisy position cannot set an inflated reference.
        _normalSpeed = Math.Min(_previousSpeed, speed);
        _previousSpeed = speed;
        return false;
    }
}

public sealed record ForwardMotion(double Heading, double PixelsPerMillisecond)
{
    public static ForwardMotion Measure(MapPosition before, MapPosition after, int milliseconds)
    {
        var distance = before.DistanceTo(after);
        if (distance is < 1.2 or > 35)
            throw new NavigationException("W前进未得到可靠位移，可能被阻挡或发生位置跳变；已停止。");
        return new(CameraSteering.Bearing(before, after), distance / milliseconds);
    }
}

public static class CameraSteering
{
    internal static bool PartialFlightResponse(double? planned, double observed) =>
        planned is { } angle && Math.Abs(angle) <= 30 && Math.Abs(observed) >= 1 &&
        Math.Sign(observed) == Math.Sign(angle) && Math.Abs(angle) - Math.Abs(observed) > 5;

    public static double Difference(double target, double current) => (target - current + 540) % 360 - 180;
    public static double Bearing(MapPosition from, MapPosition to)
    { _ = from.DistanceTo(to); return Math.Atan2(to.Y - from.Y, to.X - from.X) * 180 / Math.PI; }
    internal static double UnwrapTurn(double observed, double expected) =>
        expected + Difference(observed, expected);

    internal static bool ConsistentDuringTurn(double before, double observed, double? expected)
    {
        var delta = Difference(observed, before);
        if (Math.Abs(delta) <= 15) return true;
        if (expected is not { } planned) return false;
        return Math.Abs(Difference(observed, before + planned)) <= 15 ||
            Math.Sign(delta) == Math.Sign(planned) && Math.Abs(delta) <= Math.Abs(planned);
    }

    public static bool ReliableGain(double change, double gain, double? expectedChange = null)
    {
        if (!double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2) return false;
        var angle = Math.Abs(change);
        if (expectedChange is { } expected && Math.Sign(expected) != Math.Sign(change)) return false;
        if (angle is >= 3 and <= 120) return true;
        // Near a half-turn the signed arrow angle wraps. Only accept a response consistent with calibration.
        if (expectedChange is not { } planned) return false;
        if (angle > 160) return Math.Abs(planned) >= 100 && Math.Abs(planned - change) <= 25;
        return angle > 120 && Math.Abs(planned) >= 60 && Math.Abs(planned - change) <= Math.Abs(planned) * .45;
    }
    public static double MeasureGain(double before, double after, int delta)
    {
        var change = Difference(after, before);
        var gain = change / delta;
        return ReliableGain(change, gain) ? gain : throw new NavigationException("未测得可靠镜头转向响应。");
    }
    public static int MouseDelta(double error, double gain)
    {
        // The caller supplies the shortest signed turn. Packet size bounds each input, not the target angle.
        if (!double.IsFinite(error) || !double.IsFinite(gain) || Math.Abs(gain) is < .03 or > 2)
            throw new NavigationException("转向角度或标定增益无效，需重新观测。");
        var delta = error / gain;
        return Math.Sign(delta) * Math.Max(1, (int)Math.Round(Math.Abs(delta)));
    }
}
