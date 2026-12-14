using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.UI;

/// <summary>
/// 3D 地图浮窗：把当前地图的三角网用 D3D11 离屏渲染成一帧，贴到窗口里，并在画面上标出当前位姿。
/// <para>
/// 为什么是"同进程窗口"：用户要的是"浮窗随主进程一起被杀"。同一个进程里的 WPF 窗口天然满足
/// （进程退出即消失），不需要另起进程再做看护；代价是渲染要在 UI 线程上分帧做，所以限制在
/// 8~10 fps、离屏 512×512，够看清地形与朝向即可，不追求游戏级流畅。
/// </para>
/// <para>
/// 数据来源只读：位姿来自 <see cref="LocalizationReadout"/>（跟踪器写的），地图 id 在"自动"模式下
/// 也来自那里；本窗口**不做任何本地解算**，只负责画。
/// </para>
/// </summary>
public partial class Map3DWindow : Window
{
    private const int RenderSize = 512;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(110);

    private readonly Map3DRenderer? _renderer;
    private Map3DHelixScene? _helix;
    private Microsoft.Web.WebView2.Wpf.WebView2? _three;
    private bool _threeReady;
    private string? _threeMapId;
    private IVisionMesh? _currentMesh;
    private bool _texturesOn;
    private bool _highQuality;
    private readonly DispatcherTimer _timer;
    private WriteableBitmap? _bitmap;
    private System.Windows.Controls.Image? _legacyImage;
    private string? _loadedMeshPath;
    private string? _loadedFrameMapId;
    private MapWorldFrame? _frame;
    private string? _lastStatus;
    private bool _busy;
    private double _zoom = Math.Clamp(NavigationTuning.Current.Map3DZoom, 0.15, 3.0);
    // 鼠标拖动手动转视角：叠加在「跟随/固定」基准上的偏移，滚轮缩放之外的第二套操作
    private double _manualYaw;
    private double _manualPitch;
    private System.Windows.Point? _dragFrom;
    private double? _smoothHeight;
    private long _lastZoomSaveMs;
    private string? _lastKey;
    private readonly string? _initError;

    public Map3DWindow()
    {
        Map3DDiag.Reset();
        Map3DDiag.Write($"exe={AppContext.BaseDirectory}");
        InitializeComponent();
        ApplySavedBounds();
        _texturesOn = Environment.GetEnvironmentVariable("AZUR_MAP3D_TEXTURES") == "1";
        _highQuality = !string.Equals(Runtime.NavigationTuning.Current.HeightQuality, "fast", StringComparison.OrdinalIgnoreCase);

        // 渲染后端：默认 Helix（真 GPU 光栅 + 阴影），AZUR_MAP3D_BACKEND=legacy 退回旧的自研 D3D11 离屏管线。
        // 两种后端建不出来（老驱动/远程桌面/虚拟机）都不该把主程序带崩：退化成"只显示原因"的窗口。
        var backend = Environment.GetEnvironmentVariable("AZUR_MAP3D_BACKEND") ?? "three";
        Map3DDiag.Write($"backend={backend}");
        if (string.Equals(backend, "three", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _three = new Microsoft.Web.WebView2.Wpf.WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(16, 21, 28) };
                // 用户数据目录放 exe 旁边：免安装、避免 %LOCALAPPDATA% 在受限环境里不可写
                var dataFolder = System.IO.Path.Combine(AppContext.BaseDirectory, "three-data");
                if (!System.IO.Directory.Exists(dataFolder)) System.IO.Directory.CreateDirectory(dataFolder);
                _three.CreationProperties = new Microsoft.Web.WebView2.Wpf.CoreWebView2CreationProperties { UserDataFolder = dataFolder };
                SurfaceHost.Children.Add(_three);
            }
            catch (Exception ex)
            {
                _initError = $"WebView2 不可用：{ex.Message}";
                Map3DDiag.Write($"three failed: {ex}");
                _three = null;
            }
        }
        if (_three is null && !string.Equals(backend, "legacy", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _helix = new Map3DHelixScene();
                SurfaceHost.Children.Add(_helix.Viewport);
            }
            catch (Exception ex)
            {
                _initError = $"Helix 渲染不可用：{ex.Message}";
                Map3DDiag.Write($"helix failed: {ex}");
                _helix = null;
            }
        }
        if (_helix is null)
        {
            try
            {
                _renderer = new Map3DRenderer();
                _legacyImage = new System.Windows.Controls.Image
                {
                    Stretch = System.Windows.Media.Stretch.Uniform,
                };
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(_legacyImage, BitmapScalingMode.NearestNeighbor);
                SurfaceHost.Children.Add(_legacyImage);
            }
            catch (Exception ex)
            {
                _renderer = null;
                _initError = _initError is null ? ex.Message : $"{_initError}；旧管线也失败：{ex.Message}";
                Map3DDiag.Write($"legacy failed: {ex}");
            }
        }

        UpdateToolbar();

        _timer = new DispatcherTimer { Interval = FrameInterval };
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) =>
        {
            Map3DDiag.Write($"loaded window={ActualWidth:F0}x{ActualHeight:F0} host={SurfaceHost.ActualWidth:F0}x{SurfaceHost.ActualHeight:F0}");
            if (_three is not null) _ = InitThreeAsync();
            _timer.Start();
            Tick();
        };
        // 鼠标左键拖动 = 手动转视角（叠加在跟随基准上）；Esc 或双击恢复
        PreviewMouseLeftButtonDown += (_, e) => { if (_three is not null) return; _dragFrom = e.GetPosition(this); CaptureMouse(); };
        PreviewMouseMove += (_, e) =>
        {
            if (_three is not null) return;
            if (_dragFrom is not { } from || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var now = e.GetPosition(this);
            _manualYaw += (now.X - from.X) * 0.25;
            _manualPitch = Math.Clamp(_manualPitch - (now.Y - from.Y) * 0.25, -40, 60);
            _dragFrom = now;
            ForceRender();
        };
        PreviewMouseLeftButtonUp += (_, _) => { if (_three is not null) return; _dragFrom = null; ReleaseMouseCapture(); };
        PreviewMouseRightButtonDown += (_, _) => { if (_three is not null) return; _manualYaw = 0; _manualPitch = 0; ForceRender(); };

        PreviewMouseWheel += (_, e) =>
        {
            // 滚轮缩放：只改相机距离（0.6×~2.5×），不重算几何
            _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.15, 3.0);
            e.Handled = true;
            if (_three is not null && _threeReady)
            {
                _three.ExecuteScriptAsync($"window.map3d&&map3d.setDistance({260 * _zoom:F0})");
                var nowJs = Environment.TickCount64;
                if (nowJs - _lastZoomSaveMs > 1000)
                {
                    _lastZoomSaveMs = nowJs;
                    NavigationTuning.Current.Map3DZoom = _zoom;
                    NavigationTuning.Current.Save();
                }
                return;
            }
            // 缩放属于「选项记忆」的一部分：滚一下记一下（1 s 节流，别每次都写盘）
            var now = Environment.TickCount64;
            if (now - _lastZoomSaveMs > 1000)
            {
                _lastZoomSaveMs = now;
                NavigationTuning.Current.Map3DZoom = _zoom;
                var err = NavigationTuning.Current.Save();
                if (err is { Length: > 0 }) Map3DDiag.Write("zoom save failed: " + err);
            }
            Tick(force: true);
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            SaveBounds();
            _renderer?.Dispose();
            _helix?.Dispose();
            try { _three?.Dispose(); } catch { }
        };
    }

    /// <summary>界面切换滑块/开关后调用，让下一帧立刻按新参数画。</summary>
    public void Refresh() => Tick(force: true);

    private void TryAutoObserve(bool force)
    {
        if (force) _lastObserveTry = DateTime.MinValue;
        if ((DateTime.UtcNow - _lastObserveTry).TotalSeconds < 15) return;
        _lastObserveTry = DateTime.UtcNow;
        try
        {
            Map3DDiag.Write("auto observe");
            AutoObserve?.Invoke();
        }
        catch (Exception ex)
        {
            Map3DDiag.Write($"auto observe failed: {ex.Message}");
        }
    }

    /// <summary>主窗口注入：请求启动只读观察（打开 3D 窗时自动调用，可被重复调用）。</summary>
    public static Action? AutoObserve;

    private DateTime _lastObserveTry = DateTime.MinValue;

    private void Tick(bool force = false)
    {
        if (LocalizationReadout.Current is null) TryAutoObserve(force: false);
        if (_busy) return;
        if (!IsVisible) return;   // 窗口被关/最小化时不烧 CPU
        _busy = true;
        try
        {
            RenderOnce(force);
        }
        catch (Exception ex)
        {
            Map3DDiag.Write($"render exception: {ex}");
            SetStatus($"渲染异常：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 演示位姿：没有游戏时用 <c>AZUR_MAP3D_DEMO=x,z,yaw[,y]</c> 让人先看看窗口长什么样。
    /// 只在"还没有真实位姿"时生效，状态栏会标出来，避免把演示值当成真实定位结果。
    /// </summary>
    private static LocalizationSnapshot? DemoPose()
    {
        var raw = Environment.GetEnvironmentVariable("AZUR_MAP3D_DEMO");
        if (string.IsNullOrWhiteSpace(raw))
            return new LocalizationSnapshot(100, 60, 100, 45, 8, 0, "预览位姿", DateTimeOffset.Now);
        var parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !double.TryParse(parts[0], out var x) || !double.TryParse(parts[1], out var z) ||
            !double.TryParse(parts[2], out var yaw)) return null;
        var y = parts.Length > 3 && double.TryParse(parts[3], out var parsed) ? parsed : 60.0;
        return new LocalizationSnapshot(x, y, z, yaw, 8.0, 0.0, "演示位姿", DateTimeOffset.Now);
    }

    /// <summary>拖动/右键时立刻重画一帧（不等 110ms Tick）。</summary>
    private void ForceRender()
    {
        try { RenderOnce(true); }
        catch (Exception ex) { Map3DDiag.Write("force render: " + ex.Message); }
    }

    private void RenderOnce(bool force)
    {
        if (_renderer is null && _helix is null && _three is null)
        {
            SetStatus($"这台机器上 3D 渲染不可用，3D 地图画不了：{_initError ?? "未知原因"}");
            return;
        }

        var demo = LocalizationReadout.Current is null;
        if (demo) Map3DDiag.WriteNoPose(LocalizationReadout.Note);
        var pose = LocalizationReadout.Current ?? DemoPose();
        if (pose is null)
        {
            SetStatus(LocalizationReadout.Note is { Length: > 0 } note ? $"还没有位姿：{note}" : "等待定位结果…");
            return;
        }

        var mapId = ResolveMapId();
        if (mapId is null)
        {
            mapId = "200000";
        }

        if (!string.Equals(mapId, _loadedFrameMapId, StringComparison.Ordinal) || _frame is null)
        {
            _frame = MapWorldFrame.Load(mapId, NavigationLayout.DirectoryPath);
            Map3DDiag.Write($"frame load mapId={mapId} frame={(_frame is null ? "null" : "ok")} mesh={_frame?.MeshFile ?? "null"} dir={NavigationLayout.DirectoryPath}");
            _loadedFrameMapId = mapId;
            _helix?.SetWorldFrame(_frame);   // 地形贴底图要用它把世界坐标映到底图像素
            _helix?.SetMapId(mapId);
            if (MapLabel is not null) MapLabel.Text = $"地图 {mapId}";         // 裁切半径/三角预算按图换（城市 650m / 160 万，村庄 300m / 120 万）
        }
        var frame = _frame;
        if (frame is null)
        {
            SetStatus($"地图 {mapId} 没有登记坐标转换（world-frames.json），画不了");
            return;
        }

        if (_three is not null)
        {
            RenderThree(mapId, pose, demo);
            return;
        }

        // 优先运行期直读原始 GLB（原精度，见 Vision/GlbMeshScene.cs）；AZUR_MAP3D_GLB=0 可退回 .azm。
        var meshOverride = Environment.GetEnvironmentVariable("AZUR_MAP3D_MESH");
        // GLB 直读还开着实验开关（首帧几何展开要 10 s+，预算与八叉树分配还在调），默认走 .azm
        // 默认走 GLB：只要该地图配了 Glb 文件就用原精度；AZUR_MAP3D_GLB=0 显式回退 azm。
        var glbEnv = Environment.GetEnvironmentVariable("AZUR_MAP3D_GLB");
        var useGlb = !string.Equals(glbEnv, "0", StringComparison.Ordinal);
        var glbPath = useGlb && frame.GlbFile is { Length: > 0 } glbFile
            ? Path.Combine(NavigationLayout.DirectoryPath, glbFile)
            : null;
        if (glbPath is not null && !File.Exists(glbPath)) glbPath = null;

        var meshPath = !string.IsNullOrWhiteSpace(meshOverride)
            ? meshOverride.Trim()
            : frame.MeshFile is { Length: > 0 } file ? Path.Combine(NavigationLayout.DirectoryPath, file) : null;
        if (glbPath is null && (meshPath is null || !File.Exists(meshPath)))
        {
            SetStatus($"地图 {mapId} 没有三角网（{(glbPath is null ? frame.MeshFile ?? "未登记" : glbPath)}），需要先烘焙 .azm 或放 GLB");
            return;
        }

        var loadKey = glbPath ?? meshPath!;
        var needMesh = !string.Equals(loadKey, _loadedMeshPath, StringComparison.OrdinalIgnoreCase) ||
                       LastTriangleCount() == 0;
        if (needMesh)
        {
            IVisionMesh? mesh = null;
            if (glbPath is not null)
            {
                mesh = GlbMeshScene.TryLoad(glbPath);
                Map3DDiag.Write($"glb load path={glbPath} ok={mesh is not null} meshCount={mesh?.MeshCount} triangles={(mesh as GlbMeshScene)?.TriangleCount}");
            }
            if (mesh is null && meshPath is not null && File.Exists(meshPath))
            {
                mesh = MeshScene.TryLoad(meshPath);
                Map3DDiag.Write($"mesh load path={meshPath} ok={mesh is not null} sizes={mesh?.MeshCount}");
            }
            if (mesh is null)
            {
                SetStatus($"三角网读取失败：{glbPath ?? meshPath}");
                return;
            }
            _currentMesh = mesh;
            if (_helix is not null) _helix.SetMesh(mesh);
            else if (mesh is MeshScene legacyMesh) _renderer!.SetMesh(legacyMesh);
            else
            {
                SetStatus("旧渲染器不支持 GLB（设 AZUR_MAP3D_BACKEND=helix）");
                return;
            }
            _loadedMeshPath = loadKey;
        }

        var ground = pose.Y - pose.Height;
        // 演示位姿 y 默认 60 米，而城邦地形在 120~460 米之间，照 60 算相机会埋进山里（整屏黑只剩箭头）。
        // 只对演示位姿抬地面：真实定位的 y 是玩家海拔，不能因为网格里有屋顶就改掉。
        if (demo && _helix?.SampleGround(pose.X, pose.Z) is { } terrain && terrain > ground) ground = terrain;
        // AI 高度偶尔把点抬到天上（用户：「我明明在地上它还飘天上」）：夹到 0–15 m 并做 30% 平滑
        var rawHeight = Math.Clamp(pose.Height, 0.0, 15.0);
        _smoothHeight = _smoothHeight is { } sh ? sh * 0.7 + rawHeight * 0.3 : rawHeight;
        pose = pose with { Height = _smoothHeight.Value, Y = ground + _smoothHeight.Value };

        var camera = BuildCamera(pose, ground);
        // 帧内容没变化就不重画：位姿/滑块/缩放/地图都一样时，D3D 每 110ms 空转是白烧 CPU
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{mapId}|{pose.X:F2},{pose.Z:F2},{pose.Yaw:F1},{pose.Height:F1}|" +
            $"{NavigationTuning.Current.ViewYawFollow:F2}|{NavigationTuning.Current.ViewPitchTilt:F2}|{_zoom:F2}|{_manualYaw:F2},{_manualPitch:F2}");
        if (!force && key == _lastKey) return;
        _lastKey = key;
        var demoTag = demo ? " | 预览视角（未连接游戏，不是真实定位）" : string.Empty;

        if (_helix is not null)
        {
            var drawStarted = Stopwatch.GetTimestamp();
            _helix.Update(camera, pose.X, pose.Y, pose.Z, pose.Yaw, ground);
            var drawMs = Stopwatch.GetElapsedTime(drawStarted).TotalMilliseconds;
            SetStatus($"地图 {mapId} | 三角形 {_helix.LastTriangleCount:N0} | 建 {_helix.LastBuildMs:F0}ms 提交 {drawMs:F1}ms | " +
                      $"位姿 ({pose.X:F1}, {pose.Y:F1}, {pose.Z:F1}) yaw {pose.Yaw:F1}° pitch {pose.Pitch:F1}°" +
                      (demo ? demoTag : $" | 定位来源：{pose.Source}"));
            return;
        }

        var pixels = _renderer!.Draw(camera, RenderSize, RenderSize);
        if (pixels is null)
        {
            SetStatus($"渲染失败：{_renderer.LastError ?? "未知原因"}");
            return;
        }

        PushToScreen(pixels);
        var behind = _renderer.LastError is { Length: > 0 } err ? $" | {err}" : string.Empty;
        SetStatus($"地图 {mapId} | 三角形 {_renderer.LastTriangleCount:N0} | 建 {_renderer.LastBuildMs:F0}ms 画 {_renderer.LastDrawMs:F0}ms | " +
                  $"位姿 ({pose.X:F1}, {pose.Y:F1}, {pose.Z:F1}) yaw {pose.Yaw:F1}° pitch {pose.Pitch:F1}°{demoTag}");
    }

    private string? ResolveMapId()
    {
        // 识别到的地图优先：角色在山谷时不能还画村庄（否则融合图层和识别结果对不上，
        // 位姿永远出不来）。没有识别结果时才退回调参页的选择 / 环境变量。
        if (LocalizationReadout.MapId is { Length: > 0 } recognizing)
            return recognizing;

        var load = NavigationTuning.Current.Map3DLoad;
        if (!string.IsNullOrWhiteSpace(load) && !string.Equals(load, "auto", StringComparison.OrdinalIgnoreCase))
            return load.Trim();

        // 没连接游戏时也先给一张图，便于确认渲染链路；状态栏会标"预览视角"
        return Environment.GetEnvironmentVariable("AZUR_MAP3D_MAPID") ?? "200000";
    }

    /// <summary>
    /// 相机：站在位姿点后方 <c>dist</c> 米、抬高 <c>dist·sin(pitch)</c>，朝位姿点看。
    /// 水平朝向 = 玩家 yaw × 跟随系数（0 = 永远正北朝上，1 = 完全跟着玩家转），
    /// 俯角 = 20° + 50° × 倾角滑块（0 = 接近正俯视，1 = 贴近地平线的斜视）。
    /// </summary>
    private Map3DRenderer.Camera BuildCamera(LocalizationSnapshot pose, double ground)
    {
        var tuning = NavigationTuning.Current;
        var yawFollow = NavigationTuning.Clamp01(tuning.ViewYawFollow);
        var tilt = NavigationTuning.Clamp01(tuning.ViewPitchTilt);

        var camYaw = pose.Yaw * yawFollow + _manualYaw;
        var camPitch = Math.Clamp(20.0 + 50.0 * tilt + _manualPitch, 5.0, 85.0);
        // 机位距离按图给：村庄 1 屏看 ~350m 就够（180m），城市 1km 见方、近处全是屋顶，
        // 180m 只能看到几栋房子，所以退到 420m；滚轮仍然在 0.6~2.5 倍之间缩放。
        // 默认机位更近：用户要求「别一开始就是全局预览」，能看清脚下的地形再滚轮拉开
        var baseDist = string.Equals(_loadedFrameMapId, "101000", StringComparison.Ordinal) ? 330.0 : 200.0;
        // 调参用：AZUR_MAP3D_DIST 直接压过默认相机距离（城市 420m、村庄 180m），配合 AZUR_MAP3D_DEMO 试构图
        if (double.TryParse(Environment.GetEnvironmentVariable("AZUR_MAP3D_DIST"), out var distOverride) && distOverride > 10)
            baseDist = distOverride;
        var dist = baseDist / Math.Clamp(_zoom, 0.15, 3.0);

        var yawRad = camYaw * Math.PI / 180.0;
        var pitchRad = camPitch * Math.PI / 180.0;
        var forwardY = -Math.Sin(pitchRad);
        var forwardH = Math.Cos(pitchRad);

        var eyeX = pose.X - Math.Sin(yawRad) * forwardH * dist;
        var eyeY = pose.Y - forwardY * dist;
        var eyeZ = pose.Z - Math.Cos(yawRad) * forwardH * dist;

        // 相机别钻到地里：最低保持在地面以上 25 米（避免一帧全黑）
        if (eyeY < ground + 25.0) eyeY = ground + 25.0;

        // 抬高机位后原来的朝向就不再穿过角色点，屏幕中心会偏离角色；
        // 这里按「机位 → 角色」反算朝向，保证角色永远在画面中心（红点也跟着在中心）。
        var dx = pose.X - eyeX;
        var dy = pose.Y - eyeY;
        var dz = pose.Z - eyeZ;
        var horiz = Math.Sqrt(dx * dx + dz * dz);
        var lookYaw = horiz > 1e-6 ? Math.Atan2(dx, dz) * 180.0 / Math.PI : camYaw;
        var lookPitch = horiz > 1e-6 ? Math.Atan2(-dy, horiz) * 180.0 / Math.PI : camPitch;
        return new Map3DRenderer.Camera(eyeX, eyeY, eyeZ, lookYaw, lookPitch, 60.0);
    }

    private void UpdateToolbar()
    {
        if (QualityButton is null) return;
        QualityButton.Content = _highQuality ? "精度 1 m" : "精度 2 m";
        TextureButton.Content = _texturesOn ? "贴图 开" : "贴图 关";
        var packOk = Runtime.LocateModelPack.Inspect().AnyInstalled;
        QualityButton.ToolTip = _highQuality
            ? (packOk ? "当前：高精度 1 m（模型包）" : "当前：高精度 1 m，但未装模型包，暂用内置 2 m")
            : "当前：快速 2 m（内置高度场）";
    }

    /// <summary>一键切高度精度：改配置并落盘，下次校准生效。</summary>
    private void OnHeaderDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnToggleHeightQuality(object sender, RoutedEventArgs e)
    {
        var tuning = Runtime.NavigationTuning.Current;
        _highQuality = !_highQuality;
        tuning.HeightQuality = _highQuality ? "high" : "fast";
        var err = tuning.Save();
        UpdateToolbar();
        SetStatus(err ?? $"高度识别：{(_highQuality ? "高精度 1 m" : "快速 2 m")}（下次校准生效）");
    }

    /// <summary>一键开关 2D 底图贴图：重建场景（约 0.3 s）。</summary>
    private void OnToggleTexture(object sender, RoutedEventArgs e)
    {
        _texturesOn = !_texturesOn;
        Environment.SetEnvironmentVariable("AZUR_MAP3D_TEXTURES", _texturesOn ? "1" : "0");
        RecreateScene();
        UpdateToolbar();
        SetStatus(_texturesOn ? "已开贴图（2D 底图投到地形）" : "已关贴图（纯地形色）");
    }

    private void RecreateScene()
    {
        if (_helix is null) return;
        try
        {
            SurfaceHost.Children.Remove(_helix.Viewport);
            _helix.Dispose();
        }
        catch (Exception ex) { Map3DDiag.Write($"recreate dispose: {ex.Message}"); }
        try
        {
            _helix = new Map3DHelixScene();
            SurfaceHost.Children.Add(_helix.Viewport);
            if (_frame is not null) _helix.SetWorldFrame(_frame);
            if (_lastStatus is not null) _helix.SetMapId(_loadedFrameMapId ?? "200000");
            if (_currentMesh is not null) _helix.SetMesh(_currentMesh);
        }
        catch (Exception ex)
        {
            Map3DDiag.Write($"recreate failed: {ex}");
            _helix = null;
            SetStatus("重建 3D 场景失败：" + ex.Message);
            return;
        }
        Tick(force: true);
    }

    private int LastTriangleCount() => _helix?.LastTriangleCount ?? _renderer?.LastTriangleCount ?? 0;

    private void PushToScreen(byte[] pixels)
    {
        if (_bitmap is null)
        {
            _bitmap = new WriteableBitmap(RenderSize, RenderSize, 96, 96, PixelFormats.Bgra32, null);
            if (_legacyImage is not null) _legacyImage.Source = _bitmap;
        }
        _bitmap.WritePixels(new Int32Rect(0, 0, RenderSize, RenderSize), pixels, RenderSize * 4, 0);
    }

    private void SetStatus(string text)
    {
        Map3DDiag.Write($"status: {text}");
        if (text == _lastStatus) return;
        _lastStatus = text;
        StatusText.Text = text;
    }

    private void ApplySavedBounds()
    {
        var tuning = NavigationTuning.Current;
        if (tuning.Overlay3DWidth > 200 && tuning.Overlay3DHeight > 200)
        {
            Width = tuning.Overlay3DWidth;
            Height = tuning.Overlay3DHeight;
        }
        if (tuning.Overlay3DLeft > 0 && tuning.Overlay3DTop > 0)
        {
            Left = tuning.Overlay3DLeft;
            Top = tuning.Overlay3DTop;
            return;
        }
        // 默认贴屏幕右上角，别挡住游戏中间
        var work = SystemParameters.WorkArea;
        Left = work.Right - Width - 24;
        Top = work.Top + 24;
    }

    private void SaveBounds()
    {
        var tuning = NavigationTuning.Current;
        tuning.Overlay3DLeft = Left;
        tuning.Overlay3DTop = Top;
        tuning.Overlay3DWidth = Width;
        tuning.Overlay3DHeight = Height;
    }

    private async Task InitThreeAsync()
    {
        try
        {
            await _three!.EnsureCoreWebView2Async();
            var assets = System.IO.Path.Combine(AppContext.BaseDirectory, "assets");
            _three.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "app.assets", assets, Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
            _three.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            _three.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _three.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _three.NavigationCompleted += (_, e) =>
            {
                Map3DDiag.Write($"three: nav done ok={e.IsSuccess} err={e.WebErrorStatus}");
                if (e.IsSuccess)
                {
                    _threeReady = true;
                    _threeMapId = null;
                }
            };
            _three.CoreWebView2.ProcessFailed += (_, e) =>
                Map3DDiag.Write($"three: process failed {e.ProcessFailedKind}");
            _three.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                Map3DDiag.Write($"three msg: {e.WebMessageAsJson}");
                if (e.WebMessageAsJson.Contains("module-init-ok", StringComparison.Ordinal))
                {
                    _threeReady = true;
                    _threeMapId = null;
                }
            };
            _three.Source = new Uri("https://app.assets/three/index.html?v=" + DateTime.UtcNow.Ticks);
            Map3DDiag.Write("three: webview ready");
        }
        catch (Exception ex)
        {
            Map3DDiag.Write($"three init failed: {ex}");
            SetStatus($"三.js 初始化失败：{ex.Message}");
        }
    }

    private void RenderThree(string mapId, LocalizationSnapshot pose, bool demo)
    {
        if (!_threeReady)
        {
            SetStatus($"地图 {mapId} | 三.js 加载中…");
            return;
        }
        if (!string.Equals(mapId, _threeMapId, StringComparison.Ordinal))
        {
            _threeMapId = mapId;
            var baseUrl = $"https://app.assets/navigation/three/{mapId}/";
            _three!.ExecuteScriptAsync($"window.map3d&&map3d.loadScene('{mapId}','{baseUrl}')");
            Map3DDiag.Write($"three: load {mapId} base={baseUrl}");
        }
        var ground = pose.Y - pose.Height;
        if (demo) ground = Math.Max(0, ground);
        var js = string.Create(CultureInfo.InvariantCulture,
            $"window.map3d&&map3d.setPose({pose.X:F2},{pose.Z:F2},{pose.Y:F2},{pose.Yaw:F1},{ground:F2},{pose.Pitch:F1})");
        _three!.ExecuteScriptAsync(js);
        var demoTag = demo ? " | 预览视角（未连接游戏，不是真实定位）" : $" | 定位来源：{pose.Source}";
        SetStatus($"地图 {mapId} | 三.js | 位姿 ({pose.X:F1}, {pose.Y:F1}, {pose.Z:F1}) yaw {pose.Yaw:F1}° pitch {pose.Pitch:F1}°{demoTag}");
    }

}
