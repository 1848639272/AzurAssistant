namespace AzurAssistant.Game.Navigation.Terrain;

/// <summary>Navigation uses local map pixels. Terrain and obstacles use a shared 8192-pixel canvas.</summary>
public sealed record FlightRegion(string MapId, int Offset, int ImageSize, double MetersPerPixel)
{
    public const int CanvasSize = 8192;

    // Map scales follow APbetterMap's METERS_PER_PIXEL. Only the village uses a centered inset.
    public static readonly IReadOnlyList<FlightRegion> All =
    [
        new("100000", 0, CanvasSize, 2100.0 / CanvasSize),
        new("101000", 0, CanvasSize, 2500.0 / CanvasSize),
        new("200000", 3072, 2048, 350.0 / 2048),
    ];

    public static FlightRegion? ByMapId(string? mapId) => All.FirstOrDefault(r => r.MapId == mapId);
    public (double X, double Y) ToCanvas(double x, double y) => (x + Offset, y + Offset);
    public (double X, double Y) FromCanvas(double x, double y) => (x - Offset, y - Offset);
}
