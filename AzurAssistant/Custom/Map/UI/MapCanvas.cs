using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.UI;

/// <summary>地图画布：渲染 8192 画布的地图瓦片/整图、点位、玩家箭头、轨迹，并处理坐标换算与点位命中。</summary>
public sealed class MapCanvas : FrameworkElement
{
    private const double MinScale = 0.025, MaxScale = 1.6;
    private const double PinSize = 21;
    private readonly Dictionary<string, BitmapSource?> _tileCache = new();
    private readonly Dictionary<string, BitmapSource?> _imageCache = new();
    // 轨迹数据不放在画布实例里：主地图页与悬浮小地图共用 WorldMapPlayerTrack.Shared，
    // 这里只登记存活的画布实例，轨迹新增/清空后让所有画布一起重绘，两边始终同步。
    private static readonly object TrackCanvasGate = new();
    private static readonly List<WeakReference<MapCanvas>> TrackCanvases = [];
    private static readonly SolidColorBrush Background = Frozen(Color.FromRgb(0x13, 0x1D, 0x1E));
    private static readonly SolidColorBrush Orange = Frozen(Color.FromRgb(0xF2, 0x8C, 0x28));

    private static readonly Pen TrackPen = FrozenPen(Color.FromArgb(0xD0, 0xF2, 0xC4, 0x6D), 1.6);
    private static readonly Pen PlayerPen = FrozenPen(Colors.White, 1.4);
    private static readonly Pen SelectPen = FrozenPen(Color.FromRgb(0xFF, 0xFF, 0xFF), 2.0);
    private static readonly Pen DotPen = FrozenPen(Color.FromArgb(0x90, 0x00, 0x00, 0x00), 1.0);
    private static readonly Typeface LabelFace = new("Microsoft YaHei UI");
    private readonly Dictionary<string, SolidColorBrush> _brushes = [];
    private WorldMapTrackView? _activeTrack;
    private IReadOnlyList<(WorldMapPoi Poi, double Remain)> _arrivedTracks = [];
    private static readonly SolidColorBrush TrackBrush = Frozen(Color.FromRgb(0xF2, 0xC4, 0x6D));
    private static readonly SolidColorBrush TrackMutedBrush = Frozen(Color.FromRgb(0xB4, 0xBE, 0xC9));
    private static readonly SolidColorBrush TrackTagBackground = Frozen(Color.FromArgb(0xD8, 0x0C, 0x14, 0x16));
    private static readonly Pen TrackRingPen = FrozenPen(Color.FromRgb(0xF2, 0xC4, 0x6D), 2.2);
    private static readonly Pen TrackArrivedPen = FrozenPen(Color.FromArgb(0xC0, 0xB4, 0xBE, 0xC9), 1.4);
    private static readonly Pen TrackArrowOutline = FrozenPen(Color.FromArgb(0xAA, 0x10, 0x14, 0x18), 2.4);
    private const double TrackArrowLength = 20, TrackArrowHalf = 8, TrackArrowMargin = 30;
    private static readonly Pen RangePen = CreateRangePen();
    private WorldMapSweep? _sweep;
    private BitmapSource? _sweepBitmap;
    private long _sweepVersion = -1;
    private string? _sweepRegionKey;

    /// <summary>当前范围圈只做很淡的参考线（主视觉是暖黄范围轨迹）。</summary>
    private static Pen CreateRangePen()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x4A, 0x8F, 0xE8, 0xFF)), 1.0) { DashStyle = new DashStyle([3, 8], 0) };
        pen.Freeze();
        return pen;
    }

    public WorldMapRegion Region { get; private set; } = WorldMapRegion.All[0];
    public IReadOnlyList<WorldMapPoi> Pois { get; private set; } = [];

    public IReadOnlyList<WorldMapRoute> Routes { get; private set; } = [];
    public IReadOnlySet<string> Completed { get; private set; } = new HashSet<string>();
    public WorldMapPoi? Selected { get; private set; }
    public (double X, double Y)? Player { get; private set; }
    public double? Facing { get; private set; }
    public double Scale { get; private set; } = 0.07;
    public Point Center { get; private set; } = new(4096, 4096);
    private double _uiScale = 1.0;

    /// <summary>
    /// 图标/追踪标记/文字的绘制倍率（主地图 1.0 = 21px 图钉）。悬浮小地图窗口小，按窗口尺寸调小，
    /// 否则满屏图钉会盖住地图没法看。
    /// </summary>
    public double UiScale
    {
        get => _uiScale;
        set
        {
            var v = Math.Clamp(value, 0.35, 1.2);
            if (Math.Abs(v - _uiScale) < 0.002) return;
            _uiScale = v;
            InvalidateVisual();
        }
    }

    private bool _showRangeRing = true;
    private double _rangeMeters = 100;

    /// <summary>是否以玩家为圆心画「跑图范围圈」。</summary>
    public bool ShowRangeRing
    {
        get => _showRangeRing;
        set { if (_showRangeRing == value) return; _showRangeRing = value; InvalidateVisual(); }
    }

    /// <summary>跑图范围圈半径（米）。按区域比例尺换算成画布像素绘制。</summary>
    public double RangeMeters
    {
        get => _rangeMeters;
        set
        {
            var v = Math.Clamp(value, 5, 200);
            if (Math.Abs(v - _rangeMeters) < 0.001) return;
            _rangeMeters = v;
            InvalidateVisual();
        }
    }

    public void SetRangeRing(bool show, double meters)
    {
        var v = Math.Clamp(meters, 5, 200);
        if (_showRangeRing == show && Math.Abs(v - _rangeMeters) < 0.001) return;
        _showRangeRing = show;
        _rangeMeters = v;
        InvalidateVisual();
    }

    /// <summary>挂接「范围轨迹」数据源（跑图扫过的范围覆盖），变化时自动重绘。</summary>
    public void SetSweep(WorldMapSweep? sweep)
    {
        if (ReferenceEquals(_sweep, sweep)) return;
        if (_sweep is not null) _sweep.Changed -= OnSweepChanged;
        _sweep = sweep;
        if (IsVisible && _sweep is not null) _sweep.Changed += OnSweepChanged;
        _sweepVersion = -1;
        _sweepBitmap = null;
        InvalidateVisual();
    }

    private int _sweepPending;

    private void OnSweepChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            if (_showRangeRing && IsVisible) InvalidateVisual();
            return;
        }
        if (System.Threading.Interlocked.Exchange(ref _sweepPending, 1) != 0) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            System.Threading.Interlocked.Exchange(ref _sweepPending, 0);
            if (_showRangeRing && IsVisible) InvalidateVisual();
        }));
    }

    public MapCanvas()
    {
        IsVisibleChanged += (_, _) =>
        {
            if (_sweep is not null)
            {
                _sweep.Changed -= OnSweepChanged;
                if (IsVisible) _sweep.Changed += OnSweepChanged;
            }
            if (IsVisible) InvalidateVisual();
        };
        ClipToBounds = true;
        Focusable = false;
        SnapsToDevicePixels = true;
        lock (TrackCanvasGate)
        {
            TrackCanvases.RemoveAll(w => !w.TryGetTarget(out _));
            TrackCanvases.Add(new WeakReference<MapCanvas>(this));
        }
    }

    /// <summary>轨迹变化后让所有存活的地图画布重绘（主地图页 + 悬浮小地图）。</summary>
    private static void InvalidateTrackCanvases()
    {
        List<MapCanvas> targets = [];
        lock (TrackCanvasGate)
        {
            TrackCanvases.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var weak in TrackCanvases)
                if (weak.TryGetTarget(out var canvas)) targets.Add(canvas);
        }
        foreach (var canvas in targets)
        {
            if (canvas.Dispatcher.CheckAccess())
            {
                if (canvas.IsVisible) canvas.InvalidateVisual();
            }
            else canvas.Dispatcher.BeginInvoke(new Action(() => { if (canvas.IsVisible) canvas.InvalidateVisual(); }));
        }
    }

    private static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen FrozenPen(Color c, double width) { var p = new Pen(new SolidColorBrush(c), width); p.Freeze(); return p; }

    /// <summary>某张图的轨迹段（每段一串连续点；传送/跳变处断段）。主地图页与悬浮小地图共用同一份。</summary>
    public IReadOnlyList<IReadOnlyList<(double X, double Y)>> TrackSegmentsOf(string regionKey) =>
        WorldMapPlayerTrack.Shared.SegmentsOf(regionKey);

    /// <summary>某张图轨迹的最后一段（兼容旧调用；需要全部分段请用 <see cref="TrackSegmentsOf"/>）。</summary>
    public IReadOnlyList<Point> TrackOf(string regionKey)
    {
        var segments = WorldMapPlayerTrack.Shared.SegmentsOf(regionKey);
        if (segments.Count == 0) return [];
        return segments[^1].Select(p => new Point(p.X, p.Y)).ToList();
    }

    public void SetRegion(WorldMapRegion region, IReadOnlySet<string> completed)
    {
        Region = region;
        Completed = completed;
        Selected = null;
        RefreshVisible();
        Fit(0.07);
        InvalidateVisual();
    }

    /// <summary>切换区域但保留视图与镜头（用于实时定位自动识别出地图）。</summary>
    public void SwitchRegionKeepView(WorldMapRegion region, IReadOnlySet<string> completed)
    {
        Region = region;
        Completed = completed;
        Selected = null;
        RefreshVisible();
        InvalidateVisual();
    }

    public void SetPois(IReadOnlyList<WorldMapPoi> visible)
    {
        Pois = visible;
        InvalidateVisual();
    }

    public void SetRoutes(IReadOnlyList<WorldMapRoute> routes)
    {
        Routes = routes;
        InvalidateVisual();
    }

    public void RefreshVisible() => InvalidateVisual();

    public void SetCompleted(IReadOnlySet<string> completed) { Completed = completed; InvalidateVisual(); }

    public void SetSelected(WorldMapPoi? poi) { Selected = poi; InvalidateVisual(); }

    /// <summary>追踪视觉：当前指向的目标（视野内写名字，视野外画贴边箭头）与已到达冷却中的勾标。</summary>
    public void SetTracking(WorldMapTrackView? active, IReadOnlyList<(WorldMapPoi Poi, double Remain)> arrived)
    {
        if (active is null && _activeTrack is null && _arrivedTracks.Count == 0 && arrived is not { Count: > 0 }) return;
        _activeTrack = active;
        _arrivedTracks = arrived ?? [];
        InvalidateVisual();
    }

    public void SetPlayer((double X, double Y)? player, double? facing)
    {
        if (Player == player && Facing == facing) return;
        Player = player;
        Facing = facing;
        InvalidateVisual();
    }

    public void AddTrackPoint(string regionKey, double x, double y)
    {
        if (WorldMapPlayerTrack.Shared.Add(regionKey, x, y)) InvalidateTrackCanvases();
    }

    /// <summary>清空本图实际移动轨迹及已扫范围，保留路线和追踪目标。</summary>
    public void ClearTrack(string regionKey)
    {
        var hadPoints = WorldMapPlayerTrack.Shared.Clear(regionKey);
        // 重启后可能只有落盘的范围，不能依赖移动点或范围图层的显示状态。
        _sweep?.Clear(regionKey);
        if (hadPoints) InvalidateTrackCanvases();
    }

    public void Fit(double scale)
    {
        var w = Math.Max(1, ActualWidth); var h = Math.Max(1, ActualHeight);
        var fit = Math.Min(w / WorldMapRegion.CanvasSize, h / WorldMapRegion.CanvasSize);
        Scale = Math.Clamp(Math.Max(fit, scale), MinScale, MaxScale);
    }

    public void SetScale(double scale, Point? anchorScreen = null)
    {
        var w = ActualWidth; var h = ActualHeight;
        var anchor = anchorScreen ?? new Point(w / 2, h / 2);
        var before = ScreenToMap(anchor);
        Scale = Math.Clamp(scale, MinScale, MaxScale);
        var after = ScreenToMap(anchor);
        Center = new Point(Center.X + (before.X - after.X), Center.Y + (before.Y - after.Y));
        InvalidateVisual();
    }

    public void ZoomAt(Point screen, double factor)
    {
        var w = ActualWidth; var h = ActualHeight;
        var anchor = new Point(Math.Clamp(screen.X, 0, w), Math.Clamp(screen.Y, 0, h));
        var before = ScreenToMap(anchor);
        Scale = Math.Clamp(Scale * factor, MinScale, MaxScale);
        var after = ScreenToMap(anchor);
        Center = new Point(Center.X + (before.X - after.X), Center.Y + (before.Y - after.Y));
        InvalidateVisual();
    }

    /// <summary>把视野缩放到刚好能看完整组路线（四周留边距），镜头移到路线外接框中心；没有可画折线时返回 false。</summary>
    public bool FitRoutes(IReadOnlyList<WorldMapRoute> routes, double marginPx = 36)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 1 || h <= 1 || routes.Count == 0) return false;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var route in routes)
            foreach (var stroke in route.Strokes)
                foreach (var p in stroke.Points)
                {
                    if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                    if (p.X < minX) minX = p.X;
                    if (p.Y < minY) minY = p.Y;
                    if (p.X > maxX) maxX = p.X;
                    if (p.Y > maxY) maxY = p.Y;
                }
        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY)) return false;
        var boxW = Math.Max(1, maxX - minX);
        var boxH = Math.Max(1, maxY - minY);
        var availW = Math.Max(40, w - marginPx * 2);
        var availH = Math.Max(40, h - marginPx * 2);
        Scale = Math.Clamp(Math.Min(availW / boxW, availH / boxH), MinScale, MaxScale);
        Center = new Point(
            Math.Clamp((minX + maxX) / 2, 0, WorldMapRegion.CanvasSize),
            Math.Clamp((minY + maxY) / 2, 0, WorldMapRegion.CanvasSize));
        InvalidateVisual();
        return true;
    }

    public void CenterOn(double mapX, double mapY)
    {
        var next = new Point(Math.Clamp(mapX, 0, WorldMapRegion.CanvasSize), Math.Clamp(mapY, 0, WorldMapRegion.CanvasSize));
        if (Center == next) return;
        Center = next;
        InvalidateVisual();
    }

    public void PanByScreen(double dx, double dy)
    {
        Center = new Point(Center.X - dx / Scale, Center.Y - dy / Scale);
        InvalidateVisual();
    }

    public Point MapToScreen(double mapX, double mapY) => new(
        (mapX - Center.X) * Scale + ActualWidth / 2, (mapY - Center.Y) * Scale + ActualHeight / 2);

    public Point ScreenToMap(Point screen) => new(
        (screen.X - ActualWidth / 2) / Scale + Center.X, (screen.Y - ActualHeight / 2) / Scale + Center.Y);

    /// <summary>屏幕坐标命中的点位：9 像素以内，地标优先、其次最近。</summary>
    public WorldMapPoi? HitTest(Point screen)
    {
        WorldMapPoi? best = null; var bestDistance = 9.0; var bestLandmark = false;
        foreach (var poi in Pois)
        {
            var p = MapToScreen(poi.X, poi.Y);
            var d = Math.Sqrt((p.X - screen.X) * (p.X - screen.X) + (p.Y - screen.Y) * (p.Y - screen.Y));
            if (d > 9.5) continue;
            if (best is null || (poi.Landmark && !bestLandmark) || (poi.Landmark == bestLandmark && d < bestDistance))
            {
                best = poi; bestDistance = d; bestLandmark = poi.Landmark;
            }
        }
        return best;
    }

    private SolidColorBrush BrushOf(string hex)
    {
        if (_brushes.TryGetValue(hex, out var brush)) return brush;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            return _brushes[hex] = Frozen(color);
        }
        catch { return _brushes[hex] = Frozen(Color.FromRgb(0x58, 0x65, 0x77)); }
    }

    private BitmapSource? LoadBitmap(string path, bool cacheImage = false)
    {
        if (cacheImage)
        {
            if (_imageCache.TryGetValue(path, out var cached)) return cached;
            var loaded = Read(path);
            _imageCache[path] = loaded;
            return loaded;
        }
        if (_tileCache.TryGetValue(path, out var tile)) return tile;
        if (_tileCache.Count > 700) _tileCache.Clear();
        return _tileCache[path] = Read(path);
    }

    private static BitmapSource? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private Color? ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return null; }
    }

    /// <summary>画路线：折线 + 沿方向每 72px 的箭头 + 起点编号圆牌 + 终点方块 + 路线名。</summary>
    private void DrawRoutes(DrawingContext dc, double w, double h)
    {
        if (Routes.Count == 0) return;
        foreach (var route in Routes)
        {
            for (var si = 0; si < route.Strokes.Count; si++)
            {
                var stroke = route.Strokes[si];
                if (stroke.Points.Count < 2) continue;
                var color = ParseColor(stroke.Color) ?? Color.FromRgb(0xF2, 0x46, 0x6D);
                var points = new Point[stroke.Points.Count];
                for (var i = 0; i < points.Length; i++)
                    points[i] = MapToScreen(stroke.Points[i].X, stroke.Points[i].Y);

                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(points[0], false, false);
                    for (var i = 1; i < points.Length; i++) ctx.LineTo(points[i], true, true);
                }
                geometry.Freeze();
                var halo = new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0x0C, 0x14, 0x16)), 5.4) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                halo.Freeze();
                var line = new Pen(new SolidColorBrush(Color.FromArgb(0xE6, color.R, color.G, color.B)), 2.8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                line.Freeze();
                dc.DrawGeometry(null, halo, geometry);
                dc.DrawGeometry(null, line, geometry);

                // 方向箭头
                var arrowBrush = new SolidColorBrush(color); arrowBrush.Freeze();
                var arrowPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0x0C, 0x14, 0x16)), 1.0); arrowPen.Freeze();
                const double spacing = 72, first = 34;
                var next = first;
                var traveled = 0.0;
                for (var i = 1; i < points.Length; i++)
                {
                    var a = points[i - 1];
                    var b = points[i];
                    var dx = b.X - a.X;
                    var dy = b.Y - a.Y;
                    var segment = Math.Sqrt(dx * dx + dy * dy);
                    if (segment < 0.01) continue;
                    while (traveled + segment >= next)
                    {
                        var t = (next - traveled) / segment;
                        var x = a.X + dx * t;
                        var y = a.Y + dy * t;
                        if (x > -24 && y > -24 && x < w + 24 && y < h + 24)
                        {
                            var arrow = new StreamGeometry();
                            using (var ctx = arrow.Open())
                            {
                                ctx.BeginFigure(new Point(0, -5.6), true, true);
                                ctx.LineTo(new Point(4.8, 4.2), true, true);
                                ctx.LineTo(new Point(0, 1.8), true, true);
                                ctx.LineTo(new Point(-4.8, 4.2), true, true);
                            }
                            arrow.Transform = new RotateTransform(Math.Atan2(dy, dx) * 180.0 / Math.PI + 90.0);
                            arrow.Freeze();
                            dc.PushTransform(new TranslateTransform(x, y));
                            dc.DrawGeometry(arrowBrush, arrowPen, arrow);
                            dc.Pop();
                        }
                        next += spacing;
                    }
                    traveled += segment;
                }

                // 起点圆牌（编号）与终点方块
                var start = points[0];
                var badge = new SolidColorBrush(color); badge.Freeze();
                dc.DrawEllipse(badge, SelectPen, start, 9, 9);
                var label = string.IsNullOrWhiteSpace(stroke.Label) ? (si + 1).ToString(CultureInfo.InvariantCulture) : stroke.Label!.Trim();
                var boldFace = new Typeface(LabelFace.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    boldFace, 10.5, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(text, new Point(start.X - text.Width / 2, start.Y - text.Height / 2));
                var end = points[^1];
                dc.DrawRectangle(badge, PlayerPen, new Rect(end.X - 4, end.Y - 4, 8, 8));
                if (si == 0) DrawLabel(dc, route.Name, start.X + 12, start.Y + 10, true);
            }
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.DrawRectangle(Background, null, new Rect(0, 0, w, h));
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        var scale = Scale;
        var left = Center.X - w / (2 * scale);
        var top = Center.Y - h / (2 * scale);
        var right = left + w / scale;
        var bottom = top + h / scale;

        // 底图缺失时保留随缩放、平移变化的坐标网格，图层仍可使用。
        var step = WorldMapRegion.TileSize;
        while (step < WorldMapRegion.CanvasSize && step * scale < 64) step *= 2;
        while (step > 1 && step * scale > 128) step /= 2;
        var gridPen = FrozenPen(Color.FromRgb(0x2B, 0x40, 0x44), 1);
        for (var i = 0; i <= WorldMapRegion.CanvasSize; i += step)
        {
            var p = MapToScreen(i, i);
            if (p.X >= 0 && p.X <= w)
            {
                dc.DrawLine(gridPen, new Point(p.X, 0), new Point(p.X, h));
                DrawLabel(dc, i.ToString(CultureInfo.InvariantCulture), p.X + 3, 3, false);
            }
            if (p.Y >= 0 && p.Y <= h)
            {
                dc.DrawLine(gridPen, new Point(0, p.Y), new Point(w, p.Y));
                DrawLabel(dc, i.ToString(CultureInfo.InvariantCulture), 3, p.Y + 3, false);
            }
        }
        if (Region.Tiles)
        {
            if (scale < 0.34)
            {
                var overview = WorldMapPoiLoader.FindAsset($"{Region.Key}-overview.jpg");
                if (overview is { } ov && LoadBitmap(ov, cacheImage: true) is { } image)
                    DrawImageRect(dc, image, 0, 0, WorldMapRegion.CanvasSize, WorldMapRegion.CanvasSize);
            }
            else
            {
                // 瓦片索引以画布中心为原点。
                var tx0 = Math.Max(0, (int)Math.Floor(left / 256));
                var tx1 = Math.Min(31, (int)Math.Floor((right - 0.01) / 256));
                var ty0 = Math.Max(0, (int)Math.Floor(top / 256));
                var ty1 = Math.Min(31, (int)Math.Floor((bottom - 0.01) / 256));
                for (var tx = tx0; tx <= tx1; tx++)
                    for (var ty = ty0; ty <= ty1; ty++)
                    {
                        var path = WorldMapPoiLoader.FindAsset("tiles", Region.Key, $"{tx - 16}_{ty - 16}.png");
                        if (path is null) continue;
                        if (LoadBitmap(path) is not { } tile) continue;
                        DrawImageRect(dc, tile, tx * 256, ty * 256, 256, 256);
                    }
            }
        }
        else
        {
            var path = WorldMapPoiLoader.FindAsset($"{Region.Key}.png");
            if (path is { } imagePath && LoadBitmap(imagePath, cacheImage: true) is { } image)
                DrawImageRect(dc, image, Region.Offset, Region.Offset, Region.ImageSize, Region.ImageSize);
        }

        // ---- 范围轨迹（跑图走过的范围覆盖，黄底） ----
        DrawSweep(dc);

        // ---- 路线 ----
        DrawRoutes(dc, w, h);

        // ---- 轨迹（主地图页与悬浮小地图共用同一份；传送/跳变处断段，各段分别画） ----
        var trackSegments = WorldMapPlayerTrack.Shared.SegmentsOf(Region.Key);
        if (trackSegments.Count > 0)
        {
            var geometry = new StreamGeometry();
            var any = false;
            using (var ctx = geometry.Open())
            {
                foreach (var track in trackSegments)
                {
                    if (track.Count < 2) continue;
                    var drawing = false;
                    var previous = track[0];
                    for (var i = 1; i < track.Count; i++)
                    {
                        var current = track[i];
                        var outside = (previous.X < left - 2 / scale && current.X < left - 2 / scale)
                            || (previous.X > right + 2 / scale && current.X > right + 2 / scale)
                            || (previous.Y < top - 2 / scale && current.Y < top - 2 / scale)
                            || (previous.Y > bottom + 2 / scale && current.Y > bottom + 2 / scale);
                        if (!outside)
                        {
                            if (!drawing) ctx.BeginFigure(new Point((previous.X - left) * scale, (previous.Y - top) * scale), false, false);
                            ctx.LineTo(new Point((current.X - left) * scale, (current.Y - top) * scale), true, false);
                            any = true;
                        }
                        drawing = !outside;
                        previous = current;
                    }
                }
            }
            if (any)
            {
                geometry.Freeze();
                dc.DrawGeometry(null, TrackPen, geometry);
            }
        }

        // 分类图钉
        var ui = _uiScale;
        var showLandmarkLabels = scale >= 0.55;
        var pinSize = PinSize * ui;
        var half = pinSize / 2;
        var cull = (half + 4) / scale;
        left -= cull;
        right += cull;
        top -= cull;
        bottom += cull;
        foreach (var poi in Pois)
        {
            if (poi.X < left || poi.X > right || poi.Y < top || poi.Y > bottom) continue;
            var p = new Point((poi.X - Center.X) * scale + w / 2, (poi.Y - Center.Y) * scale + h / 2);
            var completed = Completed.Contains(poi.Id);
            var category = WorldMapPoiLoader.CategoryOf(poi.CategoryLabel);
            var icon = completed ? "check" : category.Icon;
            var color = completed ? "#525A67" : category.Color;
            if (MapPinImage.Get(icon, color) is { } pin)
            {
                dc.DrawImage(pin, new Rect(p.X - half, p.Y - half, pinSize, pinSize));
            }
            else
            {
                dc.DrawEllipse(BrushOf(color), DotPen, p, half, half);
            }
            if (poi == Selected)
            {
                dc.DrawEllipse(null, SelectPen, p, half + 2.5, half + 2.5);
                DrawLabel(dc, poi.Name, p.X + half + 4, p.Y - 9, true);
            }
            else if (showLandmarkLabels && poi.Landmark && !completed)
            {
                DrawLabel(dc, poi.Name, p.X + half + 3, p.Y - 8, false);
            }
        }

        // ---- 追踪目标（指向目标 + 已到达冷却勾标） ----
        DrawTracking(dc, w, h);

        // ---- 跑图范围圈（以玩家为圆心，半径按区域比例尺换算） ----
        DrawRangeRing(dc, w, h);

        // ---- 玩家 ----
        if (Player is { } pos)
        {
            var p = MapToScreen(pos.X, pos.Y);
            if (Facing is { } degrees)
            {
                var ps = Math.Max(0.72, ui);
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(new Point(0, -9 * ps), true, true);
                    ctx.LineTo(new Point(6 * ps, 7 * ps), true, false);
                    ctx.LineTo(new Point(0, 3.2 * ps), true, false);
                    ctx.LineTo(new Point(-6 * ps, 7 * ps), true, false);
                }
                geometry.Transform = new RotateTransform(degrees, 0, 0);
                geometry.Freeze();
                dc.PushTransform(new TranslateTransform(p.X, p.Y));
                dc.DrawGeometry(Orange, PlayerPen, geometry);
                dc.Pop();
            }
            else
            {
                dc.DrawEllipse(Orange, PlayerPen, p, 5.5 * Math.Max(0.72, ui), 5.5 * Math.Max(0.72, ui));
            }
        }
        dc.Pop();
    }

    /// <summary>画范围轨迹：把 512×512 的已扫网格生成半透明暖黄位图（边缘提亮），线性缩放铺回 8192 画布。</summary>
    private void DrawSweep(DrawingContext dc)
    {
        if (!_showRangeRing || _sweep is null) return;
        var key = Region.Key;
        var version = _sweep.Version;
        if (_sweepBitmap is null || _sweepVersion != version || _sweepRegionKey != key)
        {
            _sweepVersion = version;
            _sweepRegionKey = key;
            _sweepBitmap = _sweep.TryGetGrid(key, out var grid) ? BuildSweepBitmap(grid) : null;
        }
        if (_sweepBitmap is { } bitmap)
            DrawImageRect(dc, bitmap, 0, 0, WorldMapRegion.CanvasSize, WorldMapRegion.CanvasSize);
    }

    private static BitmapSource BuildSweepBitmap(byte[] grid)
    {
        const int side = WorldMapSweep.Side;
        const byte fillAlpha = 118, edgeAlpha = 240, haloAlpha = 78;
        const byte fillR = 0xFF, fillG = 0xD2, fillB = 0x4A;
        const byte edgeR = 0xFF, edgeG = 0xE8, edgeB = 0x8A;
        var pixels = new byte[side * side * 4];
        for (var cy = 0; cy < side; cy++)
        {
            var row = cy * side;
            for (var cx = 0; cx < side; cx++)
            {
                var idx = row + cx;
                if (grid[idx] == 0)
                {
                    // 紧贴覆盖区的外圈加一层深色晕边，把暖黄轨迹从亮底图上托出来。
                    var near = (cx > 0 && grid[idx - 1] != 0) || (cx < side - 1 && grid[idx + 1] != 0)
                        || (cy > 0 && grid[idx - side] != 0) || (cy < side - 1 && grid[idx + side] != 0);
                    if (!near) continue;
                    var hp = idx * 4;
                    pixels[hp] = (byte)(0x24 * haloAlpha / 255);
                    pixels[hp + 1] = (byte)(0x14 * haloAlpha / 255);
                    pixels[hp + 2] = (byte)(0x0C * haloAlpha / 255);
                    pixels[hp + 3] = haloAlpha;
                    continue;
                }
                var edge = cx == 0 || cy == 0 || cx == side - 1 || cy == side - 1
                    || grid[idx - 1] == 0 || grid[idx + 1] == 0 || grid[idx - side] == 0 || grid[idx + side] == 0;
                var p = idx * 4;
                if (edge)
                {
                    pixels[p] = (byte)(edgeB * edgeAlpha / 255);
                    pixels[p + 1] = (byte)(edgeG * edgeAlpha / 255);
                    pixels[p + 2] = (byte)(edgeR * edgeAlpha / 255);
                    pixels[p + 3] = edgeAlpha;
                }
                else
                {
                    pixels[p] = (byte)(fillB * fillAlpha / 255);
                    pixels[p + 1] = (byte)(fillG * fillAlpha / 255);
                    pixels[p + 2] = (byte)(fillR * fillAlpha / 255);
                    pixels[p + 3] = fillAlpha;
                }
            }
        }
        var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Pbgra32, null, pixels, side * 4);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>画跑图范围圈：以玩家为圆心、以米为半径的虚线圆，并在圆顶标注半径。</summary>
    private void DrawRangeRing(DrawingContext dc, double w, double h)
    {
        if (!_showRangeRing || Player is not { } pos || _rangeMeters <= 0) return;
        var metersPerPixel = Region.MetersPerPixel;
        if (metersPerPixel <= 0) return;
        var radius = _rangeMeters / metersPerPixel * Scale;
        if (radius < 5 || radius > Math.Max(w, h) * 6) return;
        var center = MapToScreen(pos.X, pos.Y);
        if (center.X + radius < 0 || center.Y + radius < 0 || center.X - radius > w || center.Y - radius > h) return;
        dc.DrawEllipse(null, RangePen, center, radius, radius);
    }

    /// <summary>画追踪视觉：指向目标在视野内写名字、视野外贴边箭头；已到达的点原地留 ✓ 与倒计时。</summary>
    private void DrawTracking(DrawingContext dc, double w, double h)
    {
        var ui = _uiScale;
        var visual = Math.Max(0.7, ui);
        if (_arrivedTracks.Count > 0)
        {
            foreach (var (poi, remain) in _arrivedTracks)
            {
                var p = MapToScreen(poi.X, poi.Y);
                if (p.X < -40 || p.Y < -30 || p.X > w + 40 || p.Y > h + 30) continue;
                dc.DrawEllipse(null, TrackArrivedPen, p, 11 * visual, 11 * visual);
                DrawTag(dc, WorldMapTracks.ArriveLabel(poi, remain), p.X, p.Y - 27 * visual, TrackMutedBrush, centerX: true);
            }
        }
        if (_activeTrack is not { } track) return;
        var target = MapToScreen(track.Poi.X, track.Poi.Y);
        var text = WorldMapTracks.TrackLabel(track.Poi, track.DistanceMeters);
        if (target.X >= 0 && target.Y >= 0 && target.X <= w && target.Y <= h)
        {
            dc.DrawEllipse(null, TrackRingPen, target, 14 * visual, 14 * visual);
            DrawTag(dc, text, target.X, target.Y - 29 * visual, TrackBrush, centerX: true);
            return;
        }
        var origin = Player is { } player ? MapToScreen(player.X, player.Y) : new Point(w / 2, h / 2);
        var found = EdgeArrow(origin, target, w, h, TrackArrowMargin * visual);
        if (found is null) return;
        var (tip, unit) = found.Value;
        var length = TrackArrowLength * visual;
        var halfWidth = TrackArrowHalf * visual;
        var bx = tip.X - unit.X * length;
        var by = tip.Y - unit.Y * length;
        var px = -unit.Y * halfWidth;
        var py = unit.X * halfWidth;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(tip, true, true);
            ctx.LineTo(new Point(bx + px, by + py), true, true);
            ctx.LineTo(new Point(bx - px, by - py), true, true);
        }
        geometry.Freeze();
        dc.DrawGeometry(TrackBrush, TrackArrowOutline, geometry);
        var anchor = new Point(tip.X - unit.X * (length + 11 * visual), tip.Y - unit.Y * (length + 11 * visual));
        DrawArrowTag(dc, text, anchor, unit, TrackBrush);
    }

    private static (Point Tip, Point Unit)? EdgeArrow(Point origin, Point target, double w, double h, double margin)
    {
        if (w <= 2 * margin || h <= 2 * margin) return null;
        double left = margin, top = margin, right = w - margin, bottom = h - margin;
        double tx = target.X, ty = target.Y;
        if (tx >= left && tx <= right && ty >= top && ty <= bottom) return null;
        var ox = Math.Min(right, Math.Max(left, origin.X));
        var oy = Math.Min(bottom, Math.Max(top, origin.Y));
        var dx = tx - ox;
        var dy = ty - oy;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6) return null;
        double ux = dx / length, uy = dy / length;
        var scale = double.PositiveInfinity;
        if (ux > 0) scale = Math.Min(scale, (right - ox) / ux);
        else if (ux < 0) scale = Math.Min(scale, (left - ox) / ux);
        if (uy > 0) scale = Math.Min(scale, (bottom - oy) / uy);
        else if (uy < 0) scale = Math.Min(scale, (top - oy) / uy);
        if (double.IsInfinity(scale) || scale <= 0) return null;
        return (new Point(ox + ux * scale, oy + uy * scale), new Point(ux, uy));
    }

    private double LabelFont(double baseSize) => baseSize * Math.Max(0.72, _uiScale);

    private void DrawTag(DrawingContext dc, string text, double x, double y, Brush brush, bool centerX)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LabelFace, LabelFont(11.5), brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var left = centerX ? x - ft.Width / 2 : x;
        left = Math.Clamp(left, 4, Math.Max(4, ActualWidth - ft.Width - 4));
        var top = Math.Clamp(y, 4, Math.Max(4, ActualHeight - ft.Height - 4));
        var box = new Rect(left - 4, top - 1, ft.Width + 8, ft.Height + 2);
        dc.DrawRoundedRectangle(TrackTagBackground, null, box, 4, 4);
        dc.DrawText(ft, new Point(left, top));
    }

    private void DrawArrowTag(DrawingContext dc, string text, Point anchor, Point unit, Brush brush)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LabelFace, LabelFont(11.5), brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var left = anchor.X;
        var top = anchor.Y;
        if (unit.X > 0.3) left -= ft.Width; else if (unit.X >= -0.3) left -= ft.Width / 2;
        if (unit.Y > 0.3) top -= ft.Height; else if (unit.Y >= -0.3) top -= ft.Height / 2;
        left = Math.Clamp(left, 4, Math.Max(4, ActualWidth - ft.Width - 4));
        top = Math.Clamp(top, 4, Math.Max(4, ActualHeight - ft.Height - 4));
        var box = new Rect(left - 4, top - 1, ft.Width + 8, ft.Height + 2);
        dc.DrawRoundedRectangle(TrackTagBackground, null, box, 4, 4);
        dc.DrawText(ft, new Point(left, top));
    }

    private void DrawImageRect(DrawingContext dc, ImageSource image, double mapX, double mapY, double mapW, double mapH)
    {
        var topLeft = MapToScreen(mapX, mapY);
        var bottomRight = MapToScreen(mapX + mapW, mapY + mapH);
        var rect = new Rect(topLeft, bottomRight);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        dc.DrawImage(image, rect);
    }

    private void DrawLabel(DrawingContext dc, string text, double x, double y, bool strong)
    {
        if (string.IsNullOrEmpty(text)) return;
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            LabelFace, LabelFont(strong ? 12 : 10.5), Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var box = new Rect(x - 3, y - 2, formatted.Width + 6, formatted.Height + 4);
        dc.DrawRoundedRectangle(Frozen(Color.FromArgb(strong ? (byte)0xCC : (byte)0x99, 0x0C, 0x14, 0x16)), null, box, 3, 3);
        dc.DrawText(formatted, new Point(x, y));
    }
}
