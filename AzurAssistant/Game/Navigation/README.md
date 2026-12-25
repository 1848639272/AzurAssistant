# 导航识别

- `SpecialKiboMonitor.cs` 观察特殊奇波图标，用新帧复核后报告给路线或 Boss 任务，由调用方决定停止和截图。

- `TeleportOverlap.cs` 只读地图重叠列表的各行，保留未知项并分别提供指定目标匹配和唯一可代选目标。路线及实时辅助各自决定是否执行输入。
- `NavigationRecognizer.cs` 核对地区与目标，区分重叠列表、详情及未确认的画面。
- `MountHud.cs` 读取坐骑轮盘中心、页签和骑乘状态。
