using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AzurAssistant.Game.Navigation;

/// <summary>Plans a walk to the shop using the fixed home roads and a land-only approach.</summary>
internal sealed class HomeRoadNetwork
{
    private const int CellSize = 16;
    private const int GridWidth = 512;
    private const int HeaderLength = 20;
    private const double MaximumRoadJoin = 400;
    private const double LegLength = 170;
    private readonly NavigationMap _map;
    private readonly MapPosition[] _points;
    private readonly (int From, int To)[] _roads;
    private readonly int _shop;
    private readonly byte[] _ground;

    private sealed record Point(double X, double Y);
    private sealed record RoadConfig(int SchemaVersion, string CoordinateVersion, string WalkabilitySha256, int Shop,
        Point[] Points, int[][] Paths);

    internal HomeRoadNetwork(NavigationMap map, string? directory = null)
    {
        directory ??= NavigationLayout.DirectoryPath;
        var config = JsonSerializer.Deserialize<RoadConfig>(File.ReadAllText(Path.Combine(directory, "home-roads.json")))
            ?? throw new InvalidDataException("缺少家园道路定义。");
        if (config.SchemaVersion != 1 || config.CoordinateVersion != map.CoordinateVersion || map.Id != HomeSceneReader.MapId
            || config.Points.Length < 2 || config.Shop < 0 || config.Shop >= config.Points.Length
            || config.Paths.Any(path => path.Length < 2 || path.Any(i => i < 0 || i >= config.Points.Length)))
            throw new InvalidDataException("家园道路坐标不受支持。");
        _map = map;
        _points = config.Points.Select(p => map.Position(p.X, p.Y)).ToArray();
        _roads = config.Paths.SelectMany(path => path.Zip(path.Skip(1))).ToArray();
        _shop = config.Shop;
        var bytes = File.ReadAllBytes(Path.Combine(directory, "home-walkability.bin"));
        if (bytes.Length != HeaderLength + GridWidth * GridWidth
            || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(config.WalkabilitySha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("家园通行数据校验失败。");
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("AZHW"u8) || reader.ReadInt32() != 1
            || reader.ReadInt32() != GridWidth || reader.ReadInt32() != GridWidth || reader.ReadInt32() != CellSize)
            throw new InvalidDataException("家园通行数据格式无效。");
        _ground = bytes;
    }

    internal MapPosition Shop => _points[_shop];

    internal IReadOnlyList<MapPosition> Plan(MapPosition origin)
    {
        if (!_map.Contains(origin)) throw new NavigationException("当前坐标不属于家园地图。");
        var queue = new PriorityQueue<int, double>();
        var costs = Enumerable.Repeat(double.PositiveInfinity, _points.Length).ToArray();
        var parents = Enumerable.Repeat(-1, _points.Length).ToArray();
        var joins = new MapPosition?[_points.Length];
        foreach (var (from, to) in _roads)
        {
            var a = _points[from];
            var b = _points[to];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var along = Math.Clamp(((origin.X - a.X) * dx + (origin.Y - a.Y) * dy) / (dx * dx + dy * dy), 0, 1);
            var join = _map.Position(a.X + dx * along, a.Y + dy * along);
            var distance = origin.DistanceTo(join);
            if (distance > MaximumRoadJoin || !ClearApproach(origin, join)) continue;
            // Prefer joining a close road when an off-road shortcut has a smaller geometric length.
            Prefer(from, 3 * distance + join.DistanceTo(a), -1, join);
            Prefer(to, 3 * distance + join.DistanceTo(b), -1, join);
        }
        while (queue.TryDequeue(out var current, out var cost))
        {
            if (cost > costs[current]) continue;
            if (current == _shop) break;
            foreach (var (from, to) in _roads)
            {
                if (from == current) Prefer(to, cost + _points[from].DistanceTo(_points[to]), current, null);
                if (to == current) Prefer(from, cost + _points[from].DistanceTo(_points[to]), current, null);
            }
        }
        if (!double.IsFinite(costs[_shop])) throw new NavigationException("已定位家园，当前位置没有可确认的进路通往小铺。");

        var path = new Stack<MapPosition>();
        var node = _shop;
        while (parents[node] != -1)
        {
            path.Push(_points[node]);
            node = parents[node];
        }
        path.Push(_points[node]);
        path.Push(joins[node]!);
        var legs = new List<MapPosition>();
        var previous = origin;
        foreach (var target in path)
        {
            var length = previous.DistanceTo(target);
            if (length <= 5) continue;
            var count = (int)Math.Ceiling(length / LegLength);
            for (var i = 1; i <= count; i++) legs.Add(Interpolate(previous, target, (double)i / count));
            previous = target;
        }
        return legs;

        void Prefer(int next, double cost, int parent, MapPosition? join)
        {
            if (cost >= costs[next]) return;
            costs[next] = cost;
            parents[next] = parent;
            joins[next] = join;
            queue.Enqueue(next, cost);
        }
    }

    private bool ClearApproach(MapPosition start, MapPosition end)
    {
        var length = start.DistanceTo(end);
        var samples = Math.Max(1, (int)Math.Ceiling(length / (CellSize / 2d)));
        for (var i = 0; i < samples; i++)
        {
            var point = Interpolate(start, end, (double)i / samples);
            var index = HeaderLength + (int)point.Y / CellSize * GridWidth + (int)point.X / CellSize;
            if (_ground[index] != 0) return false;
        }
        return true;
    }

    private static MapPosition Interpolate(MapPosition start, MapPosition end, double t) => start with
    {
        X = start.X + (end.X - start.X) * t,
        Y = start.Y + (end.Y - start.Y) * t
    };
}
