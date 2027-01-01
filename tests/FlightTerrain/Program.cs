using System.Text.Json;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Navigation.Terrain;
using static AzurAssistant.Game.Navigation.Terrain.FlightTerrainRoutePlanner;

var assets = Path.Combine(AppContext.BaseDirectory, "assets", "map");
foreach (var (id, width, height, pixels, meters) in new[]
{
    ("100000", 513, 513, 4695918, 2100),
    ("101000", 1281, 1409, 4751103, 2500)
})
{
    var region = FlightRegion.ByMapId(id) ?? throw new InvalidDataException(id);
    var field = FlightHeightField.LoadFromDirectory(region, Path.Combine(assets, "terrain"))
        ?? throw new InvalidDataException($"Missing terrain for {id}");
    var solids = FlightSolidObstacles.LoadFile(Path.Combine(assets, "obstacles", id + ".json.gz"), id);
    Require(field.Width == width && field.Height == height && field.CellMeters == 4, id + " heightfield");
    Require(solids.Count == pixels && solids.MaxTop(0, 0, 8191, 8191) is { } top && double.IsFinite(top), id + " obstacles");

    var settings = new TerrainFlightSettings();
    var plan = Plan(region, [(4256, 4096)], (4096, 4096), settings, field.HeightAt, heightBounds: field.HeightBounds);
    Require(plan.Samples.Count >= 3 && Math.Abs(plan.DistanceMeters - 160.0 * meters / 8192) < 1e-6
        && plan.MinimumGroundRadiusMeters >= settings.GroundRadiusMeters + ArrivalReserveMeters, id + " route coverage");
    foreach (var sample in plan.Samples)
    {
        var leg = sample.Leg;
        var length = (sample.X - leg.FromX) * region.MetersPerPixel;
        var vertical = leg.FlightHeightMeters - leg.MinGroundMeters + HeightEstimateReserveMeters;
        var radiusSquared = settings.ScanRadiusMeters * settings.ScanRadiusMeters - vertical * vertical - length * length;
        if (length is <= 0 or > MaximumLegMeters || leg.EndGroundMeters != field.HeightAt(sample.X, sample.Y)
            || leg.FlightHeightMeters < leg.MaxGroundMeters + settings.ClearanceMeters
            || Math.Abs(leg.GroundRadiusMeters * leg.GroundRadiusMeters - radiusSquared) > 1e-6)
            throw new InvalidDataException($"{id} invalid clearance or coverage at {sample.X}, {sample.Y}");
    }

    var map = new NavigationMap(id, id, 0, "test", region.ImageSize, region.ImageSize, "", "", 1, 1, "",
        [new("start", "start", 4096, 4096, "", "", id, 1, 4096, 4096)]);
    var target = map.Position(4256, 4096);
    var distance = RouteTerrainFlight.CorridorDistanceMeters(plan.Samples[^1].Leg, target, target with { Y = 4112 });
    Require(Math.Abs(distance - 16.0 * meters / 8192) < 1e-6, id + " corridor scale");
    var key = new RouteMap(id, map.Floor, map.CoordinateVersion);
    var route = new RouteDefinition(6, id, key, null,
    [
        new("start", null, null, key, TeleportId: "start", Landing: new(key, 4096, 4096)),
        new("takeoff", null, null, key, Action: new("mount", "flying")),
        .. plan.Samples.Select(s => new RoutePoint("scan", s.X, s.Y, key, 90, Terrain: s.Leg))
    ]) { TerrainFlight = settings, CharacterSwitchEnabled = true, CharacterSwitchSeconds = 10 };
    var store = new RouteStore(AppContext.BaseDirectory, [map]);
    var loaded = store.ReadBytes(JsonSerializer.SerializeToUtf8Bytes(route, JsonSerializerOptions.Web), out _);
    Require(loaded.SchemaVersion == 6 && loaded.TerrainFlight == settings && route.Points.SequenceEqual(loaded.Points),
        id + " schema 6 round trip");
    ExpectInvalid(() => (loaded with { SchemaVersion = 5 }).Validate([map]), id + " reject terrain in schema 5");
    ExpectInvalid(() => (loaded with { Points = [.. loaded.Points.Take(2), loaded.Points[^1]] }).Validate([map]),
        id + " reject disconnected legs");
}

var valley = FlightRegion.ByMapId("100000")!;
var automatic = new TerrainFlightSettings(AutomaticCoverage: true);
// A 50 m height range leaves too little radius for fixed coverage, even after subdivision.
TerrainRoutePlan Steep(TerrainFlightSettings settings) => Plan(valley, [(1064, 1000)], (1000, 1000), settings,
    (x, _) => x < 1032 ? 0 : 50);
ExpectInvalid(() => Steep(new()), "reject fixed coverage on a cliff");
var refined = Steep(automatic);
Require(refined.RefinedLegs > 0 && refined.MinimumGroundRadiusMeters < automatic.GroundRadiusMeters
    && refined.MinimumGroundRadiusMeters >= TerrainFlightSettings.MinimumAutomaticGroundRadiusMeters + ArrivalReserveMeters,
    "automatic coverage refines the cliff leg");
ExpectInvalid(() => Plan(valley, [(1064, 1000)], (1000, 1000), automatic, (_, _) => null), "reject missing terrain");

static void Require(bool condition, string name)
{
    if (!condition) throw new InvalidDataException(name);
    Console.WriteLine("PASS " + name);
}

static void ExpectInvalid(Action test, string name)
{
    try { test(); }
    catch (InvalidDataException) { Console.WriteLine("PASS " + name); return; }
    throw new InvalidOperationException(name);
}
