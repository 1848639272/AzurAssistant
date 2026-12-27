using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.UI;

/// <summary>按类别缓存图钉，无本地图标时使用几何符号。</summary>
internal static class MapPinImage
{
    private static readonly Dictionary<(string Icon, string Color), BitmapSource?> Pins = [];
    private static readonly Dictionary<string, BitmapSource?> Glyphs = [];
    private static readonly Dictionary<string, SolidColorBrush> Brushes = [];

    public static BitmapSource? Get(string icon, string color)
    {
        var key = (icon, color);
        if (Pins.TryGetValue(key, out var cached)) return cached;
        BitmapSource? result = null;
        try
        {
            const int size = 84; // 42 * 2
            var center = new Point(size / 2.0, size / 2.0);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var outline = new Pen(System.Windows.Media.Brushes.White, 6);
                outline.Freeze();
                dc.DrawEllipse(BrushOf(color), outline, center, 39, 39);
                if (LoadGlyph(icon) is { } glyph && glyph.PixelWidth > 0 && glyph.PixelHeight > 0)
                {
                    var scale = Math.Min(44.0 / glyph.PixelWidth, 44.0 / glyph.PixelHeight);
                    var w = glyph.PixelWidth * scale;
                    var h = glyph.PixelHeight * scale;
                    dc.DrawImage(glyph, new Rect(center.X - w / 2, center.Y - h / 2, w, h));
                }
                else if (icon == "check")
                {
                    dc.DrawLine(outline, new Point(22, 42), new Point(36, 56));
                    dc.DrawLine(outline, new Point(36, 56), new Point(62, 28));
                }

                else
                {
                    var pen = new Pen(System.Windows.Media.Brushes.White, 6); pen.Freeze();
                    dc.DrawLine(pen, new Point(center.X - 13, center.Y), new Point(center.X + 13, center.Y));
                    dc.DrawLine(pen, new Point(center.X, center.Y - 13), new Point(center.X, center.Y + 13));
                }
            }
            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            result = bitmap;
        }
        catch { result = null; }
        Pins[key] = result;
        return result;
    }

    private static SolidColorBrush BrushOf(string hex)
    {
        if (Brushes.TryGetValue(hex, out var brush)) return brush;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            brush = new SolidColorBrush(color);
        }
        catch { brush = new SolidColorBrush(Color.FromRgb(0x58, 0x65, 0x77)); }
        brush.Freeze();
        return Brushes[hex] = brush;
    }

    private static BitmapSource? LoadGlyph(string icon)
    {
        if (Glyphs.TryGetValue(icon, out var cached)) return cached;
        BitmapSource? image = null;
        try
        {
            if (WorldMapPoiLoader.IconPath(icon) is { } path && File.Exists(path))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                image = bmp;
            }
        }
        catch { image = null; }
        Glyphs[icon] = image;
        return image;
    }
}
