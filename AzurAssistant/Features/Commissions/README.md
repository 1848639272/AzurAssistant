# 日常委托列表

- `CommissionOptions.cs` 管理列表项、旧单项设置迁移和各任务组的有效配置。
- `CommissionTask.cs` 使用该项独立的副本、难度、队伍和领取上限，保留已识别目录的收尾回退。
- `CommissionListSearch.cs` 在可见列表中查找日常委托、主线、危机讨伐、队伍和祖灵战歌章节。每段拖动后重新识别，找到目标时把当前帧交给对应流程选中并核对。
- `UI/MainViewModel.DailyCommissionEntries.cs` 管理列表草稿和顺序。保存后下次一条龙生效。
- 云游戏的进度和确认领取次数按子项记录，重连继续执行剩余子项。

## 祖灵战歌【限时】

同一次云游戏任务重连时，已确认的领取份数继续计入上限。若中断时已尝试领取但尚未确认结算，停止并提示核对，避免重复领取。

一条龙中的独立活动项，默认关闭。请提前设好队伍。优先使用游戏内 F1 托管。展开任务设置，在「挑战章节」中选择一章，勾选「限制领取次数」并填写 1–999 的整数，点击「保存设置」。下次运行采用当前任务组的设置。

- 可选灵奏至告灵共 12 章。新任务组和未设置章节的旧任务组默认选「告灵之章」。目标已选中时直接核对计费，未选中时在章节列表中横向查找并点击目标卡片。若无法确认目标章名或可用的挑战入口，停止执行，不自动改刷其他章。
- 默认限制为 1 份，首次免费也计入份数。常规按体力和剩余额度选择 1–3 倍。体力充足时，5 份可按 3 倍加 2 倍领取。若首场免费，则免费 1 份后再领 3 份和 1 份。
- 取消限制后按剩余体力刷取，体力不足一份时结束，不购买体力。单项最多 40 场。
- 每场结算返回当前章节，确认扣费后再决定是否继续。读数冲突或领取结果不明确时停止，请先检查游戏内结算和体力。

- `AncestralWarSongTask.cs` 管理活动列表查找、选章确认、同章检查、计费核对和后续挑战，沿用 `CommissionObservation.cs` 中的 `CommissionResourcePlan` 计算领取倍率。
- `AncestralWarSongRecognizer.cs` 在主菜单定位“活动”文字上方的图标，以匹配中心为点击目标。图标未识别时不点击。进入活动后，结合活动选中行、题字、配队章名和开箱正文识别页面，区分倍率列表的开合及领取按钮悬停。
- `assets/commissions/ancestral-chapter-1.png` 至 `ancestral-chapter-12.png` 分别定位第 I 至 XII 章的卡片编号。按卡片位置核对顺序和间距，按右侧标题与配队页章名确认选择。
- `CommissionSession.cs` 负责新帧确认、受控输入、主菜单入口和游戏内托管等待。祖灵战歌横向拖动时，用输入前复核的卡片中心横坐标对齐起点，保留布局指定的高度、方向和位移。起点附近未确认卡片时停止拖动。
- `assets/commissions/ancestral-*.png` 是活动入口、行状态、章节、战斗目标、开箱和倍率控件模板。搜索范围、来源及校验值在 `recognition.json`，OCR 区域和滑动路径在 `layout.json`。

## 单人副本战斗

进入单人副本后优先使用游戏托管。周本连续确认单人目标时，托管观察期最多取 15 秒，加载时限单独计算。目标或画面中断后重新确认。若持续识别到调查或战斗目标，等待并多次复核后仍无托管入口，助手可在本场按目标指引接近、索敌、使用默认战斗方案，并在确认可交互时打开宝箱。每场重新判断。无法确认目标、长时间没有进展或开启宝箱后未确认结果时停止。各任务仍按原规则核对资源和领取上限。

- `CommissionSession.Battle.cs` 管理每场的加载、托管入口等待、接管条件和返回原任务的时机。
- `DungeonVision.cs` 识别副本目标、原生托管、方向图标、米数及同一行的 F 和开启宝箱提示。
- `DungeonSteering.cs` 根据标记相对方位及转向后的变化安排短步、转向和有界重找。
- `DungeonBattle.cs` 使用当前任务的输入和新帧执行走位、换波、战斗与开箱，明确交还奖励或结果页。
- `Game/Combat/TargetLockProbe.cs` 在路线和副本内共用中键探测与相邻帧锁定确认。
- `assets/commissions/recognition.json` 的 `dungeon-objective-title`、`dungeon-wave-objective`、`dungeon-countdown`、`dungeon-chest-objective` 确认目标与时限。`dungeon-investigation-marker-variant-1`、`dungeon-investigation-marker-variant-2` 及 `dungeon-chest-marker` 定位方向标记。`dungeon-chest-interaction` 与实时交互键模板共同确认开箱行。
