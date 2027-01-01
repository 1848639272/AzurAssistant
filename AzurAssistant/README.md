# 蔚蓝助手源码索引

以下路径相对于本目录。

## 任务、账号与界面

- `Composition/DailyRotationPlan.cs` 解析账号、任务组和结束动作。`AutomationController.Rotation.cs` 处理手动与托管派发。`DailyRotationTask.cs` 串行执行各组并生成报告。
- `Contracts/JourneyPhone.cs` 校验手机号并保留掩码。`Features/StartJourney/` 中的 `AccountListSearch.cs` 查找列表行，`AccountSwitchRecognizer.cs` 判断当前页面和账号，`AccountSwitchTask.cs` 执行切换并复核。
- `UI/DailyRotationWindow.xaml` 和同名代码文件控制账号表单、排序和轮换配置。`AssistantDialog.cs` 提供通用消息和确认窗口。`MainViewModel.CharacterGift.cs` 绑定送礼配置。
- `Features/CharacterGift/` 中的 `CharacterGiftCatalog.cs`、`CharacterGiftLayout.cs` 定义选项和布局，`CharacterGiftRecognizer.cs` 读取画面，`CharacterGiftPlanner.cs` 决定本次赠送内容，`CharacterGiftTask.cs` 和 `CharacterGiftWorkflow.cs` 负责入口和结算确认。
- `assets/start-journey/account.json` 与同目录的 account 系列模板识别账号界面。`assets/character-gift/recognition.json` 登记确认、喜爱和数量为一的三张模板。
- `Platform/OfficialLauncherInstallation.cs` 复核官方启动器更新后的安装路径与签名。`Platform/DeltaInstaller.cs` 用旧程序和增量包重建安装文件。

## 自动捕捉及返航

- `Vision/CaptureMarkerReader.cs` 提取捕捉目标。`Features/Routes/` 中的 `CaptureRouteTask` 调度捕捉路线，`CaptureRouteMarkers` 处理标记，`CaptureRouteMount` 复核坐骑，`CaptureRouteRecoveryStore` 记录进度，`CaptureRouteSwitchPulse` 处理切换输入。`TerrainPacks` 校验本地数据，`RouteTerrainFlight` 定义飞行参数，`FlightTerrainRoutePlanner` 规划飞行段。
- `Custom/Capture/` 中的 `KiboCaptureModule`、`KiboCapture`、`CaptureRun` 和 `RouteCaptureFlow` 管理一次捕捉。`CaptureSight`、`KiboSightline`、`KiboCaptureTracking` 定位目标，`BossCaptureZone` 排除首领附近的目标，`GoldCard` 识别并使用金卡。
- 同目录 `RouteCaptureApproach`、`CaptureApproachState`、`KiboApproach`、`KiboFollow`、`KiboHover` 控制接近、跟随和悬停。`CaptureTerrain` 和 `KiboDetour` 校验地形及绕行，`KiboSettlement` 处理捕捉结果，`KiboRejoin` 选择返航点。
- `Custom/Flight/` 中的 `CruiseAltitude`、`EggAltitude` 和 `RouteHeightProfile` 维护高度，`FlightSpeedReader` 与 `RouteMountSpeeds` 读取速度，`CruiseSteering`、`CruiseTurnGuard` 和 `FlightBypass` 控制转弯避障，`FlightLossMonitor`、`RouteFlightRecovery` 和 `CruiseRejoin` 处理失锁和重入。
- `Custom/KiboShared/` 中的 `KiboHuntVision` 和 `KiboTravel` 提供识别、移动与地图读取。`Custom/RouteProgress/` 中的 `RouteRecovery` 和 `RouteResumeStore` 管理恢复与断点。
- `Game/Navigation/` 中的 `CaptureCoordinateMover` 及其 `Gap` 分部处理移动和观测间隙，`CaptureMapAssistedTravel`、`NavigationSession.Recovery` 处理地图辅助与恢复。`Terrain/` 的 `FlightRegion`、`FlightHeightField` 与 `FlightSolidObstacles` 定义区域、地表高度与实体障碍。
- `Features/WorldMap/` 中的 `WorldMapModels`、`WorldMapMarkerPoi`、`WorldMapPoiMatch` 表示及匹配点位，`WorldMapStateStore` 和 `WorldMapStateMerge` 读写并合并扫描和捕捉记录，`AirWallZones` 与 `FlightBridge/FlightBypass.AirWalls` 标识和绕开边界。`Interop/` 下的 `WorldMapGroups`、`WorldMapPoiLoader`、`WorldMapPointReader` 提供分类和点位读取。

## 自动捕捉的内置地形

新芽山谷（100000）和弗利斯城邦（101000）各有三份数据。目录和文件按地图编号对应。

- `assets/map/terrain/{100000,101000}.json` 描述高度场的范围、采样间距和坐标映射。
- `assets/map/terrain/{100000,101000}.f32.gz` 保存压缩的高度采样。
- `assets/map/obstacles/{100000,101000}.json.gz` 保存飞行避障用的障碍栅格。

数据来自 guluoshen 的 [#84 地形与障碍数据说明](https://github.com/1848639272/AzurAssistant/blob/7e2df5d0dff8ea3a92f27a516e8b5596ff887d8a/AzurAssistant/assets/map/terrain/README.md)。原始场景的再分发许可未标明，代码许可不代表场景或衍生数据的许可。安装包不包含原始场景和贴图。文件大小及 SHA-256 见 `Features/Routes/TerrainPacks.cs`，读取前逐项校验。
