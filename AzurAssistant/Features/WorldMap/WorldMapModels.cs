using System.Collections.Generic;
using System.Linq;

namespace AzurAssistant.Features.WorldMap;

public sealed record WorldMapRegion(string Key, string MapId, string Name, bool Tiles, int Offset, int ImageSize)
{
    public static readonly IReadOnlyList<WorldMapRegion> All =
    [
        new("xysg", "100000", "新芽山谷", Tiles: true, Offset: 0, ImageSize: 8192),
        new("fls", "101000", "弗利斯城邦", Tiles: true, Offset: 0, ImageSize: 8192),
        new("xll", "200000", "夏露露村", Tiles: false, Offset: 3072, ImageSize: 2048),
    ];
    public const int CanvasSize = 8192;
    public const int TileSize = 256;
    public static WorldMapRegion? ByMapId(string? mapId) => All.FirstOrDefault(r => r.MapId == mapId);
    public static WorldMapRegion? ByKey(string key) => All.FirstOrDefault(r => r.Key == key);

    public (double X, double Y) ToCanvas(double x, double y) => (x + Offset, y + Offset);
    public (double X, double Y) FromCanvas(double x, double y) => (x - Offset, y - Offset);

    public double MetersPerPixel => Key switch
    {
        "xysg" => 2100.0 / CanvasSize,
        "fls" => 2500.0 / CanvasSize,
        "xll" => 350.0 / ImageSize,
        _ => 0.25,
    };
}
public sealed record WorldMapCategory(string Label, string Icon, string Color, bool DefaultVisible, bool Landmark);

public sealed record WorldMapGroup(string Name, string Color, string Icons, string Labels);

public sealed record WorldMapPoi(string Id, string Name, string CategoryLabel, double X, double Y,
    string Color, bool DefaultVisible, bool Landmark, bool Story = false, double Height = double.NaN, string? Remark = null);

public sealed record WorldMapMarker(string Id, string Name, double X, double Y);

public sealed record WorldMapEggMark(string Id, string Name, double X, double Y, string? At = null, string? Remark = null);
