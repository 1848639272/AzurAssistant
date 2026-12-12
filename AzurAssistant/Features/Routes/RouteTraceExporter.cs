using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.Routes;

internal static class RouteTraceExporter
{
    private const int SourceSize = 8192;
    internal const int ImageSize = 2048;
    private static readonly (string Id, string Name, string File)[] Maps =
        [("100000", "新芽山谷", "valley"), ("101000", "弗利斯城邦", "city")];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };
    private static readonly Color PlanColor = Color.FromArgb(255, 245, 170, 74);
    private static readonly Color TravelColor = Color.FromArgb(255, 44, 236, 223);
    private static readonly Color FailureColor = Color.FromArgb(255, 251, 75, 94);
    private static readonly Color KiboColor = Color.FromArgb(255, 237, 163, 255);

    internal sealed record ExportResult(string Directory, int Images, int ImageFailures);

    internal static ExportResult Save(string directory, RouteTraceRecording.Report report, IReadOnlyList<NavigationMap> coordinates,
        string? assetsDirectory = null)
    {
        var folder = Path.Combine(directory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(folder);
        var json = Path.Combine(folder, "轨迹.json");
        WriteAtomic(json, temp =>
        {
            using var stream = File.Create(temp);
            JsonSerializer.Serialize(stream, report, Json);
        });

        var failures = 0;
        var images = 0;
        var assets = assetsDirectory ?? Path.Combine(AppContext.BaseDirectory, "assets", "route-trace");
        foreach (var (id, name, file) in Maps)
        {
            var map = coordinates.FirstOrDefault(m => m.Id == id && m.Floor == 0 && m.CoordinateVersion == "map-pixel-v1");
            if (map is null || !UsesMap(report, map)) continue;
            try
            {
                if (map.Width != SourceSize || map.Height != SourceSize) throw new InvalidDataException("轨迹底图坐标范围不符。");
                var source = Path.Combine(assets, file + ".jpg");
                var output = Path.Combine(folder, name + ".png");
                WriteAtomic(output, temp => Draw(source, temp, map, report));
                images++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidDataException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
            { failures++; }
        }
        return new(folder, images, failures);
    }

    private static void WriteAtomic(string path, Action<string> write)
    {
        var temp = path + ".tmp";
        try { write(temp); File.Move(temp, path); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static PointF Project(MapPosition position)
        => new((float)(position.X * ImageSize / SourceSize), (float)(position.Y * ImageSize / SourceSize));

    private static bool OnMap(MapPosition? position, NavigationMap map) => position is not null && map.Contains(position);
    private static bool UsesMap(RouteTraceRecording.Report report, NavigationMap map)
        => report.Plans.SelectMany(p => p.Steps).Any(s => s.Map == new RouteMap(map.Id, map.Floor, map.CoordinateVersion)
                || OnMap(s.Landing, map))
            || report.Samples.Any(s => OnMap(s.Position, map))
            || report.Events.Any(e => OnMap(e.PlayerPosition, map));

    private static void Draw(string source, string output, NavigationMap map, RouteTraceRecording.Report report)
    {
        using var background = new Bitmap(source);
        if (background.Width != ImageSize || background.Height != ImageSize)
            throw new InvalidDataException("轨迹底图须为 2048 × 2048。");
        using var bitmap = new Bitmap(ImageSize, ImageSize, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.DrawImageUnscaled(background, 0, 0);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var planPen = new Pen(PlanColor, 4) { DashStyle = DashStyle.Dash, LineJoin = LineJoin.Round };
        using var travelPen = new Pen(TravelColor, 3) { LineJoin = LineJoin.Round };
        using var outline = new Pen(Color.FromArgb(215, 22, 30, 37), 7) { LineJoin = LineJoin.Round };
        using var labelFont = new Font("Microsoft YaHei UI", 19, GraphicsUnit.Pixel);
        using var headingFont = new Font("Microsoft YaHei UI", 25, FontStyle.Bold, GraphicsUnit.Pixel);
        using var page = new SolidBrush(Color.FromArgb(225, 24, 33, 43));
        using var ink = new SolidBrush(Color.White);
        using var labelFormat = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };

        foreach (var plan in report.Plans)
        {
            foreach (var segment in plan.Steps.Where(s => OnMap(s.Target, map)).GroupBy(s => s.Segment))
                DrawLine(segment.Select(s => s.Target!), planPen);
            foreach (var landing in plan.Steps.Select(s => s.Landing).Where(l => OnMap(l, map)))
                Marker(landing!, PlanColor, 5);
        }
        foreach (var segment in report.Samples.Where(s => OnMap(s.Position, map)).GroupBy(s => s.Segment))
            DrawLine(segment.Select(s => s.Position), travelPen);
        if (report.FailedPoint is { } failed)
        {
            var plan = report.Plans[failed.Route - 1];
            var step = plan.Steps[failed.Point - 1];
            var target = step.Target;
            if (target is null && step.TeleportId is { } id && step.Map.Id == map.Id
                && map.Teleports.FirstOrDefault(t => t.Id == id) is { } node)
                target = map.Position(node.X, node.Y);
            target ??= plan.Steps.Take(failed.Point).LastOrDefault(s => s.Segment == step.Segment && s.Target is not null)?.Target;
            if (OnMap(target, map)) Marker(target!, FailureColor, 9, $"失败点位 {failed.Point}");
        }

        foreach (var found in report.Events.Where(e => OnMap(e.PlayerPosition, map)))
            Marker(found.PlayerPosition!, KiboColor, 8, "发现时玩家位置");
        if (report.LastConfirmed is { } last && OnMap(last.Position, map))
            Marker(last.Position, TravelColor, 9, "最后确认位置");

        graphics.FillRectangle(page, 18, 18, 355, 105);
        graphics.DrawString(map.Name + " · 路线轨迹", headingFont, ink, 32, 26);
        graphics.DrawLine(planPen, 34, 74, 73, 74);
        graphics.DrawString("计划", labelFont, ink, 82, 62);
        graphics.DrawLine(travelPen, 157, 74, 196, 74);
        graphics.DrawString("实走", labelFont, ink, 205, 62);
        graphics.DrawString("X →   Y ↓   坐标比例 1:4", labelFont, ink, 33, 92);
        bitmap.Save(output, ImageFormat.Png);

        void DrawLine(IEnumerable<MapPosition> positions, Pen pen)
        {
            var points = positions.Select(Project).ToArray();
            if (points.Length == 1) Dot(points[0], pen.Color, 4);
            else if (points.Length > 1)
            {
                graphics.DrawLines(outline, points);
                graphics.DrawLines(pen, points);
            }
        }
        void Marker(MapPosition position, Color color, float radius, string? label = null)
        {
            var point = Project(position);
            Dot(point, color, radius);
            if (label is null) return;
            var size = graphics.MeasureString(label, labelFont, PointF.Empty, labelFormat);
            var x = Math.Clamp(point.X + 12, 0, ImageSize - size.Width - 12);
            var y = Math.Clamp(point.Y + 12, 0, ImageSize - size.Height - 8);
            graphics.FillRectangle(page, x, y, size.Width + 12, size.Height + 8);
            graphics.DrawString(label, labelFont, ink, new PointF(x + 6, y + 4), labelFormat);
        }
        void Dot(PointF point, Color color, float radius)
        {
            using var fill = new SolidBrush(color);
            var x = point.X - radius;
            var y = point.Y - radius;
            graphics.FillEllipse(page, x - 2, y - 2, radius * 2 + 4, radius * 2 + 4);
            graphics.FillEllipse(fill, x, y, radius * 2, radius * 2);
        }
    }
}
