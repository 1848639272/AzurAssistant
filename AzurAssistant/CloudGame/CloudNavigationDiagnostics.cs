using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>Cloud mode only: wraps upstream's navigation recognizer, times and counts what it sees, saves hard frames (UID
/// blacked out) to logs\cloud\nav-*.png, and changes two readings: the minimap facing uses CloudFacingReader on world
/// observations, and an unread movement-mode notice is accepted from an average OCR confidence of 0.70 (upstream 0.80),
/// still requiring exactly 「已切换至步行状态」 or 「已切换至奔跑状态」.</summary>
internal sealed class CloudNavigationDiagnostics(CloudGameHost host, Func<bool> saveSamples, Action<string> log)
{
    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SampleGap = TimeSpan.FromSeconds(5);
    /// <summary>A pause this long between observations starts a new run for the per-run sample limit.</summary>
    private static readonly TimeSpan RunGap = TimeSpan.FromMinutes(2);
    private const int MaxSamplesPerRun = 30;
    private const double FallbackConfidence = .70;

    private readonly Action<string> _log = CloudLog.WithPrefix(log);
    private readonly object _gate = new();
    private Counters _interval = new();
    private TimeSpan _lastReport = Now;
    private TimeSpan _lastObservation;
    private TimeSpan _lastSample;
    private int _samples;
    private int _facingMisses, _minimapMisses;

    private sealed class Counters
    {
        public readonly Dictionary<string, int> Pages = [];
        public int MinimapWorld, MinimapFixed, MinimapLost;
        public int FacingCloud, FacingUpstream, FacingBoth, FacingDisagree, FacingNone;
        public int ModeReads, ModeUpstream, ModeFallback;
        public int MapAnchors, MapAnchorPlayer, MapAnchorCloud;
        public readonly List<double> MinimapMs = [], FrameAgeMs = [], Inliers = [], FacingMs = [];
    }

    public INavigationRecognizer Wrap(INavigationRecognizer inner, PpOcrReader ocr) => new Recorder(this, inner, ocr);

    private void Touch()
    {
        var now = Now;
        lock (_gate)
        {
            if (now - _lastObservation > RunGap) { _samples = 0; _facingMisses = _minimapMisses = 0; }
            _lastObservation = now;
        }
    }

    private void MaybeReport()
    {
        string? line = null;
        lock (_gate)
        {
            if (Now - _lastReport < ReportEvery) return;
            _lastReport = Now;
            line = Describe(_interval);
            _interval = new();
        }
        if (line is not null) _log("导航识别（30 秒）：" + line);
    }

    private static string? Describe(Counters c)
    {
        if (c.Pages.Count == 0 && c.ModeReads == 0) return null;
        var parts = new List<string> { "画面 " + string.Join("，", c.Pages.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")) };
        if (c.MinimapWorld + c.MinimapLost > 0)
            parts.Add($"小地图定位 {c.MinimapFixed}/{c.MinimapFixed + c.MinimapLost}（内点中位 {Median(c.Inliers):0}）");
        if (c.FacingCloud + c.FacingNone > 0)
            parts.Add($"朝向读出 {c.FacingCloud}/{c.FacingCloud + c.FacingNone}（上游读出 {c.FacingUpstream}，两者都读出 {c.FacingBoth}，相差超过 20° {c.FacingDisagree}；读取中位 {Median(c.FacingMs):0} 毫秒）");
        if (c.MinimapMs.Count > 0)
            parts.Add($"小地图识别 中位 {Median(c.MinimapMs):0} / 95% {Percentile(c.MinimapMs, .95):0} / 最大 {c.MinimapMs.Max():0} 毫秒，画面年龄中位 {Median(c.FrameAgeMs):0} 毫秒");
        if (c.ModeReads > 0) parts.Add($"移动状态文字 读 {c.ModeReads} 次（上游读出 {c.ModeUpstream}，放宽读出 {c.ModeFallback}）");
        if (c.MapAnchors > 0) parts.Add($"地图角色箭头 {c.MapAnchorPlayer}/{c.MapAnchors}（其中云模式补认 {c.MapAnchorCloud}）");
        return string.Join("；", parts);
    }

    private static double Median(List<double> values) => Percentile(values, .5);
    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var ordered = values.Order().ToArray();
        return ordered[Math.Min(ordered.Length - 1, (int)(p * ordered.Length))];
    }

    /// <summary>Replaces upstream's facing on a world observation with the cloud reading, and counts both.</summary>
    private NavigationObservation WithCloudFacing(NavigationObservation o, ClientPoint center, string call, double elapsedMs, MapImageMatch? orientation = null)
    {
        Touch();
        NavigationObservation result = o;
        var sample = (string?)null;
        lock (_gate)
        {
            var c = _interval;
            c.Pages[o.Page.ToString()] = c.Pages.GetValueOrDefault(o.Page.ToString()) + 1;
            if (call == "minimap")
            {
                c.MinimapMs.Add(elapsedMs);
                c.FrameAgeMs.Add(NavigationSession.Age(o.Frame).TotalMilliseconds);
            }
            if (o.Page == NavigationPage.World && o.Position is not null) { c.MinimapWorld++; c.MinimapFixed++; _minimapMisses = 0; if (o.Registration is { } r) c.Inliers.Add(r.Inliers); }
            else if (o.Page == NavigationPage.Unknown && o.Diagnostic.Contains("小地图地形证据不足", StringComparison.Ordinal))
            {
                c.MinimapLost++;
                if (++_minimapMisses == 3) sample = "minimap-lost";
            }
        }
        if (o.Page != NavigationPage.World) { MaybeReport(); if (sample is not null) TrySample(o.Frame, sample); return o; }
        var facingWatch = Stopwatch.StartNew();
        var facing = CloudFacingReader.Read(o.Frame, center, out var detail);
        var facingMs = facingWatch.Elapsed.TotalMilliseconds;
        if (facing is { } north && (o.Registration ?? orientation) is { } registration)
            facing = ((north + Math.Atan2(registration.B, registration.A) * 180 / Math.PI) % 360 + 360) % 360;
        lock (_gate)
        {
            var c = _interval;
            c.FacingMs.Add(facingMs);
            if (facing is not null) { c.FacingCloud++; _facingMisses = 0; } else c.FacingNone++;
            if (o.FacingDegrees is not null) c.FacingUpstream++;
            if (facing is { } a && o.FacingDegrees is { } b)
            {
                c.FacingBoth++;
                if (Math.Abs(CameraSteering.Difference(a, b)) > 20) c.FacingDisagree++;
            }
            if (facing is null && o.Position is not null && ++_facingMisses == 3) sample ??= "facing-missing";
        }
        result = o with { FacingDegrees = facing };
        if (facing is null && o.FacingDegrees is { } upstream)
            result = result with { Diagnostic = $"{o.Diagnostic}；云模式朝向未确认（上游 {upstream:0}°，{detail}）" };
        MaybeReport();
        if (sample is not null) TrySample(o.Frame, sample);
        return result;
    }

    /// <summary>A region map on which upstream found no player arrow: the cloud marker reading, turned into a position and
    /// facing exactly as upstream does for a marker it found itself.</summary>
    private NavigationObservation WithCloudMarker(NavigationObservation o, IReadOnlyList<NavigationMap> maps)
    {
        if (o.Page is not (NavigationPage.LocalMap or NavigationPage.TeleportDetail) || o.Position is not null
            || o.Registration is not { } match || o.DisplayedMapId is not { } mapId
            || maps.SingleOrDefault(m => m.Id == mapId) is not { } map) return o;
        var marker = CloudMapMarkerReader.Find(o.Frame, out var detail);
        if (marker is not { } found) return o with { Diagnostic = $"{o.Diagnostic}；云模式角色箭头：{detail}" };
        var facing = ArrowOrientation.NorthClockwise((found.ImageAngle + Math.Atan2(match.B, match.A) * 180 / Math.PI) % 360);
        var center = match.Project(found.Point.X, found.Point.Y);
        var position = CloudMapMarkerReader.GroundAnchor(map, center, match.Scale, facing);
        if (position is null) return o with { Diagnostic = $"{o.Diagnostic}；云模式角色箭头在地图范围外" };
        lock (_gate) _interval.MapAnchorCloud++;
        return o with { Position = position, FacingDegrees = facing, Diagnostic = $"{o.Diagnostic}；云模式角色箭头（{detail}）" };
    }

    private void CountAnchor(NavigationObservation o)
    {
        Touch();
        string? sample = null;
        lock (_gate)
        {
            var c = _interval;
            c.Pages["Map:" + o.Page] = c.Pages.GetValueOrDefault("Map:" + o.Page) + 1;
            if (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail && o.Registration is not null)
            {
                c.MapAnchors++;
                if (o.Position is not null) c.MapAnchorPlayer++;
                else sample = "map-player-missing";
            }
        }
        MaybeReport();
        if (sample is not null) TrySample(o.Frame, sample);
    }

    private void CountTeleport(NavigationObservation o)
    {
        Touch();
        if (o.Page == NavigationPage.TeleportDetail && o.SelectedName is null) TrySample(o.Frame, "teleport-title");
        MaybeReport();
    }

    /// <summary>Upstream's movement-mode reading, with the cloud-only fallback when upstream reads nothing.</summary>
    private async Task<MovementMode> ReadModeAsync(INavigationRecognizer inner, PpOcrReader ocr, FrameSnapshot frame, CancellationToken token)
    {
        Touch();
        var mode = await inner.ReadMovementModeAsync(frame, token);
        if (mode != MovementMode.Unknown)
        {
            lock (_gate) { _interval.ModeReads++; _interval.ModeUpstream++; }
            return mode;
        }
        var settings = MovementSettings.Value;
        var sawText = "";
        if (settings is { } s)
        {
            foreach (var preprocessing in new[] { OcrPreprocessing.Original, OcrPreprocessing.LocalContrast, OcrPreprocessing.WhiteText })
            foreach (var scale in Enumerable.Range(s.Scale, preprocessing == OcrPreprocessing.LocalContrast ? 1 : 4 - s.Scale))
            {
                var text = await ocr.ReadAsync(frame, token, s.Region, scale, preprocessing);
                if (text.Count > 0 && sawText.Length == 0) sawText = string.Concat(text.OrderBy(t => t.X).Select(t => t.Text));
                var fallback = MovementModeReader.ReadEvidence(text, FallbackConfidence);
                if (fallback == MovementMode.Unknown) continue;
                lock (_gate) { _interval.ModeReads++; _interval.ModeFallback++; }
                _log($"移动状态文字：上游没有读出，云模式放宽读出「{(fallback == MovementMode.Walk ? "已切换至步行状态" : "已切换至奔跑状态")}」" +
                    $"（预处理 {preprocessing}，倍数 {scale}，平均置信度门槛 {FallbackConfidence:0.00}）");
                return fallback;
            }
        }
        lock (_gate) _interval.ModeReads++;
        // Only frames that show some text in the notice area are worth keeping (most reads happen before the notice).
        if (sawText.Contains("切换", StringComparison.Ordinal)) TrySample(frame, "movement-unread");
        MaybeReport();
        return MovementMode.Unknown;
    }

    private sealed record MovementOcr(int SchemaVersion, PixelRegion Region, int Scale, double MinimumConfidence);
    private static readonly Lazy<MovementOcr?> MovementSettings = new(() =>
    {
        try
        {
            var value = JsonSerializer.Deserialize<MovementOcr>(File.ReadAllText(Path.Combine(NavigationLayout.DirectoryPath, "movement-ocr.json")));
            return value is { SchemaVersion: 1, Scale: >= 1 and <= 3 } ? value : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    });

    /// <summary>Saves a UID-masked frame at most once per five seconds and up to 30 times per run.</summary>
    private void TrySample(FrameSnapshot frame, string reason)
    {
        if (!saveSamples() || host.LogDirectory is not { } logs) return;
        var now = Now;
        lock (_gate)
        {
            if (now - _lastSample < SampleGap || _samples >= MaxSamplesPerRun) return;
            _lastSample = now;
            _samples++;
        }
        var pixels = frame.Pixels.ToArray();
        var stride = frame.Stride;
        _ = Task.Run(() =>
        {
            try
            {
                var path = CloudDiagnosticFrames.Save(pixels, frame.Width, frame.Height, stride, logs, "nav", reason);
                _log($"导航识别记录：已保存画面 {Path.GetFileName(path)}（{Reason(reason)}，UID 已涂黑）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { _log($"导航识别记录：保存画面失败：{ex.Message}"); }
        });
    }

    private static string Reason(string reason) => reason switch
    {
        "minimap-lost" => "连续 3 次认不出小地图",
        "facing-missing" => "有坐标但连续 3 次读不出朝向",
        "map-player-missing" => "地区地图上找不到角色箭头",
        "teleport-title" => "传送详情没有认出名字",
        "movement-unread" => "移动状态文字读不出",
        _ => reason
    };

    private sealed class Recorder(CloudNavigationDiagnostics owner, INavigationRecognizer inner, PpOcrReader ocr) : INavigationRecognizer
    {
        private ClientPoint Center => inner.Layout.MinimapCenter;
        public NavigationLayout Layout => inner.Layout;
        public IReadOnlyList<NavigationMap> Maps => inner.Maps;
        public void SelectTeleport(string mapId, string teleportId) => inner.SelectTeleport(mapId, teleportId);
        public bool HasTravelHud(FrameSnapshot frame) => inner.HasTravelHud(frame);
        public MapPosition? MatchObscuredMinimap(FrameSnapshot frame, MapPosition origin, double maxTravel, CancellationToken token) =>
            inner.MatchObscuredMinimap(frame, origin, maxTravel, token);
        public string? ProbeAnchorTerrain(FrameSnapshot frame, MapPosition anchor, CancellationToken token) =>
            inner.ProbeAnchorTerrain(frame, anchor, token);
        public void BeginLocalization(MapPosition? landingHint = null) => inner.BeginLocalization(landingHint);
        public void FinishLanding() => inner.FinishLanding();
        public TimeSpan? TeleportArrivalTimeout => CloudTolerances.Cloud.TeleportArrivalTimeout;
        public TimeSpan? StartConfirmTimeout => CloudTolerances.Cloud.StartConfirmTimeout;

        public async Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var o = await inner.ObserveAsync(frame, token);
            return owner.WithCloudFacing(o, Center, "full", watch.Elapsed.TotalMilliseconds);
        }

        public async Task<NavigationObservation> ObserveMinimapAsync(FrameSnapshot frame, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var o = await inner.ObserveMinimapAsync(frame, token);
            return owner.WithCloudFacing(o, Center, "minimap", watch.Elapsed.TotalMilliseconds);
        }

        // Compressed HUD arrows use the stream-specific colour template even during walking calibration.
        public Task<NavigationObservation> ObserveWalkingFacingAsync(FrameSnapshot frame, TerrainComparison terrain,
            MapPosition goal, double arrivalRadius, Action<string>? diagnostic, string? step, CancellationToken token) =>
            ObserveMovingAsync(frame, terrain, goal, arrivalRadius, diagnostic, step, token);

        public async Task<NavigationObservation> ObserveMovingAsync(FrameSnapshot frame, TerrainComparison terrain,
            MapPosition goal, double arrivalRadius, Action<string>? diagnostic, string? step, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var o = await inner.ObserveMovingAsync(frame, terrain, goal, arrivalRadius, diagnostic, step, token);
            // The anchor supplies north only. Its old pixel coordinates are not a registration for this frame.
            return owner.WithCloudFacing(o, Center, "minimap", watch.Elapsed.TotalMilliseconds, terrain.Basis);
        }

        public async Task<NavigationObservation> ObserveFlightHudAsync(FrameSnapshot frame, CancellationToken token)
        {
            var o = await inner.ObserveFlightHudAsync(frame, token);
            return owner.WithCloudFacing(o, Center, "flight", 0);
        }

        public async Task<NavigationObservation> ObserveWorldPageAsync(FrameSnapshot frame, CancellationToken token)
        {
            var watch = Stopwatch.StartNew();
            var o = await inner.ObserveWorldPageAsync(frame, token);
            return owner.WithCloudFacing(o, Center, "world", watch.Elapsed.TotalMilliseconds);
        }

        Task<NavigationObservation> INavigationRecognizer.ObserveMarkerPageAsync(FrameSnapshot frame, CancellationToken token) =>
            inner.ObserveMarkerPageAsync(frame, token);

        public async Task<NavigationObservation> ObserveMapAnchorAsync(FrameSnapshot frame, CancellationToken token)
        {
            var o = await inner.ObserveMapAnchorAsync(frame, token);
            // On the world page this call reads the minimap HUD (its facing gets the cloud reading too).
            if (o.Page == NavigationPage.World) return owner.WithCloudFacing(o, Center, "anchor", 0);
            o = owner.WithCloudMarker(o, inner.Maps);
            owner.CountAnchor(o);
            return o;
        }

        public Task<NavigationObservation> ObserveHomePortalAsync(FrameSnapshot frame, CancellationToken token) =>
            inner.ObserveHomePortalAsync(frame, token);

        Task<NavigationObservation> INavigationRecognizer.ObserveCoveredTeleportAsync(FrameSnapshot frame, CancellationToken token) =>
            inner.ObserveCoveredTeleportAsync(frame, token);

        public async Task<NavigationObservation> ObserveTeleportAsync(FrameSnapshot frame, CancellationToken token) =>
            RecordTeleport(await inner.ObserveTeleportAsync(frame, token));

        async Task<NavigationObservation> INavigationRecognizer.ObserveLandingAsync(FrameSnapshot frame, CancellationToken token) =>
            RecordTeleport(await inner.ObserveLandingAsync(frame, token));

        private NavigationObservation RecordTeleport(NavigationObservation o)
        {
            if (o.Page == NavigationPage.World) return owner.WithCloudFacing(o, Center, "teleport", 0);
            owner.CountTeleport(o);
            return o;
        }

        public Task<MovementMode> ReadMovementModeAsync(FrameSnapshot frame, CancellationToken token) => owner.ReadModeAsync(inner, ocr, frame, token);
    }
}
