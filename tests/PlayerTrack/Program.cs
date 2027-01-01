using AzurAssistant.Features.WorldMap;

static void Check(bool passed, string description)
{
    if (!passed) throw new InvalidOperationException(description);
}

var track = new WorldMapPlayerTrack();
Check(!track.Add("", 1, 1) && !track.Add("a", double.NaN, 1), "invalid sample");
Check(track.Add("a", 0, 0) && !track.Add("a", .49, .49), "jitter");
var snapshot = track.SegmentsOf("a");
track.Add("a", 400, 0);
track.Add("a", 801, 0);
Check(snapshot.Single().Count == 1, "snapshot isolation");
Check(track.SegmentsOf("a").Select(s => s.Count).SequenceEqual([2, 1]), "jump threshold");
for (int i = 0; i <= WorldMapPlayerTrack.MaxPointsPerSegment; i++) track.Add("b", i, 0);
Check(track.SegmentsOf("b").Single()[0].X == 1, "point eviction");
for (int i = 0; i <= WorldMapPlayerTrack.MaxSegments; i++) track.Add("c", i * 500, 0);
Check(track.SegmentsOf("c")[0][0].X == 500, "segment eviction");
Check(track.Clear("a") && !track.Clear("a") && track.PointCount("b") == 600, "region isolation");
Check(track.ClearAll() && !track.ClearAll() && track.PointCount("c") == 0, "clear all");
Console.WriteLine("PlayerTrack PASS");
