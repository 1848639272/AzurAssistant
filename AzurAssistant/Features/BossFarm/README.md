# 每日 Boss 速刷

由 [Nero12-hs 的 #48](https://github.com/1848639272/AzurAssistant/pull/48) 提供。内置点位使用版本 1，来源提交 `93ce7377b6a418c04ad70646c2bb605771635bc3`。

| 文件 | 用途 |
| --- | --- |
| `BossApproach.cs` | 逐点接近、下骑和交接战斗 |
| `BossBattleGate.cs` | 开战与脱战证据 |
| `BossCentreReturn.cs` | 回到目标中心 |
| `BossCountReader.cs` | 剩余挑战次数及装饰过滤 |
| `BossDiagnostics.cs` | 当前位置和飞行诊断 |
| `BossFarmAssets.cs` | 战败确认和布局读取 |
| `BossFarmPoint.cs` | 内置点位、本地覆盖及执行顺序 |
| `BossFarmTask.cs` | 速刷调度、单点恢复与退出 |
| `BossFlyMover.cs` | 分段飞行、航向修正与避障 |
| `BossKeyMover.cs` | 短步及按键移动 |
| `BossMapPointRecorderTask.cs` | 地图标点录入 |
| `BossPanelStep.cs` | 追踪面板及传送确认 |
| `BossPointProgress.cs` | 单点进度和恢复 |
| `BossPointRecorderTask.cs` | 目标点记录 |
| `BossRouteClearTask.cs` | 自定义中转点清除 |
| `BossRunJournal.cs` | 运行统计与断点 |
| `BossSignals.cs` | 信号模板校验、弹窗识别与击杀证据 |
| `BossUiScale.cs` | 界面坐标换算 |
| `BossWalkProfile.cs` | 步行参数 |
| `BossWalkSimple.cs` | 步行控制 |
| `BossWalkTestTask.cs` | 步行校验任务 |

assets/boss/points.json 定义 27 个目标和中转点，layout.json 定义界面布局。signals/manifest.json 记录识别模板的逻辑 ID、来源版本与校验值。用户录入内容保存在用户数据目录的 data/boss/points.local.json，读取时兼容旧位置。纯跑图仅验证走位。
