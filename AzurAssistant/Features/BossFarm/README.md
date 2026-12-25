# 每日 Boss 速刷

由 [Nero12-hs 的 #48](https://github.com/1848639272/AzurAssistant/pull/48) 提供。内置点位使用版本 1，原始来源 `93ce7377b6a418c04ad70646c2bb605771635bc3`。飞行、拖图和中断恢复采用 [#71](https://github.com/1848639272/AzurAssistant/pull/71) 的改进。菇噜噜默认爬升 3.3 秒后直飞，已有本地路线优先。

新配置默认开启纯跑图，已有选择会保留。勾选纯跑图后，任务只验证走位，统计中的完成数不代表击杀数。

“发现特殊奇波时停止”默认关闭，独立于路线设置。开启后，在纯跑图和战斗期间会检查小地图。连续确认图标后终止整次刷取，不再换点或补跑。检测异常时停止并提示原因。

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
| `BossFlightCourse.cs` | 巡航定位时限、短步试飞及偏航复核 |
| `BossFlyMover.cs` | 分段飞行、航向修正与避障 |
| `BossKeyMover.cs` | 短步及按键移动 |
| `BossMapPointRecorderTask.cs` | 地图标点录入 |
| `BossPanelStep.cs` | 追踪面板及传送确认 |
| `BossPointProgress.cs` | 单点进度和恢复 |
| `BossPointRecorderTask.cs` | 目标点记录 |
| `BossRouteClearTask.cs` | 自定义中转点清除 |
| `BossRunJournal.cs` | 运行统计与断点 |
| `BossSignals.cs` | 信号模板校验、弹窗识别与击杀证据 |
| `BossStepRecovery.cs` | 短步中断后的画面检查与重新定位 |
| `BossUiScale.cs` | 界面坐标换算 |
| `BossWalkProfile.cs` | 步行参数 |
| `BossWalkSimple.cs` | 步行控制 |
| `BossWalkTestTask.cs` | 步行校验任务 |

assets/boss/points.json 定义 27 个目标和中转点，layout.json 定义界面布局。signals/manifest.json 记录识别模板的逻辑 ID、来源版本与校验值。用户录入内容保存在用户数据目录的 data/boss/points.local.json，读取时兼容旧位置。纯跑图仅验证走位。

## 短步移动中断后的处理

本地游戏按住方向键期间，如果观察帧超过 1 秒，助手会立即松键。只有游戏仍在前台且窗口未变时，才进入画面过期恢复流程。日志会记录实际帧龄、方向键和计划时长。

1. 最多读取 5 次松键后的画面。确认战败后重新检查复苏按钮再点击，发现 Boss 血条则优先接战。
2. 落地步行和战后回中心时，重新开图确定位置和朝向，再决定下一步。飞行补步中断后复核位置。
3. 连续两次中断允许重新定位，完成一次正常短步后清零。第三次连续中断或始终取不到新画面时，进入当前点位的重试流程。移动中断有一次独立重跑机会，重传前仍检查血条。

## 实机回归检查

- 在火岩卫战后回中心时模拟慢帧，检查松键后能否重新定位。分别验证复苏、Boss 刷新和持续缺帧，确认不会重放上一帧的移动指令。
- 移动时切换窗口，确认助手停止输入。恢复任务后检查是否重新识别位置。

- 从地图远角追踪同区目标，检查拖动后重新配准、接近目标时缩短拖动距离，以及连续无进展时停止。
- 飞行途中丢失定位时确认松开前进键。在停步转向中暂停或改变窗口，确认不会沿用先前的画面继续转向。
- 降落前连续靠近后在距离 55 至 65 附近停滞，检查是否只允许一次复核补步。降落仍需确认实际距离。
- 战后小地图长时间无坐标时，检查大地图复核能否支持持续靠近的角色回到半径 5 内。出现 Boss 血条时优先交还战斗，最后一杀直接换点。
