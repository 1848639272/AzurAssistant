using AzurAssistant.Game.Navigation.Terrain;
using AzurAssistant.Game.Navigation;
using NavigationRegression;

int passed = 0, failed = 0;
void Check(string name, Action test)
{
    try { test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {name}: {ex.Message}"); }
}

var assets = Path.Combine(AppContext.BaseDirectory, "assets", "map");
foreach (var id in new[] { "100000", "101000" })
{
    var region = FlightRegion.ByMapId(id) ?? throw new InvalidDataException("Missing region " + id);
    Check($"{id} packaged terrain and obstacle samples", () =>
    {
        var field = FlightHeightField.LoadFromDirectory(region, Path.Combine(assets, "terrain"))
            ?? throw new InvalidDataException("Missing heightfield");
        var solids = FlightSolidObstacles.LoadFile(Path.Combine(assets, "obstacles", id + ".json.gz"), id);
        var size = FlightRegion.CanvasSize;
        if (solids.Count <= 0 || solids.MaxTop(0, 0, size - 1, size - 1) is not { } top || !double.IsFinite(top))
            throw new InvalidDataException("No finite obstacle height");
        for (int y = 64; y < size; y += 128)
            for (int x = 64; x < size; x += 128)
                if (field.HeightAt(x, y) is { } ground && double.IsFinite(ground)) return;
        throw new InvalidDataException("No finite terrain height on sampling grid");
    });
    var map = new NavigationMap(id, id, 0, "test", region.ImageSize, region.ImageSize, "", "", 1, 1, "", []);
    FlightBudgetTests.Run((name, test) => Check($"{id} {name}", test), map, region.MetersPerPixel);
}

Check("only fresh confirmed forward flight clears pending escape once", () =>
{
    var origin = new MapPosition("100000", 0, "test", 100, 100);
    var target = origin with { X = 300 };
    var memo = new FlightObstacleMemo();
    memo.Bind("test", target);
    memo.NoteLift();
    memo.RecordEscape(origin, 200);
    memo.AwaitCruiseProgress(origin, 2, TimeSpan.FromMilliseconds(100));
    var ok = FlightBudgetTests.Frame(200, origin with { X = 125 });
    foreach (var invalid in new[] { FlightBudgetTests.Frame(100, ok.Position!), ok with { HasPendingPosition = true },
        ok with { IsAnchorRelative = true }, ok with { DisplayedMapId = "101000" },
        ok with { Position = origin with { X = 40 } }, ok with { Position = origin with { X = 124 } } })
        if (memo.ConfirmCruiseProgress(invalid, target) is not null || memo.LiftAttempts != 1)
            throw new Exception("Premature escape");
    if (memo.ConfirmCruiseProgress(ok, target) != 2 || memo.LiftAttempts != 0 || memo.EscapeFrom is not null
        || memo.Step != 0 || memo.ConfirmCruiseProgress(ok, target) is not null)
        throw new Exception("Escape not consumed exactly once");
});
Check("rejoin checks intermediate clearance and rejects a different floor", () =>
{
    var origin = new MapPosition("100000",0,"test",500,500);
    var end = origin with { X=600 };
    if (!FlightCorridor.CanJoin(origin,end,_=>true) || FlightCorridor.CanJoin(origin,end,p=>p.X<540 || p.X>560)
        || FlightCorridor.CanJoin(origin,end with { Floor=1 },_=>true)) throw new Exception("unsafe join");
});
Console.WriteLine($"TOTAL: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
