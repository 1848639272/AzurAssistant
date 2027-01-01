using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class KiboSightline
{
    internal enum Sight { Clear, Blocked, Unknown }

    private const double BodyMeters = 1.2;
    private const double SideMeters = 4;

    private static bool Valid(KiboTravel.Surface surface, MapPosition from, MapPosition target, double height)
    {
        var region = surface.Region;
        bool Inside(MapPosition p) => p.X >= 0 && p.Y >= 0 && p.X < region.ImageSize && p.Y < region.ImageSize;
        return double.IsFinite(height) && from.SameMap(target) && from.MapId == region.MapId && from.Floor == 0
            && from.CoordinateVersion == (region.Tiles ? "map-pixel-v1" : "village-pixel-v1")
            && Inside(from) && Inside(target) && from.DistanceTo(target) > 0;
    }

    internal static Sight Check(KiboTravel.Surface surface, MapPosition from, MapPosition target, double height)
    {
        if (!Valid(surface, from, target, height)) return Sight.Unknown;
        var (x, y) = surface.Region.ToCanvas(target.X, target.Y);
        // A projected marker gives no evidence that the creature is standing on a roof.
        if (surface.Field.HeightAt(x, y) is not { } ground || !double.IsFinite(ground)) return Sight.Unknown;
        return Trace(surface, from, target, height, ground + BodyMeters, 0, 0);
    }

    internal static double? Ground(KiboTravel.Surface surface, MapPosition point)
    {
        var (x, y) = surface.Region.ToCanvas(point.X, point.Y);
        return surface.Field.HeightAt(x, y) is { } h && double.IsFinite(h) ? h : null;
    }

    internal static bool CanReset(KiboTravel.Surface surface, MapPosition from, MapPosition target, double height)
    {
        if (!Valid(surface, from, target, height) || !surface.SafeLanding(from)
            || Ground(surface, from) is not { } ground || height < ground
            || Check(surface, from, target, height) != Sight.Clear
            || Check(surface, from, target, ground + 15) != Sight.Clear) return false;
        var region = surface.Region;
        var (x, y) = region.ToCanvas(from.X, from.Y);
        var radius = 4 / region.MetersPerPixel;
        if (surface.Field.HeightBounds(x-radius, y-radius, x+radius, y+radius) is not { } pad
            || pad.Maximum - pad.Minimum > 2
            || surface.Buildings.IntersectsOverhead(x-radius, y-radius, x+radius, y+radius,
                pad.Minimum, Math.Max(height, ground + 15) + 4)) return false;
        // A clear ray can cross a deep valley. Bound relief along the whole corridor, including its edges.
        var steps = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(target) * region.MetersPerPixel / 2));
        var low = pad.Minimum;
        var high = pad.Maximum;
        var r = 2 / region.MetersPerPixel;
        for (var i = 1; i <= steps; i++)
        {
            var t = (double)i / steps;
            var (cx, cy) = region.ToCanvas(from.X + (target.X-from.X)*t, from.Y + (target.Y-from.Y)*t);
            if (surface.Field.HeightBounds(cx-r, cy-r, cx+r, cy+r) is not { } band) return false;
            low = Math.Min(low, band.Minimum);
            high = Math.Max(high, band.Maximum);
            if (!(high - low <= 5)) return false;
        }
        return true;
    }

    internal static bool ClearVertical(KiboTravel.Surface surface, MapPosition from, double height, double delta)
    {
        if (!double.IsFinite(height) || !(Math.Abs(delta) is > 0 and <= 3)) return false;
        var (x, y) = surface.Region.ToCanvas(from.X, from.Y);
        var r = 4 / surface.Region.MetersPerPixel;
        var low = Math.Min(height, height + delta) - 4;
        return surface.Field.HeightBounds(x-r, y-r, x+r, y+r) is { } band && band.Maximum < low
            && !(surface.Buildings.MaxTop(x-r, y-r, x+r, y+r, double.NegativeInfinity) >= low)
            && !surface.Buildings.IntersectsOverhead(x-r, y-r, x+r, y+r, low, Math.Max(height, height + delta) + 4);
    }

    internal static bool ClearAdvance(KiboTravel.Surface surface, MapPosition from, double facing, double height, double meters)
    {
        if (!double.IsFinite(facing) || meters is not (> 0 and <= 12)) return false;
        var radians = (facing - 90) * Math.PI / 180;
        var pixels = (meters+1) / surface.Region.MetersPerPixel;
        var end = @from with { X=from.X + Math.Cos(radians)*pixels, Y=from.Y + Math.Sin(radians)*pixels };
        return Valid(surface,from,end,height) && Trace(surface,from,end,height,height,2,4) == Sight.Clear;
    }

    // Map Y grows down. Facing the target, (-dy, dx) is right (D).
    internal static int Side(KiboTravel.Surface surface, MapPosition from, MapPosition target, double height)
    {
        if (!Valid(surface, from, target, height)) return 0;
        var factor = SideMeters / (from.DistanceTo(target) * surface.Region.MetersPerPixel);
        for (int sign = -1; sign <= 1; sign += 2)
        {
            var step = @from with
            {
                X = from.X - sign * (target.Y - from.Y) * factor,
                Y = from.Y + sign * (target.X - from.X) * factor
            };
            if (Valid(surface, from, step, height)
                && Trace(surface, from, step, height, height, 2, 4) == Sight.Clear
                && Check(surface, step, target, height) == Sight.Clear) return sign;
        }
        return 0;
    }

    private static Sight Trace(KiboTravel.Surface surface, MapPosition from, MapPosition to,
        double start, double end, double radiusMeters, double clearanceMeters)
    {
        if (!AirWallZones.IsClearPath([(from.X, from.Y), (to.X, to.Y)], from.MapId)) return Sight.Blocked;
        var region = surface.Region;
        var r = radiusMeters / region.MetersPerPixel;
        var (sx, sy) = region.ToCanvas(from.X, from.Y);
        var (tx, ty) = region.ToCanvas(to.X, to.Y);
        var (x, y, z) = (sx, sy, start);
        // Sweep closed subsegments, including both endpoints, so thin walls and suspended layers are covered.
        var count = Math.Max(1, (int)Math.Ceiling(from.DistanceTo(to) * region.MetersPerPixel / .25));
        for (int i = 1; i <= count; i++)
        {
            var t = (double)i / count;
            var nx = i == count ? tx : sx + (tx - sx) * t;
            var ny = i == count ? ty : sy + (ty - sy) * t;
            var nz = i == count ? end : start + (end - start) * t;
            var left = Math.Min(x, nx) - r;
            var right = Math.Max(x, nx) + r;
            var top = Math.Min(y, ny) - r;
            var bottom = Math.Max(y, ny) + r;
            var low = Math.Min(z, nz) - clearanceMeters;
            var high = Math.Max(z, nz) + clearanceMeters;
            if (surface.Field.ClippedBounds(left, top, right, bottom) is not { } terrain) return Sight.Unknown;
            if (terrain.Maximum >= low
                || surface.Buildings.MaxTop(left, top, right, bottom, double.NegativeInfinity) >= low
                || surface.Buildings.IntersectsOverhead(left, top, right, bottom, low, high)) return Sight.Blocked;
            (x, y, z) = (nx, ny, nz);
        }
        return Sight.Clear;
    }
}
