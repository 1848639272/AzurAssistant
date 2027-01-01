namespace AzurAssistant.Runtime
{
    internal sealed class AssistantPaths
    {
        public static AssistantPaths Current { get; } = new();
        public string UserDirectory => throw new InvalidOperationException("Tests require an explicit path.");
    }
}

namespace AzurAssistant.Features.WorldMap
{
    public sealed record WorldMapMarker(string Id, string Name, double X, double Y);
    public sealed record WorldMapEggMark(string Id, string Name, double X, double Y, string? At, string? Remark);
    public sealed record WorldMapPoi(string CategoryLabel);
    internal sealed record WorldMapRegion(string Key, double MetersPerPixel)
    {
        public static WorldMapRegion? ByKey(string key) => key == "test" ? new(key, 1) : null;
    }
    internal static class WorldMapEggMarkPoi { public const string IdPrefix = "egg-"; }
    internal static class WorldMapMarkerPoi
    {
        public const string KiboPrefix = "point-";
        public static bool IsKiboMark(string id) => id.StartsWith(KiboPrefix, StringComparison.Ordinal);
    }
    internal static class WorldMapPoiLoader
    {
        internal sealed record Category(bool DefaultVisible);
        public static Category CategoryOf(string label) => new(label == "default");
    }
}
