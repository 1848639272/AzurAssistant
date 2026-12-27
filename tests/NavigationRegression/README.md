# 导航离线回归

## 纯 .NET 回归

在仓库根目录使用 .NET 10 SDK 运行，无需第三方测试包或 WPF。测试使用合成观测和独立临时目录，不读取用户数据。两套测试失败时都返回非零退出码。

```powershell
dotnet run --project tests/NavigationRegression/NavigationRegression.csproj -c Release
```

项目直接链接 `CloudKeyHold`、`FlightNavigationPolicy`、`CruiseRejoin`、`CruiseTurnGuard`、`CruiseSteering`、`RouteRecoveryStore`、`RouteDefinition` 和 `NavigationMapCatalog`。覆盖以下行为。

- 云端输入使用页面和宿主替身，模拟 1200 毫秒看门狗，检查长按、逐键续期、取消、过期帧、视口变化、隐藏窗口及最小化后画面停滞时的松键。
- 巡航按最近线段的投影重入，检查密集直线、折返、到点、停滞、瞄准前视、转向限幅和反馈。顺逆时针轨迹反复跨过 90 像素，并刷新最近距离，累计转角仍应触发绕圈保护。
- 一次完整避障抬升即满足高度预算的动作计数条件。单独累计 15 秒爬升不会触发。受阻后按航段方向累计 60 米有效前进，横移、退回后重复飞行、失锁空档和跳点均不计入。三步后退分别为 2.4、3.0、3.6 秒，每次抬升 5 秒，重建移动器保留计数。
- 断点及自动修正覆盖路线指纹、坐标边界、原子读写、文件锁冲突和官方路线 JSON 兼容性。

观测、坐标、地图比例和位移可信度检查使用测试替身。合成地图按每像素 0.25 米换算。纯测试不加载地形路线，实际比例与脱困确认由下方独立项目验证。

## Windows x64 地形与导航集成回归

```powershell
dotnet run --project tests/TerrainRegression/TerrainRegression.csproj -c Release
```

该项目引用真实主程序集，构建需要主项目依赖和 Windows 桌面运行时。测试从输出目录的 `assets/map` 读取 `100000`、`101000` 的高度场和障碍数据，校验可查询到有限高度。缺失资源会导致失败。测试按两张地图的真实比例重跑里程用例，并检查新鲜、已确认的前进观测只结算一次脱困步骤。全程不启动游戏或地图界面。

## 断点与实机验证

断点保存在用户目录 `data/route-resume.json`，脱困步骤保存在 `data/route-autofix.json`。路线文件保持官方格式；路线内容变化后旧记录失效。断点在任务异常、失败或取消时尽力写入，不保证进程崩溃后恢复。只保存正常大世界中已确认、非锚点相对且无待确认坐标的位置。

实机验收仍需覆盖转向手感、HUD 识别、坐骑栏位弹轮、前台竞争、云端重连、原生 Windows 输入取消后的松键，以及传送和断点续跑的端到端交互。
