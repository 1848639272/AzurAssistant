using AzurAssistant.Features.WorldMap;

static void Check(bool condition, string reason)
{
    if (!condition) throw new Exception(reason);
}

var store = new WorldMapStateStore();
var region = WorldMapRegion.All[0];
var category = WorldMapMissing.CatchableCategories[0];
WorldMapPoi first = new("first", "A", category, 12);
WorldMapPoi shared = new("pair", "B / C", category, 14);
WorldMapPoi[] points = [first with { Id = "story", Story = true }, first, first with { Id = "repeat" },
    shared with { Id = "wide", Name = "B/C/Z" }, shared];
WorldMapPoiLoader.Data["a"] = points;
WorldMapPoiLoader.Data["b"] = [first with { Id = "other" }, shared];
var result = WorldMapMissing.TrackAll(store, [" A ", "B", "C", "D"]);
Check(result.TotalPoints == 3 && result.SpeciesMatched == 3 && result.MissingSpecies.SequenceEqual(["D"])
    && result.SharedPointSpecies.SequenceEqual(["B", "C"]), "Shared point selection");
Check(store.TrackOnly && store.TrackSingle && store.Tracked("a").SequenceEqual(["first", "pair"]), "Queue order");
Check(WorldMapTracks.CheckArrival(store, region, (0,0), points, 0, out var arrived) && arrived == first
    && store.Tracked("b").Count == 0, "Arrival boundary and cross-region removal");
Check(WorldMapMissing.PruneCompleted(store, ["B"]) == 0 && WorldMapMissing.PruneCompleted(store, ["B", "C"]) == 1,
    "Partial completion of shared points");
store.SetTrackSingle(false);
store.SetTracked("a", ["pair", "first"]);
Check(!WorldMapTracks.CheckArrival(store, region, null, points, 1, out _), "Missing position");
Check(WorldMapTracks.CheckArrival(store, region, (0,0), points, 1, out _), "Nearest target");
var cooldowns = store.TrackCooldowns("a");
Check(WorldMapTracks.IsCooling(cooldowns, first, 660) && !WorldMapTracks.IsCooling(cooldowns, first, 661), "Cooldown expiry");
Check(WorldMapTracks.PickActive(store.Tracked("a"), points, (0,0), region, cooldowns, 2)?.Poi == shared, "Cooldown rotation");
store.SetTrackSingle(true);
store.SetTracked("a", ["individual"]);
store.SetTracked("b", ["other"]);
Check(WorldMapTracks.CheckArrival(store, region, (0,0), [first with { Id = "individual" }], 2, out _)
    && store.IsTracked("b", "other") && store.Tracked("a").Count == 0, "Individual isolation");
var individual = first with { Id = "individual" };
var captureStore = new WorldMapStateStore();
captureStore.SetTracked("a", []);
captureStore.Captured.Add(("a",individual.Id));
var layers = new HashSet<string> { category };
Check(WorldMapTracks.VisiblePois([individual],captureStore,"a",layers,null).Count == 0,"Captured target hidden");
captureStore.SetTracked("a", [individual.Id]);
Check(WorldMapTracks.VisiblePois([individual],captureStore,"a",layers,null).Single()==individual,"Explicit retracking wins");
Console.WriteLine("MapTracking passed");
