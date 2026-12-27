using System.IO;
using System.Text.Json.Serialization;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Navigation.Terrain;

namespace AzurAssistant.Features.Routes;

public sealed record TerrainFlightSettings(double ScanRadiusMeters = 83, double GroundRadiusMeters = 60,
    double ClearanceMeters = 10, double TakeoffHeightMeters = 5, bool AutomaticCoverage = false)
{
    internal const double MinimumAutomaticGroundRadiusMeters = 1;
    internal double RequiredRadius(TerrainFlightLeg leg) => AutomaticCoverage
        ? Math.Min(GroundRadiusMeters, leg.GroundRadiusMeters - FlightTerrainRoutePlanner.ArrivalReserveMeters)
        : GroundRadiusMeters;

    internal void Validate()
    {
        if (!Finite(ScanRadiusMeters, .1, 5000)
            || !Finite(GroundRadiusMeters, AutomaticCoverage ? MinimumAutomaticGroundRadiusMeters : .1, ScanRadiusMeters)
            || !Finite(ClearanceMeters, 0, 1000) || !Finite(TakeoffHeightMeters, .1, 1000))
            throw new InvalidDataException("地形飞行扫描半径、地面覆盖、净空或起飞偏置无效。");
    }
    internal static bool Finite(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
}

public sealed record TerrainFlightLeg([property: JsonRequired] double FromX, [property: JsonRequired] double FromY,
    [property: JsonRequired] double StartGroundMeters, [property: JsonRequired] double EndGroundMeters,
    [property: JsonRequired] double FlightHeightMeters, [property: JsonRequired] double MinGroundMeters,
    [property: JsonRequired] double MaxGroundMeters, [property: JsonRequired] double GroundRadiusMeters);

public readonly record struct FlightVelocity(double HorizontalMetersPerSecond, double VerticalMetersPerSecond)
{
    private void Validate()
    {
        if (!double.IsFinite(HorizontalMetersPerSecond) || HorizontalMetersPerSecond < 0
            || !double.IsFinite(VerticalMetersPerSecond) || VerticalMetersPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(HorizontalMetersPerSecond));
    }
    public double Resultant { get { Validate(); return Math.Sqrt(HorizontalMetersPerSecond * HorizontalMetersPerSecond + VerticalMetersPerSecond * VerticalMetersPerSecond); } }
    public double ClimbGradient { get { Validate(); return HorizontalMetersPerSecond == 0 ? double.PositiveInfinity : VerticalMetersPerSecond / HorizontalMetersPerSecond; } }
    public double HorizontalLeadForDeltaHeight(double deltaHeightMeters)
    {
        Validate();
        if (!double.IsFinite(deltaHeightMeters)) throw new ArgumentOutOfRangeException(nameof(deltaHeightMeters));
        return deltaHeightMeters == 0 ? 0 : VerticalMetersPerSecond == 0 ? double.PositiveInfinity
            : Math.Abs(deltaHeightMeters) * HorizontalMetersPerSecond / VerticalMetersPerSecond;
    }
}

internal sealed class TerrainObservationException(string reason) : NavigationException(reason);

internal class TerrainFlightEstimateLostException(string reason)
    : NavigationException("地形飞行高度估计已失效：" + reason + "；请从路线传送基准重新运行，勿从中途断点续跑。")
{
    internal string Detail { get; } = reason;
}

/// <summary>Open-loop height estimate from a completed teleport and a new takeoff, never a height sensor.</summary>
internal sealed class RouteTerrainFlight(TerrainFlightSettings settings)
{
    private double? _pendingGround;
    private int _generation;
    private string _reason = "尚未完成传送后的新起飞";
    internal double? EstimatedHeightMeters { get; private set; }
    internal double AppliedClimbSeconds { get; private set; }
    internal double AppliedDescendSeconds { get; private set; }
    private readonly MountHud _hud = new();

    internal double? ClimbBeforeTravel(TerrainFlightLeg leg)
    {
        // The nominal altitude includes the model reserve. Do not chase it on every minor rise.
        var margin = Math.Max(0, settings.ClearanceMeters - FlightTerrainRoutePlanner.HeightEstimateReserveMeters);
        return EstimatedHeightMeters is { } height && height < leg.MaxGroundMeters + margin
            ? leg.FlightHeightMeters : null;
    }

    internal double CruiseRadiusMeters(TerrainFlightLeg leg)
    {
        if (EstimatedHeightMeters is not { } height || ClimbBeforeTravel(leg) is not null) return 0;
        var spare = PredictedRadius(settings, leg, height) - settings.RequiredRadius(leg);
        if (spare + 1e-6 < FlightTerrainRoutePlanner.ArrivalReserveMeters) return 0;
        return Math.Min(FlightTerrainRoutePlanner.CorridorHalfWidthMeters, spare);
    }

    internal static bool RetryBeforeTeleport(Exception ex, int retries) => retries < 3
        && ex is ObservationInvalidatedException or ForegroundLostException or NavigationWaitTimeoutException;

    internal double? DescentAfterArrival(TerrainFlightLeg leg, double arrivalError)
    {
        if (!double.IsFinite(arrivalError) || arrivalError < 0 || arrivalError > FlightTerrainRoutePlanner.ArrivalReserveMeters)
            throw new TerrainObservationException("未确认进入扫描点，保持高度重新定位");
        if (EstimatedHeightMeters is not { } height || height <= leg.FlightHeightMeters) return null;
        if (PredictedRadius(settings, leg, height) - arrivalError + 1e-6 >= settings.RequiredRadius(leg)) return null;
        // The saved corridor includes the endpoint and a 3 m margin around it.
        return Math.Max(leg.FlightHeightMeters, leg.MaxGroundMeters + settings.ClearanceMeters);
    }

    internal double ClimbAfterBlock(TerrainFlightLeg leg, int attempts)
    {
        if (attempts >= 3) throw new NavigationException("本点已尝试三次抬升仍然受阻，停止继续顶墙");
        var height = EstimatedHeightMeters!.Value;
        return height + Math.Clamp(leg.FlightHeightMeters - height, 8, 12);
    }

    internal static readonly FlightVelocity DefaultSpeed = new(7.35, 5.5);
    internal FlightVelocity Speed { get; set; } = DefaultSpeed;

    internal void RecordTeleport(double groundMeters, int generation)
    {
        Invalidate("传送后尚未建立起飞基准");
        _pendingGround = groundMeters;
        _generation = generation;
    }

    internal void EstablishAfterTakeoff(int generation)
    {
        if (_pendingGround is not { } ground || generation != _generation)
            Fail("起飞缺少本轮传送地面基准或起飞期间已中断");
        EstimatedHeightMeters = _pendingGround!.Value + settings.TakeoffHeightMeters;
        _pendingGround = null;
    }

    internal void ContinueAirborne(double height, int generation)
    {
        if (!double.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(height));
        _generation = generation;
        _pendingGround = null;
        _suspectFrame = null;
        EstimatedHeightMeters = height;
    }

    internal void Require(int generation)
    {
        if (generation != _generation) Fail("执行代际已变化，旧持键积分失去基准");
        if (EstimatedHeightMeters is null) throw new TerrainFlightEstimateLostException(_reason);
    }

    internal void Invalidate(string reason)
    {
        EstimatedHeightMeters = null;
        _pendingGround = null;
        _suspectFrame = null;
        _reason = reason;
    }

    internal void Fail(string reason)
    {
        Invalidate(reason);
        throw new TerrainFlightEstimateLostException(reason);
    }

    internal TimeSpan VerticalDuration(double deltaMeters)
    {
        var seconds = Math.Abs(deltaMeters) / Speed.VerticalMetersPerSecond;
        if (!double.IsFinite(seconds) || seconds > 180) Fail("计划升降超过单次180秒估计上限");
        return TimeSpan.FromSeconds(seconds);
    }

    internal void CorrectHeight(double delta)
    {
        if (EstimatedHeightMeters is { } height && double.IsFinite(delta)) EstimatedHeightMeters = height + delta;
    }

    internal void ApplyClimb(TimeSpan elapsed) => ApplyVertical(true, elapsed);

    internal void ApplyVertical(bool ascend, TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (ascend) AppliedClimbSeconds += elapsed.TotalSeconds;
        else AppliedDescendSeconds += elapsed.TotalSeconds;
        if (EstimatedHeightMeters is { } height)
            EstimatedHeightMeters = height + (ascend ? 1 : -1) * elapsed.TotalSeconds * Speed.VerticalMetersPerSecond;
    }

    internal bool CanRetryObservation(Exception error, int generation, int retries) =>
        EstimatedHeightMeters is not null && generation == _generation && retries < 3
        && error is TerrainObservationException or NavigationWaitTimeoutException or MinimapUnavailableException
            or ObservationInvalidatedException or MovementFrameTimeoutException;

    internal void ObserveWorld(NavigationObservation observation, int generation)
    {
        if (EstimatedHeightMeters is null || observation.Page != NavigationPage.World) return;
        Require(generation);
        if (MountHud.CanRead(observation.Frame)) CheckMount(_hud.Read(observation.Frame), observation.Frame.Id);
    }

    private long? _suspectFrame;
    private MountHud.State _suspectState;

    internal void CheckMount(MountHud.State state, long frameId)
    {
        if (state == MountHud.State.Flying)
        {
            _suspectFrame = null;
            return;
        }
        if (state is MountHud.State.Unknown) return;
        if (state is MountHud.State.Ground or MountHud.State.OnFoot && state == _suspectState
            && _suspectFrame is { } previous && frameId > previous)
            Fail($"复核后仍显示{(state == MountHud.State.Ground ? "地面坐骑" : "步行")}，飞行基准已改变");
        _suspectFrame = frameId;
        _suspectState = state;
        throw new TerrainObservationException($"飞行标识暂不明确（{state}）");
    }

    internal static double CorridorDistanceMeters(TerrainFlightLeg leg, MapPosition target, MapPosition current)
    {
        if (!current.SameMap(target)) return double.PositiveInfinity;
        var dx = target.X - leg.FromX;
        var dy = target.Y - leg.FromY;
        var lengthSquared = dx * dx + dy * dy;
        var projection = lengthSquared <= 1e-12 ? 0 : Math.Clamp(((current.X - leg.FromX) * dx + (current.Y - leg.FromY) * dy) / lengthSquared, 0, 1);
        var x = current.X - (leg.FromX + dx * projection);
        var y = current.Y - (leg.FromY + dy * projection);
        return Math.Sqrt(x * x + y * y) * (FlightRegion.ByMapId(target.MapId)?.MetersPerPixel ?? 2100.0 / FlightRegion.CanvasSize);
    }

    private static double ScanGapSquared(TerrainFlightSettings settings, TerrainFlightLeg leg)
    {
        // Schema 6 stores the strip radius after deducting the segment length. Recover that deduction once.
        var planned = leg.FlightHeightMeters - leg.MinGroundMeters + FlightTerrainRoutePlanner.HeightEstimateReserveMeters;
        return Math.Max(0, settings.ScanRadiusMeters * settings.ScanRadiusMeters - planned * planned
            - leg.GroundRadiusMeters * leg.GroundRadiusMeters);
    }

    internal static double CoverageCeiling(TerrainFlightSettings settings, TerrainFlightLeg leg)
    {
        var required = settings.RequiredRadius(leg) + FlightTerrainRoutePlanner.ArrivalReserveMeters;
        var vertical2 = settings.ScanRadiusMeters * settings.ScanRadiusMeters - ScanGapSquared(settings,leg) - required * required;
        return leg.MinGroundMeters + Math.Sqrt(Math.Max(0, vertical2)) - FlightTerrainRoutePlanner.HeightEstimateReserveMeters;
    }

    internal static double PredictedRadius(TerrainFlightSettings settings, TerrainFlightLeg leg, double estimatedHeight)
    {
        var vertical = Math.Max(Math.Abs(estimatedHeight - leg.MinGroundMeters), Math.Abs(estimatedHeight - leg.MaxGroundMeters))
            + FlightTerrainRoutePlanner.HeightEstimateReserveMeters;
        var available = settings.ScanRadiusMeters * settings.ScanRadiusMeters - vertical * vertical - ScanGapSquared(settings, leg);
        return Math.Min(leg.GroundRadiusMeters, Math.Sqrt(Math.Max(0, available)));
    }

    internal static double GroundAfterTeleport(RouteDefinition route, int index)
    {
        for (var i = index + 1; i < route.Points.Count && route.Points[i].TeleportId is null; i++)
            if (route.Points[i].Terrain is { } leg) return leg.StartGroundMeters;
        throw new TerrainFlightEstimateLostException("传送后缺少GLB落点地面采样");
    }

    internal static void ValidateRoute(RouteDefinition route, IReadOnlyList<NavigationMap> maps)
    {
        var legs = route.Points.Where(p => p.Terrain is not null).ToArray();
        if (route.TerrainFlight is not { } settings)
        {
            if (legs.Length > 0) throw new InvalidDataException("地形腿缺少路线TerrainFlight设置。");
            return;
        }
        if (route.CharacterSwitchEnabled != true)
            throw new InvalidDataException("地形飞行需要开启定时切换角色以在巡航期间触发扫描。");
        if (legs.Length == 0) throw new InvalidDataException("地形飞行路线至少需要一条地形腿。");
        RouteMap? previousMap = null;
        double? previousX = null, previousY = null, previousGround = null;
        var teleported = false;
        var flyingMount = false;
        foreach (var point in route.Points)
        {
            if (point.TeleportId is not null)
            {
                if (point.Terrain is not null || point.Landing is not { } landing)
                    throw new InvalidDataException("地形飞行传送需要显式落点且不可附带地形腿。");
                previousMap = landing.Map;
                previousX = landing.X; previousY = landing.Y; previousGround = null;
                teleported = true; flyingMount = false;
                continue;
            }
            if (point.Action is { } action)
            {
                if (point.Terrain is not null) throw new InvalidDataException("动作步骤不可附带地形腿。");
                if (action.Kind != "wait" && !(action.Kind == "mount" && action.MountType == "flying"))
                    throw new InvalidDataException("地形路线仅支持传送、飞行起飞、等待及地形腿；独立动作请先重新生成高度计划。");
                if (action.Kind == "mount") flyingMount = action.MountType == "flying";
                if (action.Kind == "dismount") flyingMount = false;
                continue;
            }
            if (point.Terrain is not { } leg || !teleported || !flyingMount)
                throw new InvalidDataException("地形飞行移动需要传送基准、飞行坐骑动作及逐腿地形数据。");
            if (point.Map != previousMap || previousX is not { } x || previousY is not { } y
                || Math.Abs(leg.FromX - x) > .01 || Math.Abs(leg.FromY - y) > .01)
                throw new InvalidDataException("地形腿起点与上一步坐标或传送落点不连续。");
            var map = maps.Single(m => m.Id == point.Map!.Id);
            if (!TerrainFlightSettings.Finite(leg.FromX, 0, map.Width - 1e-6)
                || !TerrainFlightSettings.Finite(leg.FromY, 0, map.Height - 1e-6)
                || !TerrainFlightSettings.Finite(leg.MinGroundMeters, -100000, 100000)
                || !TerrainFlightSettings.Finite(leg.MaxGroundMeters, leg.MinGroundMeters, 100000)
                || !TerrainFlightSettings.Finite(leg.StartGroundMeters, leg.MinGroundMeters, leg.MaxGroundMeters)
                || !TerrainFlightSettings.Finite(leg.EndGroundMeters, leg.MinGroundMeters, leg.MaxGroundMeters)
                || !TerrainFlightSettings.Finite(leg.FlightHeightMeters, leg.MaxGroundMeters + settings.ClearanceMeters - 1e-6, 100000)
                || !TerrainFlightSettings.Finite(leg.GroundRadiusMeters, settings.AutomaticCoverage
                    ? TerrainFlightSettings.MinimumAutomaticGroundRadiusMeters + FlightTerrainRoutePlanner.ArrivalReserveMeters
                    : settings.GroundRadiusMeters, settings.ScanRadiusMeters)
                || previousGround is { } before && Math.Abs(before - leg.StartGroundMeters) > .01)
                throw new InvalidDataException("地形腿高度、净空、走廊范围或地面半径无效。");
            var vertical = Math.Max(Math.Abs(leg.FlightHeightMeters - leg.MinGroundMeters), Math.Abs(leg.FlightHeightMeters - leg.MaxGroundMeters));
            if (vertical * vertical + leg.GroundRadiusMeters * leg.GroundRadiusMeters > settings.ScanRadiusMeters * settings.ScanRadiusMeters + 1e-4)
                throw new InvalidDataException("地形腿预测地面覆盖超出球形扫描半径。");
            previousX = point.X; previousY = point.Y; previousGround = leg.EndGroundMeters;
        }
    }
}
