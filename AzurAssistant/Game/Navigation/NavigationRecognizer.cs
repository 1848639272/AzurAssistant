using AzurAssistant.Contracts;
using System.IO;
using System.Text.Json;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Navigation;

public sealed class NavigationRecognizer : INavigationRecognizer, IDisposable
{
    private readonly IDailyUiRecognizer _daily;
    private readonly PpOcrReader _ocr;
    private readonly TemplateCatalog _templates;
    private readonly string[] _nodeTitles;
    private readonly Dictionary<string, Lazy<MapImageMatcher>> _maps = [];
    private readonly Lazy<HomeSceneReader> _home;
    private readonly Dictionary<string, MapImageMatcher> _landingTerrain = [];
    private readonly Dictionary<string, Lazy<TerrainDetailMatcher>> _detailTerrain = [];
    private string? _lastMiniMap;
    private string? _lastDisplayMap;
    private MapPosition? _lastPosition;
    private MapPosition? _landingHint;
    private FrameSnapshot? _lastFixFrame;
    private MapPosition? _candidate;
    private long _candidateFrame;
    private TimeSpan _candidateAt;
    private (MapPosition Position, FrameSnapshot Frame)? _regionCandidate;
    private double _lastScale;
    private bool _lastFixUsedTerrainBlocks;
    private bool _lastFixUsedDeepSift;
    private TimeSpan _lastGlobalTerrainCheck;
    private bool _checkingLanding;
    private string _targetMap = "200000";
    private string _targetTeleport = "village-star-node";
    private readonly MovementModeReader _movementMode;
    private readonly List<Mat> _arrows = [];
    private readonly List<Mat> _arrowMasks = [];
    private readonly List<Mat> _arrowFills = [];
    private readonly double? _mapArrowAngle;
    public NavigationLayout Layout { get; }
    public IReadOnlyList<NavigationMap> Maps { get; }

    public NavigationRecognizer(IDailyUiRecognizer daily, PpOcrReader ocr, string? directory = null)
        : this(daily, ocr, directory ?? NavigationLayout.DirectoryPath, null) { }

    internal NavigationRecognizer(IDailyUiRecognizer daily, PpOcrReader ocr, string directory, string? onlyMap)
    {
        Layout = NavigationLayout.Load(directory);
        _daily = daily; _ocr = ocr;
        _templates = new(directory);
        var maps = NavigationMapCatalog.Load(directory, availableOnly: true).Maps;
        Maps = onlyMap is null ? maps : maps.Where(map => map.Id == onlyMap).ToArray();
        if (Maps.Count == 0) throw new InvalidDataException("缺少指定地图的定位索引。");
        _home = new(() => new(ocr, _travelHud.Value));
        _nodeTitles = Maps.SelectMany(map => map.Teleports).Where(node => !node.UsesHomePortal).Select(node => node.TitleTemplate).Distinct().ToArray();
        var initial = Maps.FirstOrDefault(m => m.Id == _targetMap && m.Teleports.Any(t => t.Id == _targetTeleport)) ?? Maps[0];
        _targetMap = initial.Id;
        _targetTeleport = initial.Teleports.FirstOrDefault()?.Id ?? "";
        foreach (var map in Maps)
        {
            _maps.Add(map.Id, new(() => new(Path.Combine(directory, map.FeatureFile), map.Width, map.Height)));
            if (map.LandingFeatureFile is { } file) _landingTerrain.Add(map.Id, new(Path.Combine(directory, file), map.Width, map.Height));
            if (map.TerrainDetailFile is { } detail)
                _detailTerrain.Add(map.Id, new(() => new TerrainDetailMatcher(Path.Combine(directory,detail),map.Width,map.Height)));
        }
        _movementMode = new(ocr, directory);
        var manifest = JsonSerializer.Deserialize<TemplateManifest>(File.ReadAllText(Path.Combine(directory, "recognition.json")))!;
        using var arrow = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(directory, manifest.Templates["map-player-arrow"].File)), ImreadModes.Color);
        using var shape = ArrowMask(arrow);
        using var fill = ArrowMask(arrow, gold: true);
        Cv2.FindContours(shape, out var outlines, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        using var shapeMask = new Mat(shape.Size(), MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillConvexPoly(shapeMask, Cv2.ConvexHull(outlines.MaxBy(c => Cv2.ContourArea(c))!), Scalar.All(255));
        _mapArrowAngle = ArrowOrientation.Read(shapeMask);
        for (var angle = 0; angle < 360; angle += 5)
        {
            using var rotation = Cv2.GetRotationMatrix2D(new Point2f(24, 24), angle, 1);
            var rotated = new Mat();
            Cv2.WarpAffine(shape, rotated, rotation, shape.Size(), InterpolationFlags.Linear);
            _arrows.Add(rotated);
            var rotatedFill = new Mat();
            Cv2.WarpAffine(fill, rotatedFill, rotation, shape.Size(), InterpolationFlags.Linear);
            _arrowFills.Add(rotatedFill);
            var rotatedMask = new Mat();
            Cv2.WarpAffine(shapeMask, rotatedMask, rotation, shape.Size(), InterpolationFlags.Nearest);
            _arrowMasks.Add(rotatedMask);
        }
    }

    internal static bool HasAdventureTitle(TemplateCatalog templates, FrameSnapshot frame, IReadOnlyList<string> nodeTitles)
    {
        if (templates.Match(frame, "adventure-title", out var compact) is not null
            || templates.Match(frame, "adventure-title-wide") is not null) return true;
        // A map icon can pass behind the compact translucent title while panning. Pair the partial
        // title with the separate bottom-right map switch before examining any terrain.
        if (compact < .74) return false;
        if (templates.Match(frame, "world-map-button", out var switchScore) is not null && switchScore >= .85) return true;
        // The teleport panel replaces the map switch. A soft title needs both the
        // panel's action button and an independently legible destination name.
        return compact >= .85 && templates.Match(frame, "teleport-button", out var button) is not null && button >= .90
            && nodeTitles.Any(id => templates.Match(frame, id, out var name) is not null && name >= .90);
    }

    internal static TemplateMatch? FindTeleportButton(TemplateCatalog templates, FrameSnapshot frame)
        => templates.Match(frame, "teleport-button");

    private enum MapPlayerRead { None, Marker, GroundAnchor, CoveredNode }
    public Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, MapPlayerRead.Marker);
    public Task<NavigationObservation> ObserveTeleportAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, MapPlayerRead.None);
    Task<NavigationObservation> INavigationRecognizer.ObserveLandingAsync(FrameSnapshot frame, CancellationToken token) =>
        ObserveAsync(frame, token, MapPlayerRead.None, confirmLanding: true);
    Task<NavigationObservation> INavigationRecognizer.ObserveCoveredTeleportAsync(FrameSnapshot frame, CancellationToken token) =>
        ObserveAsync(frame, token, MapPlayerRead.CoveredNode);
    public Task<NavigationObservation> ObserveMapAnchorAsync(FrameSnapshot frame, CancellationToken token) => ObserveAsync(frame, token, MapPlayerRead.GroundAnchor);

    public async Task<NavigationObservation> ObserveHomePortalAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _templates.ValidateFrame(frame);
        if (_home.Value.FindPortalConfirmation(frame) is { } button)
            return new(frame, NavigationPage.HomeConfirmation, TeleportButton: button);
        if (_templates.Match(frame, "world-map-title") is not null || _templates.Match(frame, "world-map-title-compact") is not null)
            return new(frame, NavigationPage.WorldMap);
        if (HasAdventureTitle(_templates, frame, _nodeTitles)) return new(frame, NavigationPage.LocalMap);
        if (await _home.Value.HasHudAsync(frame, token))
            return new(frame, NavigationPage.World, IsInHome: true);
        var state = await _daily.ObserveWithCompactWorldEscAsync(frame, token);
        return new(frame, state.Page switch
        {
            DailyPage.World => NavigationPage.World,
            DailyPage.Menu => NavigationPage.MainMenu,
            _ => NavigationPage.Unknown
        });
    }

    private readonly Lazy<AzurAssistant.Game.Interaction.InteractionAssets> _travelHud = new(() => AzurAssistant.Game.Interaction.InteractionAssets.Load(Path.Combine(AppContext.BaseDirectory,"assets","realtime")));
    public bool HasTravelHud(FrameSnapshot frame) => _travelHud.Value.HasWorldHud(frame);
    private MapPosition? _ringPosition;
    private TimeSpan _ringReferenceAt;
    private FrameSnapshot? _ringFrame;

    // 短步后的独立复核。只用起点约束可达范围，不把结果写入全局定位历史。
    MapPosition? INavigationRecognizer.MatchObscuredMinimap(FrameSnapshot frame, MapPosition origin,
        double maxTravel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!(maxTravel > 0 && maxTravel <= 48) || _checkingLanding ||
            !_detailTerrain.TryGetValue(origin.MapId, out var terrain)) return null;
        var map = Maps.Single(m => m.Id == origin.MapId);
        if (!map.Position(0, 0).SameMap(origin) ||
            !(origin.X >= 0 && origin.X < map.Width && origin.Y >= 0 && origin.Y < map.Height)) return null;
        _templates.ValidateFrame(frame);
        if (!HasTravelHud(frame) || HasAdventureTitle(_templates, frame, _nodeTitles) ||
            _templates.Match(frame, "world-map-title") is not null ||
            _templates.Match(frame, "world-map-title-compact") is not null) return null;

        var center = Layout.MinimapCenter;
        var near = new Point2d(origin.X, origin.Y);
        const double radius = 160;
        var matcher = terrain.Value;
        using var outer = new TerrainDetailMatcher.Query(frame, center, maskOverlays: true);
        if (outer.Norm < 14) return null;
        var original = matcher.Search(outer, token, near, radius);
        var result = Verify(outer, 25, local: original);
        if (result is not null || maxTravel is not (24 or 48)) return result;

        // 只有原掩膜的全图峰唯一才能重试。扩大图标遮罩后仍须通过另一轮全图校验。
        // 空中无可信局部峰时无需额外执行全图搜索。
        if (maxTravel == 48 && !original.IsUnique(0)) return null;
        var baseline = matcher.Search(outer, token);
        if (!baseline.IsUnique(0)) return null;
        if (maxTravel == 24)
        {
            using var wide = new TerrainDetailMatcher.Query(frame, center, maskOverlays: true, overlaySize: 35);
            result = Verify(wide, 35, baseline);
            if (result is not null) return result;
        }

        // 中等遮罩保留图标附近的地形。两种掩膜、内外环及独立分区都在各自原峰内细化。
        if (!original.IsUnique(0) || baseline.Center.DistanceTo(original.Center) * TerrainDetailMatcher.Factor > 2.5)
            return null;
        using var masked = new TerrainDetailMatcher.Query(frame, center, maskOverlays: true, overlaySize: 31);
        var referencePeak = matcher.RefinePeak(outer, baseline, token);
        result = Verify(masked, 31, referencePeak, refine: true);
        if (result is not null) return result;

        // 只有原掩膜在局部和全图给出同一个唯一峰，才复核可能被蓝色背景误遮掉的区域。
        // 至少恢复一个独立分区所需的样本量；仍须在新掩膜上重验双环、分区和全图唯一性。
        using var recovered = new TerrainDetailMatcher.Query(frame, center, maskOverlays: true,
            overlaySize: 31, preserveDimBlue: true);
        if (recovered.Used.Count(v => v) - masked.Used.Count(v => v) < 240) return null;
        return Verify(recovered, 31, referencePeak, refine: true, preserveDimBlue: true);

        MapPosition? Verify(TerrainDetailMatcher.Query query, int overlaySize,
            TerrainDetailMatcher.Peak? reference = null, bool refine = false, TerrainDetailMatcher.Peak? local = null,
            bool preserveDimBlue = false)
        {
            if (query.Norm < 14) return null;
            var raw = local ?? matcher.Search(query, token, near, radius);
            if (refine && !raw.IsUnique(0, .54, .23)) return null;
            var peak = refine ? matcher.RefinePeak(query, raw, token) : raw;
            if (!peak.IsUnique(0, .67, .23) || reference is not null &&
                reference.Center.DistanceTo(peak.Center) * TerrainDetailMatcher.Factor > 2.5) return null;
            var position = PositionOrNull(map, new((peak.Center.X + .5) * TerrainDetailMatcher.Factor - .5,
                (peak.Center.Y + .5) * TerrainDetailMatcher.Factor - .5));
            if (position is null || position.DistanceTo(origin) > maxTravel) return null;

            using var inner = new TerrainDetailMatcher.Query(frame, center, 67, maskOverlays: true,
                overlaySize: overlaySize, preserveDimBlue: preserveDimBlue);
            if (inner.Norm < 14) return null;
            var core = matcher.Search(inner, token, near, radius);
            if (refine && core.IsUnique(0, .54, .16)) core = matcher.RefinePeak(inner, core, token);
            if (!core.IsUnique(0, .60, .16) || core.Center.DistanceTo(peak.Center) * TerrainDetailMatcher.Factor > 2.5 ||
                matcher.VerifyTrackedRegions(query, peak, center, near, radius, token, includeDiagonals: reference is not null,
                    refine: refine) is null)
                return null;
            var global = matcher.Search(query, token);
            if (!global.IsUnique(0) || global.Center.DistanceTo(raw.Center) * TerrainDetailMatcher.Factor > 2.5) return null;
            if (refine) global = matcher.RefinePeak(query, global, token);
            return global.Center.DistanceTo(peak.Center) * TerrainDetailMatcher.Factor <= 2.5 ? position : null;
        }
    }

    public string? ProbeAnchorTerrain(FrameSnapshot frame, MapPosition anchor, CancellationToken token)
        => RingPosition(frame, anchor, 8, token, out _) is { } p ? $"双环带一致：({p.X:F1},{p.Y:F1})" : null;

    private MapPosition? RingPosition(FrameSnapshot frame, MapPosition anchor, double reach, CancellationToken token, out bool independent)
    {
        independent = false;
        if (!_detailTerrain.TryGetValue(anchor.MapId, out var terrain) || !HasTravelHud(frame)) return null;
        var center = Layout.MinimapCenter;
        using var inner = new TerrainDetailMatcher.Query(frame, center, 67);
        using var outer = new TerrainDetailMatcher.Query(frame, center);
        if (inner.Norm < 14 || outer.Norm < 14) return null;
        var near = new Point2d(anchor.X, anchor.Y);
        var a = terrain.Value.Search(inner, token, near, Math.Max(90, reach));
        var b = terrain.Value.Search(outer, token, near, Math.Max(90, reach));
        // In a bounded neighborhood both ring sizes must place the player on the same terrain.
        static bool DistinctRingPeak(TerrainDetailMatcher.Peak peak) => peak.IsUnique(0, .52, .12);
        if (!DistinctRingPeak(a) || !DistinctRingPeak(b) || a.Center.DistanceTo(b.Center) * TerrainDetailMatcher.Factor > 2.5) return null;
        var p = anchor with { X = (b.Center.X + .5) * TerrainDetailMatcher.Factor - .5,
            Y = (b.Center.Y + .5) * TerrainDetailMatcher.Factor - .5 };
        if (p.DistanceTo(anchor) > reach) return null;
        // In a stationary map handoff, ask the whole confirmed map for its strongest competing peak.
        // Only corroborate a local ring fix if distant lookalikes lose and disjoint regions agree.
        if (_checkingLanding)
        {
            var global = terrain.Value.Search(outer, token);
            independent = DistinctRingPeak(global) && global.Center.DistanceTo(b.Center) * TerrainDetailMatcher.Factor <= 2.5
                && terrain.Value.VerifyTrackedRegions(outer, global, center, near, 120, token, minimumScore: .55, minimumMargin: .14) is not null;
        }
        return p;
    }

    public Task<NavigationObservation> ObserveFlightHudAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var world = HasTravelHud(frame);
        return Task.FromResult(new NavigationObservation(frame, world ? NavigationPage.World : NavigationPage.Unknown,
            FacingDegrees: world ? ReadFacing(frame) : null));
    }

    // Recovery only needs to know whether M has already taken effect. This
    // observation never authorizes closing a map or supplies a player position.
    Task<NavigationObservation> INavigationRecognizer.ObserveMarkerPageAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _templates.ValidateFrame(frame);
        if (_templates.Match(frame, "map-filter-heading") is not null)
            return Task.FromResult(new NavigationObservation(frame, NavigationPage.MapFilter));
        if (_templates.Match(frame, "world-map-title") is not null || _templates.Match(frame, "world-map-title-compact") is not null)
            return Task.FromResult(new NavigationObservation(frame, NavigationPage.Unknown));
        if (!HasAdventureTitle(_templates, frame, _nodeTitles))
            return Task.FromResult(new NavigationObservation(frame, HasTravelHud(frame) ? NavigationPage.World : NavigationPage.Unknown));
        var page = FindTeleportButton(_templates, frame) is not null ? NavigationPage.TeleportDetail : NavigationPage.LocalMap;
        return Task.FromResult(new NavigationObservation(frame, page));
    }

    public async Task<NavigationObservation> ObserveWorldPageAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _templates.ValidateFrame(frame);
        if (HasAdventureTitle(_templates, frame, _nodeTitles) || _templates.Match(frame, "world-map-title") is not null
            || _templates.Match(frame, "world-map-title-compact") is not null)
        {
            _lastFixFrame = null;
            _candidate = null;
            return new(frame, NavigationPage.Unknown, Diagnostic: "已显示地图");
        }
        if (_home.Value.HasHud(frame)) return new(frame, NavigationPage.World, FacingDegrees: ReadFacing(frame), IsInHome: true);
        var daily = await _daily.ObserveWithCompactWorldEscAsync(frame, token);
        if (daily.Page != DailyPage.World) { _lastFixFrame = null; _candidate = null; }
        return new(frame, daily.Page == DailyPage.World ? NavigationPage.World : NavigationPage.Unknown,
            FacingDegrees: daily.Page == DailyPage.World ? ReadFacing(frame) : null, Diagnostic: daily.Diagnostic);
    }

    private async Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, MapPlayerRead playerRead,
        bool confirmLanding = false)
    {
        token.ThrowIfCancellationRequested();
        _templates.ValidateFrame(frame);
        if ((playerRead is MapPlayerRead.GroundAnchor or MapPlayerRead.CoveredNode) && _templates.Match(frame, "map-filter-heading") is not null)
        {
            var background = playerRead == MapPlayerRead.GroundAnchor ? Register(frame, false, null, token) : null;
            var panel = new NavigationObservation(frame, NavigationPage.MapFilter, Registration: background?.Match,
                DisplayedMapId: background?.Map.Id);
            var selected = _templates.Match(frame, "map-filter-all-selected", out var checkedScore);
            var cleared = _templates.Match(frame, "map-filter-all-unselected", out var emptyScore);
            if (selected is not null && checkedScore > emptyScore)
                return panel with { FilterButton = selected.Center, FilterSelection = MapFilterSelection.Selected };
            if (cleared is not null && emptyScore > checkedScore)
                return panel with { FilterSelection = MapFilterSelection.Cleared };
            return panel;
        }
        if (_templates.Match(frame, "world-map-title") is not null || _templates.Match(frame, "world-map-title-compact") is not null)
        {
            _lastFixFrame = null;
            _candidate = null;
            var target = Maps.Single(m => m.Id == _targetMap);
            var region = string.IsNullOrWhiteSpace(target.WorldTemplate) ? null : _templates.Match(frame, target.WorldTemplate)?.Center;
            var diagnostic = "";
            if (region is null)
            {
                var visible = Maps.Where(m => m.Id != target.Id && !string.IsNullOrWhiteSpace(m.WorldTemplate)
                        && _templates.Match(frame, m.WorldTemplate) is not null)
                    .Select(m => m.Name).ToArray();
                diagnostic = visible.Length == 0 ? $"世界地图上未识别到{target.Name}入口"
                    : $"世界地图可见{string.Join("、", visible)}，未显示{target.Name}入口，请核对该地区是否已开放";
            }
            return new(frame, NavigationPage.WorldMap, WorldRegion: region, Diagnostic: diagnostic);
        }
        if (HasAdventureTitle(_templates, frame, _nodeTitles))
        {
            _lastFixFrame = null;
            _candidate = null;
            // Keep the right-hand details panel and all fixed edge UI out of reference matching.
            // Teleport selection needs the map transform and named target, not a scan for the player's outline.
            var marker = playerRead switch
            {
                MapPlayerRead.None => null,
                MapPlayerRead.CoveredNode => ScanPlayerMarker(frame, MapPlayerRead.CoveredNode),
                MapPlayerRead.GroundAnchor => ScanPlayerMarker(frame, MapPlayerRead.GroundAnchor),
                _ => FindPlayerMarker(frame)
            };
            var registration = Register(frame, false, marker?.Point, token);
            var world = _templates.Match(frame, "world-map-button")?.Center;
            if (registration is null)
            {
                if (TeleportOverlap.FindAnchor(frame, _templates, out _) is not null)
                    return new(frame, NavigationPage.Unknown, Diagnostic: "重叠列表所在地图尚未确认");
                return new(frame, NavigationPage.OtherMap,
                    Diagnostic: "已进入地区地图，但可见地形或缩放不足以定位；请检查当前视口是否在未探索区域", WorldMapButton: world);
            }
            var (map, match) = registration.Value;
            double? facing = marker?.ImageAngle is { } angle
                ? ArrowOrientation.NorthClockwise((angle + Math.Atan2(match.B, match.A) * 180 / Math.PI) % 360) : null;
            MapPosition? position = null;
            if (playerRead != MapPlayerRead.CoveredNode && marker is { } player)
            {
                var center = match.Project(player.Point.X, player.Point.Y);
                position = playerRead == MapPlayerRead.GroundAnchor ? GroundAnchor(map, center, match.Scale, facing) : PositionOrNull(map, center);
            }
            var button = FindTeleportButton(_templates, frame);
            if (button is not null)
            {
                var titles = map.Teleports.Where(t => !t.UsesHomePortal && _templates.Match(frame, t.TitleTemplate) is not null).ToArray();
                return new(frame, NavigationPage.TeleportDetail, position, match, TeleportButton: button.Center,
                    SelectedName: titles.Length == 1 ? titles[0].Name : null, FacingDegrees: facing, Diagnostic: Describe(match), DisplayedMapId: map.Id);
            }
            var overlap = await ReadOverlapAsync(frame, token);
            if (overlap is not null)
            {
                // 采集交互也有同款分隔线。单独的非节点列表不应遮蔽地图定位，也不能授权点击底图。
                if (!overlap.HasTeleportIcon && overlap.Rows.All(r => r.Node is null && r.Text.Length > 0) &&
                    playerRead != MapPlayerRead.CoveredNode)
                    return new(frame, NavigationPage.LocalMap, position, match, FacingDegrees: facing, DisplayedMapId: map.Id,
                        Diagnostic: "列表未见传送节点");
                if (map.Id != _targetMap)
                    return new(frame, NavigationPage.OverlapChoices, position, match, DisplayedMapId: map.Id,
                        Diagnostic: "重叠列表位于其他地区，不选择节点");
                if (overlap.ForTarget(_targetTeleport) is { Node: { } node } choice)
                    return new(frame, NavigationPage.OverlapChoices, position, match, OverlapChoice: choice.Point,
                        SelectedName: node.Name, FacingDegrees: facing, Diagnostic: Describe(match), DisplayedMapId: map.Id);
                return new(frame, NavigationPage.Unknown, Diagnostic: "重叠列表未确认唯一目标，未选择节点");
            }
            var expected = map.Teleports.SingleOrDefault(t => !t.UsesHomePortal && map.Id == _targetMap && t.Id == _targetTeleport);
            ClientPoint? icon = null;
            CoveredTeleport? covered = null;
            var iconDiagnostic = "";
            if (expected is not null)
            {
                var projected = match.Unproject(expected.X, expected.Y);
                if (projected.X is > 95 and < 1730 && projected.Y is > 160 and < 915)
                {
                    var search = new PixelRegion((int)projected.X - 40, (int)projected.Y - 48, 80, 96);
                    if (frame.DeferIfObscured(search.X, search.Y, search.Width, search.Height))
                        return new(frame, NavigationPage.OtherMap, Diagnostic: "传送点被提醒遮挡");
                    var found = _templates.MatchWithCandidate(frame, expected.IconTemplate, out var primary, search)?.Center;
                    iconDiagnostic = $"；目标图标得分 {primary.Score:F3}";
                    TemplateMatch? simple = null;
                    if (found is null && expected.IconTemplate == "map-node-icon")
                    {
                        found = _templates.MatchWithCandidate(frame, "map-simple-node-icon", out simple, search)?.Center;
                        iconDiagnostic += $"，简易节点 {simple.Score:F3}";
                    }
                    if (found is { } p && Math.Abs(p.X - projected.X) < 30 && Math.Abs(p.Y - projected.Y) < 35) icon = p;
                    if (found is null && playerRead == MapPlayerRead.CoveredNode && marker is { } arrow &&
                        expected.IconTemplate == "map-node-icon" && MapDragPlanner.Plan(match, expected.X, expected.Y) is null &&
                        ArrowCoversNode(frame, arrow.Point, new((int)Math.Round(projected.X), (int)Math.Round(projected.Y)),
                            primary, simple, match, out var tip))
                        covered = new(map.Id, expected.Id, arrow.Point, tip);
                    if (BehindWorldDifficulty(projected.X, projected.Y) ||
                        (found is { } center && BehindWorldDifficulty(center.X, center.Y)))
                    {
                        icon = null;
                        covered = null;
                        iconDiagnostic += "，世界难度控件遮挡，需移图";
                    }
                    else iconDiagnostic += icon is not null ? "，已确认" : covered is not null ? "，箭头遮挡候选"
                        : found is null ? "，未通过图标匹配" : "，偏离预期位置";
                }
                else iconDiagnostic = "；目标尚未进入可点击范围";
            }
            return new(frame, NavigationPage.LocalMap, position, match, TeleportIcon: icon, FacingDegrees: facing, Diagnostic: Describe(match) + iconDiagnostic,
                DisplayedMapId: map.Id, WorldMapButton: world, FilterButton: playerRead is MapPlayerRead.GroundAnchor or MapPlayerRead.None && position is null
                    ? _templates.Match(frame, "map-filter-button")?.Center : null) { CoveredNode = covered };
        }
        var daily = confirmLanding || playerRead == MapPlayerRead.GroundAnchor
            ? await _daily.ObserveWithCompactWorldEscAsync(frame, token)
            : await _daily.ObserveAsync(frame, token);
        if (daily.Page != DailyPage.World && !_home.Value.HasHud(frame))
        {
            _lastFixFrame = null;
            _candidate = null;
            if (daily.Page == DailyPage.Menu) return new(frame, NavigationPage.MainMenu);
            return new(frame, NavigationPage.Unknown, Diagnostic: $"未确认大世界或地图，当前 {daily.Page}；{daily.Diagnostic}");
        }
        return (await LocateMinimapAsync(frame, token)) with { Page = NavigationPage.World };
    }

    // 地图上的图标可能透过世界难度控件可见，点击却会打开难度页。先拖到无遮挡区域再识别。
    internal static bool BehindWorldDifficulty(double x, double y) =>
        x is >= 40 and <= 344 && y is >= 132 and <= 212;

    public Task<NavigationObservation> ObserveMinimapAsync(FrameSnapshot frame, CancellationToken token) =>
        ObserveMovingAsync(frame, null, null, 0, null, null, token);

    Task<NavigationObservation> INavigationRecognizer.ObserveMovingAsync(FrameSnapshot frame, TerrainComparison terrain,
        MapPosition goal, double arrivalRadius, Action<string>? diagnostic, string? step, CancellationToken token) =>
        ObserveMovingAsync(frame, terrain, goal, arrivalRadius, diagnostic, step, token);

    Task<NavigationObservation> INavigationRecognizer.ObserveWalkingFacingAsync(FrameSnapshot frame, TerrainComparison terrain,
        MapPosition goal, double arrivalRadius, Action<string>? diagnostic, string? step, CancellationToken token) =>
        ObserveMovingAsync(frame, terrain, goal, arrivalRadius, diagnostic, step, token, confirmWalkingFacing: true);

    private async Task<NavigationObservation> ObserveMovingAsync(FrameSnapshot frame, TerrainComparison? terrain,
        MapPosition? goal, double arrivalRadius, Action<string>? diagnostic, string? step, CancellationToken token,
        bool confirmWalkingFacing = false)
    {
        token.ThrowIfCancellationRequested();
        _templates.ValidateFrame(frame);
        if (HasAdventureTitle(_templates, frame, _nodeTitles) || _templates.Match(frame, "world-map-title") is not null
            || _templates.Match(frame, "world-map-title-compact") is not null)
        {
            terrain?.Reset();
            _lastFixFrame = null;
            _candidate = null;
            return new(frame, NavigationPage.Unknown, Diagnostic: "打开地图时未显示大世界小地图");
        }
        if (terrain is null || goal is null || _checkingLanding)
        {
            terrain?.Reset();
            return await LocateMinimapAsync(frame, token);
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        void Trace(TerrainSample trial, NavigationObservation observation)
        {
            diagnostic?.Invoke(FormattableString.Invariant($"地形定位 step={step ?? "-"} frame={frame.Id} path={trial.Reason} anchor={trial.AnchorId} ageMs={trial.AgeMs:F0} votes={trial.Support} x={observation.Position?.X:F2} y={observation.Position?.Y:F2} ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}"));
        }

        TerrainSample sample;
        try
        {
            sample = terrain.Measure(frame, HasTravelHud(frame), token);
            if (sample.Estimate is { } point)
            {
                // A tracked fix must never seed a new registration or settle a marginal arrival.
                if (TerrainComparison.UsableForMovement(point, goal, arrivalRadius))
                {
                    token.ThrowIfCancellationRequested();
                    var tracked = Located(frame, point, terrain.Basis, confirmWalkingFacing && point.SameMap(goal),
                        "小地图分区位移一致", tracked: true);
                    Trace(sample, tracked);
                    return tracked;
                }
                sample = sample with { Reason = "verify", Estimate = null };
            }
        }
        catch (OpenCVException)
        {
            terrain.Reset();
            sample = new("patch_error");
        }

        var original = await LocateMinimapAsync(frame, token, confirmWalkingFacing ? goal : null);
        token.ThrowIfCancellationRequested();
        if (original.Position is { } location && location.SameMap(goal))
        {
            try { terrain.Compare(sample, original); }
            catch (OpenCVException) { terrain.Reset(); }
        }
        else terrain.Reset();
        Trace(sample, original);
        return original;
    }

    private Task<NavigationObservation> LocateMinimapAsync(FrameSnapshot frame, CancellationToken token,
        MapPosition? walkingGoal = null)
    {
        var registration = Register(frame, true, null, token);
        if (registration is null)
        {
            // A recent fix may narrow the next search. A frame without its own terrain evidence
            // still returns no position and never advances the timestamp of that fix.
            if (_lastFixFrame is { } last && (!frame.SameViewport(last) || frame.Id <= last.Id
                || frame.SystemTimestamp < last.SystemTimestamp || frame.SystemTimestamp - last.SystemTimestamp >= TimeSpan.FromSeconds(3)))
                _lastFixFrame = null;
            // A landing hint or recent independently registered terrain bounds the search.
            // Ring-only fixes never extend the time since that independent reference.
            var origin = _checkingLanding ? _landingHint : _ringPosition;
            var elapsed = _ringFrame is null ? 0 : (frame.SystemTimestamp - _ringFrame.SystemTimestamp).TotalSeconds;
            if (origin is not null && (_checkingLanding || (_ringFrame is not null && _ringFrame.SameViewport(frame)
                && frame.Id > _ringFrame.Id && elapsed is > 0 and < 1 && frame.SystemTimestamp - _ringReferenceAt < TimeSpan.FromSeconds(6))))
            {
                var reach = _checkingLanding ? 8 : Math.Clamp(5 + elapsed * 130, 8, 45);
                if (RingPosition(frame, origin, reach, token, out var independent) is { } ringPoint)
                {
                    if (_checkingLanding) _ringReferenceAt = frame.SystemTimestamp;
                    _ringPosition = ringPoint;
                    _ringFrame = frame;
                    return Task.FromResult(Located(frame, ringPoint, null, walkingGoal is not null && ringPoint.SameMap(walkingGoal),
                        independent ? "全图独立峰与分区地形一致" : "已复核锚点附近的双环带地形", relative: !independent));
                }
            }
            var pendingRegions = IsRegionCandidate(frame);
            if (!pendingRegions) _regionCandidate = null;
            var pending = pendingRegions || _candidate is not null && _candidateFrame == frame.Id && _candidateAt == frame.SystemTimestamp;
            return Task.FromResult(new NavigationObservation(frame, NavigationPage.Unknown, HasPendingPosition: pending,
                Diagnostic: pending ? "小地图候选位置等待下一帧确认" : "小地图地形证据不足"));
        }
        var (map, mini) = registration.Value;
        if (!mini.UsesTerrainRegions) _regionCandidate = null;
        var point = mini.Project(Layout.MinimapCenter.X, Layout.MinimapCenter.Y);
        var location = PositionOrNull(map, point);
        _ringPosition = location; _ringFrame = frame; _ringReferenceAt = frame.SystemTimestamp;
        _lastPosition = location;
        _lastScale = mini.Scale;
        _lastFixUsedTerrainBlocks = mini.UsesTerrainBlocks;
        _lastFixFrame = frame;
        var diagnostic = (mini.Inliers < 14 || mini.Inliers < mini.Matches * .60 ? "连续帧确认候选；" : "") + Describe(mini);
        return Task.FromResult(Located(frame, location, mini, walkingGoal is not null && location?.SameMap(walkingGoal) == true, diagnostic));
    }

    public Task<MovementMode> ReadMovementModeAsync(FrameSnapshot frame, CancellationToken token) => _movementMode.ReadAsync(frame, token);

    public void SelectTeleport(string mapId, string teleportId)
    {
        if (!Maps.Any(m => m.Id == mapId && m.Teleports.Any(t => t.Id == teleportId))) throw new ArgumentException("传送点不存在。");
        _targetMap = mapId; _targetTeleport = teleportId;
    }

    public void BeginLocalization(MapPosition? landingHint = null)
    {
        _lastPosition = null; _lastFixFrame = null; _candidate = null; _regionCandidate = null; _lastMiniMap = null;
        _ringPosition = null; _ringFrame = null;
        _landingHint = landingHint;
        _checkingLanding = landingHint is not null;
    }

    public void FinishLanding()
    {
        _checkingLanding = false;
        _landingHint = null;
        _candidate = null;
        _regionCandidate = null;
    }

    private (NavigationMap Map, MapImageMatch Match)? Register(FrameSnapshot frame, bool mini, ClientPoint? marker, CancellationToken token)
    {
        var cached = mini ? _landingHint?.MapId ?? _lastMiniMap : _lastDisplayMap;
        var previous = mini && _lastFixFrame is { } last && frame.SameViewport(last)
            && frame.SystemTimestamp >= last.SystemTimestamp && frame.SystemTimestamp - last.SystemTimestamp < TimeSpan.FromSeconds(3)
            ? _lastPosition : null;
        var recent = previous;
        if (previous is not null && !_checkingLanding && _lastFixUsedTerrainBlocks && frame.Id > _lastFixFrame!.Id)
        {
            var fresh = TrackTerrainBlocks(frame, previous, token);
            if (fresh is not null)
            {
                _candidate = null;
                _lastMiniMap = fresh.Value.Map.Id;
                _lastFixUsedDeepSift = !fresh.Value.Match.UsesTerrainBlocks;
                return fresh;
            }
            if (IsRegionCandidate(frame)) return null;
        }
        if (previous is not null && !_checkingLanding && _lastFixUsedDeepSift && frame.Id > _lastFixFrame!.Id
            && frame.SystemTimestamp - _lastGlobalTerrainCheck < TimeSpan.FromSeconds(6))
        {
            var map = Maps.Single(m => m.Id == previous.MapId);
            var distance = ReachableDistance(frame, map);
            var tracked = MatchLocalSift(frame, map, new(previous.X, previous.Y), distance, token);
            if (tracked is not null)
            {
                _candidate = null;
                _lastMiniMap = map.Id;
                return (map, tracked);
            }
        }
        if (previous is not null && !_checkingLanding && (_lastFixUsedDeepSift || _lastFixUsedTerrainBlocks)
            && frame.SystemTimestamp - _lastGlobalTerrainCheck >= TimeSpan.FromSeconds(6))
        {
            previous = null;
            cached = null;
        }
        var homeHud = mini && _maps.ContainsKey(HomeSceneReader.MapId) && _home.Value.HasHud(frame);
        var region = mini ? Layout.Minimap : new PixelRegion(80, 100, 1300, 825);
        using var query = MapImageMatcher.Extract(frame, region, mini ? 1 : .35, mini, token, marker, mini ? 0 : 75);
        var result = FindBest(query);
        var deepSift = false;
        if (mini && result is null)
        {
            // Sample more of the visible terrain when icons and sparse detail dominate the central disk.
            var center = Layout.MinimapCenter;
            var wide = new PixelRegion(center.X - 92, center.Y - 91, 184, 184);
            using var detail = MapImageMatcher.Extract(frame, wide, 1.35, true, token, detailedMinimap: true);
            result = MatchLandingTerrain(detail, token);
            if (result is null)
            {
                // The fixed-scale contrast search has bounded cost. Try it before pooling and matching
                // four SIFT scales across the atlas when the ordinary and landing indexes lack a fix.
                result = MatchTerrainBlocks(frame, previous, token, detail, recent);
                if (result is null && IsRegionCandidate(frame)) return null;
                deepSift = result is { } fromPatch && !fromPatch.Item2.UsesTerrainBlocks;
                if (result is not null) _lastGlobalTerrainCheck = frame.SystemTimestamp;
            }
            if (result is null)
            {
                using var seed = MapImageMatcher.Extract(frame, wide, 1.125, true, token, detailedMinimap: true);
                var coarseLocations = new Dictionary<string, Point2d>();
                result = FindBest(detail, seed, coarseLocations);
                if (result is null)
                {
                    using var fine = MapImageMatcher.Extract(frame, wide, 1.65, true, token, detailedMinimap: true);
                    using var finer = MapImageMatcher.Extract(frame, wide, 2.25, true, token, detailedMinimap: true);
                    using var pooled = MapQueryFeatures.MergeScales(seed, detail, fine, finer);
                    result = RefineSparseTerrain(pooled, detail, _landingHint ?? previous, coarseLocations, token);
                    if (result is null && previous is not null && !_checkingLanding)
                        return TrackCandidate(frame, previous, pooled, seed, token);
                }
                if (result is not null) deepSift = true;
            }
        }
        if (mini) _candidate = null;
        if (result is { } best)
        {
            if (mini)
            {
                _lastMiniMap = best.Map.Id;
                _lastFixUsedDeepSift = deepSift;
                if (deepSift) _lastGlobalTerrainCheck = frame.SystemTimestamp;
            }
            else _lastDisplayMap = best.Map.Id;
        }
        return result;

        (NavigationMap Map, MapImageMatch Match)? FindBest(MapQueryFeatures features, MapQueryFeatures? seedFeatures = null,
            Dictionary<string, Point2d>? coarseLocations = null)
        {
            var candidates = new List<(NavigationMap Map, MapImageMatch Match)>();
            foreach (var map in Maps.OrderByDescending(m => m.Id == cached).ThenBy(m => m.Id == HomeSceneReader.MapId))
            {
                if (homeHud && map.Id != HomeSceneReader.MapId) continue;
                if (mini && _landingHint is { } destination && map.Id != destination.MapId) continue;
                var near = mini && (_landingHint ?? previous) is { } p && p.MapId == map.Id ? new Point2d(p.X, p.Y) : (Point2d?)null;
                var matcher = _maps[map.Id].Value;
                MapImageMatch? match;
                if (seedFeatures is not null)
                {
                    match = MatchMinimapTerrain(matcher, features, seedFeatures, near, token, out var estimate);
                    if (estimate is { } point) coarseLocations![map.Id] = point;
                }
                else
                {
                    var local = near is null ? null : matcher.Match(features, 14, token, near, 450 * map.MovementScale);
                    match = local ?? matcher.Match(features, mini ? 14 : 40, token);
                }
                if (match is null || Math.Abs(Math.Atan2(match.B, match.A)) > .035) continue;
                if (mini ? !FieldMinimapScale(match.Scale) : !map.AcceptsLocalMapScale(match.Scale)) continue;
                if (seedFeatures is null && map.Id == cached) return (map, match);
                candidates.Add((map, match));
            }
            return SelectUnique(candidates);
        }
    }

    private static (NavigationMap Map, MapImageMatch Match)? SelectUnique(List<(NavigationMap Map, MapImageMatch Match)> candidates)
    {
        var ordered = candidates.OrderByDescending(c => c.Match.Inliers).ToArray();
        return ordered.Length == 0 || ordered.Length > 1 && ordered[0].Match.Inliers < ordered[1].Match.Inliers * 1.5
            ? null : ordered[0];
    }

    private (NavigationMap, MapImageMatch)? MatchLandingTerrain(MapQueryFeatures features, CancellationToken token)
    {
        // Every output is a transform of the current pixels. The destination hint only narrows the search.
        var candidates = new List<(NavigationMap, MapImageMatch)>();
        var hint = _landingHint is { } h ? new Point2d(h.X, h.Y) : (Point2d?)null;
        foreach (var map in Maps)
        {
            if (_landingHint is { } expected && expected.MapId != map.Id || !_landingTerrain.TryGetValue(map.Id, out var terrain)) continue;
            var hit = terrain.Match(features, 14, token, hint, 220);
            if (hit is { Coverage: >= .38, Scale: > 2.15 and < 2.39 } && Math.Abs(Math.Atan2(hit.B, hit.A)) < .035)
                candidates.Add((map, hit));
        }
        return SelectUnique(candidates);
    }

    private (NavigationMap, MapImageMatch)? TrackCandidate(FrameSnapshot frame, MapPosition previous,
        MapQueryFeatures detail, MapQueryFeatures seed, CancellationToken token)
    {
        var earlier = _candidate;
        _candidate = null;
        if (_lastFixFrame is not { } last || last.Id >= frame.Id) return null;
        var map = Maps.Single(m => m.Id == previous.MapId);
        var near = new Point2d(previous.X, previous.Y);
        var matcher = _maps[map.Id].Value;
        var hit = matcher.Match(detail, 10, token, near, 250 * map.MovementScale, .76, .50)
            ?? matcher.Match(seed, 10, token, near, 250 * map.MovementScale, .76, .50);
        if (hit is null || !FieldMinimapScale(hit.Scale) || Math.Abs(hit.Scale / _lastScale - 1) >= .04
            || Math.Abs(Math.Atan2(hit.B, hit.A)) >= .035) return null;
        var current = PositionOrNull(map, hit.Project(Layout.MinimapCenter.X, Layout.MinimapCenter.Y));
        double MovementLimit(TimeSpan elapsed) => map.MovementScale * (5 + 100 * elapsed.TotalSeconds);
        if (current is null || previous.DistanceTo(current) > MovementLimit(frame.SystemTimestamp - last.SystemTimestamp)) return null;

        var age = frame.SystemTimestamp - _candidateAt;
        var agrees = earlier is not null && earlier.MapId == current.MapId && frame.Id > _candidateFrame
            && age > TimeSpan.Zero && age < TimeSpan.FromMilliseconds(900) && earlier.DistanceTo(current) <= MovementLimit(age);
        _candidate = current;
        _candidateAt = frame.SystemTimestamp;
        _candidateFrame = frame.Id;
        return agrees ? (map, hit) : null;
    }

    // The north-up field HUD covers about 2.27 atlas pixels per screen pixel. The wider tolerance also
    // admits slightly different render scales, while excluding the full-map view (0.93–1.31).
    private static bool FieldMinimapScale(double scale) => scale is >= 2.05 and <= 2.52;

    private double ReachableDistance(FrameSnapshot frame, NavigationMap map) => Math.Clamp(
        28 + 150 * (frame.SystemTimestamp - _lastFixFrame!.SystemTimestamp).TotalSeconds * map.MovementScale, 60, 220);

    private MapImageMatch? MatchLocalSift(FrameSnapshot frame, NavigationMap map, Point2d near, double maxDistance,
        CancellationToken token, MapQueryFeatures? detail = null)
    {
        var center = Layout.MinimapCenter;
        var wide = new PixelRegion(center.X - 92, center.Y - 91, 184, 184);
        using var owned = detail is null ? MapImageMatcher.Extract(frame, wide, 1.35, true, token, detailedMinimap: true) : null;
        if (_landingTerrain.TryGetValue(map.Id, out var landmarks))
        {
            var match = landmarks.Match(detail ?? owned!, 14, token, near, 250, .76);
            if (match is { Coverage: >= .38 } && Consistent(match)) return match;
        }
        using var fine = MapImageMatcher.Extract(frame, wide, 2.25, true, token, detailedMinimap: true);
        var terrain = _maps[map.Id].Value.Match(fine, 14, token, near, 220);
        return terrain is not null && Consistent(terrain) ? terrain : null;

        bool Consistent(MapImageMatch hit) => hit.Scale is > 2.15 and < 2.39 && Math.Abs(Math.Atan2(hit.B, hit.A)) <= .035
            && hit.Project(center.X, center.Y).DistanceTo(near) <= maxDistance;
    }

    private (NavigationMap Map, MapImageMatch Match)? TrackTerrainBlocks(FrameSnapshot frame, MapPosition previous, CancellationToken token)
    {
        var map = Maps.Single(m => m.Id == previous.MapId);
        var radius = ReachableDistance(frame, map);
        // Check all maps periodically. Between checks the current frame must independently agree with
        // distributed terrain in the physically reachable patch, including its next-best placement.
        if (frame.SystemTimestamp - _lastGlobalTerrainCheck >= TimeSpan.FromSeconds(6))
        {
            var global = MatchTerrainBlocks(frame, previous, token, tracking: previous);
            if (global is not null) _lastGlobalTerrainCheck = frame.SystemTimestamp;
            return global;
        }
        var center = Layout.MinimapCenter;
        using var query = new TerrainDetailMatcher.Query(frame, center);
        if (query.Norm < 14) return null;
        var matcher = _detailTerrain[map.Id].Value;
        var near = new Point2d(previous.X, previous.Y);
        var searchRadius = Math.Max(72, radius);
        var peak = matcher.Search(query, token, near, searchRadius);
        if (!peak.IsUnique(0)) return null;
        var hit = peak.Score >= .63 ? matcher.Verify(query, peak, center) : null;
        hit ??= ConfirmIndependentHalves(query, map, peak, 0, near, searchRadius, token);
        // Continue a previously confirmed dispersed fix locally between independent atlas checks.
        if (hit is null && _regionCandidate is not null)
            hit = ConfirmTrackedRegions(frame, previous, map, query, peak, 0, token);
        if (hit is null) return null;
        var position = PositionOrNull(map, hit.Project(center.X, center.Y));
        return position is not null && position.DistanceTo(previous) <= radius ? (map, hit) : null;
    }

    private (NavigationMap,MapImageMatch)? MatchTerrainBlocks(FrameSnapshot frame, MapPosition? previous,
        CancellationToken token, MapQueryFeatures? detail = null, MapPosition? tracking = null)
    {
        if (_detailTerrain.Count == 0) return null;
        var center=Layout.MinimapCenter;
        using var query=new TerrainDetailMatcher.Query(frame,center);
        if (query.Norm<14) return null;
        var peaks=Maps.Where(m=>(_landingHint is null || _landingHint.MapId==m.Id) && _detailTerrain.ContainsKey(m.Id))
            .Select(m=>(Map:m,Peak:_detailTerrain[m.Id].Value.Search(query,token))).OrderByDescending(p=>p.Peak.Score).ToArray();
        if (peaks.Length==0) return null;
        var (map,peak)=peaks[0];
        var otherMapScore = peaks.Length > 1 ? peaks[1].Peak.Score : 0;
        if (!peak.IsUnique(otherMapScore)) return null;
        var verified=_detailTerrain[map.Id].Value.Verify(query,peak,center,otherMapScore);
        verified ??= ConfirmIndependentHalves(query, map, peak, otherMapScore, null, 0, token);
        if (verified is null && peak.Score >= .60 && peak.Score - Math.Max(peak.Alternative, otherMapScore) >= .20)
        {
            var estimate = new Point2d((peak.Center.X + .5) * TerrainDetailMatcher.Factor - .5,
                (peak.Center.Y + .5) * TerrainDetailMatcher.Factor - .5);
            verified = MatchLocalSift(frame, map, estimate, 6, token, detail);
        }
        if (verified is null && tracking is not null && !_checkingLanding)
            verified = ConfirmTrackedRegions(frame, tracking, map, query, peak, otherMapScore, token);
        if (verified is null) return null;
        var position=PositionOrNull(map,verified.Project(center.X,center.Y));
        if (position is null || _landingHint is { } hint && position.DistanceTo(hint)>220
            || previous is not null && previous.SameMap(position) && previous.DistanceTo(position)>450*map.MovementScale) return null;
        return (map,verified);
    }

    private bool IsRegionCandidate(FrameSnapshot frame) => _regionCandidate is { } candidate &&
        candidate.Frame.Id == frame.Id && candidate.Frame.SystemTimestamp == frame.SystemTimestamp && candidate.Frame.SameViewport(frame);

    private MapImageMatch? ConfirmTrackedRegions(FrameSnapshot frame, MapPosition previous, NavigationMap map,
        TerrainDetailMatcher.Query query, TerrainDetailMatcher.Peak peak, double otherMapScore, CancellationToken token)
    {
        if (_checkingLanding || map.Id != previous.MapId || _lastFixFrame is not { } last ||
            frame.Id <= last.Id || !frame.SameViewport(last) || frame.SystemTimestamp <= last.SystemTimestamp ||
            peak.Score < .60 || peak.Score - Math.Max(peak.Alternative, otherMapScore) < .24) return null;
        var age = (frame.SystemTimestamp - last.SystemTimestamp).TotalSeconds;
        if (age >= 3) return null;
        var radius = Math.Min(180, (6 + 100 * age) * map.MovementScale);
        var point = new Point2d((peak.Center.X + .5) * TerrainDetailMatcher.Factor - .5,
            (peak.Center.Y + .5) * TerrainDetailMatcher.Factor - .5);
        var position = PositionOrNull(map, point);
        if (position is null || position.DistanceTo(previous) > radius) return null;
        var match = _detailTerrain[map.Id].Value.VerifyTrackedRegions(query, peak, Layout.MinimapCenter,
            new(previous.X, previous.Y), Math.Max(84, radius), token);
        if (match is null) return null;
        var earlier = _regionCandidate;
        _regionCandidate = (position, frame);
        if (earlier is not { } first || !first.Position.SameMap(position) || !first.Frame.SameViewport(frame) ||
            frame.Id <= first.Frame.Id) return null;
        var separation = (frame.SystemTimestamp - first.Frame.SystemTimestamp).TotalSeconds;
        return separation is > 0 and <= .9 && first.Position.DistanceTo(position) <= (5 + 100 * separation) * map.MovementScale
            ? match : null;
    }

    private MapImageMatch? ConfirmIndependentHalves(TerrainDetailMatcher.Query query, NavigationMap map,
        TerrainDetailMatcher.Peak peak, double otherMapScore, Point2d? near, double radius, CancellationToken token)
    {
        if (peak.Score < .54 || peak.Score - Math.Max(peak.Alternative, otherMapScore) < .20) return null;
        var fit = _detailTerrain[map.Id].Value.CheckOccludedPatches(query, peak, Layout.MinimapCenter);
        if (fit is null) return null;
        // Each half independently searches the same permitted region and competes against its next-best
        // placement. A single good side or a prior position cannot establish the other side's location.
        foreach (var divideX in new[] { true, false })
        {
            if (Agrees(divideX, false) && Agrees(divideX, true)) return fit;
        }
        return null;

        bool Agrees(bool divideX, bool positive)
        {
            using var half = new TerrainDetailMatcher.Query(query, divideX, positive);
            if (half.Norm < 14) return false;
            var own = _detailTerrain[map.Id].Value.Search(half, token, near, radius);
            if (own.Score < .50 || own.Score - own.Alternative < .10
                || TerrainDetailMatcher.Factor * double.Hypot(own.Center.X - peak.Center.X, own.Center.Y - peak.Center.Y) > 5)
                return false;
            if (near is not null || _landingHint is not null) return true;
            foreach (var (id, reference) in _detailTerrain)
                if (id != map.Id && own.Score - reference.Value.Search(half, token).Score < .10) return false;
            return true;
        }
    }

    private (NavigationMap, MapImageMatch)? RefineSparseTerrain(MapQueryFeatures features, MapQueryFeatures detail, MapPosition? recent,
        IReadOnlyDictionary<string, Point2d> coarseLocations, CancellationToken token)
    {
        var candidates = new List<(NavigationMap, MapImageMatch)>();
        foreach (var map in Maps.OrderByDescending(m => recent?.MapId == m.Id))
        {
            if (_landingHint is { } destination && destination.MapId != map.Id) continue;
            var near = recent?.MapId == map.Id ? new Point2d(recent.X, recent.Y) : (Point2d?)null;
            var hasLandmarks = _landingTerrain.TryGetValue(map.Id, out var landmarks);
            var center = Layout.MinimapCenter;
            if (near is null && hasLandmarks)
            {
                var proposal = landmarks!.Match(detail, 8, token, descriptorRatio: .72, minimumInlierRatio: .50)
                    ?? landmarks.Match(features, 8, token, descriptorRatio: .72, minimumInlierRatio: .50);
                if (Plausible(proposal)) near = proposal!.Project(center.X, center.Y);
            }
            if (near is null && coarseLocations.TryGetValue(map.Id, out var coarse)) near = coarse;
            if (near is null)
            {
                // Occluding HUD icons can outvote sparse terrain across the whole atlas. A coarse global
                // transform only selects a patch. The normal local 14-inlier, 60% check still verifies it.
                near = _maps[map.Id].Value.ProposeNorthUpPatch(features, center, 2.273, token);
            }
            if (near is null) continue;
            var matcher = _maps[map.Id].Value;
            // The visible disk spans ~203 atlas pixels from its centre. A patch extending just beyond it
            // avoids distant, repetitive contours competing with true nearest neighbours.
            const double radius = 220;
            var terrain = matcher.Match(features, 14, token, near, radius, .72)
                ?? matcher.Match(features, 14, token, near, radius, .68)
                ?? matcher.Match(features, 14, token, near, radius, .76);
            if (!Plausible(terrain) && hasLandmarks)
            {
                terrain = landmarks!.Match(features, 14, token, near, 250, .76);
                if (terrain is { Coverage: < .38 }) terrain = null;
            }
            if (!Plausible(terrain)) continue;
            if (recent?.MapId != map.Id && terrain!.Project(center.X, center.Y).DistanceTo(near.Value) > 6) continue;
            if (recent?.MapId == map.Id) return (map, terrain!);
            candidates.Add((map, terrain!));
        }
        return SelectUnique(candidates);
        static bool Plausible(MapImageMatch? hit) => hit is { Scale: > 2.15 and < 2.39 } && Math.Abs(Math.Atan2(hit.B, hit.A)) <= .035;
    }

    private MapImageMatch? MatchMinimapTerrain(MapImageMatcher matcher, MapQueryFeatures features, MapQueryFeatures seedFeatures, Point2d? near,
        CancellationToken token, out Point2d? globalCandidate)
    {
        globalCandidate = null;
        if (near is not null)
        {
            var local = matcher.Match(features, 14, token, near, 250, .76)
                ?? matcher.Match(seedFeatures, 14, token, near, 250, .76);
            if (local is not null && Math.Abs(Math.Atan2(local.B, local.A)) <= .035) return local;
        }
        // A coarse global hypothesis may propose a patch. Only a geometrically consistent, fully verified
        // second match can supply the actual position, including after a teleport to a different patch.
        var seed = matcher.Match(seedFeatures, 8, token, descriptorRatio: .74);
        if (seed is null || Math.Abs(Math.Atan2(seed.B, seed.A)) > .035) return null;
        var center = Layout.MinimapCenter;
        var estimate = seed.Project(center.X, center.Y);
        if (seed.Scale is > 2.15 and < 2.39) globalCandidate = estimate;
        var refined = matcher.Match(features, 14, token, estimate, Math.Max(200, seed.Scale * 110), .76);
        return refined is not null && Math.Abs(refined.Scale / seed.Scale - 1) <= .04
            && refined.Project(center.X, center.Y).DistanceTo(estimate) <= 6 ? refined : null;
    }

    private Task<TeleportOverlap?> ReadOverlapAsync(FrameSnapshot frame, CancellationToken token) =>
        TeleportOverlap.ReadAsync(frame, _templates, _ocr, Maps.Single(m => m.Id == _targetMap).Teleports, token);

    // Reuse only a stationary transform. Detect the arrow independently on the new image.
    internal bool ConfirmStationaryPlayer(NavigationObservation basis, FrameSnapshot frame)
    {
        if (basis.Registration is not { } match || basis.Position is not { } origin ||
            basis.FacingDegrees is not { } heading || !double.IsFinite(heading) ||
            Maps.SingleOrDefault(m => m.Id == basis.DisplayedMapId) is not { } map ||
            ScanPlayerMarker(frame, MapPlayerRead.GroundAnchor) is not { ImageAngle: { } angle } arrow)
            return false;
        var facing = ArrowOrientation.NorthClockwise((angle + Math.Atan2(match.B, match.A) * 180 / Math.PI) % 360);
        var position = GroundAnchor(map, match.Project(arrow.Point.X, arrow.Point.Y), match.Scale, facing);
        return position is not null && origin.SameMap(position) && origin.DistanceTo(position) < 2.5 &&
            Math.Abs(CameraSteering.Difference(facing, heading)) <= 6;
    }

    private (ClientPoint Point, double? ImageAngle)? FindPlayerMarker(FrameSnapshot frame) =>
        ScanPlayerMarker(frame, MapPlayerRead.Marker);

    private (ClientPoint Point, double? ImageAngle)? ScanPlayerMarker(FrameSnapshot frame, MapPlayerRead mode)
    {
        var coveredNode = mode == MapPlayerRead.CoveredNode;
        using var color = MapImageMatcher.ReadRegion(frame, new(30, 95, 1750, 855));
        using var binary = ArrowMask(color);
        using var gold = ArrowMask(color, gold: true);
        // The outline can join the pulsing ring or a nearby map icon. The gold core
        // supplies independent search windows. Both still need the same rotated template.
        var windows = new List<Rect>();
        void CollectWindows(Mat mask)
        {
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var box = Cv2.BoundingRect(contour);
                if (Cv2.ContourArea(contour) is < 45 or > 1100 || box.Width is < 13 or > 48 || box.Height is < 13 or > 48) continue;
                if (!windows.Any(existing => Math.Abs(existing.X + existing.Width / 2 - box.X - box.Width / 2) <= 2
                    && Math.Abs(existing.Y + existing.Height / 2 - box.Y - box.Height / 2) <= 2)) windows.Add(box);
            }
        }
        CollectWindows(binary);
        CollectWindows(gold);
        var candidates = new List<(ClientPoint Point, double? ImageAngle)>();
        HashSet<(ClientPoint Point, int Angle)>? nearMisses = null;
        foreach (var box in windows)
        {
            var x = box.X + box.Width / 2 - 32; var y = box.Y + box.Height / 2 - 32;
            if (x < 0 || y < 0 || x + 65 > binary.Width || y + 65 > binary.Height) continue;
            using var area = new Mat(binary, new Rect(x, y, 65, 65));
            var best = 0d; var center = default(ClientPoint);
            var bestAngle = 0;
            void MatchAngle(int angle)
            {
                using var scores = new Mat();
                Cv2.MatchTemplate(area, _arrows[angle], scores, TemplateMatchModes.CCorrNormed, _arrowMasks[angle]);
                Cv2.PatchNaNs(scores, 0);
                using var invalid = new Mat();
                Cv2.Compare(scores, Scalar.All(1.0001), invalid, CmpTypes.GT);
                scores.SetTo(Scalar.All(0), invalid);
                Cv2.MinMaxLoc(scores, out _, out var score, out _, out var pos);
                if (score > best) { best = score; bestAngle = angle; center = new(30 + x + pos.X + 24, 95 + y + pos.Y + 24); }
            }
            // Coarse rotation search followed by adjacent 5-degree refinements avoids 72 masked matches per contour.
            for (var angle = 0; angle < _arrows.Count; angle += 3) MatchAngle(angle);
            var coarse = bestAngle;
            MatchAngle((coarse + _arrows.Count - 1) % _arrows.Count);
            MatchAngle((coarse + 1) % _arrows.Count);
            // A subpixel shift can weaken the thin outline. Require the gold interior to match
            // at exactly the same center and rotation before accepting a weaker outline.
            var matched = best >= .80;
            var headingReliable = best >= .74;
            // Stream compression can break the thin brown border while preserving the gold core.
            // Only the covered-node check can use this evidence. It also verifies the exposed
            // node glyph and repeated terrain projections. Never derive a heading from it.
            if (!matched && best >= (coveredNode ? .62 : .74))
            {
                using var patch = new Mat(color, new Rect(center.X - 30 - 24, center.Y - 95 - 24, 49, 49));
                using var contiguous = patch.Clone();
                using var fill = ArrowMask(contiguous, gold: true);
                using var score = new Mat();
                bool CoreMatches(int angle)
                {
                    Cv2.MatchTemplate(fill, _arrowFills[angle], score, TemplateMatchModes.CCorrNormed, _arrowMasks[angle]);
                    return score.At<float>(0, 0) is >= .90f and <= 1.0001f;
                }
                matched = CoreMatches(bestAngle);
                // Queue only a failed strong-core check at the outer edge of the fine search.
                if (mode == MapPlayerRead.GroundAnchor && !matched && candidates.Count == 0 && bestAngle != coarse)
                    (nearMisses ??= []).Add((center, NextMarkerAngle(coarse, bestAngle, _arrows.Count)));
                // The strongest outline can be one rotation step away from the gold core.
                // Both scores must pass for the same angle and center, and only for node selection.
                if (coveredNode && !matched)
                {
                    using var edge = new Mat(binary, new Rect(center.X - 30 - 24, center.Y - 95 - 24, 49, 49));
                    for (int step = -1; step <= 1; step += 2)
                    {
                        int angle = (bestAngle + step + _arrows.Count) % _arrows.Count;
                        if (!CoreMatches(angle)) continue;
                        Cv2.MatchTemplate(edge, _arrows[angle], score, TemplateMatchModes.CCorrNormed, _arrowMasks[angle]);
                        if (score.At<float>(0, 0) is not (>= .62f and <= 1.0001f)) continue;
                        matched = true;
                        headingReliable = false;
                        break;
                    }
                }
            }
            if (matched && !candidates.Any(c => Math.Abs(c.Point.X - center.X) <= 3 && Math.Abs(c.Point.Y - center.Y) <= 3))
                candidates.Add((center, headingReliable ? _mapArrowAngle - 5 * bestAngle : null));
        }
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count != 0 || nearMisses is null) return null;

        // The strongest coarse orientation need not be nearest to the actual peak.
        // Check just the next angle at the same pixel, without searching for another centre.
        (ClientPoint Point, double? ImageAngle)? recovered = null;
        foreach (var (point, angle) in nearMisses)
        {
            using var edge = new Mat(binary, new Rect(point.X - 30 - 24, point.Y - 95 - 24, 49, 49));
            using var score = new Mat();
            Cv2.MatchTemplate(edge, _arrows[angle], score, TemplateMatchModes.CCorrNormed, _arrowMasks[angle]);
            if (score.At<float>(0, 0) is not (>= .80f and <= 1.0001f)) continue;
            var direction = _mapArrowAngle - 5 * angle;
            if (recovered is { } other)
            {
                if (Math.Abs(point.X - other.Point.X) > 3 || Math.Abs(point.Y - other.Point.Y) > 3 ||
                    direction != other.ImageAngle) return null;
            }
            else recovered = (point, direction);
        }
        return recovered;
    }

    internal static int NextMarkerAngle(int coarse, int refined, int count)
    {
        var step = refined == (coarse + 1) % count ? 1 : -1;
        return (refined + count + step) % count;
    }
    // The brown outline stays opaque while the surrounding orange pulse expands and merges with terrain.
    // The blue node glyph is about 28 x 44 px. Require both the player's gold core inside
    // that footprint and exposed blue pixels at the intended click, below the arrow.
    private bool ArrowCoversNode(FrameSnapshot frame, ClientPoint arrow, ClientPoint node,
        TemplateMatch primary, TemplateMatch? simple, MapImageMatch match, out ClientPoint? tip)
    {
        tip = null;
        var dx = node.X - arrow.X;
        var dy = node.Y - arrow.Y;
        if (Math.Abs(dx) > 14 || dx * dx + dy * dy > 27 * 27) return false;
        if (dy < 4)
        {
            // 箭头从侧下方挡住尖端时，两个模板都必须指向投影上方的同一图案。
            // 只把露出的蓝色分支交给遮挡复核，不作为普通可见图标。
            if (dy < -14 || Math.Abs(dx) < 7 || simple is not { Score: >= .64 } ||
                Math.Abs(primary.Center.X - node.X) > 3 || node.Y - primary.Center.Y is < 6 or > 14 ||
                Math.Abs(simple.Center.X - primary.Center.X) > 5 || Math.Abs(simple.Center.Y - primary.Center.Y) > 4)
                return false;
            var branch = new ClientPoint(node.X + Math.Sign(dx) * 4, node.Y + 2);
            if (primary.Score >= .60 && VisibleNodeBranch(frame, node, branch))
            {
                tip = branch;
                return true;
            }

            // 只在可靠投影上复查。固定双模板选出的中心，不能搜索更有利的偏移。
            if (match.Inliers < 40 || match.Inliers > match.Matches ||
                !(match.Inliers >= .6 * match.Matches && match.Coverage >= .35 && match.MedianError is >= 0 and <= 1.5))
                return false;
            branch = new(node.X + Math.Sign(dx) * 5, node.Y + 2);
            if (dy < 0 && VisibleNodeBranch(frame, node, branch, NodePart.OuterBranch))
                tip = branch;
            else if (Math.Abs(dy) <= 1 && Math.Abs(dx) >= 10)
            {
                // 正侧遮挡可能连分支都挡住。只取远离箭头、位于收拢尾尖内的蓝色实心点。
                var tail = new ClientPoint(node.X + Math.Sign(dx), node.Y + 11);
                if ((tail.X - arrow.X) * (tail.X - arrow.X) + (tail.Y - arrow.Y) * (tail.Y - arrow.Y) > 16 * 16 &&
                    VisibleNodeBranch(frame, node, tail, NodePart.Tail))
                    tip = tail;
            }
            if (tip is null) return false;
            if (ExposedNodeMatches(frame, arrow, primary.Center)) return true;
            // 脉冲光环会让主模板峰值偏向外侧。仅正侧露出完整尾尖时，允许用简易节点
            // 自己的模板复核，中心必须在远离箭头的方向。不移动候选，也不改变普通图标门槛。
            return tip != branch && primary.Score >= .55 &&
                (simple.Center.X - node.X) * Math.Sign(dx) is >= 1 and <= 5 &&
                node.Y - simple.Center.Y is >= 8 and <= 13 &&
                ExposedNodeMatches(frame, arrow, simple.Center, simpleNode: true);
        }
        // The arrow can cover just the upper branch. In that case require both an intact
        // blue center and a tapering stem, not just a patch of color near the projection.
        bool upperBranch = dx * dx + dy * dy > 21 * 21;
        var pixels = frame.Pixels.Span;
        int gold = 0, blue = 0, center = 0, sides = 0;
        Span<int> widths = stackalloc int[13];
        widths.Clear();
        int exposed = 0, below = 0;
        for (var y = -21; y <= 17; y++)
        for (var x = -13; x <= 13; x++)
        {
            var index = (node.Y + y) * frame.Stride + (node.X + x) * 4;
            var b = pixels[index]; var g = pixels[index + 1]; var r = pixels[index + 2];
            if (y <= 12 && IsArrowGold(r, g, b)) gold++;
            if (y < -2 || !IsNodeBlue(r, g, b)) continue;
            if (y > 12)
            {
                if (y >= 15 && Math.Abs(x) <= 7) below++;
                continue;
            }
            if (Math.Abs(x) > 7) { sides++; continue; }
            blue++;
            if (Math.Abs(x) <= 2 && y <= 2) center++;
            if (y >= 5) widths[y]++;
            if (x == 0 && y is >= 7 and <= 9) exposed++;
        }
        if (blue < 40 || sides >= blue / 2) return false;
        if (upperBranch)
        {
            if (gold < 20 || center < 15 || dy < 16) return false;
        }
        else
        {
            if (gold < 45) return false;
            if (center >= 8) return true;
        }

        // When the arrow hides the center, only click a visible part of the narrow
        // blue stem. Reject water, vertical bands, and a gap at the click itself.
        if (exposed != 3 || below > 6) return false;
        int narrow = 0;
        for (var y = 5; y <= 12; y++)
            if (widths[y] is >= 3 and <= 9) narrow++;
        if (narrow < 6 || widths[12] > 7 || widths[6] + widths[7] + widths[8] < widths[10] + widths[11] + widths[12] + 2) return false;
        tip = new(node.X, node.Y + 8);
        return true;
    }

    private bool ExposedNodeMatches(FrameSnapshot frame, ClientPoint arrow, ClientPoint center, bool simpleNode = false)
    {
        // 与主模板相同的红蓝差通道和归一化相关系数。金色箭芯外还有深色轮廓，
        // 剔除已定位箭头的中心区域，保留至少三分之二的模板及足够的可见结构。
        var image = _templates.GetImage(simpleNode ? "map-simple-node-icon" : "map-node-icon");
        if (image.Channel != TemplateChannel.RedMinusBlue) return false;
        var pixels = frame.Pixels.Span;
        int count = 0, gold = 0;
        double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
        for (var row = 0; row < image.Height; row++)
        for (var col = 0; col < image.Width; col++)
        {
            var px = center.X - image.Width / 2 + col;
            var py = center.Y - image.Height / 2 + row;
            var index = py * frame.Stride + px * 4;
            var dx = px - arrow.X;
            var dy = py - arrow.Y;
            if (dx * dx + dy * dy <= 16 * 16)
            {
                if (IsArrowGold(pixels[index + 2], pixels[index + 1], pixels[index])) gold++;
                continue;
            }
            var a = image.ChannelPixels[row * image.Width + col];
            var b = Math.Round(127.5 + .5 * (pixels[index + 2] - pixels[index]));
            count++;
            x += a;
            y += b;
            xx += a * a;
            yy += b * b;
            xy += a * b;
        }
        if (gold < 40 || count * 3 < image.ChannelPixels.Length * 2) return false;
        var norm = Math.Sqrt((count * xx - x * x) * (count * yy - y * y));
        return norm > 0 && (count * xy - x * y) / norm >= (simpleNode ? .72 : .65);
    }

    private enum NodePart { Branch, OuterBranch, Tail }

    private static bool VisibleNodeBranch(FrameSnapshot frame, ClientPoint node, ClientPoint branch, NodePart part = NodePart.Branch)
    {
        var verifyStem = part != NodePart.Branch;
        int wing = 0, shoulder = 0, end = 0;
        var pixels = frame.Pixels.Span;
        int upper = 0, lower = 0, below = 0, gold = 0, gap = 0;
        int side = Math.Sign(branch.X - node.X);
        for (var y = -17; y <= (verifyStem ? 20 : 14); y++)
        for (var x = -12; x <= 12; x++)
        {
            var index = (node.Y + y) * frame.Stride + (node.X + x) * 4;
            var b = pixels[index]; var g = pixels[index + 1]; var r = pixels[index + 2];
            if (y is >= -2 and <= 14 && x * side < 0 && IsArrowGold(r, g, b)) gold++;
            if (!IsNodeBlue(r, g, b))
            {
                if (Math.Abs(node.X + x - branch.X) <= 1 && Math.Abs(node.Y + y - branch.Y) <= 1)
                    return false;
                if (part == NodePart.OuterBranch && x * side == 7 && y is >= 1 and <= 3) return false;
                continue;
            }
            // 上方主干和下方外露分支之间应有空隙，金色只在箭头所在一侧计入。
            if (y <= -7) upper++;
            if (y <= -10 && x * side is >= 4 and <= 8) gap++;
            if (y is >= -2 and <= 4) lower++;
            if (part == NodePart.Tail)
            {
                // 远侧蓝翼须弯向中心，点击框以下继续变窄，且不能向下延伸成光柱。
                if (y is >= -2 and <= 4 && x * side >= 6) wing++;
                if (y < 8) continue;
                if (y > 14 || Math.Abs(x) > (y >= 12 ? 2 : y == 8 ? 5 : 4)) return false;
                if (y <= 10) shoulder++;
                if (y >= 12) end++;
                continue;
            }
            if (y < 8) continue;
            // 偏侧遮挡可能露出细长的尾尖。只允许在向中心收拢的窄带内延伸，尾尖之下必须干净。
            if (verifyStem && (y > 16 || Math.Abs(x) > (y >= 12 ? 2 : 4))) return false;
            below++;
        }
        if (gold < 40 || gap > 6 || upper is < 48 or > 165) return false;
        if (part == NodePart.Tail)
            return wing >= 20 && lower is >= 24 and <= 64 && shoulder >= 10 && end >= 5 && shoulder >= end + 3;
        return lower is >= 34 and <= 100 && (verifyStem ? below <= 24 : below <= 12);
    }

    private static bool IsNodeBlue(byte r, byte g, byte b) => b - r > 55 && b > 145 && g > 120;

    private static bool IsArrowGold(byte r, byte g, byte b) => r >= 220 && g >= 145 && r - g >= 5 && g - b >= 55;

    private static Mat ArrowMask(Mat color, bool gold = false)
    {
        var output = new Mat(color.Rows, color.Cols, MatType.CV_8UC1);
        var inputBytes = new byte[color.Rows * color.Cols * color.ElemSize()];
        System.Runtime.InteropServices.Marshal.Copy(color.Data, inputBytes, 0, inputBytes.Length);
        var mask = new byte[color.Rows * color.Cols]; var channels = color.Channels();
        for (var i = 0; i < mask.Length; i++)
        {
            var b = inputBytes[i * channels]; var g = inputBytes[i * channels + 1]; var r = inputBytes[i * channels + 2];
            var matches = gold ? IsArrowGold(r, g, b)
                : r is >= 100 and <= 220 && g is >= 65 and <= 180 && b <= 145
                    && r - g is >= 20 and <= 90 && g - b is >= 15 and <= 80;
            if (matches) mask[i] = 255;
        }
        System.Runtime.InteropServices.Marshal.Copy(mask, 0, output.Data, mask.Length);
        return output;
    }
    private NavigationObservation Located(FrameSnapshot frame, MapPosition? position, MapImageMatch? basis,
        bool walking, string diagnostic, bool tracked = false, bool relative = false)
    {
        var facing = ReadMinimapFacing(frame, basis, walking, out var recovered);
        return new(frame, NavigationPage.World, position, tracked ? null : basis, FacingDegrees: facing,
            Diagnostic: diagnostic, IsAnchorRelative: relative) { RecoveredWalkingFacing = recovered };
    }

    private double? ReadFacing(FrameSnapshot frame, MapImageMatch? map = null) =>
        ReadMinimapFacing(frame, map, false, out _);

    private double? ReadMinimapFacing(FrameSnapshot frame, MapImageMatch? map, bool walking, out bool recovered)
    {
        var center = Layout.MinimapCenter;
        using var image = MapImageMatcher.ReadRegion(frame, new(center.X - 12, center.Y - 12, 25, 25));
        using var mask = Orange(image, minimap: true);
        var angle = ArrowOrientation.Read(mask, walking, out recovered);
        var rotation = map is null ? 0 : Math.Atan2(map.B, map.A) * 180 / Math.PI;
        return angle is { } value ? ArrowOrientation.NorthClockwise((value + rotation) % 360) : null;
    }
    private static Mat Orange(Mat color, bool minimap = false)
    {
        var channels = color.Split();
        try
        {
            using var r = new Mat(); using var g = new Mat(); using var b = new Mat();
            Cv2.InRange(channels[2], Scalar.All(231), Scalar.All(255), r);
            Cv2.InRange(channels[1], Scalar.All(101), Scalar.All(minimap ? 240 : 227), g);
            Cv2.InRange(channels[0], Scalar.All(0), Scalar.All(minimap ? 190 : 139), b);
            var result = new Mat(); Cv2.BitwiseAnd(r, g, result); Cv2.BitwiseAnd(result, b, result);
            return result;
        }
        finally { foreach (var channel in channels) channel.Dispose(); }
    }
    private static MapPosition? GroundAnchor(NavigationMap map, Point2d center, double scale, double? facing)
    {
        if (facing is not { } degrees || !double.IsFinite(degrees)) return null;
        // The marker template rotates about its image center. Its ground point is offset in client
        // pixels along the character's axes, while the HUD projection offset is in atlas pixels.
        const double forward = 2.9, right = -.75;
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return PositionOrNull(map, new(center.X - .5 + scale * (forward * sin + right * cos),
            center.Y + 2.8 + scale * (-forward * cos + right * sin)));
    }

    private static MapPosition? PositionOrNull(NavigationMap map, Point2d point) => point.X >= 0 && point.Y >= 0 && point.X < map.Width && point.Y < map.Height
        ? map.Position(point.X, point.Y) : null;
    private static string Describe(MapImageMatch match) =>
        $"{(match.UsesTerrainRegions ? "独立地形分区" : match.UsesTerrainBlocks ? "地形块" : "内点")} {match.Inliers}/{match.Matches}，误差 {match.MedianError:F2}px，比例 {match.Scale:F4}";
    public void Dispose()
    {
        foreach (var arrow in _arrows) arrow.Dispose();
        foreach (var mask in _arrowMasks) mask.Dispose();
        foreach (var fill in _arrowFills) fill.Dispose();
        foreach (var map in _maps.Values)
            if (map.IsValueCreated) map.Value.Dispose();
        foreach (var map in _landingTerrain.Values) map.Dispose();
        foreach (var detail in _detailTerrain.Values)
            if (detail.IsValueCreated) detail.Value.Dispose();
    }
}
