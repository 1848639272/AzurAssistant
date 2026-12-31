using AzurAssistant.Game.Navigation.Terrain;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

// Only the immutable map data and speed profile survive a trip. Each flight owns its height estimate.
internal sealed class KiboTravel(TaskContext context)
{
    private static readonly ConditionalWeakTable<TaskContext, KiboTravel> Runs = new();
    internal static KiboTravel For(TaskContext context) => Runs.GetValue(context, c => new(c));
    private readonly RouteMountSpeeds _speeds = new();
    private readonly Dictionary<string, Surface> _maps = [];
    private static readonly TerrainFlightSettings Settings = new(AutomaticCoverage: true);

    internal sealed record Surface(WorldMapRegion Region, FlightHeightField Field, FlightSolidObstacles Buildings)
    {
        private bool Clear(double x, double y, double radiusMeters)
        {
            var (cx, cy) = Region.ToCanvas(x, y);
            if (Field.HeightAt(cx, cy) is not { } ground || !double.IsFinite(ground)) return false;
            var r = radiusMeters / Region.MetersPerPixel;
            var top = Buildings.MaxTop(cx - r, cy - r, cx + r, cy + r,
                ground + Settings.TakeoffHeightMeters + Settings.ClearanceMeters);
            return !top.HasValue || top <= ground + 2;
        }

        internal bool SafeLanding(MapPosition fix) => Valid(fix, Region) && Clear(fix.X, fix.Y, 10);

        internal bool SafeStationaryLanding(MapPosition fix)
        {
            if (!Valid(fix,Region) || !Clear(fix.X,fix.Y,4)) return false;
            var (x,y)=Region.ToCanvas(fix.X,fix.Y);
            var r=4 / Region.MetersPerPixel;
            return Field.HeightAt(x,y) is { } ground && double.IsFinite(ground)
                && !Buildings.IntersectsOverhead(x-r,y-r,x+r,y+r,ground,ground+15);
        }

        internal bool ResumeCorridor(MapPosition from, MapPosition to)
        {
            if (!from.SameMap(to) || !Valid(from,Region) || !Valid(to,Region)
                || !AirWallZones.IsClearPath([(from.X,from.Y),(to.X,to.Y)],from.MapId)
                || KiboSightline.Ground(this,from) is not {} baseHeight) return false;
            var length = from.DistanceTo(to)*Region.MetersPerPixel;
            if (!double.IsFinite(length) || length > 14) return false;
            var steps = Math.Max(1,(int)Math.Ceiling(length));
            var (ox,oy)=Region.ToCanvas(from.X,from.Y);
            var footprint=1/Region.MetersPerPixel;
            var previousTop=Buildings.MaxTop(ox-footprint,oy-footprint,ox+footprint,oy+footprint,double.NegativeInfinity) ?? baseHeight;
            for (int i=1;i<=steps;i++)
            {
                var x=from.X+(to.X-from.X)*i/steps;
                var y=from.Y+(to.Y-from.Y)*i/steps;
                var (cx,cy)=Region.ToCanvas(x,y);
                var r=1/Region.MetersPerPixel;
                var top=Buildings.MaxTop(cx-r,cy-r,cx+r,cy+r,double.NegativeInfinity) ?? baseHeight;
                if (Field.HeightBounds(cx-r,cy-r,cx+r,cy+r) is not {} band || band.Maximum>baseHeight+2
                    || top>Math.Max(baseHeight+2,previousTop) || Buildings.IntersectsOverhead(cx-r,cy-r,cx+r,cy+r,band.Minimum,Math.Max(previousTop,baseHeight)+15)) return false;
                previousTop=top;
            }
            return true;
        }

        internal MapPosition? ResumePad(MapPosition from,MapPosition goal)
        {
            if (!from.SameMap(goal) || !Valid(from,Region)) return null;
            if (SafeStationaryLanding(from)) return from;
            var bearing = from==goal ? 0 : CaptureCameraSteering.Bearing(from,goal);
            for (int meters=2;meters<=12;meters+=2)
            for (int i=0;i<24;i++)
            {
                var angle=(bearing+((i+1)/2)*(i%2==0 ? -15 : 15))*Math.PI/180;
                var p=new MapPosition(from.MapId,from.Floor,from.CoordinateVersion,
                    from.X+meters*Math.Cos(angle)/Region.MetersPerPixel,
                    from.Y+meters*Math.Sin(angle)/Region.MetersPerPixel);
                if (SafeStationaryLanding(p) && Clear(p.X,p.Y,5) && ResumeCorridor(from,p)) return p;
            }
            return null;
        }

        internal bool CrossesBuilding(MapPosition from, MapPosition to)
        {
            var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) * Region.MetersPerPixel / FlightTerrainRoutePlanner.ProbeStepMeters));
            for (var i = 0; i <= steps; i++)
            {
                var t = (double)i / steps;
                if (!Clear(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t,
                    FlightTerrainRoutePlanner.CorridorHalfWidthMeters)) return true;
            }
            return false;
        }

        internal RoutePoint[] Plan(MapPosition from, MapPosition to)
        {
            if (!from.SameMap(to) || !Valid(from, Region) || !Valid(to, Region))
                throw new NavigationException("临时飞行坐标无效");
            var map = new RouteMap(from.MapId, from.Floor, from.CoordinateVersion);
            try
            {
                // No planner detours: only the original air-wall-checked segment is permitted.
                var plan = FlightTerrainRoutePlanner.Plan(FlightRegion.ByMapId(Region.MapId)!, [(to.X, to.Y)], (from.X, from.Y), Settings,
                    Field.HeightAt, heightBounds: Field.ClippedBounds);
                return plan.Samples.Select(p => new RoutePoint("临时飞行", p.X, p.Y, map) { Terrain = p.Leg }).ToArray();
            }
            catch (InvalidDataException ex) { throw new NavigationException("临时飞行地形采样失败：" + ex.Message); }
        }
    }

    internal Surface? Map(string mapId)
    {
        if (mapId == "200000") return null;
        if (_maps.TryGetValue(mapId, out var cached)) return cached;
        try
        {
            if (WorldMapRegion.ByMapId(mapId) is not { } region || !TerrainPacks.Installed(mapId))
                throw new CaptureResourceException("缺少室外地形或建筑数据");
            var surface = TerrainPacks.Open(mapId);
            return _maps[mapId] = new(region, surface.Field, surface.Obstacles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { throw new CaptureResourceException("临时移动地图数据读取失败：" + ex.Message); }
    }

    private static bool Valid(MapPosition p, WorldMapRegion region) => p.MapId == region.MapId && p.Floor == 0
        && p.X >= 0 && p.Y >= 0 && p.X < region.ImageSize && p.Y < region.ImageSize;

    internal static MapPosition Fix(NavigationObservation world, MapPosition goal)
    {
        if (world is not { Page: NavigationPage.World, Position: { } fix, HasPendingPosition: false, IsAnchorRelative: false })
            throw new MinimapUnavailableException("临时移动缺少独立定位");
        if (!fix.SameMap(goal) || WorldMapRegion.ByMapId(goal.MapId) is not { } region || !Valid(fix, region) || !Valid(goal, region))
            throw new NavigationException("临时移动未确认同图位置");
        return fix;
    }

    // Height samples do not become extra stopping points or advance the actual route.
    internal static int Leg(IReadOnlyList<RoutePoint> points, MapPosition fix)
    {
        var index = 0;
        while (index + 1 < points.Count)
        {
            var point = points[index];
            var leg = point.Terrain!;
            var x = point.X!.Value;
            var y = point.Y!.Value;
            if ((fix.X - x) * (x - leg.FromX) + (fix.Y - y) * (y - leg.FromY) < 0) break;
            index++;
        }
        return index;
    }

    private static void CheckPath(MapPosition from, MapPosition to)
    {
        if (!from.SameMap(to) || !AirWallZones.IsClearPath([(from.X, from.Y), (to.X, to.Y)], to.MapId))
            throw new NavigationException("临时移动直线穿过空气墙");
    }

    internal sealed class AirLeg(CruiseAltitude.AirborneFix? height)
    {
        internal CruiseAltitude.AirborneFix? Height { get; set; } = height;
        internal bool Returning { get; set; }
        internal bool ResumeRoute { get; init; }
        internal MapPosition? Target { get; set; }
        internal double StopMeters { get; set; }
    }

    internal async Task<NavigationObservation> MoveAsync(NavigationSession session, CaptureRouteMount mount,
        NavigationObservation at, MapPosition goal, bool fly, CancellationToken token, bool hunt = false, CaptureRouteMarkers? markers = null,
        AirLeg? air = null)
    {
        token.ThrowIfCancellationRequested();
        var from = Fix(at, goal);
        List<(double X, double Y)> path = hunt ? AirWallZones.Avoid([(from.X, from.Y), (goal.X, goal.Y)], goal.MapId)
            : [(from.X, from.Y), (goal.X, goal.Y)];
        if (path.Count < 2 || path[0] != (from.X, from.Y) || path[^1] != (goal.X, goal.Y)
            || !AirWallZones.IsClearPath(path, goal.MapId)) throw new NavigationException("临时移动路径被空气墙阻挡");
        var region = WorldMapRegion.ByMapId(goal.MapId)!;
        var targets = path.Skip(1).Select(p => goal with { X = p.X, Y = p.Y }).ToArray();
        if (targets.Any(p => !Valid(p, region))) throw new NavigationException("绕行点超出地图范围");
        var surface = Map(goal.MapId);
        token.ThrowIfCancellationRequested();
        fly |= session.Flying;
        for (var i = 0; !fly && surface is not null && i < targets.Length; i++)
            fly = surface.CrossesBuilding(i == 0 ? from : targets[i - 1], targets[i]);
        if (fly && surface is null) throw new NavigationException("当前地图没有飞行地形数据");
        if (fly && air is null && !surface!.SafeLanding(goal)) throw new NavigationException("临时飞行落点靠近建筑或缺少地形");
        var points = new List<RoutePoint>();
        if (fly)
        {
            _speeds.UseForResume();
            points.AddRange(surface!.Plan(from, targets[0]));
        }
        using var altitude = fly ? new CruiseAltitude(new RouteDefinition(RouteDefinition.TerrainFlightSchema,
            "奇波临时飞行", points[0].Map!, null, points) { TerrainFlight = Settings }, context, _speeds, token,
            goal.MapId, surface!.Field, surface.Buildings) : null;
        var previousRadius = session.FlightAcceptancePixels;
        session.Altitude = altitude;
        try
        {
            if (air is not null) session.FlightAcceptancePixels = air.ResumeRoute
                ? NavigationSession.FlightArrivalRadius : (air.Returning ? 7 : 2) / region.MetersPerPixel;
            if (altitude is not null)
            {
                altitude.Select(0);
                if (session.Flying && !(air?.Height is { } fix && altitude.ContinueFlight(fix, from)))
                {
                    if (air is not null) throw new NavigationException("悬停接近时缺少可信高度，保持骑乘");
                    context.Log("空中换线缺少有效高度，先确认安全落点再起飞");
                    at = await LandAsync(session, mount, at, from, token);
                    from = Fix(at, goal);
                }
                if (!session.Flying)
                {
                    if (!await mount.TryRestoreFlightAsync(goal.MapId, token, recheckOnFocus: air?.ResumeRoute == true)) throw new NavigationException("临时移动未确认起飞");
                    at = await session.PrepareRouteAsync(token, goal.MapId);
                    from = Fix(at, goal);
                    if (!mount.Flying(at.Frame)) throw new NavigationException("临时移动起飞后未确认飞行状态");
                }
                if (altitude.EstimatedHeightMeters is null) throw new NavigationException("未取得临时飞行高度基准");
            }
            var mover = new CaptureCoordinateMover(context, session, at, mount.OnFoot);
            var loss = new FlightLossMonitor();
            session.ObserveRouteWorld = world =>
            {
                if (world is { Position: { } fix, HasPendingPosition: false, IsAnchorRelative: false } && fix.SameMap(goal))
                {
                    altitude?.Select(Leg(points, fix));
                    if (air is not null && session.Flying && NavigationSession.Fresh(world.Frame)
                        && context.Execution.IsObservationCurrent(world.Frame))
                    {
                        air.Height = altitude?.CaptureFlight(fix);
                        if (!air.Returning && air.Target is { } target && fix.SameMap(target)
                            && fix.DistanceTo(target) * region.MetersPerPixel <= air.StopMeters)
                            throw new HoverReached();
                    }
                    markers?.Observe(world);
                }
                if (session.Flying) mount.CheckFlightLoss(loss, world);
            };
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                CheckPath(from, target);
                if (altitude is not null && (points[0].Terrain!.FromX != from.X || points[0].Terrain!.FromY != from.Y
                    || points[^1].X != target.X || points[^1].Y != target.Y))
                {
                    points.Clear();
                    points.AddRange(surface!.Plan(from, target));
                    altitude.Select(0);
                }
                from = await mover.MoveAsync(target, token, maximumDistance: hunt ? double.PositiveInfinity : 155 / region.MetersPerPixel);
            }
        }
        catch (CaptureRouteMarkerFound found) when (found.World.Position is { } origin && session.Flying)
        {
            altitude?.Release();
            found.DepartureHeight = altitude?.CaptureFlight(origin);
            throw;
        }
        catch (HoverReached)
        {
            context.Input.ReleaseAll();
            context.Log("已到特殊奇波外围，提前松开前进并确认悬停位置");
        }
        catch (FlightInterrupted loss)
        {
            session.ObserveRouteWorld = null;
            context.Input.ReleaseAll();
            if (air is null || !await mount.RecoverUnexpectedLandingAsync(loss, goal.MapId, token))
                throw new NavigationException("临时飞行中断，未能恢复飞行");
            context.Log("已恢复临时飞行，重新选择接回航段");
        }
        finally
        {
            session.ObserveRouteWorld = null;
            session.FlightAcceptancePixels = previousRadius;
            session.Altitude = null;
            altitude?.Release();
        }
        at = await session.PrepareRouteAsync(token, goal.MapId);
        var arrived = Fix(at, goal);
        if (air is not null)
        {
            if (fly && !mount.Flying(at.Frame)) throw new NavigationException("未确认空中悬停状态");
            air.Height = altitude?.CaptureFlight(arrived);
        }
        return at;
    }

    private sealed class HoverReached : Exception { }

    internal bool CanLower(MapPosition at, double height, double drop)
    {
        var surface = Map(at.MapId);
        if (surface is null || !double.IsFinite(height) || !(drop > 0)) return false;
        var (x,y) = surface.Region.ToCanvas(at.X, at.Y);
        var r = 4 / surface.Region.MetersPerPixel;
        var floor = surface.Field.ClippedBounds(x-r,y-r,x+r,y+r)?.Maximum;
        var roof = surface.Buildings.MaxTop(x-r,y-r,x+r,y+r,height);
        return floor is { } ground && double.IsFinite(ground) && height - drop >= Math.Max(ground,roof ?? ground) + 8;
    }

    internal async Task<NavigationObservation> PrepareResumePadAsync(NavigationSession session, CaptureRouteMount mount,
        NavigationObservation at, MapPosition target, CancellationToken token)
    {
        var fix = Fix(at,target);
        var surface = Map(fix.MapId) ?? throw new CaptureLandingAlignmentException("续跑缺少地形，保留原断点。");
        if (surface.SafeLanding(fix) && surface.SafeStationaryLanding(fix)) return at;
        context.Input.ReleaseAll();
        var epoch=context.Execution.Generation;
        async Task<NavigationObservation> Stationary() => await session.WaitAsync(o => o is
            { Page:NavigationPage.World, Position:{} p, IsAnchorRelative:false, HasPendingPosition:false }
            && p.SameMap(target) && o.Frame.SameViewport(at.Frame) && mount.Flying(o.Frame) && session.HasTravelHud(o.Frame),
            "续跑悬停后确认实际落点",token,4,300,NavigationStability.Stationary,minimapOnly:true,requestFreshFrame:true);
        var pose=await Stationary();
        fix=Fix(pose,target);
        if(epoch!=context.Execution.Generation) throw new ObservationInvalidatedException();
        var pad=surface.ResumePad(fix,target) ?? throw new CaptureLandingAlignmentException($"续跑位置 ({fix.X:F1},{fix.Y:F1}) 周围12米内没有找到可达空地，保留原断点。");
        if(pad!=fix)
        {
            context.Log($"续跑靠近建筑，从 ({fix.X:F1},{fix.Y:F1}) 悬停换至 ({pad.X:F1},{pad.Y:F1}) 后复核");
            await mount.CenterLandingAsync(pad,1/surface.Region.MetersPerPixel,null,pose.Frame,token,
                p=>surface.ResumeCorridor(p,pad));
            pose=await Stationary();
        }
        var actual=Fix(pose,target);
        if(epoch!=context.Execution.Generation) throw new ObservationInvalidatedException();
        if(!surface.SafeStationaryLanding(actual)) throw new CaptureLandingAlignmentException("续跑换点后净空不足，保留原断点。");
        context.Log($"续跑已确认悬停落点 ({actual.X:F1},{actual.Y:F1})，继续定高");
        return pose;
    }

    internal async Task<NavigationObservation> LandAsync(NavigationSession session, CaptureRouteMount mount,
        NavigationObservation at, MapPosition goal, CancellationToken token, bool stationaryResume = false)
    {
        token.ThrowIfCancellationRequested();
        var fix = Fix(at, goal);
        if (!session.Mounted) return at;
        var surface = Map(goal.MapId);
        if (stationaryResume && surface is not null)
        {
            bool Safe(MapPosition p) => p.SameMap(goal) && surface.SafeStationaryLanding(p);
            var landed = await mount.LandForResumeAsync(goal, token, Safe);
            if (!Safe(Fix(landed,goal))) throw new CaptureLandingAlignmentException("续跑落点漂移，保留原断点。");
            return landed;
        }
        bool Unsafe(MapPosition p) => surface?.SafeLanding(p) == false;
        void Check(MapPosition p)
        {
            if (Unsafe(p)) throw new NavigationException("临时落点漂移至建筑附近");
            CheckPath(p, goal);
        }
        Check(fix);
        // LandForResumeAsync takes a new fix before dismounting. Guard that fix as well as the final one.
        session.ObserveRouteWorld = world =>
        {
            if (session.Mounted && Unsafe(Fix(world, goal)))
                throw new NavigationException("下骑前实际落点已偏入建筑范围");
        };
        try { at = await mount.LandForResumeAsync(goal, token); }
        finally { session.ObserveRouteWorld = null; }
        Check(Fix(at, goal));
        return at;
    }
}
