using System.IO;

namespace AzurAssistant.Vision;

/// <summary>
/// 帧间特征模型目录：ORB 内置，其余按 ONNX 文件是否存在决定能不能用。
/// 模型统一放在 assets/ai-model/feature/ 下，对应文件名见 <see cref="FeatureModelInfo.FileName"/>。
/// </summary>
public enum FeatureModelKind
{
    Orb,
    XFeat,
    SuperPoint,
    LoFTR,
    DinoV2,
    Akaze,
}

public sealed record FeatureModelInfo(FeatureModelKind Kind, string Id, string Name, string Note, string FileName, bool Recommended);

public static class FeatureModelCatalog
{
    public static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "assets", "ai-model", "feature");

    public static IReadOnlyList<FeatureModelInfo> All { get; } = new[]
    {
        new FeatureModelInfo(FeatureModelKind.Orb, "orb", "ORB（内置）", "零依赖、最快；草地/弱纹理会丢点", string.Empty, false),
        new FeatureModelInfo(FeatureModelKind.XFeat, "xfeat", "XFeat（推荐）", "约 3 MB，CPU 40–90 ms，弱纹理比 ORB 稳", "xfeat_backbone.onnx", true),
        new FeatureModelInfo(FeatureModelKind.SuperPoint, "superpoint", "SuperPoint（6.6 MB）", "固定 640×480 输入，CPU 80–200 ms，弱纹理更稳", "superpoint_no_borders.onnx", false),
        new FeatureModelInfo(FeatureModelKind.LoFTR, "loftr", "LoFTR（122 MB）", "双目输入直接给匹配点，最稳但 CPU 0.5–2 s", "loftr.onnx", false),
        new FeatureModelInfo(FeatureModelKind.DinoV2, "dinov2", "DINOv2 特征（检索）", "约 90 MB，只做粗检索，不做精配", "dinov2.onnx", false),
        new FeatureModelInfo(FeatureModelKind.Akaze, "akaze", "AKAZE（内置，免下载）", "不需要模型文件，比 ORB 稳，纹理少的地方也更容易出点", string.Empty, true),
    };

    public static FeatureModelInfo Get(FeatureModelKind kind) => All.First(x => x.Kind == kind);

    public static FeatureModelKind Parse(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return FeatureModelKind.Orb;
        foreach (var info in All)
            if (string.Equals(info.Id, id, StringComparison.OrdinalIgnoreCase)) return info.Kind;
        return FeatureModelKind.Orb;
    }

    public static string PathFor(FeatureModelKind kind)
    {
        var info = Get(kind);
        return info.Kind is FeatureModelKind.Orb or FeatureModelKind.Akaze
            ? string.Empty
            : Path.Combine(DirectoryPath, info.FileName);
    }

    public static bool Available(FeatureModelKind kind)
    {
        if (kind is FeatureModelKind.Orb or FeatureModelKind.Akaze) return true;
        var path = PathFor(kind);
        if (!File.Exists(path)) return false;
        // XFeat / SuperPoint 的权重在同名 .data 外部数据里，缺了会加载失败
        return kind is not (FeatureModelKind.XFeat or FeatureModelKind.SuperPoint) || File.Exists(path + ".data");
    }

    public static string StatusText(FeatureModelKind kind)
    {
        if (kind is FeatureModelKind.Orb or FeatureModelKind.Akaze) return "内置，随时可用";
        var path = PathFor(kind);
        if (!File.Exists(path)) return "未安装：可点「从本地安装…」选择 .onnx 文件";
        var bytes = new FileInfo(path).Length;
        var data = path + ".data";
        if (File.Exists(data)) bytes += new FileInfo(data).Length;
        var mb = bytes / 1024.0 / 1024.0;
        return mb >= 1 ? $"已安装（{mb:F0} MB）" : $"已安装（{bytes / 1024.0:F0} KB）";
    }
}
