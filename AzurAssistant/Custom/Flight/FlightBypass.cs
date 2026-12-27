using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation.Terrain;

namespace AzurAssistant.Game.Navigation;

// In screen-map coordinates +Y points south. Turning right rotates (x,y) to (-y,x).
internal readonly partial record struct FlightBypass(MapPosition From, double ForwardX, double ForwardY, int Side,
    double SideMeters, double ForwardMeters)
{
    internal static bool IsPathClear(IReadOnlyList<(double X, double Y)> points, string mapId)
    {
        var clear = true;
        CheckPath(points, mapId, ref clear);
        return clear;
    }

    static partial void CheckPath(IReadOnlyList<(double X, double Y)> points, string mapId, ref bool clear);

    internal GameKey Key => Side > 0 ? GameKey.Right : GameKey.Left;

    internal (double Forward, double Lateral) Progress(MapPosition at)
    {
        var mpp = CoordinateMover.MetersPerPixel(From);
        var dx = (at.X - From.X) * mpp;
        var dy = (at.Y - From.Y) * mpp;
        return (dx * ForwardX + dy * ForwardY, Side * (dy * ForwardX - dx * ForwardY));
    }

    internal MapPosition Point(double forward, double lateral)
    {
        var k = CoordinateMover.MetersPerPixel(From);
        return From with { X = From.X + (forward * ForwardX - lateral * Side * ForwardY) / k,
            Y = From.Y + (forward * ForwardY + lateral * Side * ForwardX) / k };
    }

    internal static FlightBypass? Choose(NavigationObservation sample, MapPosition blocked, MapPosition goal,
        int attempt, int preferredSide, Func<MapPosition, bool>? clear, bool ceiling,
        Func<IReadOnlyList<(double X, double Y)>, string, bool>? clearPath = null)
    {
        if (sample is not { Page: NavigationPage.World, Position: { } from, FacingDegrees: { } facing,
                IsAnchorRelative: false, HasPendingPosition: false } || !double.IsFinite(facing)
            || !from.SameMap(blocked) || !from.SameMap(goal) || from.DistanceTo(goal) < 1
            || FlightRegion.ByMapId(from.MapId) is not { } map || from.MapId == "200000") return null;
        var heading = facing - 90;
        if (Math.Abs(CameraSteering.Difference(CameraSteering.Bearing(from, goal), heading)) > 30) return null;
        var angle = heading * Math.PI / 180;
        var axis = new FlightBypass(from, Math.Cos(angle), Math.Sin(angle), 1, 0, 0);
        var wall = axis.Progress(blocked);
        if (!double.IsFinite(wall.Forward) || wall.Forward is < -1 or > 50) return null;
        var ahead = Math.Min(wall.Forward + 5, axis.Progress(goal).Forward);
        if (!double.IsFinite(ahead) || ahead < 4) return null;
        // On an unmapped stall allow the first normal lift. A mapped wall or low ceiling takes priority.
        if (attempt == 0 && !ceiling && (clear is null || clear(blocked) && clear(axis.Point(wall.Forward + 3, 0)))) return null;
        var first = (preferredSide < 0 ? -1 : 1) * (attempt >= 2 ? -1 : 1);
        clearPath ??= IsPathClear;
        foreach (var width in new[] { Math.Min(7, ahead), 11.0, 15.0 })
        foreach (var side in new[] { first, -first })
        {
            if (width > ahead) continue;
            var path = axis with { Side = side, SideMeters = width, ForwardMeters = ahead };
            var turn = path.Point(width, width);
            var end = path.Point(ahead, width);
            (double X, double Y)[] points = [(from.X, from.Y), (turn.X, turn.Y), (end.X, end.Y), (goal.X, goal.Y)];
            if (!FlightCorridor.InBounds(points, from.MapId) || !clearPath(points, from.MapId)) continue;
            bool Open(MapPosition p) => p.X >= 0 && p.Y >= 0 && p.X < map.ImageSize && p.Y < map.ImageSize
                && (clear?.Invoke(p) ?? true);
            var valid = true;
            for (double d = 1; d < ahead; d += 1.5)
                if (!Open(path.Point(d, Math.Min(d, width)))) { valid = false; break; }
            if (!valid || !Open(turn) || !Open(end)) continue;
            // Check the first metres of re-entry as well, so a clear side lane cannot lead back into the same corner.
            var length = end.DistanceTo(goal) * map.MetersPerPixel;
            for (double d = 1; d <= Math.Min(8, length); d += 1.5)
                if (!Open(end with { X = end.X + (goal.X-end.X)*d/length, Y = end.Y + (goal.Y-end.Y)*d/length }))
                { valid = false; break; }
            if (valid) return path;
        }
        return null;
    }
}
