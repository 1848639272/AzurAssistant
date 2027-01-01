namespace AzurAssistant.Platform
{
    internal static class NativeMethods
    {
        // All synthetic names are ASCII. Script conversion is outside these tests.
        internal static string SimplifyChinese(string name) => name;
    }
}

namespace AzurAssistant.Features.WorldMap
{
    public record WorldMapPoi(string Id, string Name, string CategoryLabel, double X = 0, double Y = 0, bool Story = false);
    public record WorldMapRegion(string Key)
    {
        public double MetersPerPixel => 1;
        public static readonly WorldMapRegion[] All = [new("a"), new("b")];
    }
    internal static class WorldMapPoiLoader
    {
        public static Dictionary<string, WorldMapPoi[]> Data { get; } = [];
        public static WorldMapPoi[] Load(WorldMapRegion region) => Data[region.Key];
        public static WorldMapCategory CategoryOf(string label) => new(false);
    }
    internal record WorldMapCategory(bool DefaultVisible);
    internal static class WorldMapMarkerPoi { internal static bool IsKiboMark(string id) => id == "individual"; }
    internal static class WorldMapEggMarkPoi { internal static bool IsEggMark(string id) => false; }

    public class WorldMapStateStore
    {
        private readonly Dictionary<string, List<string>> queue = [];
        private readonly Dictionary<string, HashSet<string>> layers = [];
        private readonly Dictionary<string, HashSet<string>> arrived = [];
        private readonly Dictionary<string, Dictionary<string, double>> cooldowns = [];
        public HashSet<(string Region,string Id)> Captured { get; } = [];
        public object? KiboCaptureFor(string key,string id) => Captured.Contains((key,id)) ? new object() : null;
        public const int TrackLimit = 600;
        public bool TrackOnly { get; private set; }
        public bool TrackSingle { get; private set; }
        public bool HideDone { get; set; }
        public void SetTrackOnly(bool value) => TrackOnly = value;
        public void SetTrackSingle(bool value) => TrackSingle = value;
        public List<string> Tracked(string key) => queue[key];
        public void SetTracked(string key, List<string> ids) => queue[key] = ids;
        public bool IsTracked(string key, string id) => Tracked(key).Contains(id);
        public bool IsIndividualTracked(string key, string id) => id == "individual";
        public void RemoveTracked(string key, string id) => Tracked(key).Remove(id);
        public HashSet<string>? Layers(string key) => layers.GetValueOrDefault(key);
        public void SetLayers(string key, HashSet<string> labels) => layers[key] = labels;
        public HashSet<string> Completed(string key) => [];
        public HashSet<string> TrackArrived(string key) => arrived.GetValueOrDefault(key) ?? (arrived[key] = []);
        public void MarkTrackArrived(string key, string id) => TrackArrived(key).Add(id);
        public Dictionary<string, double> TrackCooldowns(string key) => cooldowns.GetValueOrDefault(key) ?? (cooldowns[key] = []);
        public void SetTrackCooldown(string key, string id, double until) => TrackCooldowns(key)[id] = until;
    }
}
