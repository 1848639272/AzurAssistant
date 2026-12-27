namespace AzurAssistant.Game.Navigation
{
    public class NavigationException(string message) : Exception(message);
    internal sealed class WallStuckException(string message) : NavigationException(message);
    public sealed record MapPosition(string MapId, int Floor, string CoordinateVersion, double X, double Y)
    {
        public bool SameMap(MapPosition other) => (MapId, Floor, CoordinateVersion) == (other.MapId, other.Floor, other.CoordinateVersion);
        public double DistanceTo(MapPosition other)
        {
            if (!SameMap(other)) throw new InvalidOperationException("Different maps");
            return Math.Sqrt(Math.Pow(X - other.X, 2) + Math.Pow(Y - other.Y, 2));
        }
    }
    public sealed record LayoutTeleport(string Id, string Name, double X, double Y, double LandingX, double LandingY);
    public sealed record NavigationLayout(string MapId, int Floor, string CoordinateVersion, int Width, int Height, LayoutTeleport Teleport)
    {
        public static string DirectoryPath => throw new InvalidOperationException("Tests never load game assets.");
    }
    public enum NavigationPage { Unknown, World, LocalMap }
    public sealed record NavigationObservation(Contracts.FrameSnapshot Frame, NavigationPage Page,
        MapPosition? Position = null, string? DisplayedMapId = null, bool HasPendingPosition = false, bool IsAnchorRelative = false);

    // Exercise the linked budget with a synthetic scale. TerrainRegression reruns it with the real mover.
    public sealed partial class CoordinateMover
    {
        internal const double ObstacleAdvanceMeters = 60, SideSampleNoise = 3, WallDedupeMeters = 5;
        internal const int FlightFixGapMilliseconds = 1200;
        internal static double MetersPerPixel(MapPosition position) => .25;
        internal static bool FlightDisplacementPlausible(double distance, double seconds) =>
            seconds > 0 && distance <= 8 + 180 * seconds;
        internal static bool ClearedCruiseObstacle(MapPosition blocked, MapPosition target, MapPosition fix, out bool passed)
            => throw new NotSupportedException("Use TerrainRegression for real obstacle clearance.");
    }
    internal static class HomeSceneReader { public const string MapId = "home"; }
}
namespace AzurAssistant.Runtime
{
    internal sealed class AssistantPaths
    {
        internal static AssistantPaths Current => throw new InvalidOperationException("Tests must use isolated explicit paths.");
        internal string UserDirectory => throw new InvalidOperationException("User data must not be accessed by tests.");
    }
}
namespace AzurAssistant.Features.Routes
{
    public sealed record TerrainFlightLeg;
    public sealed record TerrainFlightSettings
    {
        internal void Validate() => throw new NotSupportedException("Terrain routes require the main assembly.");
    }
    internal static class RouteTerrainFlight
    {
        internal static void ValidateRoute(RouteDefinition route, IReadOnlyList<Game.Navigation.NavigationMap> maps)
        {
            if (route.TerrainFlight is not null || route.Points.Any(p => p.Terrain is not null))
                throw new NotSupportedException("Terrain routes require the main assembly.");
        }
    }
    internal static class BuiltInRoutes { internal static bool IsBuiltIn(string path) => false; }
}
