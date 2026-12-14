namespace AzurAssistant.Vision;

/// <summary>
/// 渲染器只需要「按圆心取附近三角形」这一种视图，azm（离线烘焙）和 GLB（运行时原精度）都实现它。
/// </summary>
public interface IVisionMesh
{
    int MeshCount { get; }

    /// <summary>每 mesh 4 个 RGBA float（azm 是烘焙底色，GLB 是材质底色）。</summary>
    float[]? MeshColors { get; }

    /// <summary>每 mesh 的材质号（azm 用、GLB 用材质索引；没有就 null）。</summary>
    int[]? MeshMaterials { get; }

    /// <summary>每 mesh 的贴图号（GLB 无贴图为 null）。</summary>
    int[]? MeshTextures { get; }

    /// <summary>贴图名（GLB 为空数组）。</summary>
    string[] TextureNames { get; }

    /// <summary>每三角 6 个 float 的 UV（azm 为烘焙底图，GLB 无贴图为 null）。</summary>
    float[]? TriangleUvs { get; }

    double? SampleHeight(double x, double z);

    void ForEachTriangleNear(double cx, double cz, double radius, MeshScene.MeshTriangleSink sink);
}
