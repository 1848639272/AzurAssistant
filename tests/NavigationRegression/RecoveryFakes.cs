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
    internal static class BuiltInRoutes { internal static bool IsBuiltIn(string path) => false; }
}
