using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.UI;

public sealed class RoutePreviewCanvas : Control
{
    private readonly RoutePreviewViewport _viewport = new();
    private RoutePreviewGeometry _geometry = new([], []);
    private NavigationMap? _map;
    private BitmapSource? _background;
    private int? _selection;
    private Point _dragStart, _last;
    private bool _dragging, _moved, _fitOnSize = true, _fitToRoute;
    internal event Action<int>? PointSelected;
    internal bool HasBackground => _background is not null;
    internal int? SelectedIndex => _selection;
    internal RoutePreviewViewport Viewport => _viewport;

    public RoutePreviewCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        SetResourceReference(BackgroundProperty, "TileBackground");
        SetResourceReference(ForegroundProperty, "Ink");
        SizeChanged += (_, _) =>
        {
            if (_fitOnSize) { if (_fitToRoute) Fit(); else FitMap(); }
            else InvalidateVisual();
        };
    }

    internal void SetRoute(RoutePreviewGeometry geometry, NavigationMap? map, bool fit)
    {
        var changed = _map != map;
        _geometry = geometry;
        _map = map;
        if (changed) _background = LoadBackground(map);
        if (fit || changed) FitMap();
        else InvalidateVisual();
    }

    internal void Select(int? index, bool focus)
    {
        _selection = index;
        if (focus && VisibleVertices().FirstOrDefault(v => v.Index == index) is { } vertex)
        {
            _viewport.Zoom(ActualWidth / 2, ActualHeight / 2, Math.Max(1, .24 / _viewport.Scale));
            _viewport.Center(vertex.X, vertex.Y, ActualWidth, ActualHeight);
            _fitOnSize = false;
        }
        InvalidateVisual();
    }

    internal void FitMap()
    {
        if (_map is not null) _viewport.Fit(0, 0, _map.Width, _map.Height, ActualWidth, ActualHeight);
        _fitToRoute = false;
        _fitOnSize = true;
        InvalidateVisual();
    }

    internal void Fit()
    {
        _fitToRoute = true;
        var points = VisibleVertices().ToArray();
        if (_map is not null)
        {
            _viewport.Fit(points.Length == 0 ? 0 : points.Min(v => v.X), points.Length == 0 ? 0 : points.Min(v => v.Y),
                points.Length == 0 ? _map.Width : points.Max(v => v.X), points.Length == 0 ? _map.Height : points.Max(v => v.Y),
                ActualWidth, ActualHeight);
        }
        _fitOnSize = true;
        InvalidateVisual();
    }

    private IEnumerable<RoutePreviewVertex> VisibleVertices() => _geometry.Vertices.Where(v => OnMap(v.Map));
    private bool OnMap(RouteMap map) => _map is { } current &&
        (map.Id, map.Floor, map.CoordinateVersion) == (current.Id, current.Floor, current.CoordinateVersion);

    private static BitmapSource? LoadBackground(NavigationMap? map)
    {
        if (map is null || RoutePreviewGeometry.BackgroundName(map) is not { } name) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(Path.Combine(AppContext.BaseDirectory, "assets", "route-trace", name + ".jpg"));
            image.EndInit();
            if (image.PixelWidth != 2048 || image.PixelHeight != 2048) return null;
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Background ?? Brushes.Transparent, null, new Rect(RenderSize));
        if (_map is null)
        {
            DrawText(drawing, "选择路线或记录点位后显示预览", new Point(16, 16), 12);
            return;
        }
        var origin = Project(0, 0);
        var rectangle = new Rect(origin, new Size(_map.Width * _viewport.Scale, _map.Height * _viewport.Scale));
        if (_background is not null) drawing.DrawImage(_background, rectangle);
        else
        {
            var grid = new Pen(new SolidColorBrush(Color.FromArgb(55, 128, 144, 160)), 1);
            for (var n = 0; n <= 8; n++)
            {
                var x = _map.Width * n / 8d;
                var y = _map.Height * n / 8d;
                drawing.DrawLine(grid, Project(x, 0), Project(x, _map.Height));
                drawing.DrawLine(grid, Project(0, y), Project(_map.Width, y));
            }
        }
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(245, 170, 74)), 2.5);
        foreach (var stroke in _geometry.Strokes.Where(s => s.Count > 1 && OnMap(s[0].Map)))
            for (var index = 1; index < stroke.Count; index++)
            {
                var start = Project(stroke[index - 1].X, stroke[index - 1].Y);
                var end = Project(stroke[index].X, stroke[index].Y);
                drawing.DrawLine(pen, start, end);
                var direction = end - start;
                if (direction.Length < 32) continue;
                direction.Normalize();
                DrawArrow(drawing, start + (end - start) * .6, direction, pen);
            }
        foreach (var vertex in VisibleVertices())
        {
            var point = Project(vertex.X, vertex.Y);
            var selected = vertex.Index == _selection;
            if (point.X < -20 || point.Y < -20 || point.X > ActualWidth + 20 || point.Y > ActualHeight + 20) continue;
            if (selected) drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb(100, 64, 220, 210)), null, point, 13, 13);
            drawing.DrawEllipse(selected ? Brushes.Turquoise : vertex.IsLanding ? Brushes.DeepSkyBlue : Brushes.Orange,
                new Pen(Brushes.Black, 1), point, selected ? 6 : 4, selected ? 6 : 4);
            if (selected && vertex.Facing is { } facing && double.IsFinite(facing))
            {
                var radians = facing * Math.PI / 180;
                var direction = new Vector(Math.Sin(radians), -Math.Cos(radians));
                DrawArrow(drawing, point + direction * 22, direction, new Pen(Brushes.Turquoise, 2.5));
            }
            if (selected || _viewport.Scale >= .12 || _geometry.Vertices.Count < 35)
                DrawText(drawing, (vertex.Index + 1).ToString(CultureInfo.InvariantCulture), new Point(point.X + 7, point.Y - 16), 11);
        }
    }

    private static void DrawArrow(DrawingContext drawing, Point tip, Vector direction, Pen pen)
    {
        var normal = new Vector(-direction.Y, direction.X);
        drawing.DrawLine(pen, tip, tip - direction * 8 + normal * 4);
        drawing.DrawLine(pen, tip, tip - direction * 8 - normal * 4);
    }

    private void DrawText(DrawingContext drawing, string text, Point point, double size) => drawing.DrawText(
        new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyle,
            FontWeight, FontStretch), size, Foreground ?? Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip), point);
    private Point Project(double x, double y)
    { var p = _viewport.Project(x, y); return new(p.X, p.Y); }

    internal int? HitTestPoint(Point screen)
    {
        RoutePreviewVertex? best = null;
        var distance = 13d * 13;
        foreach (var vertex in VisibleVertices())
        {
            var point = Project(vertex.X, vertex.Y);
            var candidate = RoutePreviewGeometry.DistanceSquared(screen.X, screen.Y, point.X, point.Y);
            if (candidate >= distance) continue;
            best = vertex;
            distance = candidate;
        }
        return best?.Index;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var position = e.GetPosition(this);
        _viewport.Zoom(position.X, position.Y, e.Delta > 0 ? 1.22 : 1 / 1.22);
        _fitOnSize = false;
        InvalidateVisual();
        e.Handled = true;
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        Focus();
        if (e.ClickCount == 2) { _dragging = false; ReleaseMouseCapture(); Fit(); }
        else
        {
            _dragStart = _last = e.GetPosition(this);
            _dragging = CaptureMouse();
            _moved = false;
        }
        e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_dragging) return;
        var next = e.GetPosition(this);
        if (!_moved && (next - _dragStart).Length >= 3) _moved = true;
        if (_moved)
        {
            _viewport.Pan(next.X - _last.X, next.Y - _last.Y);
            _fitOnSize = false;
            InvalidateVisual();
        }
        _last = next;
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        if (!_moved && HitTestPoint(e.GetPosition(this)) is { } index) PointSelected?.Invoke(index);
        e.Handled = true;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    { _dragging = false; base.OnLostMouseCapture(e); }
}
