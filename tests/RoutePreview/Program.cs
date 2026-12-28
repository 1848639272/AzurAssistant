using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;
using AzurAssistant.UI;

var map = new RouteMap("test", 0, "v1");
NavigationMap nav = new(map.Id, "Test", 0, "v1", 100, 100, "", "", 1, 1, "", []);
RoutePoint Leg(int x, int y, int fromX, int fromY) =>
    new("leg", x, y, map, Terrain: new(fromX, fromY, 0, 0, 10, 0, 0, 60));
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

RoutePoint[] points = [new("start", 1, 1, map), new("walk", 2, 1, map),
    new("jump", null, null, map, TeleportId: "t", Landing: new(map, 3, 1)),
    Leg(4, 1, 3, 1), Leg(5, 1, 4, 1), Leg(6, 1, 5, 1), Leg(6, 2, 6, 1), Leg(6, 1, 6, 2),
    new("wait", null, null, map, Action: new("wait", Seconds: 1)), Leg(6, 0, 6, 1)];
var geometry = RoutePreviewGeometry.Build(points, map, [nav]);
Check(geometry.Vertices.Select(v => v.Index).SequenceEqual([0, 1, 2, 5, 6, 7, 9]), "vertex indices");
Check(geometry.Strokes.Count == 2 && geometry.Strokes[1][0].IsLanding, "teleport boundary");
Check(geometry.Nearest(new(map.Id, 0, "v1", 6, 2))?.Index == 6, "nearest original point");
Check(!RoutePreviewGeometry.IsHeightSample(points[3] with { PreciseLanding = true }, points[4]), "landing");
Check(!RoutePreviewGeometry.IsHeightSample(points[3], Leg(5, 1, 3, 1)), "discontinuous leg");
Check(!RoutePreviewGeometry.IsHeightSample(points[3], points[4] with { Map = map with { Floor = 1 } }), "floor");

var rows = points.Select((p, i) => new RoutePointDraft(p, "Test", null, i + 1)).ToArray();
var visible = MainViewModel.DisplayRows(rows);
Check(visible.Select(r => r.Number).SequenceEqual([1, 2, 3, 6, 7, 8, 9, 10]), "visible rows");
Check(visible[4] == rows[6], "selection identity");
visible[3].EnabledForRun = false;
MainViewModel.SyncSampleSelection(rows);
Check(rows.Where(r => !r.EnabledForRun).Select(r => r.Number).SequenceEqual([4, 5, 6]), "leg selection");
Console.WriteLine("Route preview checks passed.");
