# 路线标记视觉识别

- `WorldMarkerReader.cs` 负责原有蛋与特殊奇波识别、对照模式分派和单帧耗时统计。默认启用野外与小地图双通道识别。内部对照可选择原识别（Legacy）或影子模式（Shadow），影子模式仅用原识别结果触发动作。
- `SpecialKiboReader.cs` 负责野外紫标局部匹配及小地图独立识别，候选需复核蓝紫色主体及下方金色底座。来自两个区域的同一目标只计一次。模板见 `assets/route-actions/README.md`。
- 路线所有者在 `Features/Routes/RouteMarkers.cs` 复核连续观测，处理截图与停止。视觉层不执行输入。
- `TemplateCatalog.cs` 读取识别清单。星临图志先核对通用模板，再对已绑定的日服客户端尝试 `assets/kibo/kibo-replace-hint-jp.png`。
