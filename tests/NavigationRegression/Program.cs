using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;
using NavigationRegression;

var (passed, failed) = await CloudHoldTests.RunAsync();
var temporary = Path.Combine(Path.GetTempPath(), "azur-navigation-" + Guid.NewGuid().ToString("N"));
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
    Check("cruise arrival threshold", () => Assert(CoordinateMover.FlightCruiseReached(30, CoordinateMover.FlightCruiseArrivalRadius) && !CoordinateMover.FlightCruiseReached(30.1, CoordinateMover.FlightCruiseArrivalRadius)));
    Check("cruise stall requires full two-second window", () => Assert(!CoordinateMover.FlightCruiseStalled(TimeSpan.FromSeconds(1.99), 0) && CoordinateMover.FlightCruiseStalled(TimeSpan.FromSeconds(2), 5.99)));
    Check("cruise real movement resets stall", () => Assert(!CoordinateMover.FlightCruiseStalled(TimeSpan.FromSeconds(3), 6)));
    Check("cruise steering packets bounded both directions", () => Assert(CoordinateMover.FlightCruisePacket(900) == 192 && CoordinateMover.FlightCruisePacket(-900) == -192 && CoordinateMover.FlightCruisePacket(100) == 100));
    CruiseTests.Run(Check);
    FlightBudgetTests.Run(Check, map, .25);
    Check("height budget counts completed lifts independently of elapsed time", () =>
    {
        var height = new FlightHeightBudget();
        height.AddClimb(TimeSpan.FromSeconds(15));
        Assert(height.ClimbSeconds == 15 && !height.ShouldReset);
        height.Reset();
        height.AddClimb(TimeSpan.FromSeconds(5));
        height.CompletedLift();
        Assert(height.ShouldReset && height.ObstacleLifts == 1 && height.ClimbSeconds == 5);
        height.Reset();
        Assert(!height.ShouldReset && height.ObstacleLifts == 0 && height.ClimbSeconds == 0);
    });
    Check("height ignores negative duration", () => { var height = new FlightHeightBudget(); height.AddClimb(TimeSpan.FromSeconds(-3)); Assert(height.ClimbSeconds == 0); });
    Check("flight recovery stops after three lifts across mover rebuild", () =>
    {
        var target = map.Position(300, 100); var at = map.Position(100, 100);
        var memo = new FlightObstacleMemo(); memo.Bind("1", target);
        for (var i = 0; i < 3; i++)
        {
            var attempt = new CoordinateMover.ObstacleAttempts(startStep: memo.Step, memo: memo); attempt.Restore(memo);
            attempt.NextIsDouble(at, target, true);
            var action = attempt.NextFlightManeuver();
            Assert(action.Backpedal.TotalSeconds == new[] { 2.4, 3.0, 3.6 }[i] && action.Lift.TotalSeconds == 5);
            Assert(action.Side == 0 && action.SideSeconds == TimeSpan.Zero && attempt.LastStep == i);
            attempt.Record(at); attempt.NoteLift(); memo.RecordBlocked(at, attempt.NextStep);
        }
        var rebuilt = new CoordinateMover.ObstacleAttempts(startStep: memo.Step, memo: memo); rebuilt.Restore(memo);
        try { rebuilt.NextIsDouble(at, target, true); throw new Exception("Fourth attempt accepted"); } catch (WallStuckException) { }
    });
    Check("new target clears flight failure count", () =>
    {
        var memo = new FlightObstacleMemo(); memo.Bind("1", map.Position(100, 100)); memo.NoteLift(); memo.NoteLift(); memo.NoteLift();
        memo.Bind("2", map.Position(200, 100)); Assert(memo.LiftAttempts == 0 && memo.Step == -1 && memo.EscapeFrom is null);
    });
    Check("autofix preferred step survives restored target", () =>
    {
        var target = map.Position(300, 100); var at = map.Position(100, 100); var memo = new FlightObstacleMemo(); memo.Bind("1", target);
        var attempt = new CoordinateMover.ObstacleAttempts(preferredStep: 2, memo: memo); attempt.Restore(memo);
        attempt.NextIsDouble(at, target, true); Assert(attempt.NextFlightManeuver().Backpedal.TotalSeconds == 3.6 && attempt.LastStep == 2);
    });
    Check("two second stationary flight triggers blockage", () =>
    {
        var progress = new ForwardProgress(TimeSpan.Zero, 100); var at = map.Position(100, 100);
        Assert(!progress.ObserveFlight(TimeSpan.Zero, 100, at));
        Assert(progress.ObserveFlight(TimeSpan.FromSeconds(2), 100, at) && progress.FlightStuckInPlace);
    });
    Check("flight displacement prevents false stationary blockage", () =>
    {
        var progress = new ForwardProgress(TimeSpan.Zero, 100); progress.ObserveFlight(TimeSpan.Zero, 100, map.Position(100, 100));
        Assert(!progress.ObserveFlight(TimeSpan.FromSeconds(2), 80, map.Position(120, 100)) && !progress.FlightStuckInPlace);
    });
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
    Check("resume atomic roundtrip", () => { Assert(resume.Save(State())); Assert(resume.Read() == State() with { SavedAt = resume.Read()!.SavedAt }); });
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
