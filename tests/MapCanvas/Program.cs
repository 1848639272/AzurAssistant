using System.IO;
using System.Windows;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.UI;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var path = Path.Combine(Path.GetTempPath(), $"map-canvas-{Guid.NewGuid():N}.json");
        var main = new MapCanvas();
        var mini = new MapCanvas();
        var key = WorldMapRegion.All[0].Key;
        var other = WorldMapRegion.All[1].Key;
        var sweep = new WorldMapSweep(path);
        try
        {
            main.SetSweep(sweep);
            mini.SetSweep(sweep);
            main.SetRangeRing(true, 60);
            mini.SetRangeRing(false, 60);
            main.SetRoutes([new WorldMapRoute("sample", key, "sample", null, [])]);
            main.AddTrackPoint(other, 100, 100);
            sweep.Record(other, 100, 100, 60);
            foreach (var (writer, clearer) in new[] { (main, mini), (mini, main) })
            {
                writer.AddTrackPoint(key, 200, 200);
                writer.AddTrackPoint(key, 230, 230);
                writer.AddTrackPoint(key, 2000, 2000);
                Require(clearer.TrackSegmentsOf(key).Count == 2, "shared segments");
                Require(sweep.Record(key, 200, 200, 60), "coverage setup");
                clearer.ClearTrack(key);
                Require(writer.TrackSegmentsOf(key).Count == 0 && clearer.TrackOf(key).Count == 0, "both canvases clear");
                Require(sweep.CoveredCells(key) == 0 && sweep.Error is null, "coverage cleared");
                Require(writer.TrackOf(other).Count == 1 && sweep.CoveredCells(other) > 0, "other region retained");
                Require(main.Routes.Count == 1 && main.ShowRangeRing && !mini.ShowRangeRing && mini.RangeMeters == 60, "layers retained");
            }

            sweep.Record(key, 300, 300, 60);
            sweep.Flush();
            var restored = new WorldMapSweep(path);
            Require(restored.CoveredCells(key) > 0, "restored coverage");
            main.SetSweep(restored);
            mini.SetSweep(restored);
            mini.ClearTrack(key);
            var saved = new WorldMapSweep(path);
            Require(saved.CoveredCells(key) == 0 && saved.CoveredCells(other) > 0, "persisted coverage-only clear");
            main.Measure(new Size(320, 240));
            main.Arrange(new Rect(0, 0, 320, 240));
            Require(main.ScreenToMap(main.MapToScreen(4096, 4096)) == new Point(4096, 4096), "coordinate round trip");
            Console.WriteLine("MapCanvas: PASS");
        }
        finally
        {
            main.SetSweep(null);
            mini.SetSweep(null);
            WorldMapPlayerTrack.Shared.Clear(key);
            WorldMapPlayerTrack.Shared.Clear(other);
            File.Delete(path);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
