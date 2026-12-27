// 交互参考：APbetterMap 的扫图覆盖和北京时间 04:00 换日，来源见 THIRD_PARTY.md。
// 本项目定制：主地图与悬浮小地图共用的覆盖记录、变更通知和本地持久化。
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.WorldMap;

/// <summary>
/// 跑图「范围轨迹」（继承 APbetterMap 的扫图覆盖）：记录玩家移动扫过的范围，主地图与悬浮小地图共用。
/// 以 16 画布像素为一格（512×512 网格），每次定位把「上一位置 → 当前位置」线段按半径涂成已扫区域；
/// 按北京时间每天 04:00 换日自动清空，可手动清空当前地图。数据存 data/map-sweep.json（Deflate + Base64）。
/// </summary>
public sealed class WorldMapSweep
{
    public const int CellSize = 16;
    public const int Side = WorldMapRegion.CanvasSize / CellSize;
    /// <summary>两次定位跳变超过此画布像素数视为切图/传送，不把中间连成一条扫过的线。</summary>
    public const double MaxSegmentJump = 400;
    private static readonly TimeSpan SaveThrottle = TimeSpan.FromSeconds(3);

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _grids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double X, double Y)> _last = new(StringComparer.Ordinal);
    private string _day;
    private long _version;
    private long _lastSaveTick = long.MinValue;
    private bool _dirty;

    /// <summary>进程内共享实例（主地图页与悬浮小地图共用同一份覆盖记录）。</summary>
    public static WorldMapSweep Shared { get; } = new();

    /// <summary>覆盖记录变化（新增覆盖 / 清空 / 换日）时在原线程触发，供画布重绘。</summary>
    public event Action? Changed;

    public string? Error { get; private set; }
    public long Version => Interlocked.Read(ref _version);

    public WorldMapSweep(string? path = null, Func<DateTimeOffset>? clock = null)
    {
        _path = path ?? Path.Combine(AssistantPaths.Current.UserDirectory, "data", "map-sweep.json");
        _clock = clock ?? (() => DateTimeOffset.Now);
        _day = DayKey(_clock());
        Load();
    }

    /// <summary>换日键：北京时间 04:00 切日（03:59 仍算前一天，与 APbetterMap 一致）。</summary>
    public static string DayKey(DateTimeOffset now) =>
        now.ToOffset(TimeSpan.FromHours(8)).AddHours(-4).ToString("yyyy-MM-dd");

    /// <summary>该区域当前网格的拷贝（512×512，1 = 已扫）；没有覆盖返回 false。</summary>
    public bool TryGetGrid(string regionKey, out byte[] grid)
    {
        lock (_gate)
        {
            if (_grids.TryGetValue(regionKey, out var g))
            {
                grid = (byte[])g.Clone();
                return true;
            }
        }
        grid = [];
        return false;
    }

    /// <summary>该区域已覆盖的格子数（调试/测试用）。</summary>
    public int CoveredCells(string regionKey)
    {
        lock (_gate)
        {
            if (!_grids.TryGetValue(regionKey, out var g)) return 0;
            var count = 0;
            foreach (var v in g) if (v != 0) count++;
            return count;
        }
    }

    /// <summary>
    /// 记录一次定位：把上一位置到当前位置的移动范围涂成已扫（换日自动清空；跳变过大只标记当前点）。
    /// </summary>
    public bool Record(string regionKey, double x, double y, double meters)
    {
        var region = WorldMapRegion.ByKey(regionKey);
        if (region is null || region.MetersPerPixel <= 0 || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        if (!double.IsFinite(meters) || meters <= 0)
        {
            Break(regionKey);
            return false;
        }
        var radiusPx = Math.Min(meters, 400) / region.MetersPerPixel;
        var changed = false;
        var dayReset = false;
        lock (_gate)
        {
            var today = DayKey(_clock());
            if (today != _day)
            {
                _day = today;
                _grids.Clear();
                _last.Clear();
                _dirty = true;
                _version++;
                dayReset = true;
            }
            if (!_grids.TryGetValue(regionKey, out var grid))
                _grids[regionKey] = grid = new byte[Side * Side];
            if (_last.TryGetValue(regionKey, out var prev) && Distance(prev.X, prev.Y, x, y) <= MaxSegmentJump)
                changed = MarkSegment(grid, prev.X, prev.Y, x, y, radiusPx);
            else
                changed = MarkSegment(grid, x, y, x, y, radiusPx);
            _last[regionKey] = (x, y);
            if (changed)
            {
                _dirty = true;
                _version++;
            }
            // 本项目定制：换日清理与手动清理一样立即落盘，即使新点没有覆盖格心。
            var nowTick = Environment.TickCount64;
            if (dayReset || (changed && (_lastSaveTick == long.MinValue ||
                                         nowTick - _lastSaveTick >= (long)SaveThrottle.TotalMilliseconds)))
            {
                SaveLocked();
                _lastSaveTick = nowTick;
            }
        }
        if (changed || dayReset) RaiseChanged();
        return changed || dayReset;
    }

    /// <summary>Keep recorded disks but do not connect the next scan across an unknown interval.</summary>
    public void Break(string regionKey)
    {
        lock (_gate) _last.Remove(regionKey);
    }

    /// <summary>清空某张地图的范围轨迹（立即落盘）。</summary>
    public void Clear(string regionKey)
    {
        var changed = false;
        lock (_gate)
        {
            if (_grids.Remove(regionKey)) changed = true;
            _last.Remove(regionKey);
            if (changed)
            {
                _dirty = true;
                _version++;
                SaveLocked();
                _lastSaveTick = Environment.TickCount64;
            }
        }
        if (changed) RaiseChanged();
    }

    /// <summary>把尚未落盘的变化立即写入磁盘（退出/切页时调用）。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            SaveLocked();
            _lastSaveTick = Environment.TickCount64;
        }
    }

    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { ((Action)handler)(); } catch { }
        }
    }

    private static bool MarkSegment(byte[] grid, double x0, double y0, double x1, double y1, double radiusPx)
    {
        var r = Math.Max(1, radiusPx);
        var minCx = Math.Max(0, (int)Math.Floor((Math.Min(x0, x1) - r) / CellSize));
        var maxCx = Math.Min(Side - 1, (int)Math.Floor((Math.Max(x0, x1) + r) / CellSize));
        var minCy = Math.Max(0, (int)Math.Floor((Math.Min(y0, y1) - r) / CellSize));
        var maxCy = Math.Min(Side - 1, (int)Math.Floor((Math.Max(y0, y1) + r) / CellSize));
        var changed = false;
        for (var cy = minCy; cy <= maxCy; cy++)
        {
            var py = cy * CellSize + CellSize / 2.0;
            var row = cy * Side;
            for (var cx = minCx; cx <= maxCx; cx++)
            {
                var idx = row + cx;
                if (grid[idx] != 0) continue;
                var px = cx * CellSize + CellSize / 2.0;
                if (DistanceToSegment(px, py, x0, y0, x1, y1) <= r)
                {
                    grid[idx] = 1;
                    changed = true;
                }
            }
        }
        return changed;
    }

    private static double Distance(double x0, double y0, double x1, double y1)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceToSegment(double px, double py, double x0, double y0, double x1, double y1)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Distance(px, py, x0, y0);
        var t = Math.Clamp(((px - x0) * dx + (py - y0) * dy) / len2, 0, 1);
        return Distance(px, py, x0 + dx * t, y0 + dy * t);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("Day", out var day) || day.ValueKind != JsonValueKind.String || day.GetString() != _day)
                return; // 不是今天（过了 04:00）就当作新的一天
            if (!root.TryGetProperty("Regions", out var regions) || regions.ValueKind != JsonValueKind.Object) return;
            foreach (var region in regions.EnumerateObject())
            {
                if (region.Value.ValueKind != JsonValueKind.String || WorldMapRegion.ByKey(region.Name) is null) continue;
                try
                {
                    var bytes = Decompress(Convert.FromBase64String(region.Value.GetString() ?? ""));
                    if (bytes.Length == Side * Side) _grids[region.Name] = bytes;
                }
                catch { }
            }
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    private void SaveLocked()
    {
        try
        {
            var regions = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var pair in _grids)
            {
                if (pair.Value.Length != Side * Side) continue;
                regions[pair.Key] = Convert.ToBase64String(Compress(pair.Value));
            }
            var payload = new Dictionary<string, object>
            {
                ["Day"] = _day,
                ["Regions"] = regions,
            };
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload));
            File.Move(temp, _path, overwrite: true);
            _dirty = false;
            Error = null;
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }
}
