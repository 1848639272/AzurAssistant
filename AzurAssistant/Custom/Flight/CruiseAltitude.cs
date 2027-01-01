using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Navigation.Terrain;

namespace AzurAssistant.Features.Routes;

// Observes the original navigator. Owns only vertical keys and never advances or rejects a waypoint.
internal sealed partial class CruiseAltitude(RouteDefinition route, TaskContext context, RouteMountSpeeds speeds,
    CancellationToken lifetime, string? temporaryMapId = null, WorldMapHeightField? field = null,
    WorldMapSolidObstacles? obstacles = null) : IDisposable
{
    private readonly RouteTerrainFlight _flight = new(route.TerrainFlight!);
    private readonly bool _temporaryFlight = temporaryMapId is not null;
    private readonly RouteCruiseSpeedCheck _check = new(speeds, context.Log, lifetime);
    private int _index = -1, _generation;
    private IContinuousKeyHold? _vertical;
    private TimeSpan _started;
    private bool _up;
    private double? _target;
    private TimeSpan _nextHeightLog;
    private TimeSpan? _gentleSince, _lastGentle;
    private bool _canSprint;
    internal readonly SprintGate Sprint = new();
    internal sealed class SprintGate
    {
        private TimeSpan? _since, _last;
        private TimeSpan _ready;
        internal bool Due(TimeSpan now, bool stable)
        {
            if (!stable || _last is null || now - _last.Value > TimeSpan.FromSeconds(.8)) _since = null;
            _last = now;
            if (!stable) return false;
            _since ??= now;
            return now >= _ready && now - _since.Value >= TimeSpan.FromSeconds(.6);
        }
        internal void Sent(TimeSpan now) => _ready = now + TimeSpan.FromSeconds(6);
    }

    internal static bool SprintClear(TerrainFlightSettings settings, TerrainFlightLeg leg, double height) =>
        height >= Math.Max(leg.FlightHeightMeters, leg.MaxGroundMeters + settings.ClearanceMeters)
        && RouteTerrainFlight.PredictedRadius(settings, leg, height) >= settings.RequiredRadius(leg)
            + WorldMapTerrainRoutePlanner.ArrivalReserveMeters - 1e-6;

    internal bool SprintReady(bool aligned) => Sprint.Due(context.Execution.Elapsed, aligned && _canSprint);

    internal static bool WaitForGentleSlope(double excess, double relief, bool adequate, TimeSpan elapsed)
        => adequate && relief <= PlainToleranceMeters && excess is >= 5 and < 9 && elapsed < TimeSpan.FromSeconds(2);
    private readonly EggAltitude _eggs = new();
    private int _baseline;
    internal readonly record struct EggSample(int Baseline, double Height);

    internal EggSample? CaptureEggSample(NavigationObservation observation)
    {
        if (EstimatedHeightMeters is not { } height || observation.Position is not { } p
            || CurrentLeg(route, _index, p) is null || !context.Execution.IsObservationCurrent(observation.Frame)) return null;
        if (observation.IsAnchorRelative || observation.HasPendingPosition || !NavigationSession.Fresh(observation.Frame)) return null;
        if (_vertical is not null && _flight.EstimatedHeightMeters is { } startHeight)
        {
            var captured = context.Execution.Elapsed - NavigationSession.Age(observation.Frame);
            height = startHeight + (_up ? 1 : -1) * HeldUntil(captured).TotalSeconds * _flight.Speed.VerticalMetersPerSecond;
        }
        return new(_baseline, height);
    }

    internal void ObserveEgg(NavigationObservation observation, EggSample sample, EggAltitude.Fix? candidate)
    {
        if (sample.Baseline != _baseline || EstimatedHeightMeters is null
            || !context.Execution.IsObservationCurrent(observation.Frame)) return;
        if (candidate is not { } fix || observation.Position is not { } p || _field is null || _fieldMap != p.MapId
            || WorldMapRegion.ByMapId(p.MapId) is not { } region || GroundAt(region, p) is not { } ground

            || EggAltitude.Estimate(fix, ground, sample.Height) is not { } errors)
        {
            _eggs.Reset();
            return;
        }
        // Apply the residual at capture time, preserving vertical travel during asynchronous OCR.
        if (_eggs.Observe(fix.Egg.Id, observation.Frame.SystemTimestamp, errors) is not { } delta) return;
        _flight.CorrectHeight(delta);
        ResetDrift();
        _target = null;
        context.Log($"蛋距校准 {fix.Egg.Id} 斜距 {fix.Range:0.#}m，水平 {fix.Horizontal:0.#}m，蛋海拔 {fix.Egg.Height:0.#}m，估算修正 {delta:+0.#;-0.#;0}m");
    }
    private void ResetDrift() => _baseDescent = _flight.AppliedDescendSeconds - _flight.AppliedClimbSeconds;
    private double _baseDescent;
    private const double PlainToleranceMeters = 5;

    internal void AfterTeleport(int index)
    {
        Invalidate();
        for (var i = index + 1; i < route.Points.Count && route.Points[i].TeleportId is null; i++)
        {
            if (route.Points[i].Terrain is not { } first) continue;
            if (route.Points[i].Map?.Id is { } mapId && WorldMapRegion.ByMapId(mapId) is { } region && _fieldMap != mapId)
            {
                try { _field = WorldMapHeightField.Load(region); _fieldMap = mapId; }
                catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
                { _field = null; _fieldMap = null; context.Log("地形高差将使用路线采样：" + ex.Message); }
                EnsureObstacles(mapId);
            }
            _generation = context.Execution.Generation;
            _flight.Speed = speeds.Speed;
            _flight.RecordTeleport(first.StartGroundMeters, _generation);
            _flight.EstablishAfterTakeoff(_generation);
            break;
        }
    }

    internal double? EstimatedHeightMeters
    {
        get
        {
            if (_generation != context.Execution.Generation || _flight.EstimatedHeightMeters is not { } height) return null;
            return _vertical is null ? height : height + (_up ? 1 : -1) * HeldDuration.TotalSeconds * _flight.Speed.VerticalMetersPerSecond;
        }
    }

    // Both input backends release standalone vertical holds 800 ms after the last renewed frame.
    private TimeSpan _holdExpiry;
    private TimeSpan HeldDuration => HeldUntil(context.Execution.Elapsed);
    private TimeSpan HeldUntil(TimeSpan stamp)
    {
        var end = stamp < _holdExpiry ? stamp : _holdExpiry;
        return end > _started ? end - _started : TimeSpan.Zero;
    }

    internal readonly record struct AirborneFix(MapPosition Position, double Height, int Generation, TimeSpan Stamp, FlightVelocity Speed);
    internal AirborneFix? CaptureFlight(MapPosition position) => EstimatedHeightMeters is { } h && _fieldMap == position.MapId
        ? new(position, h, _generation, context.Execution.Elapsed, _flight.Speed) : null;

    internal bool ContinueFlight(AirborneFix fix, MapPosition current)
    {
        var age = context.Execution.Elapsed - fix.Stamp;
        if (fix.Generation != context.Execution.Generation || age < TimeSpan.Zero || age > TimeSpan.FromSeconds(10)
            || !current.SameMap(fix.Position) || !double.IsFinite(fix.Height)
            || !(current.DistanceTo(fix.Position) * MetersPerPixel(current) <= 25)) return false;
        Invalidate();
        _generation = fix.Generation;
        _flight.Speed = fix.Speed;
        _flight.ContinueAirborne(fix.Height, _generation);
        context.Log($"空中换线，沿用本次飞行估计海拔 {fix.Height:0.##}m");
        return true;
    }

    private WorldMapHeightField? _field = field;
    private string? _fieldMap = temporaryMapId;
    private WorldMapSolidObstacles? _obstacles = obstacles;
    private string? _obstacleMap = temporaryMapId;

    private AirborneFix? _loss;
    private RouteHeightProfile? _profile;
    internal void NoteFlightLoss(NavigationObservation observation)
    {
        _loss = observation is { Page: NavigationPage.World, Position: { } at, IsAnchorRelative:false, HasPendingPosition:false }
            && context.Execution.IsObservationCurrent(observation.Frame) && NavigationSession.Fresh(observation.Frame)
            ? CaptureFlight(at) : null;
        Invalidate();
    }

    private double LandingHeight(MapPosition at, double ground)
    {
        if (_loss is not { } loss || loss.Generation != context.Execution.Generation || !loss.Position.SameMap(at)
            || context.Execution.Elapsed < loss.Stamp || context.Execution.Elapsed-loss.Stamp > TimeSpan.FromSeconds(55)
            || WorldMapRegion.ByMapId(at.MapId) is not { } region || at.DistanceTo(loss.Position)*region.MetersPerPixel > 15
            || _obstacles is null || _obstacleMap != at.MapId) return ground;
        var p = region.ToCanvas(at.X,at.Y);
        var top = _obstacles.LandingSurface(p.X,p.Y,loss.Height,2*WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
        if (top is not { } support || support <= ground || Math.Abs(support-loss.Height) >= Math.Abs(ground-loss.Height)) return ground;
        context.Log($"复飞选层：落地前 {loss.Height:F1}m，脚下岩面 {support:F1}m，底层地形 {ground:F1}m");
        return support;
    }

    internal void RecordLanded(MapPosition at)
    {
        Invalidate();
        if (WorldMapRegion.ByMapId(at.MapId) is not { } region) return;
        try
        {
            if (GroundAt(region, at) is not { } ground || !double.IsFinite(ground)) return;
            _generation = context.Execution.Generation;
            _flight.RecordTeleport(ground, _generation);
            context.Log($"落地重新定高 ({at.X:0.#}, {at.Y:0.#})，当前地面 {ground:0.##}m，等待确认起飞");
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
        { context.Log("落地位置地形暂不可用，保留未定高状态：" + ex.Message); }
    }

    internal void EstablishLaunch(MapPosition launch)
    {
        if (WorldMapRegion.ByMapId(launch.MapId) is not { } region) return;
        double? ground;
        try { ground = GroundAt(region, launch); }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
        { context.Log("实际起飞处地形不可用：" + ex.Message); return; }
        if (ground is not { } value || !double.IsFinite(value)) return;
        Invalidate();
        ResumeAfterTakeoff(_index, value, context.Execution.Generation);
    }

    internal static double RelaunchHeight(double ground, double offset, double? previous) =>
        previous is { } h && h > ground + offset + WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters
            ? h + offset : ground + offset;

    internal void RebaseUnexpected(MapPosition position) => RebaseAfterFlight(_index, position, true);
    internal void RebaseAfterFlight(MapPosition position) => RebaseAfterFlight(_index, position);

    internal void RebaseAfterFlight(int index, MapPosition position, bool unexpected = false)
    {
        if ((uint)index >= (uint)route.Points.Count || route.Points[index].Terrain is null) return;
        var generation = context.Execution.Generation;
        try
        {
            var before = unexpected ? EstimatedHeightMeters : null;
            var ground = ResumeGround(index, position);
            var offset = route.TerrainFlight!.TakeoffHeightMeters;
            if (before is { } prior && _obstacles is not null && WorldMapRegion.ByMapId(position.MapId) is { } region)
            {
                var (x, y) = region.ToCanvas(position.X, position.Y);
                var r = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
                var top = _obstacles.MaxTop(x-r, y-r, x+r, y+r, prior + offset);
                if (top is null || top < prior - WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters) before = null;
            }
            var launch = RelaunchHeight(ground, offset, before);
            if (launch > ground + offset)
            {
                context.Log($"疑似停在树冠或高台，复飞沿用碰撞前估计高度 {before:0.#}m");
                ground = launch - offset;
            }
            ResumeAfterTakeoff(index, ground, generation);
            _keepClearUntil = context.Execution.Elapsed + TimeSpan.FromSeconds(2);
            context.Log($"第 {index + 1} 点重飞后已恢复地形升降");
        }
        catch (NavigationException ex)
        {
            Invalidate();
            context.Log($"第 {index + 1} 点重飞后继续导航，等待重新建立地形高度：{ex.Message}");
        }
    }

    private double? GroundAt(WorldMapRegion region, MapPosition position)
    {
        if (_fieldMap != position.MapId || _field is null)
        {
            _field = WorldMapHeightField.Load(region);
            _fieldMap = position.MapId;
        }
        EnsureObstacles(position.MapId);
        var canvas = region.ToCanvas(position.X, position.Y);
        return _field?.HeightAt(canvas.X, canvas.Y);
    }

    private void EnsureObstacles(string mapId)
    {
        if (_obstacleMap == mapId) return;
        _obstacleMap = mapId;
        try { _obstacles = WorldMapSolidObstacles.Load(mapId); }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _obstacles = null;
            context.Log("建筑避让数据暂不可读，继续按地形升降：" + ex.Message);
        }
    }

    internal bool CanFlyLevel(MapPosition at)
    {
        if (EstimatedHeightMeters is not { } height || _fieldMap != at.MapId || _field is null
            || WorldMapRegion.ByMapId(at.MapId) is not { } region) return false;
        var (x, y) = region.ToCanvas(at.X, at.Y);
        var r = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
        var terrain = _field.ClippedBounds(x-r, y-r, x+r, y+r)?.Maximum ?? _field.HeightAt(x, y);
        if (terrain is not { } ground || !double.IsFinite(ground) || ground + 4 > height) return false;
        EnsureObstacles(at.MapId);
        if (_obstacles is null) return false;
        var roof = _obstacles.MaxTop(x-r, y-r, x+r, y+r, double.NegativeInfinity);
        return !(roof + 4 > height) && !_obstacles.IntersectsOverhead(x-r, y-r, x+r, y+r, height-4, height+4);
    }

    internal MapPosition? OverheadAhead(MapPosition at, MapPosition goal, double facing)
    {
        if (_obstacles is null || _obstacleMap != at.MapId || !at.SameMap(goal) || !double.IsFinite(facing)
            || EstimatedHeightMeters is not { } height || WorldMapRegion.ByMapId(at.MapId) is not { } region) return null;
        var angle = facing - 90;
        if (Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(at, goal), angle)) > 20) return null;
        var end = Math.Min(24, at.DistanceTo(goal) * region.MetersPerPixel);
        var dx = Math.Cos(angle * Math.PI / 180) / region.MetersPerPixel;
        var dy = Math.Sin(angle * Math.PI / 180) / region.MetersPerPixel;
        var radius = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
        for (double ahead = 6; ahead <= end; ahead += 2)
        {
            var x = at.X + dx * ahead;
            var y = at.Y + dy * ahead;
            var (cx, cy) = region.ToCanvas(x,y);
            if (_obstacles.IntersectsOverhead(cx-radius,cy-radius,cx+radius,cy+radius,height-4,height+4))
                return at with { X = x, Y = y };
        }
        return null;
    }

    internal bool ClimbBlocked(MapPosition at, double seconds)
    {
        if (EstimatedHeightMeters is not { } height || WorldMapRegion.ByMapId(at.MapId) is not { } region) return false;
        EnsureObstacles(at.MapId);
        var (x, y) = region.ToCanvas(at.X, at.Y);
        var r = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
        return _obstacles?.IntersectsOverhead(x-r, y-r, x+r, y+r, height, height + RouteHeightProfile.Headroom + seconds * _flight.Speed.VerticalMetersPerSecond) == true;
    }

    internal bool UnsafeLanding(MapPosition fix)
    {
        EnsureObstacles(fix.MapId);
        if (_obstacles is null || WorldMapRegion.ByMapId(fix.MapId) is not { } region) return false;
        var (x, y) = region.ToCanvas(fix.X, fix.Y);
        var radius = 10 / region.MetersPerPixel;
        var ground = _fieldMap == fix.MapId ? _field?.ClippedBounds(x - radius, y - radius, x + radius, y + radius)?.Maximum
            ?? _field?.HeightAt(x, y) : null;
        var top = _obstacles.MaxTop(x - radius, y - radius, x + radius, y + radius,
            (EstimatedHeightMeters ?? double.PositiveInfinity) + route.TerrainFlight!.ClearanceMeters);
        return top.HasValue && (!ground.HasValue || top > ground + 2);
    }

    internal static bool NearBuilding(WorldMapSolidObstacles obstacles, WorldMapRegion region, MapPosition fix)
    {
        var (x, y) = region.ToCanvas(fix.X, fix.Y);
        // Include a second of drift between the last fix and braking.
        var radius = (WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters + BuildingMarginMeters + 8) / region.MetersPerPixel;
        return obstacles.MaxTop(x - radius, y - radius, x + radius, y + radius).HasValue;
    }

    internal static double LaunchSeconds(double height, double floor, double verticalSpeed) =>
        verticalSpeed > 0 && floor > height + 1.5 ? Math.Min(4, (floor - height) / verticalSpeed) : 0;

    internal TimeSpan RecoveryLift(MapPosition? fix)
    {
        if (fix is null || EstimatedHeightMeters is not { } height || !double.IsFinite(height)
            || _fieldMap != fix.MapId || _field is null || _obstacles is null
            || WorldMapRegion.ByMapId(fix.MapId) is not { } region) return TimeSpan.Zero;
        var (x,y) = region.ToCanvas(fix.X,fix.Y);
        if (_field.HeightAt(x,y) is not { } ground || !double.IsFinite(ground) || ground > height) return TimeSpan.Zero;
        var layer = RouteHeightProfile.ResolveLayer(height,ground,_obstacles.Layers(x,y));
        if (layer.Support is not { } floor || floor > height) return TimeSpan.Zero;
        var target = Math.Min(layer.Ceiling, floor + route.TerrainFlight!.ClearanceMeters);
        var seconds = Math.Min(1,LaunchSeconds(height,target,_flight.Speed.VerticalMetersPerSecond));
        return seconds > 0 && !ClimbBlocked(fix,seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
    }

    internal TimeSpan LaunchDuration(MapPosition? fix, bool recovering = false)
    {
        if (EstimatedHeightMeters is not { } height) return TimeSpan.Zero;
        if (fix is null) return TimeSpan.Zero;
        var index = _index;
        while ((uint)index < (uint)route.Points.Count && route.Points[index].Action is not null) index++;
        if (CurrentLeg(route, index, fix) is not { } leg) return TimeSpan.Zero;
        if (GuardLayers(index, fix, height, LineAt(index,fix,height)) is { } line)
        {
            var need = Math.Max(line.Floor,line.Roof ?? line.Floor);
            if (double.IsFinite(line.Ceiling) || (!recovering && need <= line.Ground + route.TerrainFlight!.ClearanceMeters + 1.5))
                return TimeSpan.Zero;
            var lift = LaunchSeconds(height,need,_flight.Speed.VerticalMetersPerSecond);
            return lift <= 0 || ClimbBlocked(fix,lift) ? TimeSpan.Zero : TimeSpan.FromSeconds(lift);
        }
        var (terrain, building) = LookAhead(fix, !_temporaryFlight, out var measured, index);
        var floor = Math.Max(terrain ?? leg.FlightHeightMeters, building ?? double.NegativeInfinity);
        if (measured && _field is not null && WorldMapRegion.ByMapId(fix.MapId) is { } region)
        {
            var (x,y) = region.ToCanvas(fix.X,fix.Y);
            if (_field.HeightAt(x,y) is { } ground && floor <= ground + route.TerrainFlight!.ClearanceMeters + 1.5)
                return TimeSpan.Zero;
        }
        var duration = LaunchSeconds(height, floor, _flight.Speed.VerticalMetersPerSecond);
        return duration <= 0 || ClimbBlocked(fix, duration) ? TimeSpan.Zero : TimeSpan.FromSeconds(duration);
    }

    internal double ResumeGround(int index, MapPosition position)
    {
        Invalidate();
        if (WorldMapRegion.ByMapId(position.MapId) is { } region)
        {
            try
            {
                if (GroundAt(region, position) is { } h && double.IsFinite(h))
                {
                    h = LandingHeight(position,h);
                    context.Log($"断点继续：实际落点 ({position.X:F1}, {position.Y:F1})，起飞基面海拔 {h:0.##}m");
                    return h;
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
            { context.Log($"断点地形暂不可读：{ex.Message}"); }
        }
        if (CurrentLeg(route, index, position) is not { } leg)
            throw new NavigationException("断点继续：缺少落点地面数据。");
        var end = route.Points[index].Terrain == leg ? route.Points[index] : route.Points[index - 1];
        var to = position with { X = end.X!.Value, Y = end.Y!.Value };
        if (RouteTerrainFlight.CorridorDistanceMeters(leg, to, position) > WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters)
            throw new NavigationException("断点继续：落点超出已有地形采样范围，保留原断点。");
        var dx = to.X - leg.FromX;
        var dy = to.Y - leg.FromY;
        var fraction = Math.Clamp(((position.X - leg.FromX) * dx + (position.Y - leg.FromY) * dy)
            / Math.Max(1e-6, dx * dx + dy * dy), 0, 1);
        var ground = leg.StartGroundMeters + fraction * (leg.EndGroundMeters - leg.StartGroundMeters);
        context.Log($"断点继续：按落点附近的路线地面采样插值，海拔 {ground:0.##}m");
        return ground;
    }

    internal void ResumeAfterTakeoff(int index, double ground, int generation)
    {
        _loss = null;
        _generation = generation;
        _index = index;
        _flight.Speed = speeds.Speed;
        _flight.RecordTeleport(ground, generation);
        _flight.EstablishAfterTakeoff(context.Execution.Generation);
        context.Log($"断点继续：已启用地形升降，落点地面 {ground:0.##}m + 起飞偏置 {route.TerrainFlight!.TakeoffHeightMeters:0.##}m，估计海拔 {EstimatedHeightMeters:0.##}m");
    }

    internal void Select(int index) => _index = index;
    internal sealed class ValleyLanding(MapPosition at, double seconds) : Exception
    {
        internal MapPosition Position => at;
        internal double Seconds => seconds;
    }

    internal bool AllowValleyLanding { get; set; }
    internal bool AllowGroundRecovery { get; set; }
    private int _lastLandingIndex = -1;
    private MapPosition? _valleyStart, _levelStart;
    private double _levelGround;

    internal void ValleyRecovered(MapPosition fix)
    {
        _valleyStart = fix;
        _levelStart = null;
        ResetDrift();
    }

    internal bool SameDescent(MapPosition fix, double ground, double forecast, double horizontalSpeed)
    {
        if (_valleyStart is not { } start) return false;
        if (start.SameMap(fix))
        {
            var scale = MetersPerPixel(fix);
            // Do not count the stationary summon or climb as progress down the slope.
            if (forecast >= 5 || _levelStart is null || Math.Abs(ground-_levelGround) > 3)
            {
                _levelStart = forecast >= 5 ? null : fix;
                _levelGround = ground;
                return true;
            }
            if (start.DistanceTo(fix)*scale < Math.Max(30,5*horizontalSpeed)
                || _levelStart.DistanceTo(fix)*scale < Math.Max(10,2*horizontalSpeed)) return true;
        }
        _valleyStart = _levelStart = null;
        _lastLandingIndex = -1;
        ResetDrift();
        return false;
    }

    internal static bool LongDescent(double drop, double speed) =>
        double.IsFinite(drop) && speed > 0 && drop >= 5 * speed;

    internal bool CanRebase(MapPosition p)
    {
        if (_fieldMap != p.MapId) return false;
        if (_field is null || _obstacles is null || WorldMapRegion.ByMapId(p.MapId) is not { } region
            || UnsafeLanding(p)) return false;
        var (x, y) = region.ToCanvas(p.X, p.Y);
        // Check the local footprint after the coordinate and building vetoes.
        var r = 2.5 / region.MetersPerPixel;
        return _field.ClippedBounds(x-r, y-r, x+r, y+r) is { } bounds
            && bounds.Maximum - bounds.Minimum <= PlainToleranceMeters;
    }

    private RouteHeightProfile.Reading? LineAt(int index, MapPosition position, double height)
    {
        if (_temporaryFlight || route.TerrainFlight?.AutomaticCoverage != true || _fieldMap != position.MapId
            || _field is null || WorldMapRegion.ByMapId(position.MapId) is not { } region) return null;
        if (route.Points.Count == 1 && route.Points[0] is { X: { } tx, Y: { } ty, Terrain: { } only }
            && RouteTerrainFlight.CorridorDistanceMeters(only,position with { X=tx,Y=ty },position) > 10) return null;
        EnsureObstacles(position.MapId);
        if (_obstacles is null) return null;
        if (_profile?.MapId != position.MapId) _profile = new(route,region,_field,_obstacles);
        return _profile.Predict(index,position,height,_flight.Speed);
    }

    private RouteHeightProfile.Reading? GuardLayers(int index, MapPosition position, double height,
        RouteHeightProfile.Reading? line)
    {
        EnsureObstacles(position.MapId);
        if (_obstacles is null || WorldMapRegion.ByMapId(position.MapId) is not { } region) return line;
        var (x, y) = region.ToCanvas(position.X, position.Y);
        var layers = _obstacles.Layers(x, y);
        var ceiling = line?.Ceiling ?? double.PositiveInfinity;
        if (line is null)
        {
            foreach (var sample in PathSamples(route, index, position, region.MetersPerPixel))
            {
                if (sample.AheadMeters > 24) break;
                var c = region.ToCanvas(sample.X, sample.Y);
                var ahead = RouteHeightProfile.ResolveLayer(height, double.NaN, _obstacles.Layers(c.X, c.Y));
                ceiling = Math.Min(ceiling, ahead.Ceiling);
            }
        }
        if (layers.Length == 0 && !double.IsFinite(ceiling)) return line;
        var raw = _fieldMap == position.MapId ? _field?.HeightAt(x, y) : null;
        var local = RouteHeightProfile.ResolveLayer(height, raw ?? double.NaN, layers);
        ceiling = Math.Min(ceiling, local.Ceiling);
        if (!double.IsFinite(ceiling)) return line;
        var ground = local.Support ?? double.NaN;
        if (!double.IsFinite(ground) || ground > height || ground + 4 > ceiling)
            return new(double.NaN, height, null, ceiling, 0, height, height, 0, false);
        var radius = WorldMapTerrainRoutePlanner.GroundRadius(route.TerrainFlight!.ScanRadiusMeters,
            height - ground + WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
        var straight = line?.Straight ?? ceiling >= height - 1.5;
        return new(ground, ground + 4, null, ceiling, 0, ceiling, ceiling, Math.Min(line?.Radius ?? radius, radius), straight);
    }

    private TimeSpan _keepClearUntil;
    private (MapPosition Origin, MapPosition Target, int Index)? _blocked;
    internal void GuardObstacle(MapPosition origin, MapPosition target)
    {
        _blocked = (origin, target, _index);
        _target = null;
    }

    internal Func<bool>? IsResetPending { get; set; }
    internal bool WaitingForObstacleReset => !_temporaryFlight && IsResetPending?.Invoke() == true;

    private static double MetersPerPixel(MapPosition position) =>
        FlightRegion.ByMapId(position.MapId)?.MetersPerPixel ?? 2100.0 / FlightRegion.CanvasSize;

    internal static bool ClearedCruiseObstacle(MapPosition blocked, MapPosition target, MapPosition fix, out bool passed)
    {
        const double stallPixels = 6, escapeConfirmPixels = 15, escapeProgressPixels = 25;
        passed = false;
        if (!blocked.SameMap(fix) || !blocked.SameMap(target)) return false;
        var initial = blocked.DistanceTo(target);
        if (initial <= CruiseSteering.ArrivalRadius) return false;
        var dx = (target.X - blocked.X) / initial;
        var dy = (target.Y - blocked.Y) / initial;
        var progress = (fix.X - blocked.X) * dx + (fix.Y - blocked.Y) * dy;
        var lateral = Math.Abs((fix.X - blocked.X) * dy - (fix.Y - blocked.Y) * dx);
        var distance = fix.DistanceTo(target);
        passed = progress >= initial && lateral <= CruiseSteering.ArrivalRadius;
        return passed || progress >= stallPixels && distance <= CruiseSteering.ArrivalRadius
            || blocked.DistanceTo(fix) >= escapeConfirmPixels && initial - distance >= escapeProgressPixels;
    }

    internal bool StillBlocked(MapPosition position)
    {
        if (_blocked is not { } b) return false;
        if (!ClearedCruiseObstacle(b.Origin, b.Target, position, out _)
            && !(_index > b.Index && position.SameMap(b.Target)
                && position.DistanceTo(b.Target) <= CruiseSteering.ArrivalRadius)) return true;
        _blocked = null;
        _keepClearUntil = context.Execution.Elapsed + TimeSpan.FromSeconds(2);
        context.Log("已确认前进脱困，继续保持高度2秒");
        return false;
    }

    // Reserve only the height that cannot be regained before the far wall.
    internal static double? ClimbAhead(RouteDefinition route, int index, MapPosition fix, FlightVelocity speed)
    {
        if (speed.HorizontalMetersPerSecond <= 0 || speed.VerticalMetersPerSecond <= 0
            || route.Points[index].Terrain is not { } leg) return null;
        var x = fix.X;
        var y = fix.Y;
        double distance = 0;
        double? floor = null;
        for (var i = index; i + 1 < route.Points.Count; i++)
        {
            var p = route.Points[i];
            if (p.X is not { } px || p.Y is not { } py || route.Points[i+1].Terrain is not { } next) break;
            distance += Math.Sqrt(Math.Pow(px-x,2) + Math.Pow(py-y,2)) * MetersPerPixel(fix);
            if (distance > 260) break;
            (x,y) = (px,py);
            var required = RequiredNow(next.FlightHeightMeters, distance, speed.ClimbGradient);
            if (required > leg.FlightHeightMeters) floor = Math.Max(floor ?? required, required);
        }
        return floor;
    }
    // Allow for delayed frames and less lift during the initial forward hold.
    internal static double RequiredNow(double floor, double ahead, double gradient) =>
        floor - Math.Max(0, ahead - 10) * (double.IsFinite(gradient) ? Math.Max(0, gradient) : 0) * .8;

    internal const double BuildingMarginMeters = 3;
    /// <summary>Required current altitude to clear solid buildings along upcoming samples.</summary>
    internal static double? BuildingFloor(WorldMapSolidObstacles obstacles, WorldMapRegion region,
        TerrainFlightSettings settings, IReadOnlyList<(double X, double Y, double AheadMeters)> samples, double climbGradient,
        double height = double.PositiveInfinity)
    {
        double? floor = null;
        var margin = (WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters + BuildingMarginMeters) / region.MetersPerPixel;
        var clearance = settings.ClearanceMeters + 2;
        var gradient = Math.Max(.05, climbGradient);
        if (samples.Count == 0) return null;
        var previous = region.ToCanvas(samples[0].X, samples[0].Y);
        var radius = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
        var start = 0d;
        foreach (var (x, y, ahead) in samples)
        {
            var canvas = region.ToCanvas(x, y);
            // An island above the flight path is a ceiling, not a minimum altitude.
            var top = obstacles.MaxTop(canvas.X - margin, canvas.Y - margin, canvas.X + margin, canvas.Y + margin, height);
            if (top > height) top = obstacles.MaxTop(canvas.X - margin, canvas.Y - margin,
                canvas.X + margin, canvas.Y + margin, double.NegativeInfinity);
            var distance = ahead;
            if (region.MapId == "101000" && settings.AutomaticCoverage)
            {
                var x0 = Math.Min(previous.X, canvas.X) - radius;
                var y0 = Math.Min(previous.Y, canvas.Y) - radius;
                var x1 = Math.Max(previous.X, canvas.X) + radius;
                var y1 = Math.Max(previous.Y, canvas.Y) + radius;
                if (!obstacles.IntersectsOverhead(canvas.X-margin, canvas.Y-margin, canvas.X+margin, canvas.Y+margin, double.MinValue, double.MaxValue))
                    top = obstacles.MaxTop(x0, y0, x1, y1, double.NegativeInfinity);
                distance = start;
                (previous, start) = (canvas, ahead);
            }
            if (top is not { } obstacleTop) continue;
            var requiredNow = RequiredNow(obstacleTop + clearance, distance, gradient);
            if (floor is null || requiredNow > floor) floor = requiredNow;
        }
        return floor;
    }

    private (double? Terrain, double? Building) LookAhead(MapPosition position, int? launchIndex = null)
        => LookAhead(position, false, out _, launchIndex);

    private (double? Terrain, double? Building) LookAhead(MapPosition position, bool useLive, out bool live, int? launchIndex = null)
        => LookAhead(position, useLive, out live, out _, launchIndex);

    private (double? Terrain, double? Building) LookAhead(MapPosition position, bool useLive, out bool live,
        out double descentLimit, int? launchIndex = null)
    {
        descentLimit = double.PositiveInfinity;
        EnsureObstacles(position.MapId);
        live = false;
        var index = launchIndex ?? _index;
        var terrain = ClimbAhead(route, index, position, _flight.Speed);
        if (WorldMapRegion.ByMapId(position.MapId) is not { } region) return (terrain, null);
        var settings = route.TerrainFlight!;
        var samples = PathSamples(route, index, position, region.MetersPerPixel);
        var gradient = _flight.Speed.ClimbGradient;
        if (_field is not null && _fieldMap == position.MapId)
        {
            var r = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
            var previous = samples[0];
            double? measured = null;
            var complete = true;
            var origin = region.ToCanvas(position.X, position.Y);
            var localGround = _field.HeightAt(origin.X, origin.Y);
            foreach (var (x, y, distance) in samples)
            {
                // Cover the whole swept corridor, including the corners between diagonal samples.
                var (cx, cy) = region.ToCanvas(x, y);
                if (useLive && localGround is { } here && distance > 0 && double.IsFinite(gradient)
                    && _field.HeightAt(cx, cy) is { } lower && LongDescent(here - lower, _flight.Speed.VerticalMetersPerSecond))
                {
                    var recoverable = Math.Max(0, distance - 10) * Math.Max(0, gradient) * .8;
                    descentLimit = Math.Min(descentLimit, lower + settings.ClearanceMeters
                        + 3 * WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters + recoverable);
                }
                var (px, py) = region.ToCanvas(previous.X, previous.Y);
                var bounds = _field.ClippedBounds(Math.Min(px, cx) - r, Math.Min(py, cy) - r,
                    Math.Max(px, cx) + r, Math.Max(py, cy) + r);
                if (bounds is null) complete = false;
                var top = bounds?.Maximum ?? _field.ClippedBounds(cx - r, cy - r, cx + r, cy + r)?.Maximum ?? _field.HeightAt(cx, cy);
                var start = previous.AheadMeters;
                previous = (x, y, distance);
                if (top is not { } h || !double.IsFinite(h)) continue;
                var required = RequiredNow(h + settings.ClearanceMeters, start, gradient);
                measured = Math.Max(measured ?? required, required);
            }
            // A saved leg's maximum can be at its far end, or already behind the player.
            live = useLive && complete && measured.HasValue && samples.Count > 1 && !_temporaryFlight && settings.AutomaticCoverage
                && _obstacles is not null;
            if (measured is { } floor && (live || terrain is null || floor > terrain)) terrain = floor;
        }
        var projected = Math.Max(EstimatedHeightMeters ?? double.PositiveInfinity, terrain ?? double.NegativeInfinity);
        return (terrain, _obstacles is null ? null : BuildingFloor(_obstacles, region, settings, samples, gradient, projected));
    }

    internal static List<(double X, double Y, double AheadMeters)> PathSamples(RouteDefinition route, int index,
        MapPosition position, double mpp)
    {
        var samples = new List<(double X, double Y, double AheadMeters)>(80) { (position.X, position.Y, 0) };
        var previous = position;
        var ahead = 0.0;
        for (var i = index; i < route.Points.Count && ahead < 260; i++)
        {
            var point = route.Points[i];
            if (point.X is not { } px || point.Y is not { } py) break;
            if (point.Map is { } owner && (owner.Id != position.MapId || owner.Floor != position.Floor)) break;
            var next = position with { X = px, Y = py };
            var length = previous.DistanceTo(next) * mpp;
            if (length > .01)
            {
                var span = Math.Min(length, 260 - ahead);
                var steps = Math.Max(1, (int)Math.Ceiling(span / 4));
                for (var k = 1; k <= steps; k++)
                {
                    var t = span / length * k / steps;
                    samples.Add((previous.X + (next.X - previous.X) * t, previous.Y + (next.Y - previous.Y) * t, ahead + length * t));
                }
                ahead += span;
            }
            previous = next;
        }
        return samples;
    }

    internal bool ContinuousObstacleLift => !_temporaryFlight;

    internal TimeSpan ObstacleLiftLimit(MapPosition at, MapPosition blocked, MapPosition target, int attempt, TimeSpan maximum)
    {
        if (EstimatedHeightMeters is not { } height || !at.SameMap(blocked) || !at.SameMap(target)
            || _field is null || _fieldMap != at.MapId || CurrentLeg(route, _index, at) is null
            || WorldMapRegion.ByMapId(at.MapId) is not { } region || _flight.Speed.VerticalMetersPerSecond <= 0)
            return maximum;
        // A confirmed stall may be missing from the terrain model. The mover checks motion and overhead clearance.
        if (!_temporaryFlight) return maximum;
        var (x, y) = region.ToCanvas(blocked.X, blocked.Y);
        if (_field.HeightAt(x, y) is not { } ground || !double.IsFinite(ground)) return maximum;
        var (terrain, building) = LookAhead(at);
        var (wallTerrain, wallBuilding) = LookAhead(blocked);
        if (_obstacles is null || terrain is null || wallTerrain is null) return maximum;
        var floor = Math.Max(Math.Max(terrain.Value, building ?? terrain.Value),
            Math.Max(wallTerrain.Value, wallBuilding ?? wallTerrain.Value));
        // Backpedalling increases distance to the goal. Judge proximity at the original stall.
        var near = blocked.DistanceTo(target) <= CruiseSteering.ArrivalRadius;
        if (near && height >= floor - 1.5 && CanFlyLevel(at) && CanFlyLevel(blocked)) return TimeSpan.Zero;
        // Probe unmodelled obstacles relative to the ground, never add another full lift to a high flight.
        var probe = near ? 0 : WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters * Math.Clamp(attempt, 1, 3);
        var required = Math.Max(floor, ground + route.TerrainFlight!.ClearanceMeters + probe);
        var seconds = (required - height) / _flight.Speed.VerticalMetersPerSecond;
        return seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(maximum.TotalSeconds, seconds));
    }

    internal void ObstacleClimb(TimeSpan elapsed)
    {
        _flight.ApplyClimb(elapsed);
        _target = null;
        _keepClearUntil = context.Execution.Elapsed + TimeSpan.FromSeconds(2);
    }

    internal void Invalidate()
    {
        Release();
        _target = null;
        _baseline++;
        _eggs.Reset();
        ResetDrift();
        _blocked = null;
        _flight.Invalidate("重新定位后等待新起飞基准");
        ClearCoverage();
    }

    internal void Release()
    {
        if (_vertical is not { } key) return;
        var elapsed = HeldDuration;
        _vertical = null;
        key.Dispose();
        if (elapsed > TimeSpan.Zero)
        {
            _flight.ApplyVertical(_up, elapsed);
            context.Log($"地形{(_up ? "上升" : "下降")} 第 {_index + 1} 点，按键 {elapsed.TotalSeconds:0.##} 秒，估计海拔 {_flight.EstimatedHeightMeters:0.##}m");
        }
    }

    // Original cruise advances the target early. Keep using the terrain under the player until the turn is passed.
    internal static TerrainFlightLeg? CurrentLeg(RouteDefinition route, int index, MapPosition position)
    {
        if ((uint)index >= (uint)route.Points.Count) return null;
        var point = route.Points[index];
        if (point.Terrain is not { } leg || point.Map?.Id != position.MapId || point.Map.Floor != position.Floor) return null;
        if (index > 0 && route.Points[index - 1].Terrain is { } previous &&
            (position.X - leg.FromX) * (leg.FromX - previous.FromX) + (position.Y - leg.FromY) * (leg.FromY - previous.FromY) < 0)
            return previous;
        return leg;
    }

    private static double ScanLimit(TerrainFlightSettings settings, TerrainFlightLeg underfoot,
        TerrainFlightLeg destination, double ground)
    {
        var ceiling = Math.Min(RouteTerrainFlight.CoverageCeiling(settings,underfoot),
            RouteTerrainFlight.CoverageCeiling(settings,destination));
        var required = Math.Max(settings.RequiredRadius(underfoot),settings.RequiredRadius(destination))
            + WorldMapTerrainRoutePlanner.ArrivalReserveMeters;
        var local = ground + Math.Sqrt(Math.Max(0,settings.ScanRadiusMeters*settings.ScanRadiusMeters-required*required))
            - WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters;
        return Math.Min(ceiling,local);
    }

    internal static double ReserveFloor(TerrainFlightSettings settings, TerrainFlightLeg underfoot,
        TerrainFlightLeg destination, double ground, double requiredFloor)
    {
        if (!settings.AutomaticCoverage || !double.IsFinite(ground) || !double.IsFinite(requiredFloor)) return requiredFloor;
        var available = ScanLimit(settings,underfoot,destination,ground) - requiredFloor;
        return requiredFloor + Math.Clamp(available - 1.5,0,WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
    }

    internal readonly record struct LevelBand(double Low, double High)
    {
        // Low already includes the terrain reserve. Keep one more reserve for hysteresis.
        internal LevelBand TrimCruise() => new(Low, Math.Min(High, Low + WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters));

        internal double? Target(double height, bool? rising, bool buffered = false)
        {
            // Re-enter the interior before releasing. Do not chase a changing midpoint.
            var room = Math.Min(5,(High-Low)*.4);
            var up = Low + (buffered ? Math.Min(room, 2.5) : room);
            var down = High-room;
            if (height < Low-1.5 || rising == true && height < up-1.5) return up;
            if (height > High+.01 || rising == false && height > down+1.5) return down;
            return null;
        }
    }

    internal static LevelBand CruiseBand(TerrainFlightSettings settings, TerrainFlightLeg underfoot,
        TerrainFlightLeg destination, double ground, double hardFloor, double descentLimit = double.PositiveInfinity)
    {
        var low = ReserveFloor(settings,underfoot,destination,ground,hardFloor);
        var high = Math.Min(ScanLimit(settings,underfoot,destination,ground),
            ground + settings.ClearanceMeters + 3 * WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
        var cap = Math.Max(hardFloor, Math.Min(descentLimit, high));
        return new(Math.Min(low,cap),cap);
    }

    internal static double? DesiredHeight(TerrainFlightSettings settings, TerrainFlightLeg leg, double height, double? prior, double? localRadius = null)
    {
        var floor = leg.MaxGroundMeters + Math.Max(0, settings.ClearanceMeters - WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
        if (height < floor || prior > height + 1.5 && leg.FlightHeightMeters > height + 1.5) return leg.FlightHeightMeters;
        // Tighten descent only on gentle terrain. Keep the original stop band to avoid key chatter.
        var descentThreshold = leg.MaxGroundMeters - leg.MinGroundMeters <= PlainToleranceMeters
            ? PlainToleranceMeters : 15;
        if (height > leg.FlightHeightMeters + 1.5 && (prior < height - 1.5 || height - leg.FlightHeightMeters >= descentThreshold ||
            (localRadius ?? RouteTerrainFlight.PredictedRadius(settings, leg, height)) < settings.RequiredRadius(leg) + WorldMapTerrainRoutePlanner.ArrivalReserveMeters - 1e-6))
            return leg.FlightHeightMeters;
        return null;
    }

    internal static double? DescentOnSlope(TerrainFlightSettings settings, TerrainFlightLeg leg,
        double height, double localMax, double? prior)
    {
        if (leg.StartGroundMeters - leg.EndGroundMeters < 12 || !double.IsFinite(localMax)) return null;
        var safe = Math.Max(localMax, leg.EndGroundMeters) + settings.ClearanceMeters;
        if (safe >= leg.FlightHeightMeters || height <= safe + 1.5) return null;
        var insufficient = RouteTerrainFlight.PredictedRadius(settings, leg, height)
            < settings.RequiredRadius(leg) + WorldMapTerrainRoutePlanner.ArrivalReserveMeters;
        return height - safe >= PlainToleranceMeters || insufficient || prior < height - 1.5 ? safe : null;
    }

    private double? SlopeTarget(TerrainFlightLeg leg, MapPosition position, double height, double radiusLimit)
    {
        var settings = route.TerrainFlight!;
        if (leg.StartGroundMeters - leg.EndGroundMeters >= 12 && _field is not null && _fieldMap == position.MapId
            && WorldMapRegion.ByMapId(position.MapId) is { } region)
        {
            var radius = WorldMapTerrainRoutePlanner.CorridorHalfWidthMeters / region.MetersPerPixel;
            var low = region.ToCanvas(position.X - radius, position.Y - radius);
            var high = region.ToCanvas(position.X + radius, position.Y + radius);
            if (_field.ClippedBounds(low.X, low.Y, high.X, high.Y) is { } bounds)
            {
                var localGround = Math.Max(bounds.Maximum, leg.EndGroundMeters);
                var safe = localGround + settings.ClearanceMeters;
                if (safe < leg.FlightHeightMeters)
                {
                    if (height < safe - WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters) return safe;
                    return DescentOnSlope(settings, leg, height, bounds.Maximum, _target);
                }
            }
        }
        return DesiredHeight(settings, leg, height, _target, radiusLimit);
    }

    private readonly MountHud _hud = new();
    private TimeSpan _nextRecovery;

    internal async Task UpdateAsync(NavigationObservation observation, IContinuousKeyHold? forward, bool cruising, CancellationToken token)
    {
        var frame = observation.Frame;
        _canSprint = false;
        if (WaitingForObstacleReset)
        {
            Release();
            _target = null;
            _blocked = null;
            ClearCoverage();
            return;
        }
        if (_vertical is not null && context.Execution.Elapsed >= _holdExpiry) Release();
        if (context.Execution is AzurAssistant.Runtime.TaskPauseController pause && pause.ResumedSince(_generation)
            && _flight.EstimatedHeightMeters.HasValue && observation.Position is { } resumed
            && CurrentLeg(route, _index, resumed) is not null && pause.IsObservationCurrent(frame)
            && NavigationSession.Fresh(frame, 350))
        {
            Release();
            _target = null;
            _baseline++;
            _eggs.Reset();
            _generation = pause.Generation;
            context.Log($"暂停后恢复地形升降，沿用暂停前估计海拔 {_flight.EstimatedHeightMeters:0.#}m");
        }
        if (EstimatedHeightMeters is null && observation.Position is { } recovered && !observation.IsAnchorRelative
            && !observation.HasPendingPosition && observation.Page == NavigationPage.World
            && CurrentLeg(route, _index, recovered) is not null && context.Execution.IsObservationCurrent(frame)
            && NavigationSession.Fresh(frame, 350) && MountHud.CanRead(frame) && _hud.IsFlying(frame))
        {
            Release();
            ClearCoverage();
            if (_temporaryFlight) throw new NavigationException("临时飞行高度已失效，需重新确认落点");
            if (AllowGroundRecovery && !UnsafeLanding(recovered))
                throw new FlightHeightResetRequested("空中高度基准丢失，落地重新定高");
            if (context.Execution.Elapsed >= _nextRecovery)
            {
                context.Log("缺少有效海拔，暂缓升降并等待安全落点");
                _nextRecovery = context.Execution.Elapsed + TimeSpan.FromSeconds(3);
            }
            return;
        }
        if (EstimatedHeightMeters is not { } height || observation.Position is not { } position
            || CurrentLeg(route, _index, position) is not { } leg || observation.HasPendingPosition
            || observation.Page != NavigationPage.World || !context.Execution.IsObservationCurrent(frame)
            || !NavigationSession.Fresh(frame, 350))
        {
            Release();
            return;
        }
        _flight.Speed = speeds.Speed with { VerticalMetersPerSecond = _flight.Speed.VerticalMetersPerSecond };
        var line = GuardLayers(_index, position, height, !observation.IsAnchorRelative ? LineAt(_index,position,height) : null);
        if (line is { } guarded && !double.IsFinite(guarded.Ground))
        {
            _target = null;
            Release();
            ClearCoverage();
            if (context.Execution.Elapsed >= _nextHeightLog)
            {
                _nextHeightLog = context.Execution.Elapsed + TimeSpan.FromSeconds(3);
                context.Log($"岛下地面未知，暂停升降，估计海拔 {height:F1}m，预留净空后上限 {guarded.Ceiling:F1}m");
            }
            return;
        }
        var radius = line?.Radius ?? RouteTerrainFlight.PredictedRadius(route.TerrainFlight!, leg, height);
        double? aboveGround = line.HasValue ? height-line.Value.Ground : null;
        if (line is null && _field is not null && _fieldMap == position.MapId && WorldMapRegion.ByMapId(position.MapId) is { } region)
        {
            var canvas = region.ToCanvas(position.X, position.Y);
            if (_field.HeightAt(canvas.X, canvas.Y) is { } ground && double.IsFinite(ground))
            {
                aboveGround = height - ground;
                // Off the planned line, the actual ground may be much lower than the corridor.
                radius = Math.Min(radius, WorldMapTerrainRoutePlanner.GroundRadius(
                    route.TerrainFlight!.ScanRadiusMeters, aboveGround.Value));
            }
        }
        if (observation.IsAnchorRelative) ClearCoverage();
        else PublishCoverage(position, radius, frame);
        var settings = route.TerrainFlight!;
        var blocked = StillBlocked(position);
        var allowLive = cruising && !observation.IsAnchorRelative && !blocked && context.Execution.Elapsed >= _keepClearUntil;
        bool live;
        double descentLimit;
        double? terrain, building;
        if (line is { } path)
        {
            live = true;
            terrain = path.Floor;
            building = path.Roof;
            descentLimit = path.DescentLimit;
            _target = null;
        }
        else
        {
            var excess = height - leg.FlightHeightMeters;
            _target = SlopeTarget(leg, position, height, radius);
            if (_target is null && !observation.IsAnchorRelative && excess >= PlainToleranceMeters
                && aboveGround >= settings.ClearanceMeters + WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters)
                _target = leg.FlightHeightMeters;
            if (_target < height && aboveGround is { } clearance)
            {
                var safe = height - clearance + settings.ClearanceMeters;
                _target = height > safe + 1.5 ? Math.Max(safe, _target.Value) : null;
            }
            (terrain, building) = LookAhead(position, allowLive, out live, out descentLimit);
        }
        var ahead = terrain;
        if (building is { } buildingFloor && (ahead is null || buildingFloor > ahead)) ahead = buildingFloor;
        if (ahead is { } floor)
        {
            if (live && floor < leg.FlightHeightMeters && leg.FlightHeightMeters <= leg.MaxGroundMeters + settings.ClearanceMeters + .01)
            {
                if (_target > floor) _target = null;
                if (height - floor >= PlainToleranceMeters || _vertical is not null && !_up && height > floor + 1.5)
                    _target = floor;
            }
            if (height < floor - 1.5 || _vertical is not null && _up && height < floor)
                _target = Math.Max(_target ?? floor, floor);
            else if (_target < floor) _target = height > floor + 1.5 ? floor : null;
        }
        var clearAhead = !(ahead > leg.FlightHeightMeters + BuildingMarginMeters);
        var beforeReserve = _target;
        var extra = 0d;
        LevelBand? band = null, valleyBand = null;
        if (line is { } profile)
        {
            var hard = Math.Max(profile.Floor,profile.Roof ?? profile.Floor);
            var cap = Math.Min(profile.ScanLimit,Math.Min(profile.DescentLimit,
                profile.Ground + settings.ClearanceMeters + 3*WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters));
            var room = position.MapId == "101000" && profile.Roof > profile.Floor ? 0 :
                Math.Clamp(cap-hard-1.5,0,WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters);
            var limits = new LevelBand(hard+room,Math.Max(hard,cap));
            if (double.IsFinite(profile.Ceiling))
            {
                // Do not use a ridge beyond a narrowing passage to pull a lower flight up through the roof.
                var local = profile.Ground + 4;
                limits = new(Math.Min(local,profile.Ceiling),
                    Math.Max(Math.Min(local,profile.Ceiling),Math.Min(profile.Ceiling,Math.Min(limits.High,height))));
            }
            else if (room >= WorldMapTerrainRoutePlanner.HeightEstimateReserveMeters)
            {
                valleyBand = limits;
                limits = limits.TrimCruise();
            }
            band = limits;
            extra = Math.Max(0,limits.Low-hard);
            beforeReserve = height > hard+1.5 ? hard : null;
            _target = limits.Target(height,_vertical is null ? null : _up, buffered: valleyBand.HasValue);
            if (_vertical is null && _target < height && height <= limits.High+1.5 && height <= profile.Ceiling
                && radius >= settings.RequiredRadius(leg)+WorldMapTerrainRoutePlanner.ArrivalReserveMeters) _target=null;
            if (_target < profile.Ground + 4) _target=null;
        }
        else if (!_temporaryFlight && settings.AutomaticCoverage && !observation.IsAnchorRelative
            && !blocked && context.Execution.Elapsed >= _keepClearUntil && _obstacles is not null
            && aboveGround is { } aglNow && ahead is { } hardFloor
            && route.Points[_index].Terrain is { } destination)
        {
            var groundNow = height-aglNow;
            bool Adjacent(int i) => (uint)i < (uint)route.Points.Count && route.Points[i] is
                { Terrain:not null, Action:null, TeleportId:null, Map:{ } m } && m.Id==position.MapId
                && m.Floor==position.Floor && m.CoordinateVersion==position.CoordinateVersion;
            if (Adjacent(_index-1) || Adjacent(_index+1))
            {
                // A changing ground sample must not cancel level flight within the usable scan band.
                var limits = CruiseBand(settings,leg,destination,groundNow,Math.Max(hardFloor,groundNow+settings.ClearanceMeters),
                    live ? descentLimit : double.PositiveInfinity);
                band = limits;
                extra = limits.Low-hardFloor;
                _target = limits.Target(height, _vertical is null ? null : _up);
                if (_vertical is null && _target < height && height <= limits.High + 1.5
                    && radius >= settings.RequiredRadius(leg) + WorldMapTerrainRoutePlanner.ArrivalReserveMeters)
                    _target = null;
            }
            else if (hardFloor - groundNow > settings.ClearanceMeters + 2)
            {
                var buffered = ReserveFloor(settings,leg,destination,groundNow,hardFloor);
                extra = buffered-hardFloor;
                if (height < buffered-1.5 || _vertical is not null && _up && height < buffered)
                    _target = Math.Max(_target ?? buffered,buffered);
                else if (_target < buffered) _target = height > buffered+1.5 ? buffered : null;
            }
        }
        var ceiling = _target > height && ClimbBlocked(position, .8);
        if (ceiling) _target = null;
        var protectedClimb = _target < height && (blocked || context.Execution.Elapsed < _keepClearUntil);
        if (protectedClimb) _target = null;
        var now = context.Execution.Elapsed;
        var adequate = radius >= route.TerrainFlight!.RequiredRadius(leg) + WorldMapTerrainRoutePlanner.ArrivalReserveMeters;
        var relief = leg.MaxGroundMeters - leg.MinGroundMeters;
        var balance = _flight.AppliedDescendSeconds - _flight.AppliedClimbSeconds;
        _baseDescent = Math.Min(_baseDescent, balance);
        var netDown = balance - _baseDescent + (_vertical is not null && !_up ? HeldDuration.TotalSeconds : 0);
        var speed = _flight.Speed.VerticalMetersPerSecond;
        var descentGoal = line.HasValue ? _target : band is not null && _target is null ? null : beforeReserve;
        // Optional trimming alone must not turn a short descent into a valley landing.
        if (valleyBand is { } original && _target < height)
            descentGoal = original.Target(height, _vertical is null ? null : _up);
        var remaining = descentGoal is { } lower && lower < height && speed > 0 ? (height - lower) / speed : 0;
        var aheadSeconds = line is { } upcoming && speed>0 ? upcoming.Forecast/speed : 0;
        if (_target < height && (valleyBand is null || descentGoal < height)) remaining = Math.Max(remaining,aheadSeconds);
        var repeated = _valleyStart is not null;
        if (!_temporaryFlight && !observation.IsAnchorRelative && aboveGround is { } aglHere)
            repeated = SameDescent(position,height-aglHere,aheadSeconds,_flight.Speed.HorizontalMetersPerSecond);
        if (!_temporaryFlight && !repeated && !observation.IsAnchorRelative && aboveGround.HasValue
            && !blocked && now >= _keepClearUntil && ahead <= height + 1.5 && remaining >= 5
            && AllowValleyLanding && (cruising || forward is not null) && _index != _lastLandingIndex
            && CanRebase(position))
        {
            token.ThrowIfCancellationRequested();
            _lastLandingIndex = _index;
            Release();
            context.Log($"长降复核：已净降 {netDown:0.##} 秒，预计剩余 {remaining:0.##} 秒，当前可落地，制动复核");
            throw new ValleyLanding(position, remaining);
        }
        if (_target < height && _vertical is null && adequate && relief <= PlainToleranceMeters)
        {
            if (_lastGentle is null || now - _lastGentle > TimeSpan.FromSeconds(.8)) _gentleSince = now;
            _lastGentle = now;
            if (WaitForGentleSlope(height - _target.Value, relief, adequate, now - _gentleSince!.Value)) _target = null;
        }
        else _lastGentle = null;
        _canSprint = !_temporaryFlight && !ceiling && !blocked && cruising && forward is null && speeds.Checked
            && _vertical is null && _target is null && !observation.IsAnchorRelative && now >= _keepClearUntil
            && adequate && aboveGround >= settings.ClearanceMeters
            && _index + 1 < route.Points.Count && route.Points[_index + 1].Terrain is { } next
            && (band is { } level
                ? height >= level.Low - 1.5 && height <= level.High && ahead <= height - BuildingMarginMeters
                    && (line?.Straight ?? (SprintClear(settings, leg, height) && SprintClear(settings, next, height)))
                : clearAhead && relief <= PlainToleranceMeters && next.MaxGroundMeters - next.MinGroundMeters <= PlainToleranceMeters
                    && Math.Abs(next.FlightHeightMeters - height) <= PlainToleranceMeters);
        if (context.Execution.Elapsed >= _nextHeightLog)
        {
            _nextHeightLog = context.Execution.Elapsed + TimeSpan.FromSeconds(3);
            var action = ceiling ? "上方净空不足，暂停抬升" : protectedClimb ? "复飞或避障保护" : _target is null ? "平飞" : _target > height ? "上升" : "下降";
            var agl = aboveGround is { } h ? $"{h:0.#}m" : "未知";
            var buildingNote = building is { } b && height < b - 1.5 ? $"，建筑避让目标 {b:0.#}m" : "";
            var terrainNote = terrain is { } t ? $"，地形前瞻 {t:0.#}m{(live ? "（实测走廊）" : "（保守）")}" : "";
            var bufferNote = band is { } range ? $"，平飞区间 {range.Low:0.#}–{range.High:0.#}m，留高 {extra:0.#}m，保留覆盖 {settings.RequiredRadius(leg)+WorldMapTerrainRoutePlanner.ArrivalReserveMeters:0.#}m"
                : extra > 0 ? $"，扫描留高 {extra:0.#}m" : "";
            context.Log($"地形巡航 第 {_index + 1} 点 ({position.X:0.#}, {position.Y:0.#}) 估计离地 {agl}，海拔 {height:0.#}m，计划 {leg.FlightHeightMeters:0.#}m{terrainNote}{bufferNote}，净下降按键 {netDown:0.#} 秒，预计覆盖半径 {radius:0.#}m，{action}{buildingNote}");
        }
        if (_target is null)
        {
            Release();
            if (cruising && !speeds.Checked) _check.Observe(frame);
            return;
        }
        // Give long descents a fresh key-down after a frame boundary. Do not
        // integrate vertical movement during the released interval.
        if (_vertical is not null && !_up && _target.Value < height && now - _started >= TimeSpan.FromSeconds(2.4))
        {
            Release();
            return;
        }
        var up = _target.Value > height;
        if (_vertical is not null && (forward is not null || up != _up)) Release();
        var key = up ? GameKey.Jump : GameKey.MovementMode;
        try
        {
            if (forward is not null)
            {
                // Short secondary taps leave W held by the original navigator.
                var delta = Math.Abs(_target.Value - height);
                var pulse = up ? .18 : delta >= PlainToleranceMeters && !observation.IsAnchorRelative
                    && aboveGround >= settings.ClearanceMeters + PlainToleranceMeters ? .22 : .08;
                var duration = TimeSpan.FromSeconds(Math.Min(pulse, delta / _flight.Speed.VerticalMetersPerSecond));
                var sent = context.Execution.Elapsed;
                await forward.TapAsync(frame, key, token, duration);
                var elapsed = context.Execution.Elapsed - sent;
                if (_generation == context.Execution.Generation && elapsed > TimeSpan.Zero)
                {
                    var applied = elapsed <= duration + TimeSpan.FromMilliseconds(50) ? elapsed : duration;
                    _flight.ApplyVertical(up, applied);
                    context.Log($"地形{(up ? "上升" : "下降")} 第 {_index + 1} 点，补键 {applied.TotalSeconds:0.###} 秒，估计海拔 {_flight.EstimatedHeightMeters:0.##}m");
                }
            }
            else if (cruising && _vertical is null)
            {
                _vertical = await context.Input.BeginKeyHoldAsync(frame, key, token);
                _started = context.Execution.Elapsed;
                _up = up;
            }
            else if (_vertical is not null) await _vertical.RefreshAsync(frame, token);
            if (_vertical is not null)
            {
                var valid = TimeSpan.FromMilliseconds(800) - NavigationSession.Age(frame);
                _holdExpiry = context.Execution.Elapsed + (valid > TimeSpan.Zero ? valid : TimeSpan.Zero);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is ObservationInvalidatedException or MovementFrameTimeoutException)
        {
            Release();
            _target = null;
        }
    }

    internal void ClearCoverage() => OnCoverageCleared();
    internal void RecordScan() => OnScan();

    partial void OnCoverageCleared();
    partial void PublishCoverage(MapPosition position, double radius, FrameSnapshot frame);
    partial void OnScan();
    partial void DetachObservation();
    partial void DisposeCoverage();

    public void Dispose()
    {
        DetachObservation();
        try { Release(); }
        finally
        {
            try { _check.Dispose(); }
            finally { DisposeCoverage(); }
        }
    }
}
