using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.WorldMap;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

/// <summary>小地图图标匹配到的固定刷新点（Name=点位名，Id=点位 ID）；未匹配为 null。</summary>
internal sealed record MarkerMatch(string Name, string Id, double? SceneMeters = null, MapPosition? Target = null);

internal sealed class RouteMarkerFound(NavigationObservation world, FrameSnapshot detected, bool egg, bool kibo,
    MapPosition? detectedPosition = null, MarkerMatch? eggMatch = null, MarkerMatch? kiboMatch = null,
    double? eggSceneMeters = null, double? kiboSceneMeters = null,
    IReadOnlyList<MarkerMatch>? eggMatches = null, IReadOnlyList<MarkerMatch>? kiboMatches = null) : Exception
{
    public NavigationObservation World { get; } = world;
    public FrameSnapshot Detected { get; } = detected;
    public bool Egg { get; } = egg;
    public bool Kibo { get; } = kibo;
    public MapPosition? DetectedPosition { get; } = detectedPosition ?? world.Position;
    public IReadOnlyList<MarkerMatch> EggMatches { get; } = eggMatches ?? (eggMatch is null ? [] : [eggMatch]);
    public IReadOnlyList<MarkerMatch> KiboMatches { get; } = kiboMatches ?? (kiboMatch is null ? [] : [kiboMatch]);
    public MarkerMatch? EggMatch => EggMatches.FirstOrDefault();
    public MarkerMatch? KiboMatch => KiboMatches.FirstOrDefault();
    public double? EggSceneMeters { get; } = eggSceneMeters;
    public double? KiboSceneMeters { get; } = kiboSceneMeters;
    internal IReadOnlyList<MapPosition> CatchTargets { get; init; } = [];
    internal string? CatchMarkerId(MapPosition target)
    {
        // 候选坐标去重后又按距离选取，不能用序号去取 KiboMatches。
        var ids = KiboMatches.Where(m => m.Target == target).Select(m => m.Id).Distinct().ToArray();
        return ids is [var id] && WorldMapMarkerPoi.IsKiboMark(id) ? id : null;
    }
    internal CruiseAltitude.AirborneFix? DepartureHeight { get; set; }
}

internal sealed class RouteMarkers(bool eggs, bool kibo, string? logDirectory,
    Func<RouteMarkerFound, RouteMarkerFound?>? onConfirmed = null, RouteMarkers.Counter? specialCount = null,
    Action<string>? log = null, NavigationLayout? layout = null) : IDisposable
{
    internal RouteMarkers(bool eggs, bool kibo, string? directory, Func<RouteMarkerFound,RouteMarkerFound?>? confirm,
        WorldMarkerCounter? counter, TaskExecution execution, CancellationToken cancellation)
        : this(eggs,kibo,directory,confirm)
    {
        _execution=execution;
        _cancellation=cancellation;
        _sharedCounter=counter;
    }
    private readonly WorldMarkerCounter? _sharedCounter;
    private readonly TaskExecution? _execution;
    private readonly CancellationToken _cancellation;
    private int? _sampleGeneration;

    internal sealed class Counter(TimeSpan clearDelay, bool firstKiboFrame = false)
    {
        internal bool FirstKiboFrame => firstKiboFrame;
        private int _confirmed, _candidate = -1;
        private TimeSpan _since, _last;
        private readonly object _gate = new();
        private readonly List<Tracklet> _targets = [];
        private MapPosition? _position;
        private TimeSpan _sampleTime;

        private sealed class Tracklet(MinimapHit hit, TimeSpan time)
        {
            public MinimapHit Hit = hit;
            public TimeSpan Seen = time;
            public bool Reported;
            public MinimapHit? Confirmation;
            public MapPosition? Anchor = hit.KiboTarget;
        }

        // 奇波出生区是候选，不是身份。先配准可靠坐标，再用缺方位/缺距离的观测维持轨迹。
        private void AssociateKibo(MapPosition position, TimeSpan time, IReadOnlyList<MinimapHit> hits,
            List<MinimapHit> fresh)
        {
            if (WorldMapRegion.ByMapId(position.MapId) is not { } region) return;
            var scale = region.MetersPerPixel;
            double Cost(Tracklet track, MinimapHit hit)
            {
                if (track.Anchor is { } anchor)
                {
                    if (hit.KiboTarget is { } target)
                    {
                        var distance = anchor.DistanceTo(target) * scale;
                        return distance <= KiboDriftMeters ? distance : double.PositiveInfinity;
                    }
                    if (hit.Match.Bearing.HasValue || hit.Match.SceneMeters.HasValue)
                        return ConsistentArea((anchor.X - position.X) * scale, (anchor.Y - position.Y) * scale,
                            hit.Match.Bearing, hit.Match.SceneMeters) ? Separation(track.Hit, hit) : double.PositiveInfinity;
                }
                if (track.Seen != _sampleTime || time - track.Seen >= TimeSpan.FromSeconds(2)) return double.PositiveInfinity;
                return Separation(track.Hit, hit);
            }

            var assigned = new HashSet<int>();
            var pairs = (from i in Enumerable.Range(0, hits.Count)
                         from track in _targets
                         let cost = Cost(track, hits[i])
                         where double.IsFinite(cost)
                         orderby hits[i].KiboTarget is not null descending, track.Anchor is not null descending, cost
                         select (i, track)).ToArray();
            foreach (var (i, track) in pairs)
            {
                if (track.Seen == time || !assigned.Add(i)) continue;
                var hit = hits[i];
                if (!track.Reported && hit.KiboTarget is not null && track.Seen == _sampleTime)
                {
                    track.Confirmation = hit;
                    fresh.Add(track.Confirmation);
                    track.Reported = true;
                }
                track.Anchor ??= hit.KiboTarget;
                track.Hit = hit;
                track.Seen = time;
            }
            for (var i = 0; i < hits.Count; i++)
            {
                if (assigned.Contains(i)) continue;
                var hit = hits[i];
                var track = new Tracklet(hit, time);
                _targets.Add(track);
                if (!firstKiboFrame || hit.KiboTarget is null) continue;
                track.Confirmation = hit;
                track.Reported = true;
                fresh.Add(hit);
            }
            if (fresh.Count > 0)
            {
                // 只排除本帧仍可见的已绑定目标，新增目标由 ResolveAreas 逐个分配。
                var occupied = _targets.Where(t => t.Seen == time).Select(t => t.Confirmation?.Area?.Id).OfType<string>().ToArray();
                foreach (var hit in fresh) hit.Area!.Occupied = occupied;
            }
        }

        // 跑图首帧有效紫标直接确认，蛋和巡猎保持原有连续确认。
        internal List<MinimapHit> ObserveTargets(MapPosition position, TimeSpan time, IReadOnlyList<MinimapHit> hits)
        {
            lock (_gate)
            {
                if (_position is not null && time <= _sampleTime) return [];
                if (_position is null || !_position.SameMap(position)) _targets.Clear();
                var continuous = time - _sampleTime < TimeSpan.FromSeconds(2);
                var hold = clearDelay > TimeSpan.FromSeconds(2) ? clearDelay : TimeSpan.FromSeconds(2);
                _targets.RemoveAll(t => t.Reported ? time - t.Seen > hold : !continuous);
                var fresh = new List<MinimapHit>();
                if (hits.Count > 0 && hits[0].IsKibo)
                    AssociateKibo(position, time, hits.DistinctBy(h => (h.Center, h.KiboTarget)).ToList(), fresh);
                else foreach (var hit in hits.OrderByDescending(h => h.Match.Poi is not null))
                {
                    var key = PoiKey(hit.Match.Poi?.Id);
                    Tracklet? track;
                    if (key is not null)
                    {
                        track = _targets.Find(t => PoiKey(t.Hit.Match.Poi?.Id) == key);
                        if (track?.Seen == time) continue; // 同帧同 ID 不能自我确认
                    }
                    else
                    {
                        // 未命中固定点的图标按距离、方位与屏幕连续性一对一关联。
                        track = _targets.Where(t => t.Seen != time && t.Hit.Match.Poi is null)
                            .MinBy(t => Separation(t.Hit, hit));
                        if (track is not null && !double.IsFinite(Separation(track.Hit, hit))) track = null;
                    }
                    if (track is null && key is null && continuous && hit.Match.Bearing is null)
                    {
                        // OCR 暂时失读时沿用已报目标，明确的新 ID 始终独立确认。
                        var prior = _targets.Find(t => t.Reported && t.Seen == _sampleTime && t.Hit.Match.Poi is not null
                            && Separation(t.Hit, hit) <= 18);
                        if (prior is not null)
                        {
                            prior.Hit = hit with { Match = hit.Match with { Poi = prior.Hit.Match.Poi } };
                            prior.Seen = time;
                            continue;
                        }
                    }
                    if (track is null)
                    {
                        _targets.Add(new(hit, time));
                        continue;
                    }
                    if (!track.Reported && continuous && track.Seen == _sampleTime)
                    {
                        fresh.Add(hit);
                        track.Reported = true;
                    }
                    track.Seen = time;
                    track.Hit = hit;
                }
                _targets.RemoveAll(t => !t.Reported && t.Seen != time);
                _sampleTime = time;
                _position = position;
                return fresh;
            }
        }

        private static double Separation(MinimapHit a, MinimapHit b)
        {
            var range = a.Match.SceneMeters is { } m && b.Match.SceneMeters is { } n ? Math.Abs(m - n) : 0;
            var angle = a.Match.Bearing is { } x && b.Match.Bearing is { } y ? Math.Abs((x - y + 540) % 360 - 180) : 0;
            var screen = a.Center is { } p && b.Center is { } q ? Math.Abs(p.X - q.X) + Math.Abs(p.Y - q.Y) : 0;
            return range > 20 || angle > 30 || screen > 320 ? double.PositiveInfinity : range + angle + screen / 10.0;
        }

        public bool Observe(int current, TimeSpan time, bool newObservationSeries = false)
        {
            lock (_gate)
            {
                if (time <= _last && _candidate >= 0) return false;
                var interrupted = time - _last >= TimeSpan.FromSeconds(2);
                _last = time;
                if (_candidate != current || interrupted || newObservationSeries)
                {
                    _candidate = current;
                    _since = time;
                    return false;
                }
                if (current < _confirmed && time - _since < clearDelay) return false;
                var rose = current > _confirmed;
                _confirmed = current;
                return rose;
            }
        }
    }
    private readonly Counter _eggs = new(TimeSpan.Zero), _kibo = specialCount ?? new(TimeSpan.FromSeconds(10));
    private readonly WorldMarkerReader _reader = new(eggs, kibo);
    private TimeSpan _last;
    private Task<MarkerReading>? _reading;
    private NavigationObservation? _sample;
    private CruiseAltitude.EggSample? _heightSample;
    private Task? _matchTask;
    private readonly int _minimapCenterX = layout?.MinimapCenter.X ?? 0;
    private readonly int _minimapCenterY = layout?.MinimapCenter.Y ?? 0;
    private readonly int _minimapRadius = layout?.MinimapRadius ?? 0;
    // 场景里世界标记图标下方的距离文字（「87m」）：方位角之外用它消歧/兜底（小地图图标像素距离随地图缩放变化不可信）。
    private PpOcrReader? _ocr;
    private bool _ocrDisabled;
    private readonly DistanceWindows _eggWindows = new(), _kiboWindows = new();
    internal sealed class DistanceWindows
    {
        private byte[] _last = [];
        private FrameSnapshot? _frame;
        internal bool Unchanged(FrameSnapshot frame, IReadOnlyList<(int X,int Y)> centers)
        {
            if (centers.Count is 0 or > 8 || frame.Width<=0 || frame.Height<=0 || frame.Pixels.Length < (long)frame.Width*frame.Height*4)
            { _frame=null; return false; }
            var sx=frame.Width/1920d; var sy=frame.Height/1080d;
            var w=(int)Math.Round(130*sx); var h=(int)Math.Round(52*sy);
            var length=(long)w*h*4*centers.Count;
            if(length is <= 0 or > 2097152) { _frame=null; return false; }
            var same=_frame is { } old && old.SameViewport(frame) && old.Id<frame.Id && _last.Length==length;
            if (_last.Length != length) _last=new byte[(int)length];
            int cursor=0;
            foreach(var (x,y) in centers)
            {
                var left=(int)Math.Round((x-55)*sx); var top=(int)Math.Round((y+12)*sy);
                if(left<0 || top<0 || left+w>frame.Width || top+h>frame.Height) { _frame=null; return false; }
                for(int row=0;row<h;row++)
                {
                    var source=frame.Pixels.Span.Slice(((top+row)*frame.Width+left)*4,w*4);
                    var dest=_last.AsSpan(cursor,w*4);
                    if(same && !source.SequenceEqual(dest)) same=false;
                    if(!same) source.CopyTo(dest);
                    cursor+=w*4;
                }
            }
            _frame=frame with { Pixels=default,DeferRegion=null };
            return same;
        }
    }

    private string _ocrEggKey = "", _ocrKiboKey = "";
    private TimeSpan _ocrEggAt, _ocrKiboAt;
    private double?[] _ocrEggMeters = [], _ocrKiboMeters = [];

    /// <summary>世界标记距离上限（米）：超过这个距离的图标不采集、不记录、不显示。
    /// 真机 00:37「小音浮」场景距离 223m 仍被按玩家位置记录并追踪，定位过去找不到东西（用户 2026-12-22）。</summary>
    internal const double MaxSceneMeters = EggAltitude.MaxSceneMeters;

    private sealed record MarkerReading(Measured Eggs, Measured Kibo, List<MinimapHit> EggHits, List<MinimapHit> KiboHits);
    private readonly Dictionary<(string Region, bool Egg), WorldMapPoi[]> _spawnPoints = [];

    public void Observe(NavigationObservation world) => Observe(world,null);

    public void Observe(NavigationObservation world, CruiseAltitude? altitude)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (_reading is { IsCompleted: false }) return;
        if (_execution != null && _sampleGeneration != _execution.Generation)
        {
            _reading?.GetAwaiter().GetResult();
            _reading = null;
            _sampleGeneration = _execution.Generation;
        }
        if (_reading is not null)
        {
            var reading = _reading.GetAwaiter().GetResult();
            _reading = null;
            var previous = _sample!;
            var time = previous.Frame.SystemTimestamp;
            var age = world.Frame.SystemTimestamp - time;
            if (previous.Frame.SameViewport(world.Frame) && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(2)
                && (previous.Position is null || world.Position is null || previous.Position.SameMap(world.Position)))
            {
                var position = previous.Position;
                var located = position is not null && WorldMapRegion.ByMapId(position.MapId) is not null;
                if (located && world.Position is not null && _heightSample is { } sample)
                    altitude?.ObserveEgg(previous, sample, reading.EggHits.Count == 1 ? reading.EggHits[0].AltitudeFix : null);
                var eggHits = eggs && located ? _eggs.ObserveTargets(position!, time, reading.EggHits) : [];
                var kiboHits = kibo && located ? _kibo.ObserveTargets(position!, time, reading.KiboHits) : [];
                var egg = located ? eggHits.Count > 0 : eggs && _eggs.Observe(reading.Eggs.Count, time);
                var special = located ? kiboHits.Count > 0 : kibo && (_sharedCounter?.Observe(reading.Kibo.Count,time) ?? _kibo.Observe(reading.Kibo.Count, time));
                if (egg || special)
                {
                    // 同名刷新点在不同坐标（如同一名字的蛋有多个）：显示名附点位坐标，卡片上才能区分；去重仍按点位 ID。
                    static MarkerMatch ToMatch(WorldMapPoi poi) => new(poi.CategoryLabel == "奇波候选出生位置" ? $"特殊奇波候选区（50米） ({poi.X:0}, {poi.Y:0})" : $"{poi.Name} ({poi.X:0}, {poi.Y:0})", poi.Id);
                    // 没匹配到固定刷新点也照常记录（按发现位置），显示名写明未匹配原因，不再用序号名「神秘的蛋七」。
                    static string UnmatchedName(string kind, List<MinimapHit> hits, MapPosition? at)
                    {
                        var reasons = hits.Select(hit => hit.Match.Note).Where(note => !string.IsNullOrWhiteSpace(note))
                            .Distinct().ToList();
                        var reason = reasons.Count == 0 ? "未匹配到刷新点" : string.Join("；", reasons);
                        var hit = hits.FirstOrDefault();
                        if (hit is { Projected: true }) return $"{kind}（估计位置 {hit.CanvasX:0}, {hit.CanvasY:0}，{reason}）";
                        return $"{kind}（未匹配刷新点：{reason}）{(at is { } p ? $" 发现于 ({p.X:0}, {p.Y:0})" : "")}";
                    }
                    static MarkerMatch UnmatchedMatch(string kind, List<MinimapHit> hits, MapPosition? at) =>
                        new(UnmatchedName(kind, hits, at), "");
                    static IReadOnlyList<MarkerMatch> Matches(string kind, List<MinimapHit> hits, MapPosition? at) =>
                        hits.Count == 0 ? [UnmatchedMatch(kind, hits, at)] : hits.Select(hit =>
                            (hit.Match.Poi is { } poi ? ToMatch(poi) : UnmatchedMatch(kind, [hit], at))
                            with { SceneMeters = hit.Match.SceneMeters, Target = hit.KiboTarget }).ToArray();
                    if (kiboHits.Count > 0) ResolveAreas(position!, kiboHits);
                    IReadOnlyList<MarkerMatch> eggMatches = egg ? Matches("奇波蛋", eggHits, previous.Position) : [];
                    IReadOnlyList<MarkerMatch> kiboMatches = special ? Matches("特殊奇波", kiboHits, previous.Position) : [];
                    var found = new RouteMarkerFound(world, previous.Frame, egg, special, previous.Position,
                        eggSceneMeters: egg ? (located ? eggMatches.Min(m => m.SceneMeters) : reading.Eggs.Meters.Min()) : null,
                        kiboSceneMeters: special ? (located ? kiboMatches.Min(m => m.SceneMeters) : reading.Kibo.Meters.Min()) : null,
                        eggMatches: eggMatches, kiboMatches: kiboMatches)
                    {
                        CatchTargets = kiboHits.Select(h => h.KiboTarget).OfType<MapPosition>().Distinct().ToArray()
                    };
                    if (eggHits.Count > 0) QueueMatch(true, previous.Position!, eggHits, previous.Frame.CapturedAt);
                    if (kiboHits.Count > 0) QueueMatch(false, previous.Position!, kiboHits, previous.Frame.CapturedAt);
                    if (onConfirmed is null) throw found;
                    if (onConfirmed(found) is { } action) throw action;
                }
            }
        }
        if (world.Frame.SystemTimestamp - _last < TimeSpan.FromMilliseconds(450)) return;
        _last = world.Frame.SystemTimestamp;
        _sample = world;
        _heightSample = eggs ? altitude?.CaptureEggSample(world) : null;
        _reading = Task.Run(() => ReadMarkers(world));
    }

    // Centers 与 Meters 同下标，OCR 缺失也保留占位，避免把后一个图标的距离交给前一个。
    private readonly record struct Measured(int Count, IReadOnlyList<(int X, int Y)> Centers, IReadOnlyList<double?> Meters);

    private MarkerReading ReadMarkers(NavigationObservation world)
    {
        var frame = world.Frame;
        var region = world is { Page: NavigationPage.World, Position: { } point, IsAnchorRelative: false, HasPendingPosition: false }
            ? $"{point.MapId}:{point.Floor}:{point.CoordinateVersion}" : null;
        var count = _reader.Track(frame, _minimapCenterX, _minimapCenterY, _minimapRadius, region, frame.ViewportVersion);
        var eggMeasured = eggs ? Measure(true, frame, count.EggCenters, count.KiboCenters) : new Measured(0, [], []);
        var kiboMeasured = kibo ? Measure(false, frame, count.KiboCenters, count.EggCenters) : new Measured(0, [], []);
        if (kibo && _kibo.FirstKiboFrame && region is not null && world.Position is {} here && count.KiboCenters.Count==1
            && count.MinimapKiboCenters.Count==1 && kiboMeasured.Count==0 && _ocrKiboMeters is [>=500])
        {
            var (mx,my)=count.MinimapKiboCenters[0];
            if (Math.Abs(mx-_minimapCenterX)+Math.Abs(my-_minimapCenterY)>3 && WorldMapRegion.ByMapId(here.MapId) is {} map)
            {
                var bearing=WorldMapEggMarkPoi.MinimapBearing(_minimapCenterX,_minimapCenterY,mx,my);
                var store=new WorldMapStateStore();
                var known=store.Markers(map.Key).Where(m=>WorldMapMarkerPoi.IsKiboMark(m.Id)
                    && store.KiboCaptureFor(map.Key,m.Id)==null).Select(m=>(m.X,m.Y));
                if (RecoverKiboRange(map,here,bearing,_ocrKiboMeters[0],known) is {} estimate)
                {
                    kiboMeasured=new Measured(1,count.KiboCenters,[estimate]);
                    log?.Invoke($"紫标距离异常 {_ocrKiboMeters[0]} 米，按小地图 {bearing:F0}° 唯一未捕获标记估距 {estimate:F1} 米");
                }
                else log?.Invoke($"紫标距离异常 {_ocrKiboMeters[0]} 米，方位 {bearing:F0}° 未能唯一关联百米内目标");
            }
        }
        var eggHits = eggMeasured.Count > 0 && world.Position is { } ep
            ? Resolve(true, ep, count.MinimapEggCenters, eggMeasured) : [];
        var kiboHits = kiboMeasured.Count > 0 && world.Position is { } kp
            ? Resolve(false, kp, count.MinimapKiboCenters, kiboMeasured) : [];
        return new MarkerReading(eggMeasured, kiboMeasured, eggHits, kiboHits);
    }

    internal static double? RecoverKiboRange(WorldMapRegion map, MapPosition here, double bearing, double? raw,
        IEnumerable<(double X,double Y)> known)
    {
        if (raw is not >=500 || !double.IsFinite(raw.Value) || here.MapId!=map.MapId || here.Floor!=0 || !double.IsFinite(bearing)) return null;
        var (x,y)=map.ToCanvas(here.X,here.Y);
        double? match=null;
        foreach (var p in known)
        {
            var dx=(p.X-x)*map.MetersPerPixel;
            var dy=(p.Y-y)*map.MetersPerPixel;
            var distance=Math.Sqrt(dx*dx+dy*dy);
            if(distance is not (>0 and <=MaxSceneMeters) || !ConsistentArea(dx,dy,bearing,null)) continue;
            if(match.HasValue) return null;
            match=distance;
        }
        return match;
    }

    private Measured Measure(bool isEgg, FrameSnapshot frame, IReadOnlyList<(int X, int Y)> centers,
        IReadOnlyList<(int X, int Y)> others)
    {
        if (centers.Count == 0)
        {
            if (isEgg) { _ocrEggKey = ""; _ocrEggMeters = []; }
            else { _ocrKiboKey = ""; _ocrKiboMeters = []; }
            return new Measured(0, [], []);
        }
        // 图标可以原地不动而米数在变。仅复用同视口且数字窗口内容相同的结果。
        var key = string.Join(";", centers.Concat(others).Select(c => $"{c.X},{c.Y}")) + $"/{centers.Count}";
        var samePlace = isEgg ? key == _ocrEggKey : key == _ocrKiboKey;
        var windows = isEgg ? _eggWindows : _kiboWindows;
        var unchanged = windows.Unchanged(frame, centers);
        samePlace &= unchanged;
        var age = frame.SystemTimestamp - (isEgg ? _ocrEggAt : _ocrKiboAt);
        double?[] measured;
        if (samePlace && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(1))
            measured = isEgg ? _ocrEggMeters : _ocrKiboMeters;
        else
        {
            measured = ReadSceneMeters(frame, centers, others, logMiss: isEgg);
            if (isEgg) { _ocrEggKey = key; _ocrEggAt = frame.SystemTimestamp; _ocrEggMeters = measured; }
            else { _ocrKiboKey = key; _ocrKiboAt = frame.SystemTimestamp; _ocrKiboMeters = measured; }
            var far = measured.Where(m => m > MaxSceneMeters && (isEgg || !_kibo.FirstKiboFrame || m<500)).Select(m => m!.Value).ToList();
            if (!isEgg && _kibo.FirstKiboFrame && measured.Any(m => m>=500))
                log?.Invoke($"紫标同帧复读仍异常：{string.Join("/",measured)} 米，仅按同图唯一方位复核");
            if (far.Count > 0)
                log?.Invoke($"忽略 {MaxSceneMeters:0} 米外的{(isEgg ? "奇波蛋" : "特殊奇波")}世界标记：场景距离 {string.Join("/", far.Select(m => $"{m:0}m"))}（只记录 {MaxSceneMeters:0} 米内的）");
        }
        var keptCenters = new List<(int X, int Y)>();
        var keptMeters = new List<double?>();
        for (var i = 0; i < centers.Count && i < measured.Length; i++)
        {
            if (measured[i] is { } meters && meters > MaxSceneMeters) continue; // 超过 100 米：不记录、不显示
            keptCenters.Add(centers[i]);
            keptMeters.Add(measured[i]);
        }
        return new Measured(keptCenters.Count, keptCenters, keptMeters);
    }

    /// <summary>读世界标记图标下方的距离文字（实测「87m」在 1920×1080 基准下位于图标中心下方约 20~55px、宽约 40px）；读不到的位置为 null。</summary>
    internal static double? DistanceText(IReadOnlyList<TextRegion> texts, (int X, int Y) icon,
        IReadOnlyList<(int X, int Y)> centers, IReadOnlyList<(int X, int Y)> others, double sx, double sy)
    {
        // 相邻图标的 OCR 窗口可能重叠。先归属文字框，再解析；不能把两个距离拼成一个数。
        double Offset(TextRegion t, (int X, int Y) point)
        {
            var dx = (t.X + t.Width / 2) / sx - point.X;
            var dy = (t.Y + t.Height / 2) / sy - (point.Y + 35);
            return dx * dx + dy * dy;
        }
        bool Owns(TextRegion t)
        {
            var distance = Offset(t, icon);
            return !centers.Concat(others).Any(p => p != icon && Offset(t, p) <= distance);
        }
        var owned = texts.Where(Owns).OrderBy(t => Offset(t, icon)).ToList();
        foreach (var t in owned)
            if (WorldMapEggMarkPoi.ParseMeters(t.Text) is { } meters) return meters;
        // 兼容数字和单位被分成两个相接文字框的情况。
        if (owned.Count == 2)
        {
            var left = owned.MinBy(t => t.X)!;
            var right = owned.MaxBy(t => t.X)!;
            if (right.Text.Trim() is "m" or "M" && Math.Abs(right.X - left.X - left.Width) <= 12 * sx
                && Math.Abs(left.Y - right.Y) <= 10 * sy)
                return WorldMapEggMarkPoi.ParseMeters(left.Text + right.Text);
        }
        return null;
    }

    internal static PixelRegion? RangeWindow(int width, int height, int x, int y, int w, int h, double sx, double sy)
    {
        int left = Math.Max(0, (int)Math.Round(x * sx)), top = Math.Max(0, (int)Math.Round(y * sy));
        int right = Math.Min(width, (int)Math.Round((x + w) * sx));
        int bottom = Math.Min(height, (int)Math.Round((y + h) * sy));
        return right > left && bottom > top ? new PixelRegion(left, top, right - left, bottom - top) : null;
    }

    internal static async Task<double?> RetryKiboRangeAsync(PpOcrReader ocr, FrameSnapshot frame,
        (int X, int Y) icon, IReadOnlyList<(int X, int Y)> centers, IReadOnlyList<(int X, int Y)> others,
        double sx, double sy, double raw, CancellationToken token)
    {
        // 紫标下方可能紧贴蛋的下一行。仅采纳本行实际识别出的完整距离。
        foreach (var (top, height) in new[] { (29, 17), (26, 17), (18, 29) })
        {
            if (RangeWindow(frame.Width, frame.Height, icon.X - 33, icon.Y + top, 66, height, sx, sy) is not { } roi) continue;
            foreach (var mode in new[] { OcrPreprocessing.Original, OcrPreprocessing.WhiteText })
            {
                var lines = await ocr.ReadAsync(frame, token, roi, 3, mode).ConfigureAwait(false);
                var row = lines.Where(t => Math.Abs((t.Y + t.Height / 2.0) / sy - icon.Y - 37) <= 6
                    && Math.Abs((t.X + t.Width / 2.0) / sx - icon.X) <= 19).ToArray();
                var meters = DistanceText(row, icon, centers, others, sx, sy);
                if (meters is > 0 and < 500 && (raw >= 500 || meters >= 10)) return meters;
            }
        }
        return null;
    }

    private double?[] ReadSceneMeters(FrameSnapshot frame, IReadOnlyList<(int X, int Y)> centers,
        IReadOnlyList<(int X, int Y)> others, bool logMiss)
    {
        var result = new double?[centers.Count];
        if (_ocrDisabled) return result;
        var sx = frame.Width / 1920.0;
        var sy = frame.Height / 1080.0;
        for (var index = 0; index < centers.Count; index++)
        {
            var (x, y) = centers[index];
            if (RangeWindow(frame.Width, frame.Height, x-55, y+12, 130, 52, sx, sy) is not { } region) continue;
            var text = "";
            try
            {
                _ocr ??= new PpOcrReader();
                foreach (var preprocessing in new[] { OcrPreprocessing.Original, OcrPreprocessing.WhiteText })
                {
                    var texts = _ocr.ReadAsync(frame, CancellationToken.None, region, 3, preprocessing).GetAwaiter().GetResult();
                    text = string.Concat(texts.Select(t => t.Text));
                    if (DistanceText(texts, centers[index], centers, others, sx, sy) is { } meters)
                    {
                        result[index] = meters;
                        if (!logMiss && _kibo.FirstKiboFrame && (meters is > 0 and < 10 or >= 500)
                            && RetryKiboRangeAsync(_ocr, frame, (x,y), centers, others, sx, sy, meters, CancellationToken.None)
                                .GetAwaiter().GetResult() is { } corrected)
                        {
                            result[index] = corrected;
                            log?.Invoke($"紫标同帧复读 ({x},{y}) 原 {meters} 米，独立行 {corrected} 米");
                        }
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ocrDisabled = true;
                log?.Invoke($"场景距离文字识别不可用（{ex.Message}），改用方位角匹配");
                break;
            }
            if (logMiss && result[index] is null)
                log?.Invoke($"世界标记图标 ({x}, {y}) 下方未读到距离文字（OCR：\"{text}\"）");
        }
        return result;
    }

    internal sealed class AreaBinding
    {
        internal string? Id;
        internal string[] Occupied = [];
    }

    /// <summary>未匹配时保留估计目标位置，缺少唯一的方向距离组合时使用发现位置。</summary>
    internal sealed record MinimapHit(WorldMapPoiMatch.SpawnMatch Match, double CanvasX, double CanvasY,
        (int X, int Y)? Center = null, bool Projected = false)
    {
        internal EggAltitude.Fix? AltitudeFix { get; init; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MinimapHit, AreaBinding> Bindings = new();
        internal AreaBinding Area => Bindings.GetValue(this, static _ => new());
        internal bool IsKibo { get; init; }
        internal MapPosition? KiboTarget { get; init; }
        public string Remark(string label) =>
            Match.Poi is null ? $"识别到{label}但{Match.Note}，{(Projected ? "按方位和场景距离估计" : "按发现位置记录")}" : "";
    }

    /// <summary>
    /// 匹配地图已有固定刷新点（不新建任意坐标点）：小地图图标只取方位角（图标的像素距离随地图大小/缩放变化，不可信），
    /// 方位角唯一命中就直接匹配；命中多个或没有方位时用画面里「xxm」场景距离消歧/兜底（见 WorldMapPoiMatch.MatchSpawns）。
    /// 仍匹配不到时记下发现位置（画布坐标）并附原因。
    /// </summary>
    private List<MinimapHit> Resolve(bool egg, MapPosition position, IReadOnlyList<(int X, int Y)> icons,
        Measured measured)
    {
        var region = WorldMapRegion.ByMapId(position.MapId);
        if (region is null) return [];
        string[] categories = egg ? WorldMapPoiMatch.EggCategories : WorldMapPoiMatch.KiboCategories;
        if (!_spawnPoints.TryGetValue((region.Key, egg), out var points))
            _spawnPoints[(region.Key, egg)] = points = WorldMapPoiLoader.Load(region)
                .Where(p => !p.Story && categories.Contains(p.CategoryLabel, StringComparer.Ordinal)).ToArray();
        var tolerance = egg ? WorldMapPoiMatch.EggToleranceMeters : WorldMapStateStore.KiboAreaMeters;
        var bearings = new List<double>(icons.Count);
        foreach (var (x, y) in icons)
        {
            var dx = x - _minimapCenterX;
            var dy = y - _minimapCenterY;
            if (dx * dx + dy * dy < 4) continue; // 与中心重合的图标没有方位意义
            bearings.Add(WorldMapEggMarkPoi.MinimapBearing(_minimapCenterX, _minimapCenterY, x, y));
        }
        var distances = measured.Meters.OfType<double>().ToArray();
        var matches = WorldMapPoiMatch.MatchSpawns(points, region, position, categories, tolerance,
            bearings, distances, MaxSceneMeters);
        var (cx, cy) = region.ToCanvas(position.X, position.Y);
        var hits = BindObservations(matches, measured.Centers, measured.Meters, cx, cy);
        if (!egg)
        {
            var single = hits.Count == 1 && bearings.Count <= 1;
            var paired = bearings.Count == hits.Count && distances.Length == hits.Count;
            return hits.Select(hit => LocateKibo(hit, region, position, single, paired)).ToList();
        }
        if (hits.Count == 1 && distances.Length == 1)
            hits[0] = hits[0] with { AltitudeFix = EggAltitude.Locate(points, region, position, distances[0], bearings) };
        // Only project an unmatched observation when there is no competing bearing or distance.
        if (hits.Count == 1 && bearings.Count == 1 && hits[0].Match is { Poi: null, Bearing: { } angle, SceneMeters: { } range })
        {
            var (x, y) = WorldMapEggMarkPoi.At(region, position, angle, range);
            if (x >= region.Offset && y >= region.Offset && x < region.Offset + region.ImageSize && y < region.Offset + region.ImageSize)
                hits[0] = hits[0] with { CanvasX = x, CanvasY = y, Projected = true };
        }
        AssignNearby(hits, points, region, position, egg);
        return hits;
    }

    // 100 米处 8° 角误差约 14 米，另留 4 米给定位和读数抖动。
    internal const double KiboDriftMeters = 18;

    internal static MinimapHit LocateKibo(MinimapHit hit, WorldMapRegion region, MapPosition position, bool single, bool paired)
    {
        var match = hit.Match;
        var weak = hit with { IsKibo = true, KiboTarget = null };
        if (match.Poi is { } point && (point.Story || !WorldMapPoiMatch.KiboCategories.Contains(point.CategoryLabel))) return weak;
        if (match.SceneMeters is { } meters && !(meters > 0 && meters <= MaxSceneMeters)) return weak;
        var projected = match.Bearing.HasValue && match.SceneMeters.HasValue;
        (double X, double Y) canvas;
        if (projected)
        {
            // 多图标时 MatchSpawns 会将剩余距离顺序填入空槽。只有真实匹配且残差较小才采信配对。
            if (!single && !(paired && match.Poi is not null && match.DifferenceMeters <= 10)) return weak;
            canvas = WorldMapEggMarkPoi.At(region, position, match.Bearing!.Value, match.SceneMeters!.Value);
        }
        else if (single && match.Poi is { } unique && match.Candidates == 1 &&
            (match.Bearing.HasValue || match.SceneMeters.HasValue && match.DifferenceMeters <= 5))
            canvas = (unique.X, unique.Y);
        else return weak;
        var (x, y) = region.FromCanvas(canvas.X, canvas.Y);
        if (!(x >= 0 && y >= 0 && x < region.ImageSize && y < region.ImageSize)) return weak;
        var target = position with { X = x, Y = y };
        var distance = position.DistanceTo(target) * region.MetersPerPixel;
        if (!(distance > 0 && distance <= MaxSceneMeters + 1e-6)) return weak;
        return weak with { CanvasX = canvas.X, CanvasY = canvas.Y, Projected = projected, KiboTarget = target };
    }

    internal static void AssignNearby(List<MinimapHit> hits, IReadOnlyList<WorldMapPoi> points,
        WorldMapRegion region, MapPosition position, bool egg)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (egg) foreach (var h in hits) if (h.Match.Poi is { } fixedEgg) used.Add(fixedEgg.Id);
        var (cx, cy) = region.ToCanvas(position.X, position.Y);
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var match = hit.Match;
            if (egg && match.Poi is not null) continue;
            var range = match.SceneMeters;
            var projected = match.Bearing is not null && range.HasValue;
            var (x,y) = projected ? WorldMapEggMarkPoi.At(region, position, match.Bearing!.Value, range!.Value) : (cx,cy);
            WorldMapPoi? nearest = null;
            var best = double.PositiveInfinity;
            foreach (var p in points)
            {
                if (used.Contains(p.Id) || p.Story || (!egg && !WorldMapPoiMatch.KiboCategories.Contains(p.CategoryLabel, StringComparer.Ordinal))) continue;
                var distance = Math.Sqrt(Math.Pow(p.X-x,2) + Math.Pow(p.Y-y,2)) * region.MetersPerPixel;
                if (!egg && !projected && range.HasValue) distance = Math.Abs(distance - range.Value);
                if (distance >= best || !double.IsFinite(distance)) continue;
                nearest = p;
                best = distance;
            }
            if (nearest is null || (!egg && best > WorldMapStateStore.KiboAreaMeters + 1e-6))
            {
                if (!egg)
                {
                    var valid = projected && x >= region.Offset && y >= region.Offset
                        && x < region.Offset + region.ImageSize && y < region.Offset + region.ImageSize;
                    hits[i] = hit with { Match = match with { Poi = null, Note = "50米内无候选出生位置" },
                        CanvasX = valid ? x : cx, CanvasY = valid ? y : cy, Projected = valid };
                }
                continue;
            }
            used.Add(nearest.Id);
            hits[i] = hit with { Match = match with { Poi = nearest, DifferenceMeters = best,
                Basis = egg ? "最近固定蛋点" : "特殊奇波候选区（50米容差）", Note = "" },
                CanvasX = nearest.X, CanvasY = nearest.Y, Projected = false };
        }
    }

    internal static List<MinimapHit> BindObservations(IReadOnlyList<WorldMapPoiMatch.SpawnMatch> matches,
        IReadOnlyList<(int X, int Y)> centers, IReadOnlyList<double?> meters, double cx, double cy)
    {
        // 小地图可能还有已超距的图标。只有实际保留的场景槽位可以生成目标，每个槽位最多消费一次。
        var slots = Enumerable.Range(0, centers.Count).ToList();
        var hits = new List<MinimapHit>(centers.Count);
        foreach (var match in matches.OrderByDescending(m => m.SceneMeters.HasValue).ThenByDescending(m => m.Poi is not null))
        {
            var slot = slots.FindIndex(i => meters[i] == match.SceneMeters);
            if (slot < 0) continue;
            hits.Add(new(match, cx, cy, centers[slots[slot]]));
            slots.RemoveAt(slot);
        }
        foreach (var i in slots)
            hits.Add(new(new(null, null, meters[i], double.NaN, 0, "", "无对应小地图方位或有效场景距离"), cx, cy, centers[i]));
        return hits;
    }

    internal static bool ConsistentArea(double dx, double dy, double? bearing, double? range)
    {
        var distance = Math.Sqrt(dx*dx + dy*dy);
        if (distance > MaxSceneMeters + 2 || (bearing is null && range is null)) return false;
        if (range is { } r && Math.Abs(distance-r) > 15) return false;
        return bearing is null || Math.Abs(Math.IEEERemainder(Math.Atan2(dy,dx)*180/Math.PI-bearing.Value,360)) <= 15;
    }

    private void ResolveAreas(MapPosition position, List<MinimapHit> hits)
    {
        if (WorldMapRegion.ByMapId(position.MapId) is not { } region) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        var store = new WorldMapStateStore();
        for (var i=0; i<hits.Count; i++)
        {
            var hit = hits[i];
            // 18 米用于短时轨迹配准。跨视角的地图落点按 50 米候选区复用，捕捉仍用实时投影。
            if (hit.Area is { } binding) used.UnionWith(binding.Occupied);
            var marker = store.AddKiboMark(region.Key, hit.CanvasX, hit.CanvasY, reuse: true, excluded: used, track: true);
            if (marker is null)
            {
                log?.Invoke($"特殊奇波候选区保存失败：{store.Error}");
                hits[i] = hit with { Match = hit.Match with { Poi = null } };
                continue;
            }
            used.Add(marker.Id);
            if (hit.Area is { } saved) saved.Id = marker.Id;
            var area = WorldMapMarkerPoi.ToPoi(marker);
            hits[i] = hit with { Match = hit.Match with { Poi = area, Basis = hit.Projected ? "方位距离推算" : hit.Match.Basis } };
        }
    }

    // 本次发现入队是后台任务，偏航开始前先排空，避免迟到的入队覆盖已捕获状态。
    internal Task PendingMatches => _matchTask ?? Task.CompletedTask;

    internal static string SettlementPath(string logDirectory, string mapId, string? markerId, DateTimeOffset at)
    {
        if (!Regex.IsMatch(mapId, @"\A[0-9]+\z") || (markerId is not null && !Regex.IsMatch(markerId, @"\Amarker-kibo-[a-zA-Z0-9-]+\z")))
            throw new ArgumentException("结算图标识无效");
        var local = at.ToLocalTime();
        return Path.Combine(logDirectory, "特殊标记", local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            $"结算_{mapId}_{markerId ?? "single"}_{local.ToString("HHmmssfffffff", CultureInfo.InvariantCulture)}.png");
    }

    internal static void SaveCapture(MapPosition target, string? markerId, Action<string> log,
        WorldMapStateStore? store = null, DateTimeOffset? at = null, FrameSnapshot? settlement = null, string? logDirectory = null)
    {
        if (target.Floor != 0 || WorldMapRegion.ByMapId(target.MapId) is not { } region) return;
        store ??= new WorldMapStateStore();
        var stamp = at ?? settlement?.CapturedAt ?? DateTimeOffset.Now;
        if (store.RecordKiboCapture(region.Key, markerId, stamp))
            log($"特殊奇波已捕获，{region.Name} ({target.X:0.#},{target.Y:0.#})，" +
                (markerId is null ? "无唯一标记，仅计入统计" : $"已完成追踪 [{markerId}]") +
                $"，今日捕获 {store.KiboCaptureCountOn(WorldMapStateStore.CaptureDay(stamp))} 次");
        else if (store.Error is { } error) log($"特殊奇波已捕获，地图与结果保存失败 [{markerId}]：{error}");
        if (settlement is not null)
        {
            try
            {
                var root = logDirectory ?? Path.Combine(AssistantPaths.Current.UserDirectory, "logs");
                var path = SettlementPath(root, region.MapId, markerId, stamp);
                if (!File.Exists(path))
                {
                    var bytes = Encode(settlement);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                    try { File.WriteAllBytes(temp, bytes); File.Move(temp, path); }
                    finally { if (File.Exists(temp)) File.Delete(temp); }
                }
                log("捕获结算原图已保存：" + path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            { log("保存结算图失败，继续记录捕获：" + ex.Message); }
        }
    }

    private void QueueMatch(bool egg, MapPosition position, IReadOnlyList<MinimapHit> hits, DateTimeOffset observedAt)
        => EnqueueMatch(() => MatchMinimapAsync(egg, position, hits, observedAt));

    private void EnqueueMatch(Func<Task> work)
    {
        var previous = _matchTask;
        _matchTask = Task.Run(async () =>
        {
            if (previous is not null) { try { await previous.ConfigureAwait(false); } catch { } }
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { log?.Invoke("扫图点位匹配失败：" + ex.Message); }
        });
    }

    private Task MatchMinimapAsync(bool egg, MapPosition position, IReadOnlyList<MinimapHit> hits, DateTimeOffset observedAt)
    {
        var label = egg ? "奇波蛋" : "特殊奇波";
        var region = WorldMapRegion.ByMapId(position.MapId);
        if (region is null) return Task.CompletedTask;
        var target = egg ? "奇波蛋刷新点" : "特殊奇波候选区";
        var store = new WorldMapStateStore();
        IReadOnlyList<WorldMapPoi>? points = null;
        foreach (var hit in hits)
        {
            if (hit.Match.Poi is not { } poi)
            {
                // 匹配不到固定刷新点也不跳过：按发现位置（角色坐标）记录并备注原因。
                RecordUnmatched(egg, store, region, hit.CanvasX, hit.CanvasY, hit.Remark(label));
                continue;
            }
            var status = TrackObservation(store, region.Key, poi.Id, observedAt);
            if (status == "captured") continue;
            var newlyTracked = status == "added";
            var full = status == "full";
            if (newlyTracked || !egg) store.EnableLayer(region.Key, poi.CategoryLabel, points ??= WorldMapPoiLoader.Load(region));
            log?.Invoke($"匹配到{target}「{poi.Name}」[{poi.Id}]：{DescribeMatch(hit.Match)}，{(newlyTracked ? "已加入追踪队列" : full ? "追踪队列已满" : "已在追踪队列")}");
        }
        return Task.CompletedTask;
    }

    private static string DescribeMatch(WorldMapPoiMatch.SpawnMatch match)
    {
        var parts = new List<string> { match.Basis };
        parts.Add(match.Bearing is { } b ? $"小地图方位 {b:0}°" : "无小地图方位");
        parts.Add(match.SceneMeters is { } m ? $"场景距离 {m:0}m" : "未读到场景距离");
        if (double.IsFinite(match.DifferenceMeters)) parts.Add($"距离差 {match.DifferenceMeters:0} 米");
        if (match.Candidates > 0) parts.Add($"方位候选 {match.Candidates} 个");
        return string.Join("、", parts);
    }

    /// <summary>已有有效固定蛋记录才参与发现点去重；本次未匹配截图不应阻止自身生成地图标记。</summary>
    internal static bool IndexHasEggAt(string root, WorldMapRegion region, double canvasX, double canvasY)
    {
        var markers = Path.Combine(root, "特殊标记");
        lock (RecordGate)
        {
            foreach (var entry in LoadIndex(markers))
            {
                if (entry.Kind != "神秘的蛋" || entry.Floor != 0 || PoiKey(entry.PoiId) is null
                    || IsOutOfRange(entry) || !RecordExists(markers, entry)) continue;
                var entryKey = WorldMapRegion.ByMapId(entry.MapId)?.Key ?? WorldMapRegion.ByKey(entry.MapId)?.Key;
                if (entryKey != region.Key) continue;
                if (!double.IsFinite(entry.X) || !double.IsFinite(entry.Y)) continue;
                var (ex, ey) = region.ToCanvas(entry.X, entry.Y);
                var dx = ex - canvasX;
                var dy = ey - canvasY;
                if (Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel <= RecordDedupeMeters) return true;
            }
        }
        return false;
    }

    private void RecordUnmatched(bool egg, WorldMapStateStore store, WorldMapRegion region, double x, double y, string remark)
    {
        if (egg)
        {
            var at = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var mark = store.AddEggMark(region.Key, x, y, at, remark, track: true);
            if (mark is null)
            {
                log?.Invoke(store.Error is { } reason ? $"{remark}：保存失败，{reason}" : $"{remark}：附近已有同类蛋标记");
                return;
            }
            store.EnableLayer(region.Key, "已标记奇波蛋", WorldMapPoiLoader.Load(region));
            log?.Invoke($"{remark}：已记为「{mark.Name}」({x:0}, {y:0})，{(store.IsTracked(region.Key, mark.Id) ? "已加入追踪队列" : "追踪队列已满")}");
            return;
        }
        var marker = store.AddKiboMark(region.Key, x, y, track: true);
        if (marker is null)
        {
            log?.Invoke(store.Error is { } error ? $"{remark}：保存失败，{error}" : $"{remark}：附近已有同类奇波标记");
            return;
        }
        store.EnableLayer(region.Key, "自定义标记", WorldMapPoiLoader.Load(region));
        log?.Invoke($"{remark}：已记为「{marker.Name}」({x:0}, {y:0})，{(store.IsTracked(region.Key, marker.Id) ? "已加入追踪队列" : "追踪队列已满")}");
    }

    internal static string TrackObservation(WorldMapStateStore store, string regionKey, string id, DateTimeOffset observedAt)
    {
        if (WorldMapMarkerPoi.IsKiboMark(id))
        {
            if (store.KiboCaptureFor(regionKey, id)?.LastAt >= observedAt) return "captured";
            // 手动追踪已有自己的冷却和到达规则，异步扫描无需转换为个体追踪。
            if (store.IsTracked(regionKey, id)) return "existing";
        }
        return store.AddIndividualTracked(regionKey, id);
    }

    internal sealed record Pictures(string Folder, string[] Stems);
    private readonly string _root = Path.GetFullPath(logDirectory ?? AzurAssistant.Runtime.AssistantPaths.Current.DefaultLogDirectory);

    /// <summary>每条已保存标记的检测坐标（玩家位置，与 8192 画布一致），用于跨次扫图按坐标去重。
    /// Display = 匹配到的固定刷新点名称（界面卡片显示用，未匹配为 null）；PoiId = 匹配到的固定刷新点 ID（同一点跨次去重）。
    /// SceneMeters = 检测时读到的世界标记场景距离（米，旧记录没有这个字段）。</summary>
    internal sealed record MarkerIndexEntry(string Kind, string Name, string Day, string MapId, int Floor, double X, double Y, string At,
        string? Display = null, string? PoiId = null, double? SceneMeters = null);

    /// <summary>这条索引对应的世界标记是否超过 <see cref="MaxSceneMeters"/>(100 米)：有 SceneMeters 直接用；
    /// 旧记录没有时用「发现位置到匹配刷新点」的距离近似（真机 00:37「小音浮」223m → 实测 214m）。</summary>
    internal static bool IsOutOfRange(MarkerIndexEntry entry)
    {
        if (entry.SceneMeters is { } scene) return scene > MaxSceneMeters;
        if (string.IsNullOrWhiteSpace(entry.PoiId) || !double.IsFinite(entry.X) || !double.IsFinite(entry.Y)) return false;
        var region = WorldMapRegion.ByMapId(entry.MapId) ?? WorldMapRegion.ByKey(entry.MapId);
        if (region is null) return false;
        var key = PoiKey(entry.PoiId);
        var poi = WorldMapPoiLoader.Load(region).FirstOrDefault(p => PoiKey(p.Id) == key);
        if (poi is null) return false;
        var (cx, cy) = region.ToCanvas(entry.X, entry.Y);
        var meters = Math.Sqrt(Math.Pow(poi.X - cx, 2) + Math.Pow(poi.Y - cy, 2)) * region.MetersPerPixel;
        return meters > MaxSceneMeters;
    }

    /// <summary>删除扫描记录索引里指定日期的某条记录（按存储名）；返回删除条数。截图文件由调用方删除。</summary>
    internal static int RemoveIndexEntries(string logDirectory, string day, string name)
    {
        var markers = Path.Combine(Path.GetFullPath(logDirectory), "特殊标记");
        lock (RecordGate)
        {
            var index = LoadIndex(markers);
            var removed = index.RemoveAll(entry => entry.Day == day && entry.Name == name);
            if (removed > 0) SaveIndex(markers, index);
            return removed;
        }
    }

    /// <summary>同一颗蛋/特殊奇波按检测坐标去重：真机同一颗蛋四次扫图记录（蛋一~蛋四）玩家检测位置最大相距约 64 米
    /// ——每次路线经过点不同、蛋本身没动；取 100 米容差，同一张地图同一层同类标记在容差内已有记录就不再重复保存。</summary>
    internal const double RecordDedupeMeters = 100;

    private static readonly JsonSerializerOptions IndexOptions = new() { WriteIndented = true };
    private static readonly object RecordGate = new();

    public Pictures? SaveWorld(RouteMarkerFound found) => SaveWorld(found,out _);
    internal static Pictures SaveWorld(string? directory, RouteMarkerFound found) =>
        SaveWorld(directory,found,out _) ?? new Pictures(directory ?? AssistantPaths.Current.DefaultLogDirectory, []);
    public Pictures? SaveWorld(RouteMarkerFound found, out string? duplicateOf) => SaveWorldIn(_root, found, out duplicateOf);

    internal static Pictures? SaveWorld(string? logDirectory, RouteMarkerFound found, out string? duplicateOf)
        => SaveWorldIn(Path.GetFullPath(logDirectory ?? AzurAssistant.Runtime.AssistantPaths.Current.DefaultLogDirectory), found, out duplicateOf);

    private static Pictures? SaveWorldIn(string root, RouteMarkerFound found, out string? duplicateOf)
    {
        duplicateOf = null;
        var clock = found.Detected.CapturedAt.ToLocalTime();
        var day = clock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var markers = Path.Combine(root, "特殊标记");
        var folder = Path.Combine(markers, day);
        var kinds = new List<(string Kind, string? Display, string? PoiId, double? SceneMeters)>();
        if (found.Egg) AddKinds("神秘的蛋", found.EggMatches, found.EggSceneMeters);
        if (found.Kibo) AddKinds("特殊奇波", found.KiboMatches, found.KiboSceneMeters);
        void AddKinds(string kind, IReadOnlyList<MarkerMatch> matches, double? sceneMeters)
        {
            if (matches.Count == 0) kinds.Add((kind, null, null, sceneMeters));
            else
            {
                var known = new HashSet<string>(StringComparer.Ordinal);
                foreach (var match in matches)
                {
                    if (PoiKey(match.Id) is { } id && !known.Add(id)) continue;
                    kinds.Add((kind, match.Name, match.Id, match.SceneMeters ?? (matches.Count == 1 ? sceneMeters : null)));
                }
            }
        }
        lock (RecordGate)
        {
            // 索引里指向已清理截图的条目先剔除：保留期清掉旧截图后，该坐标仍可重新记录。
            var index = LoadIndex(markers).Where(entry => RecordExists(markers, entry)).ToList();
            var position = found.DetectedPosition;
            var region = position is null ? null : WorldMapRegion.ByMapId(position.MapId);
            var today = index.Where(entry => entry.Day == day).ToList();
            var fresh = new List<(string Kind, string? Display, string? PoiId, double? SceneMeters)>();
            foreach (var kind in kinds)
            {
                if (position is not null && region is not null && FindDuplicate(today, kind.Kind, kind.PoiId, position, region) is { } duplicate)
                {
                    duplicateOf ??= duplicate.Display ?? duplicate.Name;
                    continue;
                }
                fresh.Add(kind);
            }
            if (fresh.Count == 0)
            {
                SaveIndex(markers, index);
                return null;
            }
            Directory.CreateDirectory(folder);
            var stems = new List<string>(fresh.Count);
            var image = Encode(found.Detected);
            foreach (var kind in fresh)
            {
                var stem = Reserve(folder, kind.Kind);
                SaveImage(image, folder, stem, clock, isMap: false);
                stems.Add(stem);
                index.Add(new MarkerIndexEntry(kind.Kind, stem, day, position?.MapId ?? "", position?.Floor ?? 0,
                    position?.X ?? double.NaN, position?.Y ?? double.NaN, clock.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    kind.Display, kind.PoiId, kind.SceneMeters));
            }
            SaveIndex(markers, index);
            return new(folder, stems.ToArray());
        }
    }

    internal static MarkerIndexEntry? FindDuplicate(List<MarkerIndexEntry> index, string kind, string? poiId,
        MapPosition position, WorldMapRegion region)
    {
        foreach (var entry in index)
        {
            if (entry.Kind != kind) continue;
            // 超过 100 米的旧记录（如「小音浮 223m」）不参与去重：之后在 100 米内真扫到还能重新记录。
            if (IsOutOfRange(entry)) continue;
            // 旧索引条目的 MapId 可能是区域 Key（xysg）而不是导航 MapId（100000），统一按区域归一后比较。
            var entryKey = WorldMapRegion.ByMapId(entry.MapId)?.Key ?? entry.MapId;
            if (entryKey != region.Key || entry.Floor != position.Floor) continue;
            // 新识别到固定 ID，附近的未匹配截图没有足够依据将它判为重复。
            if (PoiKey(poiId) is { } key)
            {
                if (key == PoiKey(entry.PoiId)) return entry;
                continue;
            }
            if (PoiKey(entry.PoiId) is not null) continue;
            var dx = entry.X - position.X;
            var dy = entry.Y - position.Y;
            if (Math.Sqrt(dx * dx + dy * dy) * region.MetersPerPixel < (kind == "特殊奇波" ? WorldMapStateStore.KiboAreaMeters : WorldMapStateStore.EggMarkDedupeMeters)) return entry;
        }
        return null;
    }

    private static string? PoiKey(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id[(id.LastIndexOf(':') + 1)..];

    private static bool RecordExists(string markers, MarkerIndexEntry entry) =>
        Directory.Exists(Path.Combine(markers, entry.Day))
        && Directory.EnumerateFiles(Path.Combine(markers, entry.Day), entry.Name + "*.png").Any();

    internal static List<MarkerIndexEntry> LoadIndex(string markers)
    {
        var path = Path.Combine(markers, "marker-index.json");
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<List<MarkerIndexEntry>>(File.ReadAllText(path)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static void SaveIndex(string markers, List<MarkerIndexEntry> entries)
    {
        Directory.CreateDirectory(markers);
        var path = Path.Combine(markers, "marker-index.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, IndexOptions));
        File.Move(temp, path, overwrite: true);
    }

    public void SaveMap(Pictures pictures, FrameSnapshot map, Action<string>? saved = null)
    {
        var image = Encode(map);
        foreach (var stem in pictures.Stems)
        {
            SaveImage(image, pictures.Folder, stem, map.CapturedAt.ToLocalTime(), isMap: true);
            saved?.Invoke(stem);
        }
        new DailyLogStore(_root).Maintain();
    }

    // The monitor saves the scene. Only the route owner may use the map, after releasing action inputs.
    internal sealed class PendingScreenshots
    {
        private readonly object _gate = new();
        private List<Pending> _pending = [];
        private TimeSpan _departedAt;

        public Pictures? SaveScene(string? directory, RouteMarkerFound found, int generation)
        {
            lock (_gate)
            {
                var scene = SaveWorld(directory, found, out _);
                if (scene is null) return null;
                if (found.Detected.SystemTimestamp > _departedAt)
                    _pending.Add(new(scene, found.Detected, generation));
                return scene;
            }
        }

        public bool HasPending
        {
            get { lock (_gate) return _pending.Count != 0; }
        }

        public List<Pending>? Take()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return null;
                var saved = _pending;
                _pending = [];
                return saved;
            }
        }

        // A delayed observation from the departure must never be paired with the landing.
        public int Depart()
        {
            lock (_gate)
            {
                _departedAt = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                var count = _pending.Count;
                _pending.Clear();
                return count;
            }
        }
    }

    internal sealed record Pending(Pictures Scene, FrameSnapshot Frame, int Generation)
    {
        public bool Matches(TaskContext context, FrameSnapshot current) =>
            Generation == context.Execution.Generation && Frame.SystemTimestamp <= current.SystemTimestamp &&
            Frame.SameViewport(current) && context.Execution.IsObservationCurrent(Frame);
    }

    internal void SavePendingMaps(TaskContext context, IReadOnlyList<Pending> saved, FrameSnapshot map, CancellationToken token)
    {
        foreach (var entry in saved)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Matches(context, map) || !context.Execution.IsObservationCurrent(map))
            {
                context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
                continue;
            }
            try
            {
                SaveMap(entry.Scene, map);
                context.Log($"已补拍特殊奇波地图：{string.Join("、", entry.Scene.Stems)}（大世界、地区地图）");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { context.Log("特殊奇波的地区地图截图保存失败：" + e.Message); }
        }
    }

    internal async Task CapturePendingMapAsync(TaskContext context, NavigationSession session,
        INavigationRecognizer recognizer, string mapId, IReadOnlyList<Pending> saved, CancellationToken token)
    {
        if (saved.Count == 0) return;
        token.ThrowIfCancellationRequested();
        var generation = context.Execution.Generation;
        NavigationObservation world;
        try
        {
            world = await session.WaitAsync(o => o.Page == NavigationPage.World, "标记后确认大世界", token,
                4, 0, NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
        }
        catch (NavigationWaitTimeoutException)
        {
            context.Log("未确认大世界，仅保留特殊奇波现场截图");
            return;
        }
        if (generation != context.Execution.Generation || !saved.Any(entry => entry.Matches(context, world.Frame)))
        {
            context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
            return;
        }

        bool SamePage(NavigationObservation o) => world.Frame.SameViewport(o.Frame) && generation == context.Execution.Generation;
        bool Map(NavigationObservation o) => SamePage(o) && o.DisplayedMapId == mapId
            && o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail;
        await session.ActAsync(world, o => SamePage(o) && o.Page == NavigationPage.World,
            (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开特殊奇波标记地图", token,
            NavigationStability.Page, observeForInput: session.WorldPageReader);
        var page = await session.WaitAsync(Map, "等待特殊奇波标记地图稳定", token, 7,
            RouteTask.SpecialKiboMapSettle.TotalMilliseconds, NavigationStability.Page,
            observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
        SavePendingMaps(context, saved, page.Frame, token);

        // The retained detail panel, if present, closes before the map itself.
        for (var i = 0; i < 2; i++)
        {
            var source = page.Page;
            await session.ActAsync(page, o => Map(o) && o.Page == source,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭特殊奇波标记地图", token,
                NavigationStability.Page, observeForInput: recognizer.ObserveTeleportAsync);
            page = await session.WaitAsync(o => SamePage(o) && (o.Page == NavigationPage.World ||
                source == NavigationPage.TeleportDetail && o.Page == NavigationPage.LocalMap && Map(o)),
                "确认标记后返回大世界", token, 4, 300, NavigationStability.Page, observationOnly: true,
                observe: source == NavigationPage.LocalMap ? recognizer.ObserveWorldPageAsync : recognizer.ObserveMapAnchorAsync);
            if (page.Page == NavigationPage.World) return;
        }
        throw new NavigationException("未确认特殊奇波标记地图已关闭。");
    }

    private static string Reserve(string folder, string kind)
    {
        // Both a resumed route and another assistant using this log directory share the daily counter.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant() + kind)));
        using var mutex = new Mutex(false, @"Local\AzurAssistant.Marker." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("标记截图目录正忙"); }
        catch (AbandonedMutexException) { /* The previous writer exited. The counter is replaced atomically. */ }
        try
        {
            var counter = Path.Combine(folder, kind + ".seq");
            var last = File.Exists(counter) && int.TryParse(File.ReadAllText(counter), out var value) ? Math.Max(0,value) : 0;
            string stem;
            do { stem = kind + Ordinal(checked(++last)); }
            while (Directory.EnumerateFiles(folder, stem + "*.png").Any(p =>
                Path.GetFileName(p).Length > stem.Length && char.IsAsciiDigit(Path.GetFileName(p)[stem.Length])));
            var temp = counter + ".tmp";
            File.WriteAllText(temp, last.ToString(CultureInfo.InvariantCulture));
            File.Move(temp, counter, overwrite: true);
            return stem;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static string Ordinal(int n)
    {
        const string digits = "零一二三四五六七八九";
        if (n < 10) return digits[n].ToString();
        var (value, unit) = n >= 100000000 ? (100000000, "亿") : n >= 10000 ? (10000, "万")
            : n >= 1000 ? (1000, "千") : n >= 100 ? (100, "百") : (10, "十");
        var remainder = n % value;
        var left = n is >= 10 and < 20 ? unit : Ordinal(n / value) + unit;
        if (remainder == 0) return left;
        var right = remainder is >= 10 and < 20 ? "一" + Ordinal(remainder) : Ordinal(remainder);
        return left + (remainder < value / 10 ? "零" : "") + right;
    }

    private static unsafe byte[] Encode(FrameSnapshot frame)
    {
        BitmapSource bitmap;
        fixed (byte* pixels = frame.Pixels.Span)
        {
            bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null,
                (nint)pixels, frame.Pixels.Length, frame.Stride);
        }
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void SaveImage(byte[] image, string folder, string stem, DateTimeOffset time, bool isMap)
    {
        var path = Path.Combine(folder, stem + time.ToString("HH-mm-ss", CultureInfo.InvariantCulture) + ".png");
        if (isMap && File.Exists(path)) path = Path.ChangeExtension(path, null) + "-地图.png";
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, image);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose()
    {
        try { _reading?.GetAwaiter().GetResult(); } finally { _reader.Dispose(); }
        if (_matchTask is not null) { try { _matchTask.Wait(TimeSpan.FromSeconds(10)); } catch { /* 任务内已记录失败 */ } }
        _ocr?.Dispose();
    }
}

internal sealed class RouteKiboMonitor(TaskContext context, Func<FrameSnapshot, bool> worldHud, Action<RouteMarkerFound> onFound)
    : SpecialKiboMonitor(context, worldHud, frame => onFound(
        new RouteMarkerFound(new NavigationObservation(frame, NavigationPage.World), frame, false, true)));
