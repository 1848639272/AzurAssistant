using AzurAssistant.Features.WorldMap;

static void Check(bool passed, string description)
{
    if (!passed) throw new InvalidOperationException(description);
}

var path = Path.Combine(AppContext.BaseDirectory, $"sweep-{Guid.NewGuid():N}.json");
var now = new DateTimeOffset(2026, 1, 1, 19, 59, 59, TimeSpan.Zero);
WorldMapSweep Open() => new(path, () => now);
try
{
    var sweep = Open();
    Check(!sweep.Record("unknown", 8, 8, 1), "unknown region");
    sweep.Record("a", 8, 8, 1);
    sweep.Record("a", 408, 8, 1);
    Check(sweep.CoveredCells("a") == 26, "continuous segment");
    sweep.Record("a", 824, 8, 1);
    sweep.Break("a");
    sweep.Record("a", 904, 8, 1);
    Check(sweep.CoveredCells("a") == 28, "jump and explicit break");
    sweep.Record("b", 8, 8, 1);
    sweep.Clear("a");
    var saved = Open();
    Check(!saved.TryGetGrid("a", out _) && saved.CoveredCells("b") == 1, "immediate clear and retention");
    sweep.Record("a", 920, 8, 1);
    Check(sweep.CoveredCells("a") == 1, "clear resets previous position");
    now = now.AddSeconds(1);
    sweep.Record("a", 8, 8, 1);
    saved = Open();
    Check(saved.CoveredCells("a") == 1 && saved.CoveredCells("b") == 0, "04:00 UTC+8 persisted reset");
    sweep.Record("b", 8, 8, 1);
    sweep.Flush();
    Check(Open().CoveredCells("b") == 1 && sweep.Error is null, "flush");
    Console.WriteLine("MapCoverage PASS");
}
finally
{
    File.Delete(path);
}

// Synthetic fixtures only. Production supplies both types.
namespace AzurAssistant.Features.WorldMap
{
    internal sealed record WorldMapRegion(double MetersPerPixel)
    {
        public const int CanvasSize = 8192;
        public static WorldMapRegion? ByKey(string key) => key is "a" or "b" ? new(1) : null;
    }
}

namespace AzurAssistant.Runtime
{
    internal sealed class AssistantPaths
    {
        public static AssistantPaths Current { get; } = new();
        public string UserDirectory => AppContext.BaseDirectory;
    }
}
