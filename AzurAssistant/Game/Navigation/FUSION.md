# 融合定位（天际线 + 特征边）

天际线给 **yaw**（强），大模型特征边给 **pitch / height**（强），键鼠积分维持帧级连续。
两路在同一帧上互补，正好覆盖各自的退化维度。

```
截图 ─┬─ 小地图 SIFT ──▶ (x,z)                    [已有]
      ├─ 天际线 ──────▶ yaw（+pitch/height 初值）   SkylineLocalizer / SkylineSolver
      ├─ 特征边投影 ──▶ pitch/height 精化           FusedLocalizer + FeatureEdgeSolver
      └─ 键鼠积分 ────▶ 帧级连续追踪                InputOdometry
```

## 代码位置

| 文件 | 作用 |
| --- | --- |
| `Vision/FeatureEdgeField.cs` | AZFE 特征边库（加载/查询空间桶） |
| `Vision/FeatureEdgeSolver.cs` | 特征边投影 + 方向感知 trimmed chamfer + (pitch,height) 分层搜索 |
| `Vision/ScreenEdges.cs` | 截图 Canny 边缘 + Sobel 切向提取（喂给 chamfer） |
| `Game/Navigation/FusedLocalizer.cs` | 融合求解器：天际线解 yaw → 特征边精化，输出 `FusedPose` |
| `Game/Navigation/SkylineLocalizer.cs` | 天际线校准 + 全景 + 键鼠积分（被融合器复用） |

## 用法

```csharp
var fused = new FusedLocalizer(
    "assets/navigation/city-heightfield.bin",
    "assets/navigation/city-feat-edges.bin",
    startX, startZ);

fused.MoveTo(x, z);                       // 小地图配准给出的平面位置
if (fused.ShouldCalibrate(nowMs))         // 默认 500ms；特征边搜索约 0.5-1s，建议 ≥1000
{
    var pose = fused.Calibrate(frameBgr); // pose.Yaw / pose.Pitch / pose.Height
}
fused.Turn(degrees); fused.Advance(dt);   // 帧级积分
```

`Calibrate` 的流程：

1. `SkylineLocalizer.Calibrate` 解 `(yaw, pitch, height)`；
2. 同一帧 `ScreenEdges.FromFrame` 提取边缘点（≤2000 点）；
3. 在 yaw 固定、pitch/height 限定于天际线初值附近的窗口内做粗搜(9×9)→细搜(5×5)；
4. 残差 ≤ `FeatureAcceptPx`（默认 8px）才采纳特征边的 pitch/height，否则退回天际线结果；
5. 用融合结果重置 `InputOdometry`（清漂移）。

天际线失败（纯天空/高空）时退化：用当前积分朝向作 yaw、用地面以上全量程搜特征边；
特征边也不可信则返回 null，保持积分位姿。

## 特征边数据（AZFE）

由 `tools/apb-re/export_azfe.py` 从 GLB 预计算：世界长边（≥6m）∩ 二面角（≥60°），
按 50m 空间桶建索引。

```
"AZFE" | int32 ver=1 | int32 nSegs
float64 x0, z0 | float64 cell | int32 nx, nz
int32 bucketStart[nx*nz+1] | int32 cellSegs[total]
float32 segs[nSegs*6]      // x0,y0,z0,x1,y1,z1
float32 dirs[nSegs*3]      // 水平方向单位向量 (dx,0,dz)
```

城市图实测：517127 段，2702 个实例，桶 77×81（cell=50m），文件约 20MB。
`city-feat-edges.bin` 放在 `assets/navigation/`（随 `assets/**` 打包）。

重新生成：

```
cd tools/apb-re
python export_azfe.py --glb pydata/forestfield_scene.glb --out ../azur-build/AzurAssistant/AzurAssistant/assets/navigation/city-feat-edges.bin
```

## 关键参数

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `Radius` | 200 m | Patch 半径；越大越稳、越慢 |
| `MinLenPx` | 20 px | 屏幕投影短于此的边丢弃 |
| `VFovDeg` | 30° | 竖直视场，必须与游戏一致 |
| `DirThreshDeg` | 30° | chamfer 方向一致性阈值 |
| `KeepRatio` | 0.4 | trimmed chamfer 取最近 40% |
| `MaxPoints` | 2000 | 截图边缘点上限 |
| `MaxProjected` | 0 | 投影线段上限；密集场景（>2000 条）建议设 800–1200 抑制地形退化 |
| `FeaturePitchHalfSpan` | 8° | 以天际线 pitch 为中心的搜索半宽 |
| `FeatureAcceptPx` | 8 px | 采纳特征边解的门槛 |

## 性能（本机实测）

| 环节 | 数值 |
| --- | --- |
| AZFE 加载 | ~0.4s（20MB） |
| Patch 查询 | <1ms |
| 单次 (pitch,height) 评估 | 投影 5–20ms + chamfer 20–80ms（视段数） |
| 完整 9×9 + 5×5 搜索 | 0.3–6s，典型 0.5–1.5s（城市密集区偏慢） |

对比 Python 版（同输入 9.94s）约 18× 提速。低频校准（≥1s 一次）可接受。

## 验证

`tools/azur-build/AzurAssistant/_verify` 是独立控制台工程（不依赖 OpenCV / WPF）：

```
dotnet run --project _verify -c Release -- --azfe <azfe> --fixture <dir>    # 单例，逐位对齐
dotnet run --project _verify -c Release -- --azfe <azfe> --cases <dir>      # 多例稳健性
dotnet run --project _verify -c Release -- --azfe <azfe> --cases <dir> --cap 800
dotnet run --project _verify -c Release -- --azfe <azfe> --cases <dir> --landscape out.json
```

夹具由 `tools/apb-re/make_fixture.py` / `make_cases.py` 生成（`points.bin`: float32 n×3 = x, y, dir）。
`dump_landscape.py` + `compare_landscape.py` 用于逐格对比 C# 与 Python 的误差地形。

结果（golden 用例）：真值 chamfer 0.000px，pitch=15.000、height=131.423、err=0.000px，533ms，PASS。

## 已知限制

- **密集场景地形平坦**：当 Patch 投影出数千条线段时，几乎任何位姿的 chamfer 都很小，
  argmin 不可靠（合成夹具里出现过 4° / 26m 的偏移）。对策：`MaxProjected` 限制投影数、
  用天际线初值收窄搜索窗、只在残差足够小时采纳。
- 特征边是**建筑物**换来的，纯自然地形（树林、山体）上退化。
- 方向来自截图 Sobel，运动模糊/低分辨率会放大切向误差。
- 未做遮挡处理：屏幕上的 UI、角色模型会带来外点（chamfer 的 trimmed 部分吸收一部分）。

## 接进导航管道（本轮）

新增两个文件，把融合定位挂到已有的观测循环上，不改 `NavigationSession` 的识别逻辑：

| 文件 | 作用 |
| --- | --- |
| `Game/Navigation/MapWorldFrame.cs` | 地图底图像素 ↔ 世界米（含底图旋转）；数据来自 `assets/navigation/world-frames.json` |
| `Game/Navigation/VisualLocalizationTracker.cs` | 观测驱动：`OnObservation` 立刻返回，后台线程降频跑 `FusedLocalizer.Calibrate` |

接线点：`Features/NavigationTest/NavigationTestTask.cs` 的 `Observe` 回调——每次识别出坐标后
`fusion.OnObservation(observation)`，`Observe` 循环每 3s 打一行 `fusion.Describe()`。
挂上后 `NavigationSession` 的每次观测都会顺带更新融合位姿（`LastPose` / `PoseUpdated`）。

```json
// assets/navigation/world-frames.json（200000 夏露露村）
{ "Canvas": 2048, "PxPerMeter": 5.851429, "OffsetX": 20.0, "OffsetZ": -2.289,
  "RotationDeg": 180.0, "Heightfield": null, "FeatureEdges": "village-feat-edges.bin" }
```

`Heightfield` / `FeatureEdges` 为 `null` 时跟踪器自己跳过（只记日志），不会拿错图凑数。
当前 200000 用的是 `village-heightfield.bin`（见下节，粗糙但能跑）+ `village-feat-edges.bin`。
`YawOffsetDegrees`（小地图箭头朝向 − 融合 yaw）用于反查底图旋转是否填对：稳定偏差 ≈ 常数就说明 `RotationDeg` 要改。

换算自检：

```
dotnet run --project _verify -c Release -- --mapframe 200000
```

## ⚠ 资产坐标系不一致（当前阻塞）

实测三套数据不是同一片地：

| 数据 | 实际是哪 | 证据 |
| --- | --- | --- |
| 应用导航的图 | 夏露露村 200000，2048² | `layout.json` 的 `MapId`/`Width` |
| `city-heightfield.bin` | 弗利斯城邦 101000 | `convert_heightfield.py` 默认输入 `heightfield_101000.npz`；网格 1151×1111/2m、高度 119.9–463.9m，与新芽山谷 npz 不重合 |
| `city-feat-edges.bin` | 新芽山谷 100000 | 由 `forestfield_scene.glb` 导出；`world_planes.json` 里 100000 的 border 是 `tex_airwall_forestfield_01` |

定量：新芽山谷 GLB 节点 77% 落在高度场范围内，但 `h − glbY` 中位数 +181m、GLB y 与高度场 h 相关系数 **−0.127**
→ 两张图只是范围重叠，不是同一地形。

村庄高度场已用「方案 2」临时补上：`tools/apb-re/make_village_heightfield.py` 把 `charluluvillage_scene.glb`
的 257 万三角面栅格化成 2m 网格（540×549，覆盖 90%，屋顶=天际线，未覆盖格填地面 -18.1m 附近的 10% 分位），
输出 `assets/navigation/village-heightfield.bin`（1.2MB）。它**不是官方地形碰撞体**，海拔只有相对形状可信；
等抽出 `ast_terrain_*_collison` 瓦片后应重生成。下一步二选一：

1. **抽村庄地形**：`extracted_scene/charluluvillage` 目前只有道具，缺 `ast_terrain_*_collison` 地形瓦片
   （`containers_terrain_summary.json` 里有 `unity_charluluvillage_art` 条目，说明包在本地游戏目录里），
   抽出后跑 `bricks_to_heightmap.py` 同款流程 → `village-heightfield.bin`；
2. **先用建筑代替地形**：把 `charluluvillage_scene.glb` 的三角面栅格化成 2m 高度场（屋顶=天际线），
   平地部分填地面高度。精度低但当天能用。

`village-feat-edges.bin` 已导出（`export_azfe.py pydata/charluluvillage_scene.glb`）：5439 条世界边、17×15 桶、0.21MB。
边少是因为村庄 GLB 只有道具（局部长边 1910 条/19 个 mesh），没有地形与大体量建筑。

## 天际线掩码与软判据（遮挡 / HUD 鲁棒化）

实机截图验证发现的天际线问题：`ExtractHorizon` 逐列取「天空色 → 非天空色」的第一个转变，
没有任何遮挡防护。骑乘巨兽横在画面上时，轮廓占了 120 列中的 105 列且形状平滑，
求解器把它当成山脊，解出 yaw=106.0° / pitch=10.8° / h=86.8m / err=3.1px —— 残差很“漂亮”，
位姿完全是错的。残差小只说明「拟合得好」，不说明「拟合到了地形」。

### 判据分层

| 层 | 判据 | 实现 | 处理的遮挡 |
| --- | --- | --- | --- |
| L0 | HUD 固定掩码（像素级跳过 + 整列停用） | `Vision/HudMasks.cs` → `SkylineLocalizer.IgnoreRects` | 小地图、功能图标、队伍面板、任务列、底部状态栏 |
| L0 | 屏幕中央低权重（软判据，非一票否决） | `SkylineLocalizer.CenterColumnWeight`（默认 0.25；用软框时置 1.0 避免双重降权） | 角色/坐骑常驻的中央区 |
| L0 | **遮挡物软框**（框心 0、边缘 ramp、框外 1） | `Vision/OcclusionMask.cs`：`SoftBoxMask` + `CompositeMask` | 巨兽/坐骑本体；框外露出的地形照常判定 |
| L0 | 转变行太靠上 / 上方天空太短 → 弃列 | `minRowRatio=0.10`、`minSkyRun=6` | 贴镜头的遮挡物顶边 |
| L2 | 有效权重下限 → 拒绝出解 | `MinValidWeight=40` | 大面积遮挡（画面被吃掉一半） |
| L2 | 左右两侧残差分裂 / 离群列过多 → 拒绝 | `SkylineSolver.CheckConsistency` | 只遮一侧的遮挡物 |

### 权重语义

`HorizonObservation(Row, Valid, Weight)`：`Weight=1` 正常、`0` 禁用、中心列 `0.25`。
求解器用**加权中位数 / 加权 MAD**（`WeightedMedian`/`WeightedMad`），拒绝阈值也按权重和算。
旧签名 `Solve(float[] row, bool[] valid, ...)` 保留，内部包一层 `Weight=1`。

### 参数

| 参数 | 位置 | 默认 | 说明 |
| --- | --- | --- | --- |
| `IgnoreRects` | `SkylineLocalizer` | `HudMasks.ForFrame(w,h)` | null = 不启用掩码 |
| `CenterColumnWeight` | `SkylineLocalizer` | 0.25 | 0 = 完全忽略中心，1 = 同权 |
| `MinValidWeight` | `SkylineLocalizer` | 40 | 低于此值直接拒绝出解 |
| `halfSplitMaxPx` | `CheckConsistency` | 12.0 | 左右中位残差允许差 |
| `outlierFractionMax` | `CheckConsistency` | 0.6 | \|残差\|>8px 的列占比上限 |

### 自检（`_verify`）

```
--sky <png>           真实截图：带掩码提取 + 加权求解 + 一致性校验，输出权重和/拒绝原因
--skysynth clear      合成天际线（已知 yaw=37° pitch=8° h=60m），必须解回原值
--skysynth occluder   同图叠加平滑遮挡条，记录当前判据的极限
```

结果：

| 用例 | 结果 |
| --- | --- |
| `--skysynth clear` | yaw=37.0° / pitch=8.1° / h=60.0m / err=0.28px，一致性通过（提取基线中位 0.28px） |
| `--sky icy_night.png`（骑乘巨兽实机帧） | 有效列 41/120、权重和 22 < 40 → **拒绝出解**（改前会自信输出 106°/86.8m） |
| `--azfe city-feat-edges.bin --cases` | 2 PASS / 2 FAIL，与改动前一致（未回归） |

### 软框：框住会动的遮挡物，只判它露出来的部分

`IOcclusionMask` 把「哪些像素不算数」抽象成两级：

- `IsBlocked(x,y)`：硬跳过——既不当作天空，也不触发「天空→地形」转变（HUD 面板、模板死区）。
- `WeightAt(x,y)`：软权重——0 = 完全不采信，1 = 同权。`SoftBoxMask` 就是「软框」：框心 `CoreWeight`，
  向外经 `RampFraction` 过渡到 1；**它从不硬跳过**，所以框内露出来的地平线仍然参与解算，只是权重低。

`CompositeMask` 把 HUD 矩形与遮挡软框求交（任一硬跳过即跳过、权重取最小）。
`VisualLocalizationTracker.BuildOcclusionMask` 的默认组合：HUD 硬跳过 + 中央软框
（`x∈[0.30,0.70]w, y∈[0.15,0.60]h`，核心 0.15、过渡 10%）。

框从哪里来（三种，按成本从低到高）：

1. **模板**：坐骑/角色与相机刚性绑定，屏幕位置基本固定，出品时打一张保守掩码图（或直接写矩形）即可。
2. **运动累计**：连续帧做绝对差，转向时纹丝不动的那块像素就是「贴着相机的物体」，累积成软掩码。
3. **颜色/轮廓团块**：按色相分离巨兽本体，取连通域包围盒外扩 margin 当软框（换白色坐骑时失效）。

验证（`--skysynth masked`）：同一张合成长空图，在真实地平线上压一条 28% 宽、18% 高的遮挡条，
软框按遮挡条位置给出（框心 0）——

```
[masked] 权重和 53（有效列 78）
解算：yaw=37.0°（真 37） pitch=8.1°（真 8） h=60.0m（真 60） err=0.34px  一致性：通过
```

也就是说：**框对了，框外露出的地形足以把位姿解回来**。反过来，框太大（遮挡条 60% 宽）时权重和掉到 40 以下，
直接拒绝出解——这是刻意的保守行为，不是失败。

#### 运动累计：让「框」自己长出来

软框要人给，难看的是坐骑换装、巨兽变形之后框就不对了。运动累计把这件事变成自标定：

- **前提**：两次观测之间相机真的转了（`MinYawDeltaDegrees = 8°`）。不转时无法区分「屏幕固定」与「世界没动」，直接跳过。
- **判据**：同一屏幕格子在两帧间灰度差 < 6 视为「没动」，> 25 视为「世界在动」（阈值高于压缩噪声与天空颗粒）。
- **填空**：遮挡物内部可能整块同色（灰度差接近 0），所以按行把「被两个动格夹住的静段」填成遮挡；
  静段跨度超过屏宽 25%（`MaxHoleFraction`）就不填——那种大块通常是海面/雪原这类远景。
- **天空排除**：用**上一帧**的地平线观测，地平线以上的格子不参与累计。这一条很关键：天空本来就与转向无关，
  不排除的话整片天空会在两帧后变成"遮挡物"。
- **衰减**：每帧乘 0.995，掉到 0.35 以下归零，于是世界转回去、坐骑换位后估计会自己消退。

权重映射：静态度 `s` → 权重 `max(0.02, 1 - s)`（`s < 0.5` 时权重 1）。它不是二值掩码，而是随静态度连续变化的软权重。

自检（`--motionmask`：两帧合成图，相机 37° → 49°，中央压一条与屏幕刚性绑定的遮挡条）：

```
遮挡条静态度 0.60（权重 0.40），侧面地形静态度 0.00（权重 1.00）
[motion] 权重和 76（有效列 76）
解算：yaw=48.5°（真 49） pitch=7.5°（真 8） h=51.8m（真 60） err=0.91px  一致性：通过
```

值得注意的是 `h=51.8m`（真 60）：遮挡条压掉了中部一段地平线，可用列只剩 76 条，高度解就开始偏低——
这仍然比"拿遮挡边当地平线"强，但它说明**遮挡面积变大时要靠时间维（多帧）而不是硬解**。

### 已知极限

平滑遮挡物若覆盖 >50% 宽度、且边缘恰好贴着真实地平线，**单帧几何上不可分**：
求解器可以用 pitch/height 互换把这条边拟合成“更远/更矮的地形”，残差依旧 <1px。
`--skysynth occluder` 就是这种情形（解出 yaw=19.5°，一致性判据没拦住；换成 `masked` 给对软框则回到真值）。
真正可靠的信号是**时间维**：坐骑刚性绑定相机，它的轮廓在屏幕上几乎不动，而真实世界随转向移动。
下一步（L3）在 `VisualLocalizationTracker` 里比两帧轮廓：轮廓位移 <2px 而 yaw 变了 >10° → 判定为遮挡。

## 高度场 vs GLB 网格：天际线一致性验证（2026-12-12）

问题：「高度场会不会把天际线压平，导致 yaw/pitch/height 系统性偏？」

做法：**不靠合成图，直接用 GLB 网格当真值**。

1. 用 `glb_renderer.GlbScene` 读 `charluluvillage_scene.glb`，把 2186 个节点的网格全部变换到世界坐标，得到 **2,191,453 个顶点**。
2. 对某个相机位姿 (x,z,yaw,pitch=8°,height=60m)，C# 侧 `--dumpsky x,z,yaw,pitch,height,1280` 导出高度场天际线每一列的屏幕行（`HeightFieldPanorama.Build` + `SkylineSolver.RenderSkyline`）。
3. Python 侧把每个顶点按同一投影算到列 u、仰角 e，每列取最大仰角 → 网格真值行。
4. 两者逐列比，换算成角度差。

结果（6 个位姿、7674 列，`tools/azur-build/.../_verify` + `.work/verify_glb/compare.py`）：

```
Delta 仰角 中位 -0.49°    |Delta| 中位 0.61°    |Delta| p90 4.33°    最大 44.6°
  yaw   0 -> -0.41°  p90 1.46°
  yaw  37 -> -0.40°  p90 2.97°
  yaw 120 -> -2.78°  p90 8.23°   (城楼/高塔密集方向，最差)
  yaw  45 -> -0.35°  p90 3.49°
  yaw 200 -> -0.41°  p90 4.56°
  yaw 300 -> -0.39°  p90 1.70°
```

对比曲线：`.work/verify_glb/cmp_-30_-61_37.png`（红=高度场，绿=GLB 网格），两者在整条水平线上基本重合。

**结论：高度场天际线没有系统性压平**。中位偏差 0.6°（约 15px@k=24），极端方向 2–8°；
残余来自三处可解释误差，而不是模型错：
- 网格真值用「顶点最大仰角」近似，不是三角形求交，会**高估**地平线（树冠、栏杆顶点），所以 Delta 恒为负；
- 高度场 2m 栅格把细高物体（塔尖、旗杆）抹平，高估方向相反；
- `RenderSkyline(height)` 的 `height` 是**绝对 Y**（表 `_heights = ground..ground+300`）。
  应用内口径是统一的：`SkylineLocalizer` 构造时 `_odom.Reset(x, z, 0, ground)` 就把 `Height` 种成绝对高度，
  `FusedLocalizer` 的搜索区间也用 `Math.Max(ground, sky.Height - half)` —— **不是 bug**。
  我中途一度按 `ground+60` 放网格相机，得到 −0.78° 的系统偏差；改成与 solver 相同的绝对 60m 后降到 −0.49°，差额就是这 3.3m 地面高。

### 两条踩坑记录（重要）

1. **相机模型必须和 C# 一致**：`SkylineLocalizer.FovV = 30°` → `fovH = 2*atan(tan(15°)*W/H) = 50.94°`，
   `k = 720/30 = 24 px/°`。最初 Python 侧按 `tan(30°)*W/H` 算成 `fovH=91.5°/k=12`，
   整轮比对凭空差 2 倍，还一度被误读成「高度场系统性偏高 3.5°」。换算角度前先核对 `k`。
2. **验证脚本自己也要先验证**：`--dumpsky` 与 `--panodump` 的输出要和 `Panorama.HorizonElev` 对得上，
   本次就是靠 `--panodump`（新增诊断模式）发现「差的是屏幕模型、不是高度场」。

## 全景来源与自检（2026-12 增补）

| 环境变量 | 默认 | 作用 |
| --- | --- | --- |
| `AZUR_PANORAMA` | `light` | `light`=高度场；`heavy`=三角网直采；`auto`=有网格就用重型 |
| `AZUR_PANO_REFRESH_MS` | 2000 | 轻型全景重建间隔（另有位移阈值） |
| `AZUR_PANO_HEAVY_MS` | 6000 | 重型全景重建间隔 |
| `AZUR_PANO_SELFCHECK_MS` | 30000 | 低频自检间隔；≤0 关闭 |
| `AZUR_MESH_AZT` | 空 | 开发期扁平三角形汤（92 MB，不随包发布） |

自检：每 30 s 用三角网（360 方位 / 8 m，约 0.4 s）算「标准答案」天际线，与高度场
天际线逐方位比，输出 `[pano] 自检 … 中位 x° 最大 y°`。只观不改，网格缺失/异常自动停用。

实测（5 位姿，1440×4 m 重型对照）：yaw/pitch 误差均为 0.00°，残差中位 0.02–0.03°，
孤立建筑边缘最大 7–14°，占 1–3% 方位 → 高度场作为运行时快路径成立。

## 3D 地图浮窗（2026-12）

定位调参页新增「3D 地图」卡片：用当前地图烘焙好的三角网（`.azm`）做离屏 D3D11 渲染，把地形/建筑和当前位姿画出来。它是**只读消费端**——位姿来自 `LocalizationReadout`，地图 id 在"自动"模式下也来自那里，窗口本身不做任何本地解算。

### 性能模型（2026-12 深度优化）

3D 浮窗的贵不是画，是**建几何**：每次相机移动超过半径 1/4 就把「半径内的三角形」重新收集、上传顶点缓冲。原始实现用 `MeshScene.AppendTrianglesNear` 做**全量线性扫**——城邦 12.1M 三角形、村庄 2.5M，每重建一次都要从头走一遍。

| 环节 | 优化前 | 优化后 | 说明 |
| --- | --- | --- | --- |
| 三角形收集 | `AppendTrianglesNear` 全量线性扫：城邦 92 ms、村庄 258 ms | `ForEachTriangleNear` 走 8m CSR 桶：城邦 37 ms、村庄 71 ms | 只碰半径覆盖的格子；跨格三角形用版本戳去重，格子中心先做圆粗筛 |
| 截断策略 | 按扫描顺序 `maxTriangles` 硬截断 → 先扫到的格子吃满预算，画面出现斜切空洞 | 按格子分预算（`perCell = maxTriangles × 1.6 / 半径内格子数`） | 同样的三角形上限，画面完整度完全不同 |
| 顶点列表 | `List<Vertex>(1<<18)` 反复扩容 | 一次按 `maxTriangles*3` 预分配 | 去掉几十万次的数组拷贝 |
| 空转 | 110 ms 定时器照画，位姿没变也烧 CPU | 帧 key（地图/位姿/两个滑块/缩放）不变就跳过；窗口不可见直接不画 | 站着不动时 CPU 降到 0 |
| 相机 | 距离固定 180 m | 滚轮缩放 0.6×~2.5× | 不重算几何，只改视锥 |
| 读数 | 只有三角形数 | 状态栏显示「建 xx ms 画 xx ms」 | 卡顿时一眼看出是建几何慢还是绘制慢 |

**实测（`_verify --map3d`, 720×720）**

- 村庄 200000 @ (-29.56,-60.74) yaw 0：建 68 ms、画 5.1 ms、413k 三角形
- 城邦 101000 @ (-285.55,-136.19) yaw -51.8：建 37 ms、画 4.0 ms、358k 三角形
- 浮窗内实拍（WPF，512² 位图推送）：村庄「三角形 300,953 | 建 51 ms 画 80 ms」（画含 staging 回读 + WriteableBitmap 推送）
- 对照：同一帧走旧线性扫路径，城邦 92 ms、村庄 258 ms（`AZUR_MAP3D_LINEAR=1` 可复现）

**调参开关（环境变量，dev 用）**：`AZUR_MAP3D_RADIUS`（默认 230 m）、`AZUR_MAP3D_MAXTRI`（默认 600k）、`AZUR_MAP3D_MINA`（最小三角形面积过滤，默认 0 = 关，开大会把帐篷/树梢一起削掉，慎用）、`AZUR_MAP3D_LINEAR=1`（回到旧线性扫做 A/B）、`AZUR_MAP3D_DEBUG`（打印 VB 大小与投影诊断）。

**还可以再压**（按收益排序，暂未做）：① 顶点格式从 24 B（pos+normal）压到 16 B（法线用 8 位打包）→ 上传量降 1/3；② 分块常驻顶点缓冲（按 32 m 格子缓存，走近才上传，离开 LRU 释放），彻底消掉"移动一次卡一下"；③ 背景线程建几何 + 双缓冲，主线程只做 20 ms 的缓冲切换。

### 页面控件

| 控件 | 落盘字段 | 语义 |
| --- | --- | --- |
| 加载地图 | `Map3DLoad` | `auto` = 跟随最近一次解算用的地图；也可固定某张图 |
| 朝向跟随 | `ViewYawFollow` | 0 = 相机始终正北朝上（地图不转），1 = 完全跟玩家 yaw 转；中间线性插值 |
| 俯仰倾角 | `ViewPitchTilt` | 相机俯角 = 20° + 50° × 该值；0 接近正俯视，1 贴近地平线 |
| 打开 3D 浮窗 | `Overlay3DOpen` | 立即开关；窗口位置/大小关闭时记进 `Overlay3DLeft/Top/Width/Height` |

### 实现要点

- `Vision/Map3DRenderer.cs`：D3D11 离屏渲染器（Vortice）。`SetMesh(MeshScene)` 上传顶点（≤70 万三角形、半径 220m 内，`AZUR_MAP3D_MAXTRI/RADIUS` 可调），`Draw(Camera, w, h)` 返回 BGRA 字节；`ViewProjMatrix(cam, w, h)` 供窗口把世界点投影成屏幕坐标画箭头。
- `UI/Map3DWindow.xaml(.cs)`：`Topmost` 的**同进程** WPF 窗口（进程退出即消失，不需要看护进程），约 9 fps 渲染到 `WriteableBitmap`；底部状态栏写地图/三角形数/位姿，画面里用青色三角标出位姿朝向。
- 相机：站在位姿点后方 180m、按俯角抬高，朝位姿点看；最低保持地面以上 25m，避免钻进地里一帧全黑。
- 容错：D3D11 建不出来（老驱动/远程桌面/虚拟机）只在浮窗里显示原因，不把主程序带崩。

### HLSL 的两个坑（已踩）

1. **shader 里不能有非 ASCII 注释**：中文注释会让 fxc 在 ANSI 代码页下解析错乱，报「undeclared identifier 'lerp'」「unrecognized identifier 'floa'/'fl'/'ret'」这类错、行列还会漂移。只写 ASCII。
2. 别用 `fog` 当变量名（与旧版 shader 状态名冲突），改用 `fogAmt`。

### 调试开关与冒烟工具

- `AZUR_MAP3D_DEMO=x,z,yaw[,y]`：没有游戏时给一个"演示位姿"预览浮窗（状态栏会标注"演示位姿"）。
- `AZUR_MAP3D_MAXTRI` / `AZUR_MAP3D_RADIUS`：三角形上限与取景半径。
- `.work/wpf3d/`：不启动主程序的 WPF 冒烟工具（引用已编译的 `AzurAssistant.dll`，渲染成 PNG）；它抓到过 `BitmapScalingMode="Nearest"` 这种会在真机上炸掉的 XAML 错误。
