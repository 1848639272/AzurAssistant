# 飞行导航的地形与障碍数据

运行时只读取地形高度场和相邻 `obstacles` 目录的障碍栅格。两个室外区域共用 8192 × 8192 画布。夏露露村（200000）只有坐标换算，没有对应的三维数据。

## 来源与许可

地形元数据 `source` 和障碍文件的 `source`、`sha256` 标识相同的本地 GLB 输入。下表为实际输入的 SHA-256。完整场景、模型和贴图均未随附。

| 地图 | 原始输入 | SHA-256 |
| --- | --- | --- |
| 100000 新芽山谷 | `unity_forestfield_art-complete.glb` | `fbd1897931392b17f9dcc31217f633d9cf853142f3d8480bcb6f6d14fd3ca658` |
| 101000 弗利斯城邦 | `unity_neutralfield_art-complete.glb` | `5bddba58caffacb92eb889ed60e41163ab1d70b0602cb904a16a16ad0a4c6476` |

现有输入及元数据未标明原始场景的发布者、下载地址或再分发许可。哈希仅用于核对输入。项目代码的 GPL-3.0-only 许可不证明这些场景或衍生数据获准分发。公开分发前需核实权利来源及适用条款。

## 当前高度场

`{mapId}.json` 记录 v2 格式、坐标变换、统计、原始块信息和哈希。`{mapId}.f32.gz` 解压后先存按 Unity Z 递增分行、X 递增排列的小端 float32 高度（米）。NaN 表示缺失。接着每条接缝记录占 20 字节，依次为小端 uint32 单元索引和四个 float32 角高 `h00,h10,h01,h11`。索引为 `row*(width-1)+column`。查询使用 `tx+tz=1` 对角线切分的三角形，在共享边上取有效表面的最高值。

| 地图 | 4 米格网 | 有效 / 缺失 | 接缝记录 | 抬高采样点 / 接缝角 | gzip 字节 |
| --- | --- | --- | --- | --- | --- |
| 100000 | 513 × 513 | 263169 / 0 | 261 | 12459 / 2 | 689121 |
| 101000 | 1281 × 1409 | 1370945 / 433984 | 6234 | 6017 / 5 | 2975491 |

当前高度场已按估计水位抬高内部采样点和相关接缝角，保留岸线混合三角形。`postprocessing.originalRawSha256` 记录处理前的原始网格哈希，`rawSha256` 和 `dataSha256` 分别对应当前解压内容与压缩文件。`blocks` 仍描述原始 GLB。`statistics.triangleQueryMaxErrorMeters` 表示处理前后探针的最大高差，两图分别约为 20.23 米和 11.06 米。导航使用估计表面，实际碰撞可能存在偏差。

Unity `(X,Y,Z) = (-GLB.x,GLB.y,GLB.z)`，高度取 Y，画布坐标按以下公式换算。

- 100000 使用 `((X+1039)*8192/2100, (1006-Z)*8192/2100)`。
- 101000 使用 `((X+650)*8192/2500, (1850-Z)*8192/2500)`。

## 当前障碍栅格

`../obstacles/{mapId}.json.gz` 是 gzip 压缩的 `azur-solid-obstacles-v3` JSON。导出器按名称筛选建筑、浮岛等静态几何，每个画布像素对应一格。`runs` 以 `[y,xStart,topCm,...]` 记录地面建筑。`overheadRuns` 按 `[y,xStart,baseCm,topCm,...]` 成对记录悬空层，允许多层重叠。`overhead` 以 `[minX,minY,maxX,maxY,baseMeters,topMeters]` 保存悬空包围盒。

| 地图 | 地面行段 | 地面像素 | 悬空行段 | 悬空包围盒 | gzip 字节 |
| --- | --- | --- | --- | --- | --- |
| 100000 | 52040 | 4695918 | 9289 | 142 | 7428825 |
| 101000 | 70316 | 4751103 | 3567 | 0 | 4755687 |

## 离线导出

在仓库根目录执行，输入目录由使用者自行准备。地形导出需要 Python 3 和 NumPy，障碍导出另需 cffi 与 clang，Windows 还需 lld-link。应用运行时无需这些工具。

```powershell
python -B scripts/export_terrain_heightfields.py --source-dir ./glb --output-dir ./export/terrain
python -B scripts/extract_solid_obstacles.py ./glb --output ./export/obstacles
```

地形脚本只导出名称匹配 `^terrain_[0-9]+_[0-9]+$` 的原始地形并校验网格拓扑。可加 `--inspect-only` 只检查输入。脚本未包含上述水位后处理，直接导出的高度场与当前文件有差异。障碍脚本默认读取项目内当前高度场来区分部分悬空结构，`--output` 只改变障碍输出目录。
