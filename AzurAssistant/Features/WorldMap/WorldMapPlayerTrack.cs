using System;

namespace AzurAssistant.Features.WorldMap;

/// <summary>
/// 跑图「轨迹」（玩家实际走过的路线折线）：主地图页与悬浮小地图共用同一份数据，
/// 任意一边记录新位置另一边立刻能看到，任意一边清空两边一起清空。
/// 与地图上手画的「路线」（.apbroute.json）不是一回事。
/// 轨迹相邻两点距离超过 <see cref="JumpBreakPixels"/>（画布像素，对应传送/切图/定位跳变）会另起一段，
/// 不把两点硬连成一条横穿地图的假轨迹线。
/// </summary>
public sealed class WorldMapPlayerTrack
{
    /// <summary>相邻轨迹点跳变超过该画布像素数（与范围轨迹同一阈值，400 px ≈ 100 米）时断段，不连线。</summary>
    // 本项目定制：独立维护原 WorldMapSweep.MaxSegmentJump 的画布像素阈值。
    public const double JumpBreakPixels = 400;
    /// <summary>单段轨迹最多保留的点数（超出丢最早的）。</summary>
    public const int MaxPointsPerSegment = 600;
    /// <summary>每张图最多保留的轨迹段数（超出丢最早的一段，避免传送/跳变过多时无限增长）。</summary>
    public const int MaxSegments = 40;

    private readonly object _gate = new();
    private readonly Dictionary<string, List<List<(double X, double Y)>>> _segments = new(StringComparer.Ordinal);

    /// <summary>进程内共享实例（主地图页与悬浮小地图共用同一份轨迹）。</summary>
    public static WorldMapPlayerTrack Shared { get; } = new();

    /// <summary>某张图的所有轨迹段（每段是一串连续位置，按时间顺序）；返回拷贝，调用方可安全遍历。</summary>
    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> SegmentsOf(string regionKey)
    {
        lock (_gate)
        {
            if (!_segments.TryGetValue(regionKey, out var segments) || segments.Count == 0)
                return [];
            var result = new List<IReadOnlyList<(double X, double Y)>>(segments.Count);
            foreach (var segment in segments)
                if (segment.Count > 0) result.Add(segment.ToArray());
            return result;
        }
    }

    /// <summary>该图轨迹总点数（调试/测试用）。</summary>
    public int PointCount(string regionKey)
    {
        lock (_gate)
        {
            if (!_segments.TryGetValue(regionKey, out var segments)) return 0;
            var count = 0;
            foreach (var segment in segments) count += segment.Count;
            return count;
        }
    }

    /// <summary>记录一次定位位置。和上一位置几乎重合（< 0.5 px）时忽略并返回 false。</summary>
    public bool Add(string regionKey, double x, double y)
    {
        if (string.IsNullOrEmpty(regionKey) || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        lock (_gate)
        {
            if (!_segments.TryGetValue(regionKey, out var segments)) _segments[regionKey] = segments = [];
            if (segments.Count == 0) segments.Add([]);
            var current = segments[^1];
            if (current.Count > 0)
            {
                var last = current[^1];
                if (Math.Abs(last.X - x) < 0.5 && Math.Abs(last.Y - y) < 0.5) return false;
                if (Math.Sqrt((last.X - x) * (last.X - x) + (last.Y - y) * (last.Y - y)) > JumpBreakPixels)
                {
                    current = [];
                    segments.Add(current);
                    if (segments.Count > MaxSegments) segments.RemoveAt(0);
                }
            }
            current.Add((x, y));
            if (current.Count > MaxPointsPerSegment) current.RemoveRange(0, current.Count - MaxPointsPerSegment);
            return true;
        }
    }

    /// <summary>清空某张图的轨迹（主地图页与悬浮小地图同时生效）。</summary>
    public bool Clear(string regionKey)
    {
        lock (_gate) return _segments.Remove(regionKey);
    }

    /// <summary>清空全部地图的轨迹。</summary>
    public bool ClearAll()
    {
        lock (_gate)
        {
            if (_segments.Count == 0) return false;
            _segments.Clear();
            return true;
        }
    }
}
