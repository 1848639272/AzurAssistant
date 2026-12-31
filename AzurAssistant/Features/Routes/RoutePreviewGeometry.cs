using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal sealed record RoutePreviewVertex(int Index, RouteMap Map, double X, double Y, bool IsLanding = false, double? Facing = null);
internal sealed record RoutePreviewGeometry(IReadOnlyList<RoutePreviewVertex> Vertices,
    IReadOnlyList<IReadOnlyList<RoutePreviewVertex>> Strokes)
{
    // Schema 6 stores the incoming leg even for the first sample after a teleport.
    // Only collapse continuous forward legs; a reversal is a real corner.
    internal static bool IsHeightSample(RoutePoint point, RoutePoint? next)
    {
        if (point is not { Terrain: { } leg, X: { } x, Y: { } y, Action: null, TeleportId: null,
                Landing: null, EscapeStep: null, PreciseLanding: false }
            || next is not { Terrain: { } outgoing, X: { } nx, Y: { } ny, Action: null, TeleportId: null }
            || point.Map != next.Map || DistanceSquared(x, y, outgoing.FromX, outgoing.FromY) > 1e-12)
            return false;
        var ax = x - leg.FromX;
        var ay = y - leg.FromY;
        var bx = nx - x;
        var by = ny - y;
        var dot = ax * bx + ay * by;
        return dot > 0 && Math.Abs(ax * by - ay * bx) <= 1e-8 * dot;
    }

    internal static RoutePreviewGeometry Build(IReadOnlyList<RoutePoint> points, RouteMap? fallback,
        IReadOnlyList<NavigationMap> maps)
    {
        var vertices = new List<RoutePreviewVertex>();
        var strokes = new List<IReadOnlyList<RoutePreviewVertex>>();
        var current = new List<RoutePreviewVertex>();
        void Flush()
        {
            if (current.Count > 1) strokes.Add(current.ToArray());
            current.Clear();
        }
        void Add(int index, RouteMap? owner, double? x, double? y, bool landing = false)
        {
            var map = Resolve(owner, maps);
            if (map is null || x is not { } px || y is not { } py || !Contains(map, px, py))
            { Flush(); return; }
            if (current.Count > 0 && current[^1].Map != owner) Flush();
            var vertex = new RoutePreviewVertex(index, owner!, px, py, landing, landing ? null : points[index].FacingDegrees);
            vertices.Add(vertex);
            current.Add(vertex);
        }
        for (var index = 0; index < points.Count; index++)
        {
            var point = points[index];
            if (index + 1 < points.Count && IsHeightSample(point, points[index + 1])) continue;
            var owner = point.Map ?? fallback;
            if (point.TeleportId is not null)
            {
                Flush();
                if (point.Landing is { } landing) Add(index, landing.Map, landing.X, landing.Y, true);
            }
            else if (point.Action is not null)
            {
                if (current.Count > 0 && current[^1].Map != owner) Flush();
            }
            else Add(index, owner, point.X, point.Y);
        }
        Flush();
        return new(vertices, strokes);
    }

    internal RoutePreviewVertex? Nearest(MapPosition position)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y)) return null;
        return Vertices.Where(v => (v.Map.Id, v.Map.Floor, v.Map.CoordinateVersion) ==
                (position.MapId, position.Floor, position.CoordinateVersion))
            .MinBy(v => DistanceSquared(v.X, v.Y, position.X, position.Y));
    }

    internal static NavigationMap? Resolve(RouteMap? owner, IReadOnlyList<NavigationMap> maps) => owner is null ? null
        : maps.FirstOrDefault(m => (m.Id, m.Floor, m.CoordinateVersion) == (owner.Id, owner.Floor, owner.CoordinateVersion));
    internal static bool Contains(NavigationMap map, double x, double y) => double.IsFinite(x) && double.IsFinite(y)
        && x >= 0 && y >= 0 && x < map.Width && y < map.Height;
    internal static double DistanceSquared(double x, double y, double targetX, double targetY) =>
        (x - targetX) * (x - targetX) + (y - targetY) * (y - targetY);
    internal static string? BackgroundName(NavigationMap map) =>
        (map.Floor, map.CoordinateVersion, map.Width, map.Height) != (0, "map-pixel-v1", 8192, 8192) ? null : map.Id switch
        { "100000" => "valley", "101000" => "city", _ => null };
}

internal sealed class RoutePreviewViewport
{
    internal double Scale { get; private set; } = 1;
    internal double OffsetX { get; private set; }
    internal double OffsetY { get; private set; }
    internal (double X, double Y) Project(double x, double y) => (x * Scale + OffsetX, y * Scale + OffsetY);
    internal void Pan(double x, double y) { OffsetX += x; OffsetY += y; }
    internal void Zoom(double screenX, double screenY, double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0) return;
        var next = Math.Clamp(Scale * factor, .005, 8);
        OffsetX = screenX - (screenX - OffsetX) * next / Scale;
        OffsetY = screenY - (screenY - OffsetY) * next / Scale;
        Scale = next;
    }
    internal void Center(double x, double y, double width, double height)
    { OffsetX = width / 2 - x * Scale; OffsetY = height / 2 - y * Scale; }
    internal void Fit(double left, double top, double right, double bottom, double width, double height)
    {
        if (width <= 1 || height <= 1) return;
        Scale = Math.Clamp(Math.Min(Math.Max(1, width - 48) / Math.Max(128, right - left),
            Math.Max(1, height - 48) / Math.Max(128, bottom - top)), .005, 8);
        Center((left + right) / 2, (top + bottom) / 2, width, height);
    }
}
