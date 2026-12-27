using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

var (passed, failed) = (0, 0);
var temporary = Path.Combine(Path.GetTempPath(), "azur-route-recovery-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
void Check(string name, Action test)
{
    try { test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
}
void Assert(bool value) { if (!value) throw new Exception("Assertion failed"); }
var map = new NavigationMap("test", "test", 0, "v1", 1000, 1000, "", "", 1, 1, "", []);
var owner = new RouteMap(map.Id, map.Floor, map.CoordinateVersion);
var route = new RouteDefinition(4, "route", owner, null,
    [new("first", 100, 100, owner, 0), new("second", 200, 200, owner, 0)]);
RouteResumeState State() => new(route.Name, RouteRecoveryIdentity.Fingerprint(route), 1,
    map.Id, map.Floor, map.CoordinateVersion, 150, 150, DateTimeOffset.UtcNow);
try
{
    Check("resume valid", () => Assert(State().Matches(route, [map])));
    Check("resume changed point rejected", () => Assert(!State().Matches(route with { Points = [route.Points[0], route.Points[1] with { X = 201 }] }, [map])));
    Check("resume changed action rejected", () => Assert(!State().Matches(route with { AutoCombat = true }, [map])));
    Check("resume renamed route rejected", () => Assert(!State().Matches(route with { Name = "other" }, [map])));
    Check("resume invalid index rejected", () => Assert(!(State() with { PointIndex = 99 }).Matches(route, [map])));
    Check("resume negative index rejected", () => Assert(!(State() with { PointIndex = -1 }).Matches(route, [map])));
    Check("resume wrong floor rejected", () => Assert(!(State() with { Floor = 1 }).Matches(route, [map])));
    Check("resume wrong coordinate version rejected", () => Assert(!(State() with { CoordinateVersion = "v2" }).Matches(route, [map])));
    Check("resume other map rejected", () => Assert(!(State() with { MapId = "other" }).Matches(route, [map])));
    Check("resume NaN rejected", () => Assert(!(State() with { X = double.NaN }).Matches(route, [map])));
    Check("resume infinity rejected", () => Assert(!(State() with { Y = double.PositiveInfinity }).Matches(route, [map])));
    Check("resume boundary rejected", () => Assert(!(State() with { X = 1000 }).Matches(route, [map])));
    Check("resume negative coordinate rejected", () => Assert(!(State() with { X = -1 }).Matches(route, [map])));
    var resume = new RouteResumeStore(Path.Combine(temporary, "resume.json"));
    Check("resume atomic roundtrip", () => { var state = State(); Assert(resume.Save(state)); Assert(resume.Read() == state); });
    Check("resume invalid record not saved", () => Assert(!resume.Save(State() with { Y = double.NaN })));
    Check("resume unrelated completion preserved", () => { resume.ClearMatching(route with { Name = "other" }); Assert(resume.Read() is not null); });
    Check("resume matching completion cleared", () => { resume.ClearMatching(route); Assert(resume.Read() is null); });
    Check("resume malformed JSON ignored", () => { File.WriteAllText(resume.FilePath, "{"); Assert(resume.Read() is null); });
    var fixPath = Path.Combine(temporary, "autofix.json");
    var fix = new RouteAutoFixStore(fixPath, route);
    Check("autofix missing defaults", () => Assert(fix.PreferredStep(0) == -1));
    Check("autofix remembers valid step", () => { Assert(fix.Remember(0, 1)); Assert(new RouteAutoFixStore(fixPath, route).PreferredStep(0) == 1); });
    Check("autofix merges point records", () => { Assert(fix.Remember(1, 2)); Assert(fix.PreferredStep(0) == 1 && fix.PreferredStep(1) == 2); });
    Check("autofix bound to route revision", () => Assert(new RouteAutoFixStore(fixPath, route with { AutoCombat = true }).PreferredStep(0) == -1));
    Check("autofix rejects invalid step and index", () => Assert(!fix.Remember(1, 3) && !fix.Remember(-1, 0) && !fix.Remember(2, 0)));
    Check("autofix lock conflict preserves existing file", () =>
    {
        var before = File.ReadAllText(fixPath);
        using var locked = new FileStream(fixPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert(!fix.Remember(0, 2));
        Assert(File.ReadAllText(fixPath) == before);
    });
    Check("official route schema still roundtrips", () =>
    {
        var store = new RouteStore(Path.Combine(temporary, "routes"), [map]);
        var path = store.Save(route);
        var loaded = store.Read(path);
        Assert(loaded.SchemaVersion == 4 && loaded.MarkEggs is null && loaded.MarkKibo is null);
        Assert(RouteRecoveryIdentity.Fingerprint(loaded) == RouteRecoveryIdentity.Fingerprint(route));
    });
    Check("official route rejects unknown escapeStep", () =>
    {
        var directory = Path.Combine(temporary, "unknown"); Directory.CreateDirectory(directory);
        var store = new RouteStore(directory, [map]);
        var path = store.Save(route);
        var text = File.ReadAllText(path).Replace("\"name\": \"first\"", "\"name\": \"first\", \"escapeStep\": 1");
        File.WriteAllText(path, text);
        try { store.Read(path); throw new Exception("Unknown property accepted"); }
        catch (System.Text.Json.JsonException) { }
    });
}
finally { Directory.Delete(temporary, true); }
Console.WriteLine($"TOTAL: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
