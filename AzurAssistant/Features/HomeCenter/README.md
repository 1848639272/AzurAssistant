# 家园中枢

## 自动磨坊

- `../../UI/MainViewModel.Mill.cs` 管理工具页的磨坊设置、启停和运行状态。

- `Mill/BackgroundMillOptions.cs` 保存本次任务的配方与检查间隔。
- `Mill/BackgroundMillTask.cs` 处理进入磨坊、接管队列、领取、等待以及断线后核实未确认的操作。
- `Mill/MillSession.cs` 在同一输入会话内依次确认配方、品级、数量及生产结果，操作前复核新帧。
- `Mill/MillLayout.cs` 定义六种配方、队列与库存的识别区域，以及数量和品级排列的校验规则。
- `Mill/MillReader.cs` 读取配方标签、材料用量、五档库存和生产进度。库存缺失时保留未知状态。
- `HomeCraftRecognizer.cs` 仅在自动磨坊模式下切换队列识别区域。一条龙仍按原识别范围和库存设置运行。

## 家园买种

- `HomeCenterTask.cs` 在家园工作前执行已启用的买种步骤。
- `HomeSeedShop.cs` 定义可采购种类和小铺交互，包含近处定位、批量订单和购买结果确认。
- `HomeShopTravel.cs` 在家园内调用通用大小地图定位和步行控制，沿家园道路接近栗栗花小铺。到附近后回到小铺的招牌与选中行确认。
- `Game/Navigation/HomeSceneReader.cs` 识别家园 HUD 和进入家园的确认弹窗。家园传送入口与家园场景确认由导航共用。
- `Game/Navigation/HomeRoadNetwork.cs` 和 `assets/navigation/home-roads.json` 定义固定主路、喷泉绕行和桥梁。`home-walkability.bin` 用于排除连接道路时穿过水面及迷雾。
- `assets/navigation/home-features.bin` 和 `home-terrain-detail.bin` 是家园 `701001` 的定位索引，来源为蓝色星原：旅谣公测资源 `3217420`，坐标单位为 8192 底图像素。文件校验及「家园」传送边界见 `assets/navigation/maps.json`。
- `assets/home-seeds/recognition.json` 登记小铺、家园提示和局部小地图模板及校验值。 `quantity-1.png` 用于选购数量栏的单字识别补充。
- `UI/MainViewModel.HomeSeeds.cs` 编辑当前任务组的买种总开关和种子列表。
