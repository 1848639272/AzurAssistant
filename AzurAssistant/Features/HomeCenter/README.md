# 家园中枢

## 孵化桩

- `HatchEggFilter.cs` 定义资质、星彩、闪光的筛选档位与特殊蛋规则。缺少某类词条时该项通过。排除无词条蛋仅针对完全没有词条的蛋。
- `HatchRunState.cs` 汇总本次运行的筛选跳过数和已孵化数。
- `HatchSiftEngine.cs` 按可见卡位逐张复核，跳过占用和无法确认的卡片。
- `HatcheryEggDetailReader.cs` 读取右侧蛋名、词条和概率档位。
- `HatchStartRetrier.cs` 在开始操作前复核当前画面。发出点击后结果不明时停止，避免重复消耗。

## 一条龙制作

- `Mill/MillCraftEngine.cs` 校验用量、配方和队列，材料不足时尝试切换品级。每个磨坊配方默认上限为 10000。
- `HomeCraftRecognizer.cs` 按当前模式识别队列，独立自动磨坊单独处理。

## 自动磨坊

- `Mill/BackgroundMillOptions.cs` 保存本次任务的配方与检查间隔。
- `Mill/BackgroundMillTask.cs` 处理进入磨坊、接管队列、领取、等待以及断线后核实未确认的操作。
- `Mill/MillSession.cs` 在同一输入会话内依次确认配方、品级、数量及生产结果，操作前复核新帧。
- `Mill/MillLayout.cs` 定义六种配方、队列与库存的识别区域，以及数量和品级排列的校验规则。
- `Mill/MillReader.cs` 读取配方标签、材料用量、五档库存和生产进度。库存缺失时保留未知状态。

## 家园买种

- `HomeCenterTask.cs` 在家园工作前执行已启用的买种步骤。
- `HomeSeedShop.cs` 定义可采购种类和小铺交互，包含近处定位、批量订单和购买结果确认。
- `HomeShopTravel.cs` 在家园内调用通用大小地图定位和步行控制，沿家园道路接近栗栗花小铺。到附近后回到小铺的招牌与选中行确认。
- `Game/Navigation/HomeSceneReader.cs` 识别家园 HUD 和进入家园的确认弹窗。家园传送入口与家园场景确认由导航共用。
- `Game/Navigation/HomeRoadNetwork.cs` 和 `assets/navigation/home-roads.json` 定义固定主路、喷泉绕行和桥梁。`home-walkability.bin` 用于排除连接道路时穿过水面及迷雾。
- `assets/navigation/home-features.bin` 和 `home-terrain-detail.bin` 是家园 `701001` 的定位索引，来源为蓝色星原：旅谣公测资源 `3217420`，坐标单位为 8192 底图像素。文件校验及「家园」传送边界见 `assets/navigation/maps.json`。
- `assets/home-seeds/recognition.json` 登记小铺、家园提示和局部小地图模板及校验值。 `quantity-1.png` 用于选购数量栏的单字识别补充。
- `UI/MainViewModel.HomeSeeds.cs` 编辑当前任务组的买种总开关和种子列表。

## 订单看板与闪亮奇珍

[订单看板 #55](https://github.com/1848639272/AzurAssistant/pull/55) 和 [闪亮奇珍 #56](https://github.com/1848639272/AzurAssistant/pull/56) 由 CCND214 贡献。两项需要分别启用。

- OrderBoardGoods.cs 列出订单商品。OrderBoardReader.cs 识别订单卡和次数。OrderBoardWorkflow.cs 负责筛选、刷新和提交。缺料刷新默认关闭，开启后在违规订单处理完毕后检查各等级的缺料订单。
- ShinyTreasureReader.cs 识别货架、余额和购买弹窗。ShinyTreasureWorkflow.cs 根据周期、折扣和购买前余额决定是否执行 MAX 购买。余额阈值无法保证购买后仍保留该金额。
- HomeActionCheck.cs 在输入前复核视口和目标区域。提交和购买后若结果不明则停止相应阶段。
- assets/daily/recognition.json 索引家园入口、订单卡、商店标题与按钮模板。
