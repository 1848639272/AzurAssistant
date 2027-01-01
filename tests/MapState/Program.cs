using AzurAssistant.Features.WorldMap;
using System.Text.Json.Nodes;

const string region = "test";
var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.json");
static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

try
{
    var a = new WorldMapStateStore(path);
    var b = new WorldMapStateStore(path);
    a.SetRegionChoice(region);
    a.EnableLayer(region, "manual", [new("default")]);
    b.SetRangeMeters(204);
    Check(b.RegionChoice == region && b.RangeMeters == 200 && b.Layers(region)!.SetEquals(["default", "manual"]), "settings");
    Parallel.Invoke(() => a.AddMarker(region, "one", 1, 2), () => b.AddMarker(region, "two", 3, 4));
    a.Reload();
    Check(a.Markers(region).Count == 2 && a.Error == null && b.Error == null, "concurrent marker additions");
    var id = a.Markers(region)[0].Id;
    Check(a.RenameMarker(region, id, "changed"), "rename");
    a.Toggle(region, id);
    a.SetTracked(region, [id, "a", "a"]);
    a.SetTrackCooldown(region, id, 10);
    Check(a.DeleteMarker(region, id), "delete");
    b.Reload();
    Check(b.Tracked(region).SequenceEqual(["a"]) && !b.IsCompleted(region, id) && b.TrackCooldownUntil(region, id) == 0, "cleanup");
    b.ToggleTracked(region, "b");
    a.RemoveTracked(region, "a");
    Check(a.Tracked(region).SequenceEqual(["b"]), "queue merge");
    a.SetTrackCooldown(region, "b", 42);
    a.AddIndividualTracked(region, "b");
    Check(a.IsIndividualTracked(region, "b") && a.TrackCooldownUntil(region, "b") == 0, "individual tracking");
    Check(a.AddEggMark(region, 1, 1) != null && b.AddEggMark(region, 2, 2) == null, "duplicate point");
    Check(a.AddKiboMark(region, 8, 8) != null && a.Tracked(region).SequenceEqual(["b"]), "manual points");
    var egg = a.AddEggMark(region, 120, 120, track:true)!;
    var special = a.AddKiboMark(region, 200, 200, track:true)!;
    Check(a.Tracked(region).SequenceEqual(["b",egg.Id,special.Id]), "only scan discoveries join the queue");
    var time = DateTimeOffset.UtcNow;
    Check(a.RecordKiboCapture(region,special.Id,time) && !a.RecordKiboCapture(region,special.Id,time), "settlement deduplication");
    b.Reload();
    Check(!b.IsTracked(region,special.Id) && b.IsTracked(region,egg.Id) && b.KiboCaptureCount == 1, "capture clears only that target");
    a.SetTracked(region, Enumerable.Range(0, 605).Select(i => i.ToString()));
    b.Reload();
    Check(b.Tracked(region).Count == 600 && b.ToggleTracked(region, "extra") == "full", "limit");
    static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
    var merged = WorldMapStateMerge.Merge(Parse("""{"items":[{"id":"p","x":1,"y":1}]}"""),
        Parse("""{"items":[{"id":"p","x":2,"y":1}]}"""), Parse("""{"items":[{"id":"p","x":1,"y":3}]}"""));
    Check(JsonNode.DeepEquals(merged, Parse("""{"items":[{"id":"p","x":2,"y":3}]}""")), "field merge");
    Console.WriteLine("MapState PASS");
}
finally
{
    File.Delete(path);
}
