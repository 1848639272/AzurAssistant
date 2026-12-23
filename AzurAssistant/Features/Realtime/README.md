# 实时辅助

## 地图重叠选项

`RealtimeRecognizer.cs` 复用导航的列表识别。`TeleportListSelection.cs` 核对连续两帧的行名和位置，限制一次代选并检查后续详情。`RealtimeTask.cs` 仅在自动点击传送和多选时优先传送都开启时执行代选。

## 剧情跳过

`RealtimeRecognizer.cs` 区分普通确认框、无选项的剧情梗概和带「本次登录不再提示」的剧情梗概。`RealtimeTask.cs` 负责单击空圈、在新画面确认勾选状态和复核跳过按钮。

`assets/realtime/manifest.json` 登记剧情控件的搜索区域、来源和校验值。带选项的梗概复用原有标题与跳过按钮，另使用以下模板。

- `dialogue-summary-reminder-label.png` 定位提醒文字。
- `dialogue-summary-reminder-unselected.png` 和 `dialogue-summary-reminder-selected.png` 区分空圈与对勾，包括鼠标悬停放大的状态。
- `dialogue-summary-confirm-hover.png` 识别鼠标悬停时的「跳过剧情」按钮。

## 小游戏

小游戏通过 `RealtimeMiniGame.cs` 接入实时辅助的取帧、调度和输入租约。窗口或任务代次变化后重新确认页面。本地游戏模式下可分别启用四项。

- `JengaPageGate.cs` 确认祖赞卡之梯界面，`JengaVisionTracker.cs` 追踪方块与放置结果，`JengaMotionPredictor.cs` 计算落点，`JengaCoordinator.cs` 编排放置，`JengaModels.cs` 定义观测，`JengaDebugCapture.cs` 提供可选诊断。
- `RhythmPageGate.cs` 确认音游界面，`RhythmColorThresholds.cs` 和 `RhythmRecognizer.cs` 读取音符，`RhythmSession.cs` 处理命中时机和按键释放，`RhythmCoordinator.cs` 管理进入退出，`RhythmModels.cs` 定义观测，`RhythmDebugCapture.cs` 提供可选诊断。
- `LinkGamePageGate.cs` 确认连连看界面，`LinkGameBoardRecognizer.cs` 读取棋盘，`LinkGameSolver.cs` 寻找可连对子，`LinkGameCoordinator.cs` 复核选择和清除结果，`LinkGameModels.cs` 定义棋盘和对子，`LinkGameDebugCapture.cs` 提供可选诊断。
- `LockpickPageGate.cs` 确认开锁界面，`LockpickRecognizer.cs` 读取钥匙与色带，`LockpickCoordinator.cs` 预测并点击，`LockpickModels.cs` 定义观测，`LockpickDebugCapture.cs` 提供可选诊断。

对应资源位于 `assets/jenga`、`assets/rhythm`、`assets/linkgame`、`assets/lockpick`。基于 [PR #27](https://github.com/1848639272/AzurAssistant/pull/27) 的独立玩法模块。
