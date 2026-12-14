using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Media3D;
using HelixToolkit.SharpDX.Core;
using HelixToolkit.Wpf.SharpDX;
using SharpDX;
using Color4 = SharpDX.Color4;
using Vector2 = SharpDX.Vector2;
using System.IO;
using System.Linq;
using System.Numerics;
using AzurAssistant.Game.Navigation;
using PerspectiveCamera = HelixToolkit.Wpf.SharpDX.PerspectiveCamera;
using OrthographicCamera = HelixToolkit.Wpf.SharpDX.OrthographicCamera;
using MeshGeometry3D = HelixToolkit.SharpDX.Core.MeshGeometry3D;
using Vector3 = SharpDX.Vector3;

namespace AzurAssistant.Vision;

/// <summary>
/// 浮窗的 HelixToolkit 渲染后端：把 <see cref="MeshScene"/> 按「相机半径 + 分格预算」挑出来的三角形
/// 建成 <see cref="MeshGeometry3D"/>，交给同一个 <see cref="Viewport3DX"/> 实时画。
/// <para>
/// 和旧的 <see cref="Map3DRenderer"/> 保持同一套取舍：半径默认 300m、全局上限 120 万三角、8m 格子分预算、
/// 相机位移超过半径 1/4 才重建几何（重建 = 重新挑三角形 + 重传顶点缓冲，白做很贵）。
/// 区别有两点：① 不再把帧回读成像素，画面由 WPF 的同进程窗口直接合成，位姿箭头也变成 3D 节点；
/// ② AZMS v2 带 GLB 材质底色，这里按来源 mesh 分成若干组（各组一个 PBR 材质），
/// 还原游戏里草地/岩石/沙地/水面的配色，而不是一片惨白。
/// </para>
/// </summary>
public sealed class Map3DHelixScene : IDisposable
{
    // 覆盖优先：用户反馈「地图没显示全」，默认圆盘从 300m 拉到 550m、三角预算随之抬到 220 万
    private const double DefaultRadius = 550.0;
    private const int DefaultMaxTriangles = 2_200_000;
    private const double DefaultMinArea = 0.0;
    private const float Brightness = 0.95f;   // 整体压一点，避免 PBR 无环境光时发灰

    /// <summary>一个材质色对应的几何组（同色的 mesh 合进一个 draw call）。</summary>
    private sealed class ColorGroup
    {
        public uint Key;
        public int TexIndex = -1;          // -1 = 用调色板底色，>=0 = 贴贴图表里的第 N 张
        public Color4 Albedo;
        public MeshGeometryModel3D Model = null!;
        public Vector3Collection Positions = null!;
        public Vector3Collection Normals = null!;
        public Vector2Collection? Uvs;
        public IntCollection Indices = null!;
        public bool Used;
    }

    private readonly Viewport3DX _viewport;
    private readonly PerspectiveCamera _camera;
    private readonly DirectionalLight3D _sun;
    private readonly ShadowMap3D? _shadowMap;
    private readonly List<ColorGroup> _groups = new();
    private readonly bool _shadowEnabled;
    private MapWorldFrame? _frame;
    private TextureModel? _mapTexture;
    private const int MapTexIndex = -2;   // -2 = 用世界坐标投影底图（地形），-1 = 调色板

    private IVisionMesh? _mesh;
    private bool[]? _hiddenMesh;
    private double _vbCenterX = double.NaN;
    private double _vbCenterZ = double.NaN;
    private double _vbRadius;

    // 当前地图的裁切预算（SetMapId 按 mapId 换；环境变量仍优先，见 EnsureGeometry）
    private string? _mapId;
    private double _budgetRadius = DefaultRadius;
    private int _budgetMaxTriangles = DefaultMaxTriangles;
    private bool _isGlb;

    // 底图贴图能不能用来投影：按"贴图像素宽 == 画布宽"判断，结果按文件路径缓存
    private string? _mapProbePath;
    private int _mapProbeWidth = -1;

    /// <summary>本帧实际送进 GPU 的三角形数量（= 缓冲区里的三角形，不是候选数）。</summary>
    public int LastTriangleCount { get; private set; }

    /// <summary>上次重建几何花的毫秒（不含 GPU 绘制时间）。</summary>
    public double LastBuildMs { get; private set; }

    /// <summary>窗口里挂这个控件。</summary>
    public Viewport3DX Viewport => _viewport;

    public Map3DHelixScene()
    {
        var effects = new DefaultEffectsManager();
        var shadow = Environment.GetEnvironmentVariable("AZUR_MAP3D_SHADOW") is not null;
        _shadowEnabled = shadow;

        _viewport = new Viewport3DX
        {
            EffectsManager = effects,
            ShowViewCube = false,
            ShowCameraInfo = false,
            ShowFrameRate = false,
            ShowCoordinateSystem = false,
            IsShadowMappingEnabled = shadow,
            // 显示时按物理像素渲染：1.5x DPI 下如果不缩放，D3DImage 会被拉大，画面发糊 = 用户说的「粗糙」
            EnableDpiScale = true,
            // MSAA：地形边缘锯齿很显眼，4x 在 60fps 的余量里几乎免费
            MSAA = MSAALevel.Four,
            BackgroundColor = System.Windows.Media.Color.FromRgb(16, 21, 28),
        };

        // 后处理：SSAO 让沟壑/树根有接触阴影，FXAA 兜底细边锯齿；都能用 AZUR_MAP3D_QUALITY=0 关掉
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_QUALITY") != "0")
        {
            try
            {
                _viewport.EnableSSAO = true;
                _viewport.SSAOIntensity = 1.2;
                _viewport.SSAOQuality = SSAOQuality.High;
                _viewport.SSAOSamplingRadius = 0.6;
                _viewport.FXAALevel = FXAALevel.High;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[map3d] 后处理不可用：{ex.Message}");
            }
        }

        _camera = new PerspectiveCamera
        {
            FieldOfView = 60,
            NearPlaneDistance = 2,
            FarPlaneDistance = 15000,
            Position = new Point3D(0, 100, -100),
            LookDirection = new Vector3D(0, -20, 1),
            UpDirection = new Vector3D(0, 1, 0),
        };
        _viewport.Camera = _camera;

                // 角色点位（小红球）：几何用 SharpDX 侧 MeshBuilder 生成，Emissive 让它在阴影里也看得见
        var markerBuilder = new HelixToolkit.SharpDX.Core.MeshBuilder();
        markerBuilder.AddSphere(Vector3.Zero, 1.6, 8, 6);
        _markerTransform = new TranslateTransform3D();
        _markerModel = new MeshGeometryModel3D
        {
            Geometry = markerBuilder.ToMeshGeometry3D(),
            Material = new PhongMaterial
            {
                DiffuseColor = new Color4(0.95f, 0.10f, 0.10f, 1f),
                EmissiveColor = new Color4(0.75f, 0.05f, 0.05f, 1f),
            },
            CullMode = SharpDX.Direct3D11.CullMode.None,
            EnableViewFrustumCheck = false,
            Transform = _markerTransform,
        };
        _viewport.Items.Add(_markerModel);

_viewport.Items.Add(new AmbientLight3D
        {
            // 环境光别给太高：PBR 的 albedo 已经是线性色，ambient + sun 超过 1 会整片压成白灰
            Color = System.Windows.Media.Color.FromRgb((byte)52, (byte)56, (byte)64),
        });

        _sun = new DirectionalLight3D
        {
            Direction = new Vector3D(-0.45, -0.85, 0.3),
            Color = System.Windows.Media.Color.FromRgb((byte)255, (byte)252, (byte)240),
        };
        _viewport.Items.Add(_sun);

        if (shadow)
        {
            var d = 1600.0;
            var sunDir = new Vector3D(-0.45, -0.85, 0.3);
            var lightCam = new OrthographicCamera
            {
                Position = new Point3D(-sunDir.X * d, -sunDir.Y * d, -sunDir.Z * d),
                LookDirection = sunDir,
                UpDirection = new Vector3D(0, 1, 0),
                NearPlaneDistance = 0.1,
                FarPlaneDistance = d * 3,
                Width = 2400,
            };
            _shadowMap = new ShadowMap3D
            {
                Resolution = new System.Windows.Size(1024, 1024),
                LightCamera = lightCam,
                Intensity = 0.6,
            };
            _viewport.Items.Add(_shadowMap);
        }
    }

    /// <summary>
    /// 换图：丢掉旧网格，下一帧按新图重建。
    /// <para>
    /// AZMS v3 带了每个 mesh 的 GLB 材质下标，<c>AZUR_MAP3D_HIDE_MATS</c> 可以按材质跳过（逗号分隔，
    /// 默认空 = 全画）。村庄 GLB 的材质分布：0 地面(平,130k tri)、1 树、2 灰(岩石/建筑)、3 沙、
    /// **4 蓝灰(地形起伏,1.04M tri)**、5 紫。曾误以为 4 是导航网格，隐藏后整片山都没了——实测 4 是山，
    /// 真正显得"糊"的是光照过曝，不是几何。
    /// </para>
    /// </summary>
    public void SetMesh(IVisionMesh? mesh)
    {
        _mesh = mesh;
        _hiddenMesh = null;
        if (mesh?.MeshMaterials is { } mats)
        {
            var hide = Environment.GetEnvironmentVariable("AZUR_MAP3D_HIDE_MATS") ?? string.Empty;
            if (hide.Length > 0)
            {
                var set = new HashSet<int>();
                foreach (var part in hide.Split(','))
                    if (int.TryParse(part.Trim(), out var id)) set.Add(id);
                _hiddenMesh = new bool[mats.Length];
                for (var i = 0; i < mats.Length; i++) _hiddenMesh[i] = set.Contains(mats[i]);
            }
        }
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null && mesh is not null)
        {
            var mt = mesh.MeshTextures;
            var nz = 0;
            if (mt is not null) foreach (var v in mt) if (v >= 0) nz++;
            Console.WriteLine($"# mesh id={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mesh)} texNames={mesh.TextureNames.Length} meshTextures={(mt?.Length ?? -1)} textured={nz}");
        }
        var wasGlb = _isGlb;
        _isGlb = mesh is GlbMeshScene;
        if (wasGlb != _isGlb)
        {
            (_budgetRadius, _budgetMaxTriangles) = BudgetFor(_mapId, _isGlb);
        }
        _vbCenterX = double.NaN;
        _vbCenterZ = double.NaN;
        _anchorX = double.NaN;
        _anchorZ = double.NaN;
        _vbRadius = 0;
        LastTriangleCount = 0;
        foreach (var g in _groups) g.Model.Geometry = null;
    }

    /// <summary>
    /// 告诉场景当前是哪张图：裁切半径/三角预算按图换（<see cref="BudgetFor"/>）。
    /// <para>
    /// 村子的 300m / 120 万三角套到城邦（1km 见方、1211 万展开三角）上，只能看到中心一小块，
    /// 四周被圆盘边缘切开，像一座浮空岛——所以城市要更大的半径和预算。
    /// 环境变量 <c>AZUR_MAP3D_RADIUS</c> / <c>AZUR_MAP3D_MAXTRI</c> 仍然优先，方便临时试参数。
    /// </para>
    /// </summary>
    public void SetMapId(string? mapId)
    {
        if (string.Equals(mapId, _mapId, StringComparison.Ordinal)) return;
        _mapId = mapId;
        (_budgetRadius, _budgetMaxTriangles) = BudgetFor(mapId);
        _vbRadius = 0;   // 预算变了，下一帧必须重建
    }

    /// <summary>各图的默认裁切预算（半径米、三角上限）；未登记的地图沿用村子那套。</summary>
    public static (double Radius, int MaxTriangles) BudgetFor(string? mapId, bool isGlb = false) => isGlb ? (3000.0, 5_000_000) : mapId switch
    {
        // 弗利斯城邦：包围盒 1055m × 1093m（x[-333,722] z[-114,979]），中心 (194,432)，是村庄的 9 倍。
        // 村子那套 300m/120 万套上来只能截出中心一块"浮空岛"；650m/240 万实测发射 90–130 万三角、
        // 建几何 0.4–0.6s、窗口显示刷新 ~55–62fps，是画质和移动卡顿的折中。
        "101000" => (650.0, 2_400_000),
        _ => (DefaultRadius, DefaultMaxTriangles),
    };

    /// <summary>该点地面高度（米）；没有三角网或该点没数据时返回 null。演示位姿抬相机用。</summary>
    public double? SampleGround(double x, double z) => _mesh?.SampleHeight(x, z);

    /// <summary>按位姿/相机更新一帧：相机朝向、位姿箭头，必要时重建地形几何。</summary>
    public void Update(Map3DRenderer.Camera cam, double poseX, double poseY, double poseZ, double yawDeg, double ground)
    {
        // 相机：和旧渲染器同一套约定（yaw 自正北顺时针，pitch 为俯角、正值向下）
        var yaw = cam.YawDeg * Math.PI / 180.0;
        var pitch = cam.PitchDeg * Math.PI / 180.0;
        var dir = new Vector3D(Math.Sin(yaw) * Math.Cos(pitch), -Math.Sin(pitch), Math.Cos(yaw) * Math.Cos(pitch));
        _camera.Position = new Point3D(cam.X, cam.Y, cam.Z);
        _camera.LookDirection = dir;
        _camera.UpDirection = new Vector3D(0, 1, 0);
        _camera.FieldOfView = cam.FovDeg;

        // 裁切圆心用「角色位置」而不是相机位置：相机可以拉远（城市默认 420m），
        // 拉远时圆心会跟着退到城市外，视野中间反而没有几何。
        EnsureGeometry(poseX, poseZ);

        if (_markerTransform is not null)
        {
            var markerY = Math.Max(poseY, ground + 1.0) + 1.6;
            _markerTransform.OffsetX = poseX;
            _markerTransform.OffsetY = markerY;
            _markerTransform.OffsetZ = poseZ;
        }
    }

    /// <summary>抓一帧成 PNG（给自检/日志用；浮窗本身不需要回读）。</summary>
    public void RenderToFile(string path, int width, int height)
    {
        var bmp = _viewport.RenderBitmap(width, height);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = System.IO.File.Create(path);
        encoder.Save(fs);
    }

    /// <summary>告诉渲染器当前地图的世界坐标框架，用于把 2D 底图投影到地形上（无贴图的草地/山地组）。</summary>
    public void SetWorldFrame(MapWorldFrame? frame)
    {
        _frame = frame;
        _mapTexture = null;
        foreach (var g in _groups.Where(x => x.TexIndex == MapTexIndex))
        {
            // 换了底图就重建组材质；组本身在下一次 Update 会重新填充
            _viewport.Items.Remove(g.Model);
        }
        _groups.RemoveAll(x => x.TexIndex == MapTexIndex);
    }

    // 世界锚点：几何按「固定锚点」裁切，角色在锚点附近走动时地形不动，只有相机在动。
    // 只有角色快走出已加载的圆盘（>0.7R）才把锚点挪过去重建一次，看起来才像「地图固定、视角在动」。
    private double _anchorX = double.NaN;
    private double _anchorZ = double.NaN;

    // 角色点位：一颗 1.6m 的小红球，位置每帧跟随位姿（用户要求：点要小）
    private MeshGeometryModel3D? _markerModel;
    private TranslateTransform3D? _markerTransform;

    private void EnsureGeometry(double poseX, double poseZ)
    {
        if (_mesh is null) { LastTriangleCount = 0; return; }

        var radius = double.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_RADIUS"), out var rr) ? rr : _budgetRadius;
        var movedFromAnchor = double.IsNaN(_anchorX)
            ? double.PositiveInfinity
            : Math.Sqrt((poseX - _anchorX) * (poseX - _anchorX) + (poseZ - _anchorZ) * (poseZ - _anchorZ));
        if (!double.IsNaN(_anchorX) && _vbRadius == radius && movedFromAnchor < radius * 0.7) return;
        _anchorX = poseX;
        _anchorZ = poseZ;
        var camX = _anchorX;
        var camZ = _anchorZ;

        var started = Stopwatch.GetTimestamp();
        var maxTriangles = int.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_MAXTRI"), out var mt) ? mt : _budgetMaxTriangles;
        var minArea = double.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_MINA"), out var ma) ? ma : DefaultMinArea;
        var cellsInRadius = Math.Max(1, (int)(Math.PI * radius * radius / 64.0));
        var perCell = Math.Max(64, (int)(maxTriangles * 1.6 / cellsInRadius));
        // GLB 直读：发射顺序已按到玩家的距离排序，用全局预算即可；分格预算会把密集地形拒掉大半（实测只收 1,929 个）
        var isGlb = _mesh is GlbMeshScene;

        foreach (var g in _groups)
        {
            g.Positions.Clear();
            g.Normals.Clear();
            g.Uvs?.Clear();
            g.Indices.Clear();
            g.Used = false;
        }

        var cellUsed = new Dictionary<long, int>();
        var triCount = 0;
        // 默认"白板"：只上调色板颜色，贴图/底图都关掉（AZUR_MAP3D_TEXTURES=1 / AZUR_MAP3D_MAP=1 才开）
        var texturesOn = Flag("AZUR_MAP3D_TEXTURES");
        var mapOn = Flag("AZUR_MAP3D_MAP");
        // 底图投影要求"贴图像素宽 == 画布宽"，否则世界坐标投上去是错的（城市画布 8192、贴图只有 2048）
        var mapTexUsable = mapOn && MapTextureMatchesCanvas();
        var meshColors = _mesh.MeshColors;
        var meshMaterials = _mesh.MeshMaterials;
        var meshTextures = _mesh.MeshTextures;
        var triUvs = _mesh.TriangleUvs;
        var triSeq = 0;
        _mesh.ForEachTriangleNear(camX, camZ, radius, (cix, ciz, meshId, ax, ay, az, bx, by, bz, gx, gy, gz, nx, ny, nz) =>
        {
            var triIndex = triSeq++;
            if (triCount >= maxTriangles) return;
            if (_hiddenMesh is not null && (uint)meshId < (uint)_hiddenMesh.Length && _hiddenMesh[meshId]) return;
            var cellKey = ((long)ciz << 32) | (uint)cix;
            cellUsed.TryGetValue(cellKey, out var used);
            if (!isGlb && used >= perCell) return;   // 分格预算：只防单格吃满全局上限，避免斜切空带
            cellUsed[cellKey] = used + 1;
            if (minArea > 0)
            {
                var ux = bx - ax; var uy = by - ay; var uz = bz - az;
                var vx = gx - ax; var vy = gy - ay; var vz = gz - az;
                var cxx = uy * vz - uz * vy; var cyy = uz * vx - ux * vz; var czz = ux * vy - uy * vx;
                if (0.5 * Math.Sqrt(cxx * cxx + cyy * cyy + czz * czz) < minArea) return;
            }

            var meshMaterial = meshMaterials is not null && (uint)meshId < (uint)meshMaterials.Length
                ? meshMaterials[meshId]
                : -1;
            var texIndex = meshTextures is not null && (uint)meshId < (uint)meshTextures.Length
                ? meshTextures[meshId]
                : -1;
            if (texIndex >= 0 && _mesh.TextureNames.Length == 0) texIndex = -1;
            if (!texturesOn) texIndex = -1;
            // 地形(0)和山地(4)用世界坐标投影的 2D 底图：bake 虽然把底图名写进了 texIndex，
            // 但 bake 的 UV 是按全局 [-512,512] 归一化的，和 world-frames.json 的
            // Canvas/PxPerMeter/Offset/Rotation 对不上（村庄底图只覆盖 ~350m 且转了 180°），
            // 贴在几何上只会采到图中间一小块。这里统一改走 MapTexIndex：逐三角形用世界 x/z
            // 反查底图像素，既对齐又不用重新烘焙。
            var mapTex = mapTexUsable && (meshMaterial == 0 || meshMaterial == 4)
                         && (texIndex < 0 || IsMapTexture(texIndex));
            // 有世界坐标系、底图却对不上画布（城市：画布 8192、贴图 2048）：此时 bake 写进 texIndex 的
            // 底图 UV 是按全局 [-512,512] 归一化的，贴上去只能采到图中间一小块（整片地变成绿/黑斑）。
            // 地面/山体干脆不贴图，退回调色板纯色。
            var texMismatch = _frame is not null && !mapTexUsable
                              && (meshMaterial == 0 || meshMaterial == 4) && texIndex >= 0;
            var n = new Vector3((float)nx, (float)ny, (float)nz);
            // 地形/山地网格的三角形绕序是反的（bake 出来的几何法线朝下，实测平地平均法线≈(0,-1,0)），
            // Phong 的 N·L 恒为 0，于是整片地形只剩环境光、底图永远看不见。这些组按"朝上的那一面"取向。
            if (mapTex && n.Y < 0f) n = -n;
            // 城市这种底图不可用（画布 8192 vs 贴图 2048）的图，地形/山地(0/4)退回调色板 PBR：
            // PBR 没有 Phong 的环境光兜底，绕序反的三角形 N·L=0 会直接画成黑块（看起来像地形缺块）。
            // 同样按"朝上的那一面"取向，只处理地面/山体，房子树木等其它材质不动。
            else if ((meshMaterial == 0 || meshMaterial == 4) && n.Y < 0f) n = -n;
            var albedo = mapTex ? new Color4(1f, 1f, 1f, 1f) : AlbedoFor(meshColors, meshId, meshMaterial);
            if (!texturesOn && !mapTex && texIndex < 0)
            {
                // 基础着色区分：陡坡/墙面混岩石灰褐，平地保持草色——没有贴图时全靠这个立起来
                var up = Math.Abs(n.Y);
                if (up < 0.55f)
                {
                    var t = Math.Min(1f, (0.55f - up) / 0.55f);
                    albedo = new Color4(
                        albedo.Red + (0.36f - albedo.Red) * t,
                        albedo.Green + (0.34f - albedo.Green) * t,
                        albedo.Blue + (0.30f - albedo.Blue) * t, 1f);
                }
                else if (meshMaterial == 3)
                {
                    albedo = new Color4(0.62f, 0.54f, 0.34f, 1f);   // 沙/路始终亮黄，和草分开
                }
            }
            var group = GetGroup(albedo, mapTex ? MapTexIndex : texMismatch ? -1 : texIndex);
            group.Used = true;
            var start = group.Positions.Count;
            group.Positions.Add(new Vector3((float)ax, (float)ay, (float)az));
            group.Positions.Add(new Vector3((float)bx, (float)by, (float)bz));
            group.Positions.Add(new Vector3((float)gx, (float)gy, (float)gz));
            group.Normals.Add(n); group.Normals.Add(n); group.Normals.Add(n);
            if (group.Uvs is not null)
            {
                if (group.TexIndex == MapTexIndex && _frame is not null)
                {
                    var (u1, v1) = _frame.ToPixel(ax, az);
                    var (u2, v2) = _frame.ToPixel(bx, bz);
                    var (u3, v3) = _frame.ToPixel(gx, gz);
                    var c = _frame.Canvas;
                    group.Uvs.Add(new Vector2((float)(u1 / c), (float)(v1 / c)));
                    group.Uvs.Add(new Vector2((float)(u2 / c), (float)(v2 / c)));
                    group.Uvs.Add(new Vector2((float)(u3 / c), (float)(v3 / c)));
                }
                else if (triUvs is not null && triIndex * 6 + 5 < triUvs.Length)
                {
                    var o6 = triIndex * 6;
                    group.Uvs.Add(new Vector2(triUvs[o6], 1f - triUvs[o6 + 1]));
                    group.Uvs.Add(new Vector2(triUvs[o6 + 2], 1f - triUvs[o6 + 3]));
                    group.Uvs.Add(new Vector2(triUvs[o6 + 4], 1f - triUvs[o6 + 5]));
                }
                else
                {
                    group.Uvs.Add(Vector2.Zero); group.Uvs.Add(Vector2.Zero); group.Uvs.Add(Vector2.Zero);
                }
            }
            group.Indices.Add(start); group.Indices.Add(start + 1); group.Indices.Add(start + 2);
            triCount++;
        });

        _vbRadius = radius;
        _vbCenterX = camX;
        _vbCenterZ = camZ;
        LastTriangleCount = triCount;

        foreach (var g in _groups)
        {
            if (!g.Used) { g.Model.Geometry = null; continue; }
            g.Model.Geometry = new MeshGeometry3D
            {
                Positions = g.Positions,
                Normals = g.Normals,
                Indices = g.Indices,
                TextureCoordinates = g.Uvs,
            };
        }

        LastBuildMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_DEBUG") is not null)
        {
            Console.WriteLine($"# helix vb: {triCount:N0} tri, rebuild {LastBuildMs:F0}ms");
            foreach (var item in _viewport.Items)
                Console.WriteLine($"#   item {item?.GetType().Name}");
            foreach (var g in _groups)
                Console.WriteLine($"#   group albedo {g.Albedo.Red:F2},{g.Albedo.Green:F2},{g.Albedo.Blue:F2} tex={g.TexIndex} tri={g.Positions.Count / 3} used={g.Used}");
        }
    }

    /// <summary>取 mesh 的材质底色；v1 无颜色时退回中性灰。</summary>
    private Color4 AlbedoFor(float[]? colors, int meshId, int material)
    {
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_SOLID") == "green") return new Color4(0f, 1f, 0f, 1f);
        // 游戏观感映射：GLB 的 baseColorFactor 只是"材质类别"的平均色（山地是 0.55 蓝灰），
        // 直接画出来整张图发灰；这里按材质下标换成游戏里的草地/树/岩石/沙。
        var usePalette = Environment.GetEnvironmentVariable("AZUR_MAP3D_PALETTE") != "0";
        if (usePalette && material >= 0 && material < Palette.Length)
        {
            var c = Palette[material];
            return new Color4(c.Red * Brightness, c.Green * Brightness, c.Blue * Brightness, 1f);
        }
        if (colors is null || meshId * 4 + 3 >= colors.Length) return new Color4(0.72f, 0.72f, 0.7f, 1f);
        var o = meshId * 4;
        return new Color4(colors[o] * Brightness, colors[o + 1] * Brightness, colors[o + 2] * Brightness, colors[o + 3]);
    }

    /// <summary>村庄 GLB 的材质下标 → 游戏观感色（线性色）：0 平地/4 山地=草，1 树，2 岩石建筑，3 沙，5 点缀。</summary>
    private static readonly Color4[] Palette =
    {
        new(0.20f, 0.34f, 0.13f, 1f),
        new(0.07f, 0.18f, 0.06f, 1f),
        new(0.34f, 0.33f, 0.30f, 1f),
        new(0.62f, 0.54f, 0.34f, 1f),
        new(0.15f, 0.27f, 0.10f, 1f),
        new(0.42f, 0.34f, 0.50f, 1f),
    };

    /// <summary>同色/同贴图合并；第一次出现时补一个模型 + 材质。</summary>
    private static bool Flag(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return v is not null && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    private ColorGroup GetGroup(Color4 albedo, int texIndex)
    {
        var key = (uint)((byte)Math.Clamp((int)(albedo.Red * 255f), 0, 255) << 24
                       | (byte)Math.Clamp((int)(albedo.Green * 255f), 0, 255) << 16
                       | (byte)Math.Clamp((int)(albedo.Blue * 255f), 0, 255) << 8
                       | (byte)Math.Clamp((int)(albedo.Alpha * 255f), 0, 255));
        foreach (var g in _groups)
            if (g.Key == key && g.TexIndex == texIndex) return g;

        HelixToolkit.Wpf.SharpDX.Material material;
        if (texIndex == MapTexIndex)
        {
            var mapFile = MapFileName();
            if (!string.Equals(_mapFileName, mapFile, StringComparison.OrdinalIgnoreCase)) _mapTexture = null;
            _mapFileName = mapFile;
            _mapTexture ??= LoadTextureFile(mapFile);
            // 底图缺失/解码失败时退回调色板草色，至少不会整片惨白（Phong + null map 就是白）
            material = _mapTexture is null
                ? new PBRMaterial
                {
                    AlbedoColor = new Color4(0.32f, 0.42f, 0.23f, 1f),
                    MetallicFactor = 0,
                    RoughnessFactor = 0.9f,
                    RenderShadowMap = _shadowEnabled,
                }
                : new PhongMaterial
                {
                    DiffuseColor = new Color4(1f, 1f, 1f, 1f),
                    DiffuseMap = _mapTexture,
                    AmbientColor = new Color4(0.45f, 0.45f, 0.45f, 1f),
                    SpecularColor = new Color4(0.02f, 0.02f, 0.02f, 1f),
                    RenderShadowMap = _shadowEnabled,
                };
        }
        else if (texIndex >= 0 && texIndex < _mesh!.TextureNames.Length)
        {
            // 道具贴图走 Phong：树叶/草是带 alpha 的卡片，必须用 alpha 贴图 + 透明排序，
            // 否则整片叶子会画成实心绿块。PBR 没开 IBL 时贴图也会偏灰，Phong 更接近游戏观感。
            var tex = LoadTexture(_mesh.TextureNames[texIndex]);
            material = new PhongMaterial
            {
                DiffuseColor = new Color4(1f, 1f, 1f, 1f),
                DiffuseMap = tex,
                DiffuseAlphaMap = tex,
                AmbientColor = new Color4(0.42f, 0.42f, 0.42f, 1f),
                SpecularColor = new Color4(0.04f, 0.04f, 0.04f, 1f),
                RenderShadowMap = _shadowEnabled,
            };
        }
        else
        {
            material = new PBRMaterial
            {
                AlbedoColor = albedo,
                MetallicFactor = 0,
                RoughnessFactor = 0.9,
                RenderShadowMap = _shadowEnabled,
            };
        }
        var model = new MeshGeometryModel3D
        {
            Material = material,
            // GLB 场景的三角形绕序和 azm 相反，单面剔除会把大量面片剔成黑洞；
            // 地图窗口不在意性能损耗的那一点，直接双面渲染。
            CullMode = SharpDX.Direct3D11.CullMode.None,
            IsTransparent = texIndex > 0,
            IsThrowingShadow = _shadowEnabled,
            EnableViewFrustumCheck = false,   // 几何已经是半径裁过的，交给 GPU 顶点裁剪更省
        };
        _viewport.Items.Add(model);
        var group = new ColorGroup
        {
            Key = key,
            TexIndex = texIndex,
            Albedo = albedo,
            Model = model,
            Positions = new Vector3Collection(1 << 16),
            Normals = new Vector3Collection(1 << 16),
            Uvs = texIndex >= 0 || texIndex == MapTexIndex ? new Vector2Collection(1 << 16) : null,
            Indices = new IntCollection(1 << 16),
        };
        _groups.Add(group);
        return group;
    }

    private readonly Dictionary<string, TextureModel> _textures = new();
    private string _mapFileName = "village-map.png";

    /// <summary>texIndex 是否指向 2D 底图（老 bake 会把底图名直接写进 texIndex）。</summary>
    private bool IsMapTexture(int texIndex)
    {
        if (_mesh is null || texIndex < 0 || texIndex >= _mesh.TextureNames.Length) return false;
        return BaseName(_mesh.TextureNames[texIndex]).EndsWith("-map.png", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>底图画布文件名：优先用场景里注册的那张（village-map.png / city-map.png），否则退回村庄底图。</summary>
    private string MapFileName()
    {
        if (_mesh is not null)
            foreach (var name in _mesh.TextureNames)
            {
                var file = BaseName(name);
                if (file.EndsWith("-map.png", StringComparison.OrdinalIgnoreCase)) return file;
            }
        return "village-map.png";
    }

    /// <summary>
    /// 底图贴图能不能拿来按世界坐标投影：只有"贴图像素宽 == 本图画布宽"时，
    /// <see cref="MapWorldFrame.ToPixel"/> 算出的像素才正好落在图上。
    /// <para>
    /// 城市 azm 里 bake 写进去的是 <c>village-map.png</c>（2048²，只覆盖村庄那张 2048 画布），
    /// 城市画布却是 8192，硬投上去整片青白斑——这种情况退回按材质调色板（草绿/岩石灰）。
    /// 读不出尺寸（不是 PNG）时按"不知道"放行，保持旧行为；<c>AZUR_MAP3D_MAPTEX=0</c> 可强制关掉底图投影。
    /// </para>
    /// </summary>
    private bool MapTextureMatchesCanvas()
    {
        if (_frame is null) return false;
        if (Environment.GetEnvironmentVariable("AZUR_MAP3D_MAPTEX") == "0") return false;
        var path = Path.Combine(NavigationLayout.DirectoryPath, MapFileName());
        if (!string.Equals(path, _mapProbePath, StringComparison.OrdinalIgnoreCase))
        {
            _mapProbePath = path;
            _mapProbeWidth = PngWidth(path);   // -1 = 不是 PNG / 读不了
        }
        return _mapProbeWidth < 0 || Math.Abs(_mapProbeWidth - _frame.Canvas) < 1.0;
    }

    /// <summary>读 PNG 头的像素宽度；不是 PNG 或读不了返回 -1（表示"不知道"，按放行处理）。</summary>
    private static int PngWidth(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[24];
            if (stream.Read(head, 0, head.Length) < head.Length) return -1;
            if (head[0] != 0x89 || head[1] != (byte)'P' || head[2] != (byte)'N' || head[3] != (byte)'G') return -1;
            return (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static string BaseName(string name)
    {
        var slash = name.LastIndexOfAny(new[] { '/', '\\' });
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    /// <summary>按 assets/navigation 下的绝对文件名加载贴图（底图这类不带 textures/ 前缀）。</summary>
    private TextureModel LoadTextureFile(string png)
    {
        var path = Path.Combine(NavigationLayout.DirectoryPath, png);
        try { return new TextureModel(path); } catch { return null!; }
    }

    /// <summary>按 PNG 文件名加载贴图（缓存；贴图小，直接同步读进 WPF）。</summary>
    private TextureModel LoadTexture(string png)
    {
        if (_textures.TryGetValue(png, out var cached)) return cached;
        var path = Path.Combine(NavigationLayout.DirectoryPath, "textures", png);
        TextureModel tex;
        try
        {
            tex = new TextureModel(path);
        }
        catch
        {
            tex = null!;
        }
        _textures[png] = tex;
        return tex;
    }

    public void Dispose()
    {
        foreach (var g in _groups) g.Model.Geometry = null;
        _viewport.EffectsManager?.Dispose();
        // Viewport3DX 本身由 WPF 回收；EffectsManager 是设备级资源，必须显式释放。
    }
}
