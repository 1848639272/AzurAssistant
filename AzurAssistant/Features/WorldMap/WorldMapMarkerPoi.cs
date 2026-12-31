using System;
using System.Text.RegularExpressions;
using AzurAssistant.Game.Navigation;

namespace AzurAssistant.Features.WorldMap;

public static class WorldMapEggMarkPoi
{
    public const string CategoryLabel = "已标记奇波蛋";
    public const string IdPrefix = "eggmark-";
    private static readonly Regex MetersPattern = new(@"(?<!\d)(\d{1,3})\s*[mM]", RegexOptions.CultureInvariant);

    public static bool IsEggMark(string? id) => id is not null && id.StartsWith(IdPrefix, StringComparison.Ordinal);

    public static WorldMapPoi ToPoi(WorldMapEggMark mark)
    {
        var category = WorldMapPoiLoader.CategoryOf(CategoryLabel);
        return new(mark.Id, mark.Name, CategoryLabel, mark.X, mark.Y, category.Color, true, category.Landmark,
            false, double.NaN, mark.Remark);
    }

    public static double? ParseMeters(string? text)
    {
        var match = MetersPattern.Match(text ?? "");
        return match.Success && int.TryParse(match.Groups[1].Value, out var meters) && meters > 0 ? meters : null;
    }

    public static (double X, double Y) At(WorldMapRegion region, MapPosition position, double bearingDegrees, double meters)
    {
        var bearing = bearingDegrees * Math.PI / 180;
        var pixels = meters / region.MetersPerPixel;
        return region.ToCanvas(position.X + pixels * Math.Cos(bearing), position.Y + pixels * Math.Sin(bearing));
    }

    public static double MinimapBearing(int centerX, int centerY, int iconX, int iconY)
    {
        var screen = Math.Atan2(iconY - centerY, iconX - centerX) * 180 / Math.PI;
        return (screen + 720) % 360;
    }
}

public static class WorldMapMarkerPoi
{
    internal const string KiboPrefix = "marker-kibo-";
    internal static bool IsKiboMark(string? id) => id?.StartsWith(KiboPrefix, StringComparison.Ordinal) == true;
    public static WorldMapPoi ToPoi(WorldMapMarker marker)
    {
        var category = WorldMapPoiLoader.CategoryOf("自定义标记");
        return new(marker.Id, marker.Name, "自定义标记", marker.X, marker.Y, category.Color, true, category.Landmark);
    }
}
