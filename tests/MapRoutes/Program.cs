using AzurAssistant.Features.WorldMap;

static void Check(bool ok, string? message)
{
    if (!ok) throw new InvalidOperationException(message);
}

var file = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.apbroute.json");
try
{
    File.WriteAllText(file, """
        {"map":{"id":"200000"},"points":[{"x":1,"y":2},{"action":{}},{"x":3,"y":4},
        {"teleportId":"test","x":10,"y":10},{"x":5,"y":6},{"x":7,"y":8}]}
        """);
    Check(WorldMapRouteLoader.TryParseAssistantRoute(file, out var input) && input is { PointCount: 4, Strokes.Count: 2 }, "assistant segments");
    Check(input!.Strokes[0].Points[0] == (3073, 3074), "canvas offset");
    Check(WorldMapRouteLoader.Export(file, input, out var error), error);
    Check(WorldMapRouteLoader.Parse(file, out var output, out error), error);
    Check(output!.RegionKey == input.RegionKey && output.Strokes.Count == 2 &&
        output.Strokes.Zip(input.Strokes).All(s => s.First.Points.SequenceEqual(s.Second.Points)), "round trip");
    Check(!WorldMapRouteLoader.Export(file, input with { Strokes = [] }, out _) &&
        WorldMapRouteLoader.Parse(file, out _, out _), "invalid export must preserve existing file");
    Check(WorldMapRouteLoader.SimplifyPolyline([(0, 0), (1, 0.1), (2, 0)], 0.2).Count == 2, "simplification");
    Console.WriteLine("MapRoutes passed");
}
finally { File.Delete(file); }
