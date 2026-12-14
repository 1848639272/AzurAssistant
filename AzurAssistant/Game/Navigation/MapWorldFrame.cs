using System;
using System.IO;
using System.Text.Json;

namespace AzurAssistant.Game.Navigation;

/// <summary>
/// 一张地图的「底图像素 ↔ 世界米」换算。
///
/// 约定来自游戏地图数据（world_planes.json）：
/// <list type="bullet">
/// <item>底图像素：x 向右、y 向下，原点左上，范围 [0, Canvas)；</item>
/// <item>世界坐标：x 向东、z 向北，单位米；</item>
/// <item>不旋转时 <c>px = (x - OffsetX) * PxPerMeter + Canvas / 2</c>、<c>py = Canvas / 2 - (z - OffsetZ) * PxPerMeter</c>；</item>
/// <item><see cref="RotationDeg"/> 是底图相对世界的旋转量，绕画布中心生效（200000 夏露露村为 180°）。</item>
/// </list>
/// </summary>
public sealed class MapWorldFrame
{
    private readonly double _rotation;
    private readonly double _cos;
    private readonly double _sin;

    public MapWorldFrame(string mapId, int canvas, double pxPerMeter, double offsetX, double offsetZ, double rotationDeg,
        string? heightfieldFile = null, string? featureEdgesFile = null, string? meshFile = null,
        string? heightfieldHighFile = null, string? glbFile = null)
    {
        if (canvas <= 0) throw new ArgumentOutOfRangeException(nameof(canvas));
        if (!(pxPerMeter > 0)) throw new ArgumentOutOfRangeException(nameof(pxPerMeter));
        MapId = mapId;
        Canvas = canvas;
        PxPerMeter = pxPerMeter;
        OffsetX = offsetX;
        OffsetZ = offsetZ;
        RotationDeg = rotationDeg;
        HeightfieldFile = heightfieldFile;
        FeatureEdgesFile = featureEdgesFile;
        MeshFile = meshFile;
        HeightfieldHighFile = heightfieldHighFile;
        GlbFile = glbFile;
        _rotation = rotationDeg * Math.PI / 180;
        _cos = Math.Cos(_rotation);
        _sin = Math.Sin(_rotation);
    }

    public string MapId { get; }
    public int Canvas { get; }
    public double PxPerMeter { get; }
    public double OffsetX { get; }
    public double OffsetZ { get; }
    public double RotationDeg { get; }

    /// <summary>该地图的高度场文件名（assets/navigation/ 下）；null = 还没产出。</summary>
    public string? HeightfieldFile { get; }

    /// <summary>该地图的特征边库文件名（assets/navigation/ 下）；null = 还没产出。</summary>
    public string? FeatureEdgesFile { get; }

    /// <summary>该地图的三角网文件名（assets/navigation/ 下）；null = 没有重型全景可用。</summary>
    public string? MeshFile { get; }

    /// <summary>高精度（1 m）高度场文件名；null = 没有高精度版本，用 <see cref="HeightfieldFile"/> 兜底。</summary>
    public string? HeightfieldHighFile { get; }

    /// <summary>原始 glTF/GLB 场景（运行期直读，原精度）；null = 没有。</summary>
    public string? GlbFile { get; }

    public double Center => Canvas / 2.0;

    /// <summary>底图像素 → 世界米。</summary>
    public (double X, double Z) ToWorld(double px, double py)
    {
        // 先去掉底图旋转，得到「北朝上」的像素，再按北朝上换算世界。
        var dx = px - Center;
        var dy = py - Center;
        var u = dx * _cos + dy * _sin;
        var v = -dx * _sin + dy * _cos;
        return (u / PxPerMeter + OffsetX, OffsetZ - v / PxPerMeter);
    }

    /// <summary>世界米 → 底图像素。</summary>
    public (double Px, double Py) ToPixel(double x, double z)
    {
        var u = (x - OffsetX) * PxPerMeter;
        var v = (OffsetZ - z) * PxPerMeter;
        var px = u * _cos - v * _sin + Center;
        var py = u * _sin + v * _cos + Center;
        return (px, py);
    }

    /// <summary>按 <paramref name="mapId"/> 从 assets/navigation/world-frames.json 读取；缺项返回 null。</summary>
    public static MapWorldFrame? Load(string mapId, string? directory = null)
    {
        var path = Path.Combine(directory ?? Path.Combine(AppContext.BaseDirectory, "assets", "navigation"), "world-frames.json");
        if (!File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("Frames", out var frames)) return null;
        if (!frames.TryGetProperty(mapId, out var entry)) return null;
        var canvas = entry.TryGetProperty("Canvas", out var c) ? c.GetInt32() : 2048;
        var pxPerMeter = entry.GetProperty("PxPerMeter").GetDouble();
        var offsetX = entry.GetProperty("OffsetX").GetDouble();
        var offsetZ = entry.GetProperty("OffsetZ").GetDouble();
        var rotation = entry.TryGetProperty("RotationDeg", out var r) ? r.GetDouble() : 0;
        var heightfield = ReadFileName(entry, "Heightfield");
        var featureEdges = ReadFileName(entry, "FeatureEdges");
        var mesh = ReadFileName(entry, "Mesh");
        var heightfieldHigh = ReadFileName(entry, "HeightfieldHigh");
        var glb = ReadFileName(entry, "Glb");
        return new MapWorldFrame(mapId, canvas, pxPerMeter, offsetX, offsetZ, rotation, heightfield, featureEdges, mesh, heightfieldHigh, glb);
    }

    private static string? ReadFileName(JsonElement entry, string property)
        => entry.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
