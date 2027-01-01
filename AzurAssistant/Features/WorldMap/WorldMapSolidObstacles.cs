using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace AzurAssistant.Features.WorldMap;

public readonly record struct SolidObstacleBox(double MinX, double MinY, double MaxX, double MaxY, double TopMeters);

/// <summary>One canvas pixel per cell. Each row run stores [y, xStart, topCm, ...].</summary>
public sealed class WorldMapSolidObstacles
{
    private const int Size = 8192;
    private readonly SolidObstacleBox[] _boxes = [];
    private readonly int[][] _runs = [];
    private readonly int[] _rowStarts = [];
    public int Count { get; }

    private WorldMapSolidObstacles(SolidObstacleBox[] boxes)
    {
        _boxes = boxes;
        Count = boxes.Length;
    }

    private WorldMapSolidObstacles(int[][] runs)
    {
        _runs = runs;
        _rowStarts = new int[Size + 1];
        int row = -1, end = 0;
        foreach (var run in runs)
        {
            if (run is not { Length: >= 3 and <= Size + 2 } || (uint)run[0] >= Size
                || run[0] < row || run[1] < (run[0] == row ? end : 0) || run[1] > Size - (run.Length - 2))
                throw new InvalidDataException("建筑高度行范围或顺序无效");
            row = run[0];
            end = run[1] + run.Length - 2;
            _rowStarts[row + 1]++;
            Count += run.Length - 2;
        }
        for (var i = 1; i <= Size; i++) _rowStarts[i] += _rowStarts[i - 1];
    }

    public static WorldMapSolidObstacles? Load(string mapId)
    {
        if (string.IsNullOrWhiteSpace(mapId) || mapId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        foreach (var root in AssetRoots())
        {
            var path = Path.Combine(root, "obstacles", mapId + ".json.gz");
            if (File.Exists(path)) return LoadFile(path, mapId);
        }
        return null;
    }

    private readonly double[][] _overhead = [];
    private readonly int[][] _overheadRuns = [];
    private readonly int[] _overheadStarts = [];
    private sealed record Raster(string Format, string MapId, int Canvas, int[][] Runs, double[][]? Overhead,
        int[][]? OverheadRuns);

    private WorldMapSolidObstacles(Raster data) : this(data.Runs)
    {
        _overhead = data.Overhead ?? [];
        if (_overhead.Any(b => b is not { Length: 6 } || b.Any(v => !double.IsFinite(v)) || b[0] > b[2] || b[1] > b[3] || b[4] > b[5]))
            throw new InvalidDataException("悬空建筑范围无效");
        _overheadRuns = data.OverheadRuns ?? [];
        if (_overheadRuns.Length == 0) return;
        _overheadStarts = new int[Size + 1];
        var row = -1;
        // Different meshes may overlap in XY without occupying the intervening air.
        foreach (var run in _overheadRuns)
        {
            if (run is not { Length: >= 4 and <= Size * 2 + 2 } || run.Length % 2 != 0
                || (uint)run[0] >= Size || run[0] < row || run[1] < 0 || run[1] > Size - (run.Length - 2) / 2)
                throw new InvalidDataException("悬空障碍行范围或顺序无效");
            for (int j = 2; j < run.Length; j += 2)
                if (run[j] > run[j + 1]) throw new InvalidDataException("悬空障碍高度区间无效");
            row = run[0];
            _overheadStarts[row + 1]++;
        }
        for (var i = 1; i <= Size; i++) _overheadStarts[i] += _overheadStarts[i - 1];
    }

    internal static WorldMapSolidObstacles LoadFile(string path, string? mapId = null)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var data = JsonSerializer.Deserialize<Raster>(gzip, JsonSerializerOptions.Web);
        if (data is not { Format: "azur-solid-obstacles-v2" or "azur-solid-obstacles-v3", Canvas: Size, Runs.Length: > 0 }
            || (data.Format == "azur-solid-obstacles-v3" && data.OverheadRuns is null)
            || (mapId != null && mapId != data.MapId))
            throw new InvalidDataException("建筑障碍数据格式或地图编号无效：" + path);
        return new(data);
    }

    public static WorldMapSolidObstacles FromBoxes(IEnumerable<SolidObstacleBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        return new(boxes.ToArray());
    }

    /// <summary>Maximum absolute altitude in metres over the canvas query, or null in empty space.</summary>
    public double? MaxTop(double x0, double y0, double x1, double y1, double upperBound = double.PositiveInfinity)
    {
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1)) return null;
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);
        var floor = GroundTop(x0, y0, x1, y1);
        if (double.IsNegativeInfinity(upperBound)) return floor;
        var overhead = OverheadTop(x0, y0, x1, y1, double.NegativeInfinity, upperBound, firstHit: false);
        return overhead is double top ? Math.Max(floor ?? top, top) : floor;
    }

    /// <summary>Tests the canvas rectangle against suspended solids only, in absolute metres (inclusive).</summary>
    internal bool IntersectsOverhead(double x0, double y0, double x1, double y1, double minHeight, double maxHeight)
    {
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1)
            || !double.IsFinite(minHeight) || !double.IsFinite(maxHeight)) return false;
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);
        if (maxHeight < minHeight) (minHeight, maxHeight) = (maxHeight, minHeight);
        return OverheadTop(x0, y0, x1, y1, minHeight, maxHeight, firstHit: true).HasValue;
    }

    internal readonly record struct SpanMeters(double Bottom, double Top);

    internal SpanMeters[] Layers(double x, double y)
    {
        if (!(x >= 0 && x < Size && y >= 0 && y < Size)) return [];
        List<SpanMeters>? layers = null;
        foreach (var b in _overhead)
            if (x >= b[0] && x <= b[2] && y >= b[1] && y <= b[3]) (layers ??= []).Add(new(b[4],b[5]));
        var row = (int)y;
        if (_overheadRuns.Length != 0)
            for (var i = _overheadStarts[row]; i < _overheadStarts[row+1]; i++)
            {
                var run = _overheadRuns[i];
                var j = 2 + 2 * ((int)x - run[1]);
                if (j >= 2 && j + 1 < run.Length) (layers ??= []).Add(new(run[j] / 100d, run[j+1] / 100d));
            }
        if (layers is null) return [];
        layers.Sort((a,b) => a.Bottom.CompareTo(b.Bottom));
        var n = 0;
        for (var i=1; i<layers.Count; i++)
        {
            var a = layers[n]; var b = layers[i];
            if (b.Bottom <= a.Top) layers[n] = new(a.Bottom, Math.Max(a.Top,b.Top));
            else layers[++n] = b;
        }
        return layers.GetRange(0,n+1).ToArray();
    }

    internal double? LandingSurface(double x, double y, double previousHeight, double tolerance)
    {
        double? nearest = null;
        foreach (var layer in Layers(x,y))
            if (Math.Abs(layer.Top-previousHeight) <= tolerance && (nearest is null ||
                Math.Abs(layer.Top-previousHeight) < Math.Abs(nearest.Value-previousHeight))) nearest = layer.Top;
        return nearest;
    }

    private double? OverheadTop(double x0, double y0, double x1, double y1, double minHeight, double maxHeight, bool firstHit)
    {
        double? maximum = null;
        foreach (var b in _overhead)
        {
            if (b[2] < x0 || b[0] > x1 || b[3] < y0 || b[1] > y1 || b[4] > maxHeight || b[5] < minHeight) continue;
            if (firstHit) return b[5];
            maximum = Math.Max(maximum ?? b[5], b[5]);
        }
        if (_overheadRuns.Length == 0 || x1 < 0 || y1 < 0 || x0 >= Size || y0 >= Size) return maximum;
        int left = (int)Math.Max(0, x0), right = (int)Math.Min(Size - 1, x1);
        int first = (int)Math.Max(0, y0), last = (int)Math.Min(Size - 1, y1);
        for (int i = _overheadStarts[first]; i < _overheadStarts[last + 1]; i++)
        {
            var run = _overheadRuns[i]; // [y, xStart, baseCm, topCm, ...]
            var stop = Math.Min(run.Length, 2 + 2 * (right - run[1] + 1));
            for (int j = 2 + 2 * Math.Max(0, left - run[1]); j < stop; j += 2)
            {
                var top = run[j + 1] / 100.0;
                if (run[j] / 100.0 > maxHeight || top < minHeight) continue;
                if (firstHit) return top;
                maximum = Math.Max(maximum ?? top, top);
            }
        }
        return maximum;
    }

    private double? GroundTop(double x0, double y0, double x1, double y1)
    {
        if (_runs.Length != 0)
        {
            if (x1 < 0 || y1 < 0 || x0 >= Size || y0 >= Size) return null;
            int left = (int)Math.Max(0, x0), right = (int)Math.Min(Size - 1, x1);
            int first = (int)Math.Max(0, y0), last = (int)Math.Min(Size - 1, y1);
            var cm = int.MinValue;
            for (var i = _rowStarts[first]; i < _rowStarts[last + 1]; i++)
            {
                var run = _runs[i];
                var stop = Math.Min(run.Length, right - run[1] + 3);
                for (var j = Math.Max(2, left - run[1] + 2); j < stop; j++) cm = Math.Max(cm, run[j]);
            }
            return cm == int.MinValue ? null : cm / 100.0;
        }
        double? maximum = null;
        foreach (var box in _boxes)
        {
            if (box.MaxX < x0 || box.MinX > x1 || box.MaxY < y0 || box.MinY > y1) continue;
            if (maximum is null || box.TopMeters > maximum) maximum = box.TopMeters;
        }
        return maximum;
    }

    private static IEnumerable<string> AssetRoots()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "assets", "map");
            yield return Path.Combine(dir.FullName, "AzurAssistant", "assets", "map");
        }
    }
}
