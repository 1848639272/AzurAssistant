# 3D 地图：HelixToolkit 后端（2026-12-12 落地）

原来的 3D 浮窗是自己写的 D3D11 离屏管线（`Map3DRenderer`，CPU 端做三角形裁剪 + 手写光栅）。
为了拿真 GPU 光栅、真阴影、更稳的帧率，改成默认走 **HelixToolkit v2.27.3**，旧管线保留为回退。

## 后端选择

| 环境变量 | 行为 |
| --- | --- |
| `AZUR_MAP3D_BACKEND` 未设 / `helix` | 用 Helix（GPU） |
| `AZUR_MAP3D_BACKEND=legacy` | 用老的自研管线（CPU 光栅，CPU 兜底） |

Helix 初始化失败（老驱动 / 远程桌面 / 无 D3D11）会自动退回 legacy，再失败才在状态栏报错，不会带崩主程序。

## 相关环境变量

- `AZUR_MAP3D_LOAD`：`auto`（跟随识别到的地图）或具体地图 id（`200000` 村庄 / `100000` 新芽山谷 / `101000` 城市）
- `AZUR_MAP3D_DEMO=x,z,yaw[,y]`：没有游戏位姿时用演示位姿（状态栏会标注"演示位姿"）
- `AZUR_MAP3D_LIT`：存在则用 PBR 光照，否则亮一点的平光
- `AZUR_MAP3D_SHADOW`：存在则开 ShadowMap（默认关；开了要多画一遍 shadow pass）
- `AZUR_MAP3D_RADIUS`（默认 230）、`AZUR_MAP3D_MAXTRI`（默认 600000）、`AZUR_MAP3D_MINA`：几何预算，跟旧管线同一套语义

## 实现要点

- 新类 `Vision/Map3DHelixScene.cs`：`Viewport3DX` + `PerspectiveCamera` + `AmbientLight3D` + `DirectionalLight3D`（+ 可选 `ShadowMap3D`）+ `MeshGeometryModel3D`（PBR）。
- 几何预算/分格逻辑照搬 `Map3DRenderer.EnsureGeometry`：按 8m 格、半径内向心采样，预算 60 万三角，相机位移超过半径 1/4 才重建。
- 位姿箭头是一小块独立网格（3 个三角形，法线朝上），贴着地面（`max(poseY, ground+1.5)`）。
- `Map3DWindow.xaml` 的画布从 `<Image>` 换成 `<Grid x:Name="SurfaceHost">`，两种后端都往这个 Grid 里挂控件。
- 帧率：窗口里 `Viewport3DX` 自己在合成线程渲染，`RenderOnce` 只负责按位姿/地图/缩放变化更新相机与几何（同一 key 不重复提交）。

## 已验证（本机 RTX / Win11 / .NET 10）

- 村庄图 `village-mesh.azm`：165 个网格、2186 个实例、39.3 万唯一三角 → 展开 257 万三角；加载 ~150ms。
- 浮窗实际渲染预算后 428,569 个三角；重定位重建 64ms，提交更新 66ms。
- 屏幕合成帧率（3 秒采样）：**Helix ≈ 63.7 fps（被 vsync 限住）**，旧管线 ≈ 32.5 fps。
- 离屏渲染（512²，`RenderBitmap`，测试工程里）：全量 257 万三角约 57ms/帧；开 ShadowMap 后约同量级。
- 阴影：`ShadowMap3D.LightCamera` + 被投影物 `IsThrowingShadow=true` + 接收面 `PBRMaterial.RenderShadowMap=true` 三件套齐了才出阴影，方向光和聚光灯都支持（细节见 `.work/helix-test` 的 A/B 图）。
- 两条后端都能正常出图（见 `.work/helix-test/window-helix.png` / `window-legacy.png`）。

## 已知问题

1. **`ViewportExtensions.RenderBitmap(view)` 在"已显示到窗口的 Viewport3DX"上会 NRE**（`DX11ImageSourceRenderHost` 的 back buffer 在合成线程外不可读）。自检截图已从窗口里拿掉；离屏渲染（未显示到窗口）没问题。要自动截图请用 Win32 `PrintWindow`/`BitBlt` 抓窗口，别用 `RenderBitmap`。
2. 视觉偏"白灰"：PBR 没配环境贴图、材质较亮，和旧管线的偏绿手绘风差异大，需要一次美术调色（albedo/环境光/曝光）。
3. **城市图 `city-mesh.azm` 展开 1211 万三角**（1965 网格 × 36230 实例），当前"展开成单网格"的做法扛不住，城市图要靠实例化（`MeshGeometryModel3D.Instances`）或更大力度裁切，尚未实现。
4. 依赖来自离线包仓库 `.work/nuget-feed`（`NuGet.config` 里加了绝对路径的 `local-feed`）。换机器/清 `.work` 后需要改回官方源，或把包固化进仓库。

## 材质与配色（2026-12-12 追加）

- **AZMS 升 v3**：每 mesh 在 RGBA 后面再存 `u32 material`（GLB 材质下标），`tools/apb-re/bake_mesh_bin.py` 负责写、`Vision/MeshScene.cs` 读（v1/v2/v3 都兼容，v1/v2 的 `MeshMaterials` 为 null）。
- 渲染端按材质底色分组：同色三角形塞进同一个 `MeshGeometryModel3D`（`_groups`），每组一个 `PBRMaterial`，避免几百个 draw call。
- **材质底色来自 GLB 的 `baseColorFactor`（线性色）**，村庄图实测分布：
  | 材质 | 颜色 | 节点数 | 三角形 | 含义 |
  | --- | --- | --- | --- | --- |
  | 0 | 0.55,0.68,0.45 | 1 | 130k | 平地（y 0~1.8，整块是平的） |
  | 1 | 0.30,0.60,0.30 | 194 | 206k | 树 |
  | 2 | 0.70,0.70,0.70 | 783 | 758k | 岩石/建筑 |
  | 3 | 0.85,0.72,0.45 | 101 | 437k | 沙地 |
  | **4** | **0.55,0.55,0.58** | **1103** | **1042k** | **地形起伏（山体）** |
  | 5 | 0.75,0.65,0.80 | 4 | 256 | 点缀 |
- **教训**：曾经以为材质 4 是"导航网格"并默认隐藏，结果整片山都没了——4 就是山。`AZUR_MAP3D_HIDE_MATS` 留作调试开关（逗号分隔材质下标），**默认空 = 全画**。
- **"糊/发白"的真正原因**：
  1. 环境光 + 平行光相加超过 1，PBR 的 albedo 被压成白色（ambient 150 → 画面全白）。现用 ambient ≈ (48,52,62)、sun ≈ (255,252,240)、albedo × 0.95。
  2. GLB 只烘了**扁平底色、没有贴图**（`TEXCOORD_0` 有，但材质没有 texture 引用）。游戏里好看是因为有贴图 + 雾 + 后处理；我们的顶点色渲染天然就是"塑料感/糊"。
- **已加"游戏观感调色"** `AZUR_MAP3D_PALETTE`（默认开，`=0` 关闭）：按 GLB 材质下标映射到 0/4 草地绿、1 树深绿、2 岩石灰、3 沙、5 紫，绕过 GLB 里"山地=0.55 蓝灰"的塑料感。环境光 (96,102,116)、太阳 (255,252,240)。
- **想更接近游戏**的下一步：把 2D 底图（`world-frames.json` 给出 `PxPerMeter/OffsetX/OffsetZ/RotationDeg`，`MapWorldFrame.ToPixel` 现成）按世界 XZ 平面投影成地形贴图（`PBRMaterial.DiffuseMap` + `MeshGeometry3D.TextureCoordinates`），或从游戏包里导原始贴图。当前 `assets/navigation/` 里没有 1024+ 的底图，只有 `tools/apb-re/pydata/map_hires_200000.png`（2048²）可作候选。

## 调试开关（追加）

- `AZUR_MAP3D_SOLID=green`：所有三角形强制绿色，用来验证材质通道是否生效（能变绿 = 通道正常，发白就是光照问题）。
- `AZUR_MAP3D_HIDE_MATS=4`：按 GLB 材质下标隐藏（调试用）。
- `AZUR_MAP3D_DEBUG=1`：向 stdout 打印 `# helix vb`（三角形数/重建耗时）、viewport 上每个 item 的类型、每个颜色组的 albedo 与三角形数。

## 已接入的地图（2026-12-12）

三张图都通过 `world-frames.json` 的 `Mesh` 键接入；`AZUR_MAP3D_MESH` 只是诊断覆盖，不是接入方式。

| mapId | 地图 | `Mesh` | 文件大小 | 网格 / 实例 / 展开三角 | 默认预算 | 验证 |
| --- | --- | --- | --- | --- | --- | --- |
| 200000 | 夏露露村 | `village-mesh.azm` | 11.4 MB | 165 / 2,186 / 2.57M | 300 m / 120 万 | 428,569 三角，重建 64 ms |
| 100000 | 新芽山谷 | `valley-mesh.azm` | 156.9 MB | 1,398 / 3,454 / 9.2M | 300 m / 120 万 | 首帧 87,389 / 160,141 三角，稳态 79,886 / 109,635 三角；建 49–125 ms，首帧 3.8–4.1 s，显示 63–65 fps |
| 101000 | 弗利斯城邦 | `city-mesh.azm` | 30.2 MB | 1,965 / 36,230 / 12.1M | 650 m / 160 万 | 需实例化路径，见「已知问题 3」 |

- 山谷数据来自 `tools/apb-re/pydata/neutralfield_scene.glb`（209.6 MB），用 `bake_mesh_bin.py ... empty_texmap.json` 烘出（空 texmap → 调色板，避免串村庄底图）。
- **山谷底图暂缺**：`world-frames.json` 的 Canvas 是 8192，但 `assets/navigation/` 没有 8192 的谷地图；`tools/apb-re/extracted_maps/map_100000_8192.png` 是全黑占位（8192²，0.3 MB），真实小地图只有 2048²（`tex_miniMap_100000.png`）。按 `MapTextureMatchesCanvas()` 的规则 2048 ≠ 8192，强行投影会采错，所以走调色板草绿兜底（与城市一致）。要补底图，需 8192 资源，或让底图支持"整数倍缩放"并加每图白名单，避免城市误用村庄图。
- 验证走真实加载路径：`AZUR_MAP3D_LOAD=100000` + `Map3DWindow` 读 `frame.MeshFile`，未设 `AZUR_MAP3D_MESH`；截图 `.work/azm-pilot/shots/valley-realpath*.png`（宿主自截图坏，用 PrintWindow 抓窗口）。

## 2026-12-12 收尾：默认「白板」

- 默认外观改回**调色板纯色**（白板）：道具贴图、2D 底图投影默认都关。
- 想开贴图：`AZUR_MAP3D_TEXTURES=1`（道具贴图，需 textures 目录）；想开底图：`AZUR_MAP3D_MAP=1`（要求贴图宽 == world-frames 的 Canvas）。
- 两个开关都在 `Map3DHelixScene.EnsureGeometry` 里，默认关；调色板颜色见 `AlbedoFor`。
- 当前接入：200000 村庄（300m/120 万）、101000 城邦（650m/240 万）、100000 山谷（149.6MiB azm）。城市黑片、叶子 alpha、山谷底图均未处理——白板模式下都不影响。

### 白板模式的基础着色

- 调色板按 GLB 材质下标取色（`AlbedoFor` + `Palette`）：0/4 草、1 树、2 岩石灰、3 沙/路、5 点缀紫。
- 坡度着色（`EnsureGeometry` 内）：`|n.Y| < 0.55` 的三角形混入岩石灰褐（墙面/峭壁），平地保持草色；材质 3 恒亮沙色。这条让没有贴图也能分清"平地/坡面/建筑"。
- 光照：环境光 52/56/64 + 白色平行光，PBR 粗糙度 0.9 —— 对比度比之前的 96 环境光高很多。
- 想单独看某类：`AZUR_MAP3D_HIDE_MATS=...`；想整体调亮：改环境光那一行的 RGB。

## 集成收尾（2026-12-12）

- Helix 渲染器是 `Map3DWindow` 的默认后端（`AZUR_MAP3D_BACKEND=legacy` 才回退旧渲染器）；浮窗入口在 `MainWindow.SetMap3DOpen`，开关状态存 nav-tuning。
- **已删除**实验性的 GPU instancing 路径（`Vision/InstancedMeshScene.cs`、`SetInstancedMesh`、`AZUR_MAP3D_INSTANCED` 分支）：三路验证均为空白，不可用，避免死代码。
- 冒烟：`AZUR_MAP3D_LOAD=200000 AZUR_MAP3D_DEMO=100,100,45 Map3DHarness.exe out.png` → 486,366 三角、建 518ms、截图正常（`.work/helix-test/final-smoke.png`）。
- 正式 `AzurAssistant.exe` 带 requireAdministrator 清单，直接起会报 `(os error 740) 请求的操作需要提升` → 需从管理员终端/资源管理器提权启动后人工点「3D 地图」验证。
- 构建：`dotnet build AzurAssistant.sln -c Release` 0 错误（2 个 NU1900 警告，网络取漏洞库失败，与代码无关）。

### 为什么"没输出"（2026-12-12）

旧逻辑：没有游戏/没有定位结果（`LocalizationReadout.Current == null`）时 `RenderOnce` 直接返回，只写状态栏"等待定位结果…"，画布保持空白。

现在的回退：
- 无真实位姿 → 用预览位姿（村庄中心 100,100 / yaw 45 / 高 60），状态栏标「预览视角（未连接游戏，不是真实定位）」
- `AZUR_MAP3D_DEMO=x,z,yaw[,y]` 仍可覆盖预览位姿
- 自动选图拿不到 mapId 时默认 `200000`，可用 `AZUR_MAP3D_MAPID` 覆盖

### 去掉位姿箭头（2026-12-12）

- Helix 场景里的 `_arrowModel`（贴地黄色三角+尾巴）已删除；旧渲染器 `DrawPoseArrow/Project/FillTriangle/ScanRow` 也一并删除。
- 现在画面中心 **就是预测点位**：相机仍按位姿点取景（第三人称，距离村庄 180m / 城邦 420m，俯角 20°+50°×倾角），不再叠任何标记。
- 无定位时状态栏显示「预览视角（未连接游戏，不是真实定位）」，画面不会空。


### 朝向/俯仰改成选项（2026-12-12）

- 调参页原来的两个滑杆（朝向跟随 0..1、俯仰倾角 0..1）换成**单选选项**：
  - 朝向：固定正北 / 跟摄像头
  - 俯仰：正俯视 / 斜视
- 绑定在 `MainViewModel`：`ViewYawFixedNorth`、`ViewYawFollowIsCamera`、`ViewPitchTopDown`、`ViewPitchOblique`（选中写 0 或 1，立即刷新 3D 浮窗）。
- 旧的 `ViewYawFollow` / `ViewPitchTilt`（0..1）仍保留在调参模型里，兼容已保存的 nav-tuning.json；选项按 >=0.5 归到「跟摄像头 / 斜视」。


### 打开浮窗自动挂观察 + 无位姿诊断（2026-12-12）

- `MainViewModel.EnsureNavigationObserve()`：打开 3D 浮窗时，如果没有任务在跑，就自动 `StartNavigation(Observe)`（只识别、不发输入；已有任务时不打扰）。
- `Map3DWindow` 在没有位姿时每 5 秒往 `map3d.log` 写一行 `no pose: <LocalizationReadout.Note>`，用来区分「没识别到小地图 / 融合没收敛 / 任务没跑」。
- 注意：3D 地图本身不解算，位姿只来自 `NavigationTestTask.Observe` → `VisualLocalizationTracker`。

## 2026-12-13 新芽山谷（100000）融合定位资源

### 结论先说

- 100000 的真实场景是 **forestfield（森林原野 `unity_neutralfield_art` 之外的 2 km 谷地）**，不是现在 `valley-mesh.azm` 用的 neutralfield（5 km 中立原野）。`forestfield_scene.glb` 的地形网格与 `pydata/forestfield_heightmap_2048.npz` 逐点比对，高差中位 **0.54 m**（p1/p99 = -11.1 / +8.3 m），可以确认高度场来源正确。
- 现有 `city-feat-edges.bin` 的 header 是 517,127 条边 / x0=-1555 / z0=-2104 / 77×81；用 `forestfield_scene.glb` 以 6 m / 60° 重导，得到 **字节完全一致** 的 517,127 条边（sha256 `09fe04ab…`）。也就是说它本来就是山谷的特征边，只是此前被登记给了 101000。
- 因此本次交付：`valley-heightfield.bin` 来自 forestfield 高度图；`valley-feat-edges.bin` 直接复用 forestfield 边。

### 文件与生成方式

| 文件 | 大小 | 来源 / 做法 |
| --- | --- | --- |
| `assets/navigation/valley-heightfield.bin` | 4,418,444 B | `pydata/forestfield_heightmap_2048.npz`（1 m、2048²、origin (-1024, 65.9, -1024)，`source` 全 1）双线性重采样到 2 m |
| `assets/navigation/valley-feat-edges.bin` | 21,139,004 B | `forestfield_scene.glb` 导出（6 m / 60°，50 m 桶），与 `city-feat-edges.bin` 字节一致 |
| `tools/apb-re/make_valley_heightfield_forestfield.py` | — | 生成 + 校验 + hillshade 预览脚本 |
| `pydata/valley-heightfield-forestfield-preview.png` | — | 高度场 hillshade，红十字为地图中心 (11, -44) |

AZHF 网格：`x0=-1039, z0=-1094, cell=2, nx=nz=1051`，覆盖 x[-1039,1061] / z[-1094,1006]，与 8192 底图通过 `MapWorldFrame` 完全对齐；源只覆盖 [-1024,1024]，外围约 1.5% 用最近边缘值补齐（hillshade 里淡蓝色领口）。高度 0–486.1 m，中位 122.0 m，地图中心 (11,-44) 为 2.56 m（中央水涡）。

### 精度与局限

- **水平精度**：高度图原生 1 m，但 forestfield 地形网格本身约 4 m（512×512 覆盖 2048 m），2 m 落盘不会丢失源精度；边缘补齐区没有真实地形，只是防止 `HeightField.Height()` 返回 null。
- **垂直精度**：源高度与 GLB 地形中位差 0.54 m，属于重采样误差；但 heightmap 只含**地形**，不含建筑、树木、岩石。天际线用高度场时，这些地物的轮廓不会出现，靠特征边补。
- **特征边**：517,127 条世界边，6 m 最小长度 / 60° 二面角；地形被 `build_feat_edges` 跳过（避免把缓坡当边），所以山脊线主要靠 6 m 以上的陡坎/断崖。地图边缘 1 km 外仍有边，但玩家在边界附近时桶查询覆盖会变稀。
- **可用性判断**：平面锚点 (x,z) 来自小地图配准，与高度场/特征边同一世界系，**坐标锚点可用**；山谷默认 `AZUR_PANORAMA=light`（`NavigationTuning.PanoramaMode` 默认 `light`），只用高度场，因此当前 `valley-mesh.azm` 的错误不会影响默认融合。若在调参页切到 `heavy`/`auto`，或异常升级触发重型，天际线会改采样 neutralfield 三角网，**会与 forestfield 高度场冲突，天际线可能不收敛**。要彻底一致，需用 `forestfield_scene.glb` 重烘 `valley-mesh.azm`（本次未动，避免改 156.9 MB 渲染资产）。补充可行性：`forestfield_scene.glb` 全量烘 AZM 为 710 mesh / 1,910,169 顶点 / **30,460,341 展开三角**（20,138 实例）/ 65.6 MB；`MeshScene` 会实例化展开，作为 3D 常驻网格过重，不能直接替换。另可确认：neutralfield 网格在 (11,-44) 处 H≈**199.6 m**，与底图中心水面（forestfield 2.56 m）矛盾，支持“100000=forestfield”的判断。
- **已知副作用**：101000 仍登记 `city-feat-edges.bin`，而那份数据实际是山谷边；101000 的城市特征边本来就不对，本次未改（属于另一张图的历史问题）。

### 验证

- `HeightField.LoadAzHf("valley-heightfield.bin")`：1051×1051，`Height(11,-44)=2.5635`；`FeatureEdgeField.LoadAzFe("valley-feat-edges.bin")`：`SegCount=517127`，`X0=-1555, Z0=-2104, Nx=77, Nz=81`。
- `MapWorldFrame.Load("100000")`：Canvas 8192 / PxPerMeter 3.900952 / Offset (11,-44) / rot 0；`ToWorld(4096,4096)=(11,-44)`，`ToPixel(11,-44)=(4096,4096)`。
- 3D 测试壳 `dotnet build -c Release` 因主程序正在运行、`AzurAssistant.exe` 被锁（MSB3021/MSB3027），没有 kill 它；改用已编译的 `Map3DHarness.exe` + 手动复制资产到输出目录验证。
- `map3d.log`：`frame load mapId=100000 frame=ok mesh=valley-mesh.azm`；`mesh load ... valley-mesh.azm ok=True sizes=1398`；状态栏 `地图 100000 | 三角形 135,525 | 位姿 (11.0,-44.0) yaw 0.0° | 预览视角`。
- 对齐预览：`pydata/valley-heightfield-forestfield-overlay.png`（8192 底图降采样 + 垂直翻转后与 hillshade 55/45 混合），山脊/河谷与底图道路、湖泊基本重合；`pydata/valley-heightfield-forestfield-preview.png` 是纯 hillshade，红十字为地图中心 (11,-44)。
- 截图：`.work/helix-test/valley-100000-skyline.png`（近景山体 + 岩石/树/塔，最能说明渲染链路）、`.work/helix-test/valley-100000-close.png`（近景）、`.work/helix-test/valley-100000-wide.png`（远视角，地形边缘）、`.work/helix-test/valley-100000.png`（早期近景，纯绿不可读）。注意截图里的几何是 neutralfield，不是 forestfield；仅证明“100000 帧能加载、渲染链路通”。

补充：本版本的 `map3d.log` 的 `frame load` 行只打印 mapId/frame/mesh/dir，**不含 Heightfield 字段**；因此用 C# 反射直接验证了 `MapWorldFrame.Load`（hf/fe 文件名非空）、`HeightField.LoadAzHf`（1051×1051）、`FeatureEdgeField.LoadAzFe`（517,127 条）和 `new FusedLocalizer(...)`（`PanoramaSource=light`、`GroundHeight(11,-44)=2.5635`、`HasFix=True`）。这等价于 `VisualLocalizationTracker.TryCreate` 的文件存在性检查 + 融合初始化。
## 2026-12-12 深夜：定位链路打通（地图跟随）
- `Map3DWindow.ResolveMapId()` 现在**识别到的地图优先**（`LocalizationReadout.MapId`），其次 `tuning.Map3DLoad`，最后 `AZUR_MAP3D_MAPID`。
- `NavigationTestTask` 增加 `EnsureFusion(mapId)`：观测 mapId 与融合帧不同时按该图重建 `VisualLocalizationTracker`（此前固定 200000，「在新芽山谷识别到 100000 却按村庄融合」导致永远不出解，日志 `地图不一致：识别到 100000，融合图层是 200000`）。
- 诊断：`map3d.log` 里 `calib start` / `calib end OK: x,z,yaw` / `calib end 未出解` / `融合校准卡住 Xs` / `no pose: ...`；日志在 exe 同目录。
- 已知数据错配（未修，交给 frame-fix）：100000 的网格仍是 neutralfield（`valley-mesh.azm`），而其高度场是 forestfield；101000 的 `FeatureEdges` 实为山谷边。修好前 100000 只能用 `AZUR_PANORAMA=light`。

## 2026-12-13 00:52：100000 帧修正完成（资产已复制进 bin）
- `world-frames.json`：100000 → `Mesh: forestfield-mesh.azm`（22,075,330 B，201 mesh/558,897 顶点/2,423,946 展开三角，半径 300m 裁剪，`MeshScene.TryLoad` 447ms）+ `Heightfield: valley-heightfield.bin` + `FeatureEdges: valley-feat-edges.bin`；101000 → `FeatureEdges: city-feat-edges-correct.bin`（600,449 条，24,560,604 B）。
- 旧 `valley-mesh.azm`（neutralfield 错配）保留但不再被 100000 引用；`city-feat-edges.bin`（山谷边错装）保留不引用。
- 新资产已复制到 `bin/Release/.../assets/navigation/`，主程序重启即生效（无需重建）。
- 已知取舍：100000 网格只保留 300m 半径内地形，300m 外没有树石/道具；101000 的边来自 collider 网格而非美术网格，精度略低于视觉。
- 审计与验证细节：`tools/apb-re/FRAME-AUDIT.md`。

## 2026-12-13 01:15：日志判读（定位没出来 = 帧采集没跑起来）
- 新进程 01:10:31 启动（新代码生效），`frame load mapId=200000` 后 3D 窗只是预览位姿。
- 应用日志：01:10:33 自动只读观察直接失败「未找到国服或日服游戏窗口」；01:12:01 手动启动卡在「正在获取游戏画面」后无后续日志 —— 帧采集在读第一帧时挂住，导航观察/融合根本没开始。
- `map3d.log` 里的 `提交 0.0ms` 是 3D 浮窗被游戏窗口遮挡时 WPF 不再合成 D3DImage 的正常现象（状态条因此冻结在预览位姿），不是渲染错误。
- 结论：当前卡点在 **帧采集（CapturePreviewService / WindowsGraphicsFrameSource）**，不在融合算法；高度场/特征边/网格的离线验证此前已通过。

## 2026-12-13 01:23：采集/窗口健壮性
- `GameWindow.FindIfPresent` 增加「最近一次成功窗口」缓存：游戏切场景/加载时主窗口短暂隐藏，不再误报「未找到国服或日服游戏窗口」（`LastKnownAlive()` 只在句柄仍有效时兜底）。
- `CapturePreviewService.ReadAfterAsync` 增加 8 秒无新帧超时；`Map3DWindow` 每 15 秒自动重试只读观察（`auto observe` 写入 map3d.log）；`EnsureNavigationObserve` 写 `observe request` 便于日志定位。

## 2026-12-13 01:33：山谷不出坐标的根因方向
- 实时定位显示「观测 453 次，带坐标 0 次」：`NavigationRecognizer.LocateMinimapAsync` 在 100000 上始终给不出 `Position`（诊断「小地图地形证据不足」），融合定位因此从未被调用。
- 地图 200000 能出坐标；100000 的 DEM 资产是 `valley-terrain-detail.bin`（AZTD v1，1365×1365），怀疑仍是旧 neutralfield 地形，和 forestfield 对不上 → 地形配准失败。
- 已派子智能体 `valley-minimap` 做离线审计：解析 AZTD、与 8192 底图/forestfield 高度场对齐核验，若确认错配则重建 `valley-terrain-detail.bin` 并反射验证。

## 小地图降级位姿（2026-12-13）
树林里地平线被挡时天际线长期拒解，但小地图坐标已经识别出来。`VisualLocalizationTracker.Calibrate`
现在在这种情况退化成「小地图定位」：平面 (x,z) 用小地图配准、朝向用小地图箭头、高度/俯仰用键鼠积分，
并照常 `PublishPose(..., "小地图")`，所以实时定位和 3D 地图都能动起来。状态条会显示「定位来源：小地图」。

## 构建 / 运行
- 构建：`dotnet build AzurAssistant/AzurAssistant.csproj -c Release`（exe 被占用时先关掉 AzurAssistant）。
- 运行需要管理员权限（`requireAdministrator`）。
- 诊断日志：`bin/Release/.../map3d.log`（3D 地图）与 `logs/AzurAssistant-YYYY-MM-DD.log`（应用）。

- 小地图箭头拿不到朝向时（facing 为 null）也用键鼠积分朝向顶上，保证失败分支始终会发布「小地图」位姿。

## 自测（无游戏，M02928 之后）
`.work/pose-test` 是个无界面小工程：对 100000/200000 各建一次 `VisualLocalizationTracker`，
喂一条「只有小地图坐标、没有箭头朝向」的观测，等 400ms 读 `LocalizationReadout.Current`。
2026-12-13 结果：两条都拿到 `src=小地图（朝向用积分）`，坐标有效（100000 得到 x=-782.7 z=698.4，
高度取自高度场 y=77.0）。说明发布链路不再依赖融合/天际线。

## 定位配准方式（识别模型）与可选模型包

「定位调参」页新增「识别模型（定位配准）」卡片：

- **地形相关 + 天际线（推荐）**：默认。小地图坐标 + 天际线 + 特征边融合，抗遮挡、可给高度/俯仰；单次校准约 0.5–1 s、单核 10–20%、内存约 300 MB。
- **仅小地图（省 CPU）**：只信小地图配准，跳过天际线与特征边；几乎不占 CPU、内存约 120 MB，但在树林/遮挡下精度差、无高度。

对应配置键：`NavigationTuning.LocateMatcher`，取值 `hybrid`（混用，默认；与旧值 `terrain` 等价）/ `skyline`（仅天际线+特征边，精修成功才发布位姿）/ `minimap`（仅小地图，省 CPU），落盘 `nav-tuning.json`，改完立即生效。

AI 视觉模型：当前版本未提供（界面里是禁用项），接入前不放出可点选项。

### 可选定位模型包（locate-model-pack.zip）

内置 2 m 高度场/特征边已经够用；模型包用于（a）把高度识别切到 1 m，（b）不重发程序就更新某张地图的配准数据。

高度识别档位（定位调参页「高度识别」）：`NavigationTuning.HeightQuality`（`fast` / `high`，落盘 `nav-tuning.json`，默认 `high`）。

- `high`：优先用模型包里的 1 m 高度场（文件名含 `heightfield-hi`，如 `valley-heightfield-hi.bin`）；没装包或包里没有就从内置 2 m 回落。
- `fast`：只用内置 2 m 高度场，不依赖模型包。

开销参考：高精度 1 m 需下载 17.7 MB 高度场（包内）；常驻内存约 +34 MB、首次加载约 +0.3 s；快速 2 m 零下载、内存约 9 MB。档位改完立即生效，下一次校准按新值重建。

- 安装目录：`<exe>/assets/locate-models/<mapId>/`，内含 `manifest.json` + `*.bin`（2 m 高度场、1 m 高度场、特征边）。
- 清单格式：`{"schemaVersion":1,"name":"...","version":"...","files":["xxx-heightfield.bin","xxx-feat-edges.bin"]}`（键名大小写不敏感）。
- 下载源：GitHub Release 最新版附件 `locate-model-pack.zip`（`https://api.github.com/repos/1848639272/AzurAssistant/releases/latest`）。
- 打包：`python tools/apb-re/make_locate_model_pack.py` 生成 `.work/locate-model-pack.zip`（约 38.2 MB，含山谷 1 m 高度场）。
- 开销：磁盘约 38 MB（山谷 2 m + 1 m + 特征边、城邦一套）、首次加载 +0.5–1 s。

### 发版与自测

1. 打包：`python tools/apb-re/make_locate_model_pack.py` → `.work/locate-model-pack.zip`（约 38.2 MB）。
2. 发版：在该仓库的 GitHub Release 上传为附件，文件名必须是 `locate-model-pack.zip`；「下载模型包」读 `releases/latest` 的 `assets[]`。
3. 本地自测不依赖 GitHub：设环境变量 `AZUR_LOCATE_PACK_URL=file:///C:/path/locate-model-pack.zip`（也支持 http(s)），按钮会直接取这个 zip 并安装。
   也可以直接用页面上的「从本地安装…」选 zip——这台机器的 .NET/schannel 握手失败时这是唯一可用路径。
4. 仓库回退：先查官方 `1848639272/AzurAssistant` 的 `releases/latest`，没有 `locate-model-pack.zip` 再查 `PYH0200717/AzurAssistant`；两边都查不到时把原因一起显示。
5. 安装结果看 `assets/locate-models/<mapId>/` 是否出现 `manifest.json` + `*.bin`；定位会让 `map3d.log` 出现「融合定位使用定位模型包：<mapId>（高度精度 高精度 1 m…/快速 2 m…）」。

## 模型包下载：暂停 / 断点续传 / 打开目录（2026-12-13）

- 进度条右侧新增两个按钮：`暂停`（下载中显示，暂停后变 `继续`）与 `打开目录`（始终显示，目录不存在会先创建）。
- 暂停保留断点文件 `%TEMP%\locate-model-pack.part`；`继续` 用 HTTP `Range: bytes=<已下>-` 从断点续传，服务器返回 200 时自动改为整包重下（GitHub Release 走 S3，支持 206）。
- 下载成功并安装后会删掉 `.part`；安装失败或取消时保留，便于再次续传。
- 相关实现：`Runtime/LocateModelPack.cs`（`PartialPath` / `PartialBytes` / `DownloadAndInstallAsync`）、`UI/MainViewModel.cs`（`IsModelPackPaused` / `PauseModelPackText` / `TogglePauseModelPack` / `EnsureModelPackDirectory`）、`UI/MainWindow.xaml.cs`（`OnPauseLocateModelPack` / `OnOpenLocateModelPackFolder`）。

## 下载边界（2026-12-13 修正）

- **内置、不下载**：每张地图的高度场、特征边、三角网（`assets/navigation/`）；`world-frames.json` 的 `HeightfieldHigh` 指向 1 m 高度场（100000=`valley-heightfield-hi.bin`，缺图的图自动回落 2 m）。
- **需要下载的只有 AI 视觉模型**：Release 附件 `ai-locate-model.zip` → 解到 `assets/ai-model/`（`manifest.json` + 模型文件）。
- UI：「识别模型」里 AI 项装好后才可点；下载/暂停/打开目录/从本地安装都在 AI 那一行下面；「定位精度」不再依赖任何下载。
- 打包脚本：`tools/apb-re/make_ai_model_pack.py`（读 `.work/ai-model/`，产出 `.work/ai-model-pack.zip`）。
- 旧的 `Runtime/LocateModelPack.cs` 仅作历史保留，界面已不再使用；下载实现（Range 断点续传）迁到 `Runtime/AiModelPack.cs`。

## AI 深度模型（高度/俯仰求解，可选）

来源与参考项目：`tools/apbettermap-up176`（APbetterMap，Python）。本仓移植其两段实现：

| Python（参考） | C#（本仓） | 说明 |
| --- | --- | --- |
| `bsm/depth_estimate.py` | `Vision/DepthEstimator.cs` | Depth Anything V2（ViT-S, ONNX）→ 相对深度图；392×392、ImageNet 归一化、4 线程 CPU |
| `bsm/z_solver.py` | `Game/Navigation/ZAxisSolver.cs` | 渲染-比对：扫描 (y,pitch,scale)，只渲染中央竖剖面的“预期地面深度”，稳健 log 中位误差取最优 |

- 模型内置：`assets/ai-model/depth_anything_v2_vits.onnx`（27.5 MB）+ `manifest.json`，随构建复制到输出目录。
- 用法：定位 → 识别模型 → 「AI 深度模型（内置 ViT-S）」；小地图给平面 (x,z)，深度模型给高度/俯仰，发布位姿来源显示「AI 深度」。
- 兜底：模型缺失或求解失败（valid < 12 / 无候选）→ 记说明并回落「混用」（地形+天际线）。
- 注意：Depth Anything 输出是**相对逆深度**（大=近），而渲染剖面是距离（大=远）。方向不做硬编码：两种方向都比一次，取误差更小的一侧（`ZAxisSolver.Solve` 内）。
- 实测（本机 CPU）：1081×637 画面推理 ≈ 0.5 s；高度场求解 ≈ 10–20 ms。节流 3 s，后台线程执行，不阻塞观测循环。

## AI 深度整图比对（2026-12-13 下午）

- 新增 `Vision/DepthMatcher.cs`：小地图给平面 (x,z)，在 yaw/pitch/离地高度上夹逼搜索；
  用高度场按候选视角渲染 44×26 的深度图，与 AI 深度模型整图比对（5/95 分位归一化，误差=平均绝对差+未命中惩罚）。
  粗搜 (yaw ±18°/9 档、pitch 12–56/9 档、高度 0–12 m/5 档) 后细搜 ±2°/±1 m。
- `VisualLocalizationTracker.ScheduleDepthSolve` 改为优先整图比对，失败回落 `ZAxisSolver` 剖面法；
  位姿来源标注「AI 深度整图」/「AI 深度剖面」。
- 实测（1081×637 真机帧 + valley-heightfield 1m）：深度 730 ms/次，比对 270–580 ms/次，
  误差 0.13–0.36（随位置单调变化，可用于选优）；默认 matcher 改为 `ai`。

## 天际线弃用 + GLB 入资源（2026-12-13 12:00）

- 天际线/特征边比对**弃用**：`VisualLocalizationTracker` 非 AI 分支改为「仅小地图」发布（平面 + 积分高度），
  不再跑 `FusedLocalizer.Calibrate` 的天际线求解；UI 识别模型只剩两项：`AI 深度整图比对（推荐）` / `仅小地图（省 CPU）`，
  `LocateMatcher` 默认 `ai`。
- GLB 打包：`assets/navigation/glb/forestfield_scene.glb`（91,821,480 B，md5 76d4b0227423d2303b2361befc15f146，
  即 pydata 原本的 forestfield_scene.glb）；`<Content Include="assets\**\*">` 自动随构建/发布复制，输出体积 +92 MB。


## 特性匹配自检（2026-12-13 12:35）

- `Vision/FeatureMatcher.cs`：自己按 BT.601 转灰度（`r*77+g*150+b*29>>8`）再喂 ORB。
  之前用 `Mat.FromPixelData(CV_8UC4)` / `Marshal.Copy` 在这台机器上均值恒为 0、ORB 0 角点，
  换 1 通道 `CV_8UC1` 的 `Mat` 后正常。
- 自检：真实截图旋转 10° 后 → `rot=9.76° scale=1.145 matches=92 ok=True`（`.work/depth-match-test`）。
- 帧间结果只在「仅小地图」分支发布到实时定位备注：`帧间特征：旋转 …° 缩放 …（匹配 N）`，2 s 节流。

## 三.js 后端（AZUR_MAP3D_BACKEND=three，默认）

- 页面：`assets/three/index.html`（three r160 + GLTFLoader/OrbitControls/RoomEnvironment），importmap 把 `three` 指到 `/three/three.module.js`。
- 加载：`Map3DWindow.InitThreeAsync` 建 WebView2，`SetVirtualHostNameToFolderMapping("app.assets", <exe>/assets)`，导航 `https://app.assets/three/index.html`；地图 GLB 走 `https://app.assets/navigation/<GlbFile>`。
- 桥接：C# 每帧 `map3d.setPose(x,z,y,yaw,ground,pitch)`；换图 `map3d.loadScene(mapId,url)`；滚轮 `map3d.setDistance(d)`。
- 观感：ACES 色调映射 + RoomEnvironment IBL + 2048² PCFSoft 阴影 + fog；按 GLB 材质顺序套 8 色调色板。
- 手动视角：OrbitControls 拖拽/滚轮；用户拖动后 2.5 s 内不抢镜头（`lastUserInput`）。
- 回退：`AZUR_MAP3D_BACKEND=helix`（Helix/D3D11 版）或 `legacy`（自研离屏管线）。
- 已知：WebView2 在 DSH 沙箱里初始化报 `0x8000FFFF E_UNEXPECTED`（子进程被限制），真机由用户启动正常；用户数据目录固定在 exe 旁 `three-data/`。

## 渲染对比求高度（原型验证，2026-12-13）

脚本 `tools/apb-re/render_compare_demo.py`：同一 (x,z,yaw,pitch) 下扫相机高度 h，
用 GLB 轮廓边投影图与参考帧边做 trimmed chamfer，取最小值为高度估计。

自测结果（参考帧 = 同一 GLB 真值高度渲染）：

| 场景 | 位姿 | 真值 h | 恢复 h |
|---|---|---|---|
| 夏露露村 village_scene.glb | (100,100) yaw45 pitch35 | 12m | 12.0（0.000） |
| 夏露露村 | (-120,60) yaw200 pitch20 | 8m | 8.0 |
| 夏露露村（±1px 抖动 + 20% 外点） | 同上 | 12m | 12.0（0.071） |
| 弗利斯城邦 forestfield_scene.glb | (194,432) yaw30 pitch30 | 20m | 20.0 |

误差曲线在真值处最尖（12m→0.000，14m→0.077，8m→0.090），2m 步长可辨识；
下一步是把它移植进 C#（Patch 投影 + chamfer）并在真机画面上与小地图高度 A/B。

### C# 移植（渲染对比）
`Vision/RenderCompare.cs` + `GlbMeshScene.BuildRenderPatch()`：按圆心取附近实例，焊接顶点、
算面法线/面心与边邻接，投影成轮廓线段后做 trimmed chamfer。
验证（`.work/rendercompare-test`）：村庄 (100,100) yaw45 pitch35 真值 12m → 恢复 12.0；
(-120,60) yaw200 pitch20 真值 8m → 恢复 8.0；patch 构建约 4s（420m 半径、144 万顶点、382 万边），
单次投影约 3 千条线段，可用于低频高度复核，不适合每帧。
