<p align="center">
  <img src="AzurAssistant/assets/branding/cabbird-64.png" width="128" height="128" alt="蔚蓝助手 Logo">
</p>

# 蔚蓝助手

蓝色星原：旅谣自动化辅助

[项目官网](https://azurassistant.com/) · [使用说明](https://azurassistant.com/manual/) · [路线仓库](https://github.com/1848639272/AzurAssistant-Routes)

蔚蓝助手（AzurAssistant）是一款基于计算机视觉的《蓝色星原：旅谣》自动化辅助，通过图像识别、OCR 与模拟键鼠操作，处理日常领奖、副本挑战、剧情与采集交互，并提供地图定位和路线管理。

> 如果你对蔚蓝助手感兴趣，欢迎点击右上角的 **⭐ Star**，支持项目持续更新！

**交流1群：1129014322**<br>
**交流2群：1136083581**<br>
**交流3群：1136869209**<br>
**交流4群：571525436**

## 安装与使用

从 [GitHub Releases](https://github.com/1848639272/AzurAssistant/releases) 下载 Windows x64 安装包，运行后按提示授权。首次安装可选程序目录，覆盖安装沿用已登记目录。设置、路线和日志保存在 `%LOCALAPPDATA%\AzurAssistant`，首次运行复制缺失的旧数据并保留原件。卸载保留个人数据。需要 Windows 10 2004 或更高版本，中文游戏界面支持 1600×900、1920×1080、2560×1440 和 3840×2160 客户区。

1. 在「设置」中选择官方启动器 `launcher.exe`。
2. 在「一条龙」勾选日常任务并配置副本、队伍或路线，或在「实时辅助」选择需要的功能，然后点击开始。
3. 默认按 **F9** 暂停或继续，按 **F10** 停止。控制台可以查看当前任务和日志。

本地和云游戏的一条龙记录都在 `logs\AzurAssistant-yyyy-MM-dd.log`。普通日志和云游戏诊断（`logs\cloud`）分别保留 7 天，特殊标记截图（`logs\特殊标记`）保留 3 天。三类各限 128 MiB，超限时会提前清理。

## 功能

- **云游戏**可在侧栏选择官方云游戏并重启，在独立游戏窗口登录。安装版的云游戏登录数据保存在当前用户的 `%LOCALAPPDATA%\AzurAssistant\cloudgame-data`。`CloudGame/CloudBrowserProfile.cs` 负责首次使用时复制旧版数据，保留原目录且不覆盖已有登录。

- **一条龙**支持登录领奖、邮件、商城、家园餐桌、孵化桩、添种和制作、日常周常、通行证、委托副本及自定义路线。单人副本优先使用游戏内托管。周本在持续确认目标且无托管入口时可由助手接管。
- **家园**可筛选孵化词条和特殊蛋。订单看板的缺料刷新默认关闭，开启后会消耗刷新次数。一条龙磨坊每个配方默认上限为 10000，其他建筑默认为 1000。
- **实时辅助**支持剧情跳过、自动传送、大世界战斗模板、采集、挖矿、砍树和隐藏 UID。默认按高性能模式观察；开启低配模式后按普通频率观察。普通采集按白名单拾取，可按名称搜索、逐项关闭或添加自定义物品。
- **小游戏辅助**可在实时辅助中分别开启祖赞卡之梯、花灵演奏、连连看和宝箱开锁，适用于本地游戏。
- **路线管理**提供六条内置路线，包括夏露露村采集、弗利斯城邦采蛋，以及新芽山谷和弗利斯城邦各一条特殊奇波扫图和每日随机宝箱路线。新芽山谷有 45 个随机宝箱候选点，弗利斯城邦有 50 个随机宝箱候选点和 1 个宝箱怪点。两条宝箱路线默认开启自动采集和特殊奇波截图，关闭自动战斗。1 号坐骑推荐蝴蝶。「在线仓库」提供全部、助手内置、采集、扫图、测试五个筛选项，支持搜索和导入路线，在编辑页缩放地图、选择点位或定位到最近点。单独运行前会显示路线说明，运行队列和一条龙按顺序直接执行。内置路线可以编辑并另存为新路线。录制或编辑时勾选「开启自动采集」，保存后路线名称右侧会显示手形标记。手动运行和一条龙都按路线设置在坐标点停稳后采集。手动调试可以勾选点位，一条龙执行完整路线。支持定位坐标、前往传送点、导出路线，以及多选 JSON 或整文件夹导入。步行起步，编辑时可以插入骑乘、飞行升降、普攻、重击和切换队伍角色步骤，也可按路线开启定时切换角色、选择战斗模板并插入「索敌清怪」。在「添加角色操作」中选择「重击」会添加一次原地长按左键 1 秒的操作，需先下坐骑，无需开启自动战斗。保存时可填写路线说明，鼠标悬停即可查看。普通路线同名时可选「保存并覆盖」，换用新名称可选「保存新路线」。
- **奇波标记与轨迹** 可分别设置发现特殊奇波时截图和全局停止。路线运行可保存轨迹报告，队列也可统一开启。
- **开机自启动**默认关闭。管理员账户勾选后，登录 Windows 时自动以管理员权限启动，无需再次确认。手动双击仍按系统设置请求授权。安装版若提示目录权限不足，可核对建议的新位置后选择「修复并启用」。助手会从 GitHub 获取并校验相同构建的安装包，保留个人数据。原来用过旧登录项的用户需重新勾选一次。是否自动运行已选任务组由「启动助手后自动运行一条龙」单独控制。
- **设置**可调整快捷键、性能模式、悬浮日志、状态边框和托盘行为。运行时显示蓝色，暂停时显示红色，故障时短暂显示黄色。 开启自动更新后，每日首次启动发现新版时会显示提醒；可稍后处理，一条龙继续执行。

在「设置」检查更新后可查看下载进度，选择立即或稍后安装。设置页底部可查看「使用须知」和随安装包附带的「版本更新说明」。全新安装首次启动时会显示使用须知。

一条龙的「祖灵战歌【限时】」默认关闭，可独立勾选和拖动排序。请先预设队伍并为目标章解锁 F1 托管。展开后可选择 12 章中的一章，默认「告灵之章」。助手会横向查找并确认选中的章节。可设置领取份数，默认限 1 份，首次免费也计 1 份。常规按剩余份数和体力选择 1–3 倍。取消限制后按剩余体力刷取，不购买体力。领取结果不明确时请在游戏内核对体力与结算。

展开一条龙中的「日常委托」可为当前任务组添加多项，分别指定副本、难度、队伍及领取上限。保存后按列表顺序运行。

### 默认战斗方案

实时辅助和路线战斗均可使用内置的三槽轮换，也可选择已有的自定义模板。内置方案确认当前槽位后按 1、2、3 循环，每个槽位站场约 10 秒，尝试就绪的 R、E、Q 并在空档普攻。两种方案均优先响应战斗中的破韧盾牌与 F 提示。

### 家园传送

自动传送通过 `assets/tracked-teleport/enter-home.png` 匹配进入家园的提示正文，再核对右侧确认按钮。

### 用启动参数运行一条龙

在助手已退出时，可从安装目录运行以下命令，也可将参数填入 Windows 任务计划程序。

```powershell
.\AzurAssistant.exe --run-daily
.\AzurAssistant.exe --run-daily --task-group "采集路线" --exit-after-daily
```

第一条运行「默认任务组」。第二条运行你在一条龙页面保存的「采集路线」组，并在结束后退出助手。组名含空格时请保留引号。指定的组只用于本次运行。名称不存在时会记录错误并停止启动任务。

一条龙结束后，点击任务列表上方的「执行报告」可查看中文结果、耗时与失败原因。每次运行的结构化报告写入数据目录的 `reports/daily/<运行编号>.json`，中文报告在同目录的「中文报告」文件夹中。因体力不足等条件跳过的步骤单独列出。

外部调度程序应在同一 Windows 用户会话中以管理员身份运行。先用 `--list-task-groups` 查询任务组，再用 `--run-daily --unattended --task-group-id <组标识>` 启动一次托管。按标准输出中的 `AZAS_RUN` 和 `AZAS_RESULT` 核对本轮运行编号及结果，需要停止时调用 `--stop-run <运行编号>`。若未确认清理完成或领取结果，请先核对游戏状态。

单场首领可使用 `--run-daily --task-group "登录" --boss-once <点位ID> --exit-after-daily`。其中「登录」为仅含启动和进入游戏的已保存任务组。请先在每日 Boss 速刷关闭纯跑图，只勾选对应点位并清空临时名单。该入口与无人值守模式互斥。

<details>
<summary>从源码构建和打包</summary>

### 角色送礼与特殊奇波

- 角色送礼默认关闭。开启前请指定角色、每人送礼上限和库存保留量。默认只送喜爱礼物。
- 在路线中勾选「扫描特殊奇波」后，打开特殊奇波设置选择继续、暂停、停止或自动捕捉并返航。截图和记录蛋可单独设置。暂停时可以手动下骑，继续执行时助手会检查坐骑和当前位置。
- 自动捕捉默认关闭，开启后会消耗金色星结卡。请将银边金色星结卡放在当前页或下一页。默认跳过地区首领周围 50 米内的目标。
- 自动捕捉已内置新芽山谷和弗利斯城邦的地形高度和障碍数据。当前区域缺少可用数据时只记录目标，不投卡。

### 一条龙多账号轮换

在本地国服打开「一条龙 → 账号管理」，添加游戏已记住的账号。进入「多账号轮换」，勾选 2 至 10 个账号，为每个账号选择任务组。多个账号可以使用同一个任务组。按住右侧手柄拖动排序，账号列表顺序和轮换顺序分别保存。

「仅保存」记住账号和方案。「开始轮换」按勾选顺序切换账号、进入游戏并运行对应日常。手动「运行一条龙」始终使用当前登录账号。定时和托管默认仍只运行一个任务组。

只按首组设置启动游戏。轮换时暂时忽略各组的关闭游戏和退出助手设置。默认遇到失败就停止整轮，可改为页面恢复后跳过本组剩余任务并继续下一组。需要人工验证、无法确认账号或无法恢复页面时都会停止，已执行的任务不会自动重跑。从首页日志栏的「执行报告」查看轮换总报告和每个已开始账号的分组报告。总报告按执行顺序列出账号备注、任务组、结果、耗时和分组报告文件名，另列收尾动作。

跑完可保留最后一个账号、切回主号或退出游戏。主号可以选择未参与轮换的账号。切回时只登录并进入游戏，已在主号则省略这一步。停止或异常中断时不会执行结束动作。

- `AzurAssistant/UI/DailyRotationWindow.xaml` 和 `DailyRotationWindow.xaml.cs` 管理账号、选择任务组、显示任务摘要，处理拖动排序和结束选项。
- `AzurAssistant/Composition/DailyRotationPlan.cs` 读取账号和轮换顺序，兼容旧方案，根据账号和任务组生成本轮配置及结束动作。
- `AzurAssistant/Composition/AutomationController.Rotation.cs` 检查本地手动与托管轮换入口、首组启动准备及运行状态。`DailyRotationTask.cs` 串行运行、分组保存报告并处理失败和收尾。
- `AzurAssistant/UI/AssistantDialog.cs` 提供消息、确认和表单窗口，复用 `UI/Theme.xaml` 及 `UI/ThemePalette.cs` 的样式和颜色。

支持轮换的 AUTO-MAS 插件可以在「一条龙任务组」中选择「多账号轮换」。启动前会核对助手已保存的方案。也可通过 `--run-daily --unattended --rotation` 明确启动整轮，此时不能同时指定单个任务组。方案失效时停止启动。

### 一条龙账号切换

「进入游戏」旁可打开「账号管理」。添加账号时输入 11 位手机号，助手只保存前三位和后四位。请用简短备注区分账号。手机号脱敏后相同的账号无法自动区分。

旧版绑定仅在自动启动、定时和单组托管时继续使用，手动运行无需选择账号。确认不再需要时可点「解除旧绑定」。旧账号及轮换顺序在首次保存方案时迁移。

切换会登出当前账号。请先阅读并接受游戏的用户协议和隐私政策，切换过程中如遇到对应提示，助手会依次点击两层「同意」。账号超过一屏时，助手会滚动查找，选中后再次核对号码。请勿在切换时移动鼠标或手动滚动。遇到重复掩码、验证要求或无法核对的画面时，本组会停止。

- `AzurAssistant/Contracts/JourneyPhone.cs` 处理手机号校验和掩码。
- `AzurAssistant/Features/StartJourney/AccountSwitchRecognizer.cs` 识别菜单、确认框、标题及账号面板。`AccountSwitchTask.cs` 控制返回、登出、选中复核及登录交接。
- `AzurAssistant/Features/StartJourney/AccountListSearch.cs` 判断滚动位置，按行核对列表覆盖范围、顺序与目标唯一性。
- `AzurAssistant/assets/start-journey/account.json` 登记 `account-menu-exit.png`、`account-return-prompt.png`、`account-logout-prompt.png`、`account-confirm.png`、`account-logout.png`、`account-logout-light.png` 和 `account-settings.png` 的识别范围与校验值。
- 标题页的 `account-logout.png` 和 `account-logout-light.png` 分别匹配深浅背景下最下方的 MJ 账号入口。账号面板使用 `account-expand.png`、`account-collapse.png` 区分列表开合，`account-enter.png` 定位「进入游戏」，`account-list-footer.png` 只用于识别底部「登录其他账号」区域。
- `account-list-row-end.png` 用于核对可见行数，禁止作为点击目标。协议提示使用 `account-terms-title.png`、`account-terms-accept.png` 核对标题与首层按钮，使用 `account-terms-confirm.png`、`account-terms-accept-again.png` 核对二次提示正文与上层按钮。

### 从源码构建

安装 .NET SDK 10.0.400（或同系列更新补丁），在仓库根目录运行：

```powershell
dotnet build AzurAssistant.sln -c Release
```

构建后的可执行文件位于 `AzurAssistant/bin/Release/net10.0-windows10.0.19041.0/AzurAssistant.exe`。源码仓库不预置编译结果；构建目录、缓存和用户数据已由 `.gitignore` 排除。

### 生成完整安装包

完整发布使用 PowerShell 7：

```powershell
pwsh -File scripts/Build-Release.ps1 -CompilerPath C:/Tools/Inno/ISCC.exe -VCRedistPath C:/Tools/vc_redist.x64.exe
```

Inno Setup 6.7.3 和微软签名的 x64 Visual C++ v14 完整离线运行库仅在打包时使用。完整安装包内置 .NET 和 VC++ 依赖。脚本默认按 `AzurAssistant/release.json` 中的产品版本在 `out/` 下创建对应的 `v` 前缀子目录，也可用 `-OutputDirectory` 指定新的空目录。输出内容包括 `program/`、`release/` 和发布说明。再次发布使用递增 BuildNumber（默认 UTC 秒），GitHub Release 标签使用清单中的 ReleaseId，附件上传 `release/` 内的 EXE、`release-manifest.json` 和 `SHA256SUMS.txt`。

### 程序更新

安装版在「设置 → 检查更新」中自动选择下载方式。增量包默认覆盖前七个正式版本，实际支持范围以发布清单为准。助手在更新缓存中复用本机未变的程序文件，还原并校验独立安装包。旧版不匹配、VC++ x64 运行库缺失或版本过低、校验或重建失败时自动下载完整包。用户取消后停止下载。可立即安装或稍后再装。

1.0.12 及更早的客户端首次升级仍下载完整安装包。请为重建和安装预留磁盘空间。首次安装、修复和手动覆盖安装仍使用完整 EXE。源码启动的助手保持只检查公开版本，避免覆盖本地开发目录。

- `AzurAssistant/Platform/DeltaInstaller.cs` 只读核对受管程序文件，在独立缓存中重建安装包。`UpdatePackageStore.cs` 管理待安装包、临时文件清理及安装前复核。
- `scripts/Get-DeltaBases.ps1` 从正式发布记录选择来源版本，`scripts/New-DeltaPackage.ps1` 为这些版本生成一份直达目标版本的增量 ZIP。参数、下载渠道和校验方式见 [安装包构建](installer/README.md)。

### 更新源

默认更新仓库已在 [update-source.json](AzurAssistant/update-source.json) 配置为 `1848639272/AzurAssistant`。已发布的 beta Release 参与更新检查，草稿不参与。早期未配置地址的安装包需要先手动安装本仓库发布的完整 EXE，之后才能通过程序检查后续更新。

全新安装默认开启自动更新，可在设置中关闭。从第二次启动起，每天首次启动时检查更新。

设置中也可选择 Mirror酱。检查版本可留空 CDK，下载时填写自己的 CDK。助手会校验完整安装包，下载后可立即安装或稍后安装。

</details>

<details>
<summary>源码和资源索引</summary>


| 文件或目录 | 用途 |
|---|---|
| `AzurAssistant.sln` | 正式程序解决方案 |
| `AzurAssistant/` | WPF 程序源码及项目文件 |
| `AzurAssistant/Runtime/ForegroundRecovery.cs` | 按一条龙输入会话限制置前次数，恢复后要求重新观察 |
| `AzurAssistant/Runtime/FrameInterruption.cs` | 在共享捕获帧上判断临时遮挡，管理输入暂停、消失确认与恢复 |
| `AzurAssistant/Composition/UidOverlayTask.cs` | 管理实时辅助遮罩的创建与销毁，复用游戏捕获服务 |
| `AzurAssistant/UI/VersionNotesWindow.xaml`、`VersionNotesWindow.xaml.cs` | 使用须知与版本更新说明弹窗 |
| `AzurAssistant/release-notes.txt` | 随程序分发的更新说明，首行为发布标题，其余为 GitHub Release 正文 |
| `AzurAssistant/Features/Routes/OnlineRouteCatalog.cs` | 加载在线目录，验证下载大小、路径、摘要和路线内容 |
| `AzurAssistant/UI/OnlineRoutesWindow.xaml`、`OnlineRoutesWindow.xaml.cs` | 分类、搜索、导入在线路线及打开投稿入口 |
| `AzurAssistant/Features/Routes/RoutePreviewGeometry.cs` | 分段生成地图点线，按地图、楼层和坐标版本匹配最近点 |
| `AzurAssistant/UI/RoutePreviewCanvas.cs` | 绘制底图、路线和选中点，处理缩放、平移与点选 |
| `AzurAssistant/UI/MainWindow.RoutePreview.cs` | 在地图选择、视野和编辑点之间同步显示 |
| `AzurAssistant/UI/MainViewModel.RoutePreview.cs` | 向录制会话请求当前位置并定位到最近点，支持取消 |
| `AzurAssistant/UI/MainViewModel.Hatchery.cs` | 绑定孵化词条档位和特殊蛋开关 |
| `AzurAssistant/Features/KiboAtlas/KiboAtlasProgress.cs` | 结合速刷历史计算图志未完成项 |
| `AzurAssistant/Features/KiboFarm/KiboFarmProgress.cs` | 保存未完成组的位置、轮次与模式，恢复前核对配置 |
| `AzurAssistant/Features/KiboFarm/KiboFarmEndNotice.cs` | 汇总速刷结束原因和进度提示 |
| `AzurAssistant/assets/routes/【内置】新芽山谷-每日随机宝箱（31个点位）-7a08b1e8.json` | 每日随机宝箱 45 点路线，保留旧文件名以兼容已有队列 |
| `AzurAssistant/assets/routes/【内置】弗利斯城邦-每日随机宝箱-5ce55d87.json` | 弗利斯城邦每日随机宝箱路线，共 274 步 |
| `AzurAssistant/Features/Routes/RouteRecordingTask.cs` | 在录制会话中持续定位，处理记录点及前往传送点的请求 |
| `AzurAssistant/UI/RouteTeleportWindow.xaml`、`RouteTeleportWindow.xaml.cs` | 显示录制用地图与节点选择框并接收确认 |
| `AzurAssistant/assets/navigation/world-map-title-compact.png`、`adventure-title-wide.png` | 分别识别紧凑版世界地图标题和宽布局冒险地图标题 |
| `AzurAssistant/assets/navigation/maps.json`、`recognition.json`、各节点 `*-title.png` | 地图坐标、目标和落点目录，以及选择传送前核对完整名称的模板；同目录的 `map-filter-*.png` 用于角色箭头受遮挡时识别筛选入口、面板和全选状态 |
| `AzurAssistant/assets/navigation/village-landing-features.bin`、`valley-landing-features.bin`、`city-landing-features.bin` | 夏露露村、新芽山谷和弗利斯城邦落地附近的小地图地形特征，用于在当前画面中恢复定位 |
| `AzurAssistant/Vision/TerrainDetailMatcher.cs`、`AzurAssistant/assets/navigation/*-terrain-detail.bin` | 小地图可用特征点不足时，从三张地图的局部明暗纹理中搜索位置，核对候选之间的差距与分布在不同方向的地形细节 |
| `AzurAssistant/Game/Navigation/NavigationSession.LocalMap.cs`、`MapAssistedTravel.cs` | 停步后确认地区图上的角色位置，回到大世界核对位置与朝向，并逐段确认移动结果 |
| `AzurAssistant/assets/navigation/map-sun-tower-icon.png`、`overlap-row-divider.png`、`overlap-city-node-label.png` | 日渡塔遗迹图标、事件重叠选择行及城邦节点行名称 |
| `AzurAssistant/UI/UidMaskWindow.cs` | 绘制边缘渐隐的圆角 UID 遮罩，跟随游戏客户区并允许鼠标穿透 |
| `AzurAssistant/UI/GameOverlaySurface.cs` | 管理跟随游戏客户区的独立透明窗口、屏幕坐标、鼠标穿透及资源释放 |
| `AzurAssistant/UI/GameStatusWindow.cs` | 在游戏窗口边缘显示状态颜色，在左侧显示实时辅助名称与最近日志 |
| `AzurAssistant/UI/MainWindow.Presentation.cs` | 应用游戏状态显示选项、申请系统捕获边框权限、处理关闭到托盘与恢复 |
| `AzurAssistant/Runtime/ReferenceSpaceFrameSource.cs` | 检查游戏客户区是否支持，向识别模块提供参考画面并保留原始尺寸 |
| `AzurAssistant/Vision/FrameNormalizer.cs` | 将 1600×900 画面等比放大、1440p 和 4K 画面等比缩小至 1920×1080 识别基准 |
| `AzurAssistant/Composition/JourneyRestartConnection.cs` | 游戏自重启后的窗口查找、输入激活与画面重连 |
| `AzurAssistant/Composition/LauncherPreparation.cs`、`AzurAssistant/Features/LaunchGame/LauncherButtonRecognizer.cs` | 打开或复用官方启动器，在启动器窗口识别可用的「启动游戏」按钮 |
| `AzurAssistant/assets/start-journey/update-progress.png`、`update-restart.png` | 更新中的状态文字、更新完成的重启提示正文 |
| `AzurAssistant/Game/Ui/ExtraRewardTask.cs` | 在当前任务输入租约内确认奖励展示、点击返回并继续取帧 |
| `AzurAssistant/Game/Ui/CombatRestrictionReader.cs` | 读取菜单操作后画面顶部的战斗限制提示 |
| `AzurAssistant/Game/Ui/SpecialDungeonNoticeReader.cs`、`AzurAssistant/assets/daily/special-dungeon-notice-*.png` | 通过左侧倒计时标记与同一条横幅上的标签识别特殊副本提醒 |
| `AzurAssistant/Game/Ui/CombatMenuRecovery.cs` | 菜单入口因战斗受限时传送至夏露露村，确认落地后继续原任务 |
| `AzurAssistant/Game/Ui/RewardLayers.cs` | 逐层关闭已确认的奖励展示，核对同样式弹窗的物品变化和原任务的返回页面 |
| `AzurAssistant/assets/daily/extra-return.png`、`extra-change.png`、`extra-equip.png` | 特殊奖励展示的返回、更换和装配按钮 |
| `AzurAssistant/assets/realtime/dialogue-summary-continue.png`、`dialogue-summary-skip-edge.png`、`dialogue-prompt-cancel.png`、`dialogue-prompt-confirm-edge.png` | 剧情确认文字被遮挡时核对另一按钮和确认按钮外缘 |
| `AzurAssistant/assets/realtime/dialogue-auto-label.png`、`dialogue-skip-label.png` | 同时定位右上角「AUTO」和「SKIP」按钮 |
| `AzurAssistant/assets/realtime/dialogue-login-reminder-label.png`、`dialogue-login-reminder-unselected.png`、`dialogue-login-reminder-selected.png` | 在剧情确认框中定位「本次登录不再提示」，区分空选框与勾选标记 |
| `AzurAssistant/assets/daily/ranch-management.png` | 用右下角的「牧场管理」文字确认牧场内部页面 |
| `AzurAssistant/assets/daily/buildings-back.png`、`home-ranch-locked.png` | 建筑管理返回箭头和中枢牧场快捷入口锁标 |
| `AzurAssistant/assets/daily/home-close-hover.png`、`dining-cake-one.png`、`dining-cake-two.png` | 家园关闭按钮悬停外观、食材栏波波饼的两种饼面外观，识别时忽略星级 |
| `AzurAssistant/Features/HomeCenter/HatcheryRecognizer.cs`、`HatcheryWorkflow.cs` | 识别生产建筑列表、孵化桩与蛋，逐桩执行收取和孵化 |
| `AzurAssistant/Features/HomeCenter/BuildingNumberReader.cs` | 读取建筑卡片的编号，并将画面中可核实的孵化桩状态关联到对应编号 |
| `AzurAssistant/Platform/UpdatePackageStore.cs`、`UpdateCacheDirectory.cs` | 管理助手下载的安装包、完整性校验、缓存目录权限和升级清理 |
| `AzurAssistant/assets/hatchery/` | 孵化桩、槽位状态、蛋卡片、道具消耗确认、默认星结卡用尽提示及取消按钮、奇波展示的识别模板与清单 |
| [祖灵战歌模块](AzurAssistant/Features/Commissions/README.md) | `AncestralWarSongTask.cs` 控制选章、同章挑战、领取上限和体力核对，`AncestralWarSongRecognizer.cs` 识别活动、开箱和结算页面 |
| `AzurAssistant/assets/commissions/ancestral-*.png` | 活动入口与选中状态、章节、托管目标、免费与付费正文、下拉箭头和领取悬停模板 |
| `AzurAssistant/assets/commissions/weekly-title-public.png`、`catalog-back-story.png`、`crisis-solo.png` | 往厄残影标题、主线目录返回箭头、危机讨伐单人挑战按钮 |
| `AzurAssistant/assets/commissions/crisis-tier-*-public.png`、`crisis-glyph-*-public.png`、`crisis-level-tag.png` | 危机难度选中状态、可选罗马数字和所选难度下方的等级标签 |
| `AzurAssistant/assets/commissions/crisis-selected-five-public.png`、`crisis-selected-six-public.png` | 结合等级标签确认危机讨伐选中的 V 或 VI |
| `AzurAssistant/assets/commissions/crisis-choice-five-public.png`、`crisis-choice-six-public.png` | 在相邻行识别可切换的难度 V 或 VI，锁定时不提供切换坐标 |
| `AzurAssistant/assets/commissions/crisis-result-complete-public.png` | 危机讨伐结算页的「完成委托」文字，与右下角「返回」共同确认结算完成 |
| `AzurAssistant/assets/commissions/dungeon-exit-icon.png`、`investigate-objective.png` | 通过退出图标和「前往调查」目标确认副本已入场，等待游戏开放自动战斗入口 |
| `AzurAssistant/assets/battle-pass/empty-unlock-label.png` | 根据右侧解锁按钮的文字与位置确认当前分页已无可领取项 |
| `AzurAssistant/assets/daily/mail-empty-banner.png`、`menu-party.png`、`reward-dismiss-faint.png` | 空邮件横幅、主菜单编队标记、普通奖励关闭提示 |
| `AzurAssistant/assets/realtime/home-leave-label.png` | 识别家园探索画面右侧的「离开家园」操作提示 |
| `AzurAssistant/Features/Shop/ShopTask.cs`、`ShopRecognizer.cs` | 每日商城免费领取流程、分类选中状态、首格与详情页验证 |
| `AzurAssistant/assets/shop/` | 商城分类、首格商品、免费详情、奖励提示模板及识别清单 |
| `AzurAssistant/assets/realtime/world-chat-hud.png`、`dungeon-exit-hud.png`、`interact-key-bright.png` | 校验简化界面、副本场景及亮背景下的选中交互键 |
| `AzurAssistant/assets/realtime/teleport-star-header.png`、`teleport-basic-header.png`、`teleport-ruin-header.png` | 识别星脉节点、简易节点与遗迹传送详情 |
| `AzurAssistant/assets/realtime/weave-interaction-icon.png` | 识别选中行的织补交互图标 |
| `AzurAssistant/assets/routes/【内置】夏露露村-采集测试-816f2d3b.json` | 夏露露村采集路线，共 62 步 |
| `AzurAssistant/assets/routes/【内置】新芽山谷-特殊奇波扫图测试-c3509736.json` | 新芽山谷特殊奇波扫图路线，共 113 步 |
| `AzurAssistant/assets/routes/【内置】弗利斯城邦-特殊奇波扫图测试-7412284e.json` | 弗利斯城邦特殊奇波扫图路线，共 153 步 |
| `AzurAssistant/assets/routes/【内置】弗利斯城邦-采蛋测试-3f28f8e9.json` | 弗利斯城邦采蛋路线，共 329 步。请将蝴蝶放在飞行坐骑 1 号位 |
| `AzurAssistant/Runtime/AssistantPaths.cs` | 解析安装版和源码版目录，按用户迁移旧数据 |
| `AzurAssistant/Platform/LoginStartup.cs` | 登录开关、旧启动项清理和普通或兼容入口选择 |
| `AzurAssistant/Platform/WindowsLoginTasks.cs` | 当前账户交互登录任务的创建、读取、验证与撤销 |
| `AzurAssistant/Platform/LoginProgramDirectory.cs` | 校验高权限登录任务所用目录、程序文件和依赖的权限，创建受保护的安装目录 |
| `AzurAssistant/Platform/LoginRepair.cs` | 获取同版本官方安装包并核验修复请求，取消时清理下载 |
| `AzurAssistant/Features/Routes/BuiltInRoutes.cs` | 内置路线标识、安装和旧文件名兼容 |
| `AzurAssistant/UI/RouteRunWindow.xaml`、`RouteRunWindow.xaml.cs` | 单独运行内置路线时显示路线说明并确认 |
| `AzurAssistant/assets/realtime/pickup-allowlist.json` | 游戏图鉴五类、特殊采集物及其交互名称 |
| `AzurAssistant/Game/Interaction/EggPickupReward.cs` | 拾取神秘的蛋后确认获得页面，点击空白处并等待返回大世界 |
| `AzurAssistant/Game/Interaction/PickupAllowlistCatalog.cs` | 加载分类，匹配交互行名称，处理新版收录的自定义条目 |
| `AzurAssistant/Runtime/PickupPreferences.cs` | 保存自定义名称及逐项开关 |
| `AzurAssistant/UI/PickupAllowlistWindow.xaml`、`PickupAllowlistWindow.xaml.cs` | 分类白名单窗口、开关与自定义物品编辑 |
| `AzurAssistant/assets/realtime/mining-icon.png`、`logging-icon.png`、`dialogue-prompt-confirm-hover.png` | 挖矿、砍树交互和剧情确认按钮高亮状态 |
| `AzurAssistant/assets/battle-pass/title.png`、`close.png` | 通行证标题文字与右上角关闭按钮 |
| `AzurAssistant/assets/activity/row-go-day.png`、`row-go-highlighted.png`、`row-locked.png`、`zero-activity.png` | 日常前往按钮、未解锁任务和零活跃度标记 |
| `AzurAssistant/assets/commissions/team-list-hover.png` | 委托准备页中鼠标停留时的「队伍列表」文字，与开始按钮共同确认页面 |
| `AzurAssistant/assets/commissions/catalog-back.png`、`catalog-back-light.png` | 委托副本选择页右上角返回箭头的深、浅背景模板 |
| `AzurAssistant/assets/commissions/hub-close.png` | 委托总览右上角关闭按钮 |
| `AzurAssistant/assets/commissions/reward-claim-and-settle.png`、`reward-skip-and-settle.png` | 委托领取或跳过并结算的完整按钮文字 |
| `AzurAssistant/assets/commissions/stamina-capacity.png` | 定位固定的 /300，从左侧读取当前体力 |
| `AzurAssistant/assets/start-journey/reward-dismiss-faint.png`、`login-card-edge-future-variant-4.png` 至 `login-card-edge-future-variant-8.png` | 入场奖励关闭提示和签到后续卡片边缘 |
| `AzurAssistant/Game/Interaction/ToolActivity.cs`、`assets/realtime/*-active-tool.png`、`tool-efficiency-label.png` | 确认砍伐与采矿的效率标记及动作结束 |
| `AzurAssistant/assets/realtime/narration-*.png` | 旁白剧情的播放与跳过控件 |
| `AzurAssistant/assets/` | 程序图标、裁剪识别模板及导航特征索引 |
| `AzurAssistant/models/` | 本地 OCR 模型、清单和字典 |
| `LICENSE` | 蔚蓝助手程序代码与构建脚本的 GNU GPL 第 3 版许可全文 |
| [NOTICE](NOTICE) · [THIRD_PARTY.md](THIRD_PARTY.md) | 地图组件的版权说明、兼容格式与参考来源。自动捕捉使用内置地形和障碍数据，不随包分发外部点位和分类表。 |
| `AzurAssistant/licenses/` | 第三方许可与通知 |
| `AzurAssistant/Platform/MirrorChyanReleaseClient.cs` | 查询 Mirror酱 版本，取得用户授权的完整安装包 |
| `AzurAssistant/Platform/InstallerDownload.cs` | 更新响应限长、安装包下载进度和 SHA-256 校验 |
| `AzurAssistant/update-source.json` | GitHub 更新仓库配置 |
| `AzurAssistant/release.json` | 开发版本标识；打包时在临时副本生成正式构建号 |
| `scripts/Build-Release.ps1` | 完整程序与 EXE 安装包构建入口 |
| `AzurAssistant/assets/tracked-teleport/` | 任务地图的前往按钮和传送确认识别资源 |
| `installer/` | 安装、覆盖升级和卸载脚本及中文翻译 |
| `global.json`、`NuGet.config` | SDK 版本与依赖还原配置 |
| `.gitignore` | 排除构建输出、缓存和用户数据 |
| `.gitattributes` | 保留 GNU 许可证和 .NET 第三方通知的原始换行格式 |

从源码构建或安装时需保留识别模板、导航特征索引和 OCR 模型。助手用索引匹配当前游戏画面，得到地图坐标。

小游戏、日常委托的源码入口与模块说明见对应目录。[实时辅助小游戏](AzurAssistant/Features/Realtime/README.md) · [日常委托列表](AzurAssistant/Features/Commissions/README.md)

本次新增的账号、送礼、扫描、捕捉及返航模块见[程序源码索引](AzurAssistant/README.md)。

### 路线执行模块

- `Features/Routes/RouteRecoveryStore.cs` 保存单条路线断点和已验证的脱困方式，按路线内容与点位核对。
- `Game/Navigation/FlightNavigationPolicy.cs` 管理飞行受阻后的退让、抬升与侧向移动。`CruiseTurnGuard.cs` 记录同一目标的连续转向和位移进展。
- `Game/Ui/ChallengeSignals.cs` 识别挑战失败与复苏按钮，`Game/Ui/WorldRecoveryTask.cs` 负责中断及复苏后的大世界确认，详见 [通用画面](AzurAssistant/Game/Ui/README.md)。
- `Contracts/WindowFrameRead.cs` 记录窗口取帧各阶段信息，`Platform/WindowPixelBuffer.cs` 复用窗口像素缓冲，`Runtime/WindowCaptureStatistics.cs` 汇总取帧统计。
- `Composition/LogLocation.cs` 检查日志目录的可用性并处理切换。`UI/MainViewModel.KiboDuel.cs` 管理对决参数和运行状态。单人对决实现见 [奇波对决](AzurAssistant/Features/KiboDuel/README.md)。


- `Features/Routes/RouteQueueTask.cs` 按顺序和循环次数运行选定路线。
- `Features/Routes/RouteMount.cs` 执行骑乘、结束骑乘和飞行升降。
- `Vision/WorldMarkerReader.cs` 识别并计数大世界中的特殊奇波和蛋标记。
- `Features/Routes/RouteMarkers.cs` 在标记数量增加时请求记录地区地图。`assets/route-actions/` 提供骑乘界面与标记识别模板。
- `Game/Navigation/MountHud.cs` 使用 `assets/route-actions/mount-wing.png` 和 `mount-ground-arc.png` 区分飞行和地面坐骑，`mount-utensils.png` 辅助确认骑乘。

### 导航、战斗与家园源码索引

- `Composition/DailyCommands.cs` 解析任务组和停止信号，`Composition/ManagedDailySession.cs` 负责托管启动、停止与结果发布，`Runtime/DailyRunReport.cs` 汇总普通与托管一条龙的逐项结果。
- `Composition/CombatTemplateSelection.cs` 统一选择各战斗入口的模板。`Runtime/CombatLibrary.cs` 统一管理模板与策略，`CombatStrategy.cs` 定义策略，`CombatStrategyFiles.cs` 负责策略文件读写，`CombatStrategyValidator.cs` 校验配置。
- `Game/Combat/CombatObserver.cs` 读取战斗画面，`FieldTargetTracker.cs` 跟踪目标，`CombatEvaluation.cs` 评估可用动作，`CombatScheduling.cs` 定义调度数据，`CombatScheduler.cs` 选择下一步，`CombatActionExecutor.cs` 执行动作。
- `Game/Combat/FieldCombat.Strategy.cs` 对接野外战斗，`CombatStrategySession.cs` 管理单次策略运行，`CombatSimulation.cs` 提供离线模拟。
- `UI/CombatStrategyWindow.cs` 提供高级策略编辑器，`CombatStrategyWindow.Fields.cs` 编辑条件与动作，`CombatStrategyWindow.Simulation.cs` 展示模拟结果。

- `Features/Routes/RouteCombat.cs` 负责路线遇敌与战后恢复，`Game/Combat/FieldCombat.cs` 执行模板，`Vision/EnemyHealthBars.cs` 识别敌方血条，`assets/preview-actions/` 存放连击提示识别资源。
- `Runtime/CombatTemplates.cs` 管理模板文件，`UI/CombatTemplateWindow.cs` 提供模板编辑器。
- `Features/HomeCenter/HomeCraftCatalog.cs` 定义建筑与配方，`HomeCraftRecognizer.cs` 识别制作界面，`HomeCraftWorkflow.cs` 和 `HomeFarmWorkflow.cs` 分别执行制作与添种。`assets/home-craft/` 和 `assets/daily/home-farm.png` 提供识别资源。
- `Runtime/HomePreferences.cs` 整理配方配置，`Runtime/HomeSettingsLog.cs` 汇总家园设置，`Runtime/DiagnosticScreenshotStore.cs` 保存诊断画面，`UI/HomeRecipeChoice.cs` 绑定建筑和配方选项。

- `AzurAssistant/Game/Combat/SlotRotation.cs` 根据连续观察安排换人、技能及普攻。
- `AzurAssistant/Vision/CombatHud.cs` 读取槽位编号、技能状态及破韧提示。
- `AzurAssistant/assets/combat-hud/recognition.json` 登记三个技能键帽（skill-key-q/e/r）与破韧盾徽、F 键帽（break-emblem、break-key）的裁剪、校验和及适用区域。

</details>

## 实用工具与路线试跑

- 在「实用工具」中选择「自动奇波对决」。请先手动进入单人对决大厅并核对对手。默认沿用当前阵容，开启允许补阵后才会尝试补齐或调整阵容并保存。可选仅观察、打完当前一场、获胜后停止或按设置次数连续挑战。仅用于单人挑战。
- 单独运行路线时，若中断后留下可用断点，可在路线运行页选择「继续上次跑图」。路线内容、位置或进度无法核实时，请重新开始。内置路线需另存副本后编辑。
- 弗利斯城邦与新芽山谷的每日随机宝箱路线默认开启采集和特殊奇波截图，默认关闭自动战斗。请先把蝴蝶放在坐骑 1 号栏。宝箱随机刷新，部分点位当天可能没有宝箱。
- 任务开始时若确认战败，助手会点击一次复苏，确认回到大世界后再开始。一般任务中途复苏后会停止，请确认位置再重启任务。每日 Boss 速刷沿用独立的战败处理。
- 设置中可选择日志保存位置，并开启最小化收至托盘。云游戏任务运行时可收起游戏窗口。两窗都收起时可按 Ctrl+Shift+F11 找回助手。

- 在「实用工具」中展开「自动磨坊」，勾选配方并设置检查间隔（5 至 600 秒）。助手会自动领取成品，按星级从低到高选择原料，并使用 MAX 设置每批生产数量。请在启动前确认所选配方的原料可以消耗。
- 在「实用工具」展开星临图志速刷卡片，可设置起止奇波小屋、栏位和轮数。启动前请核对塑流圜影Ⅰ的队伍并确认提示。进度保存在本机。范围、轮次和图鉴过滤设置一致时，可从未完成的进度继续。
- 在本地客户端或云游戏运行「星临图志扫描」并保存结果后，速刷时可勾选「图鉴过滤模式」。助手会跳过已完成的奇波，并按剩余进度缩减轮数。切换账号后请重新扫描。
- 「每日 Boss 速刷」可勾选目标，默认只跑图。建议先确认飞行坐骑和地图点位。关闭纯走位并确认后会自动战斗，可能消耗挑战次数。可单独勾选「发现特殊奇波时停止」，在纯跑图或战斗中确认图标后结束本次刷取。
- 「订单看板」和「闪亮奇珍」可以分别开启。前者可刷新并提交符合条件的订单，后者按限购周期、折扣和购买前余额筛选，按最大数量购买。余额阈值不保证购买后仍保留该金额。
- 编辑既有路线时可勾选点位并试跑当前草稿。路线编辑支持 Q、E、R 技能和原地等待步骤。路线运行页可查看特殊奇波标记，点击缩略图会用系统默认应用打开原图。

<details>
<summary>源码和资源索引</summary>

- `Features/KiboFarm/` 实现速刷范围、编队与轮次。`Game/Kibo/KiboFarmScreenDriver.cs` 识别并交互对应关卡，`assets/kibo/` 提供位置配置与模板。
- `Features/KiboAtlas/` 下的 `IKiboAtlasDriver.cs` 定义扫描操作，`KiboAtlasLayout.cs` 加载布局，`KiboAtlasImageMetrics.cs` 判断画面变化，`KiboAtlasModels.cs` 定义扫描数据，`KiboAtlasParser.cs` 解析识别结果，`KiboAtlasScanTask.cs` 管理翻页与详情扫描，`KiboAtlasStore.cs` 保存和读取扫描结果。
- `Game/Kibo/KiboAtlasScreenDriver.cs` 负责图志页面识别和交互，`UI/MainViewModel.KiboAtlas.cs` 提供扫描控制与结果查看。`assets/kibo-atlas/` 下的 `layout.json` 和 `layout.sample.json` 提供布局及示例，`recognition.json` 登记菜单入口、总览、翻页和详情页的识别模板。
- `Features/KiboFarm/KiboFarmAtlasFilter.cs` 计算需要刷取的奇波与轮数，`KiboFarmHistory.cs` 记录扫描后的速刷进度。
- `Game/Navigation/FlightTurnCalibration.cs` 根据有效转向样本估算转向幅度，分别保存本地客户端和云游戏的标定结果。
- `Vision/TerrainPatchTracker.cs` 比较小地图中多个区域的地形纹理，估算相对位移。
- `Game/Navigation/TerrainComparison.cs` 用最近一次可靠定位校验地形位移，基准过期、画面重复或接近到点边界时交由原定位复核。
- `Game/Navigation/TerrainShadow.cs` 提供可选的定位对照诊断，启用时只记录地形跟踪结果，移动仍由原定位控制。
- `UI/MainViewModel.Kibo.cs` 负责速刷参数，`UI/KiboFarmStartWindow.xaml` 及同名后台文件提供开始前的确认。
- `Features/HomeCenter/HomeBuildingSession.cs` 管理家园建筑识别结果与详情页进出。
- [每日 Boss](AzurAssistant/Features/BossFarm/README.md) 包含点位、飞行、识别与战斗流程。UI/MainViewModel.BossFarm.cs 处理操作选项，Game/Combat/SwitchMonitor.cs 观察切人结果。
- [家园中枢](AzurAssistant/Features/HomeCenter/README.md) 包含订单看板及闪亮奇珍。Runtime/HomeOrderPreferences.cs 规范配置，UI/MainViewModel.HomeOrders.cs 和 UI/MainViewModel.ShinyTreasure.cs 分别提供两项设置，UI/HomeShinyBalanceInput.cs 校验余额阈值输入。
- `Runtime/SpecialKiboArchive.cs` 读取特殊奇波记录，`UI/MainWindow.KiboArchive.cs` 显示记录和缩略图。

- `Features/Routes/RouteEnemySweep.cs` 按角色朝向扫描四个方向，在清怪后继续索敌。`Vision/TargetLockMarker.cs` 识别锁定标记。
- `Features/Routes/RouteSwitchGate.cs` 与 `RouteSwitchPulse.cs` 负责定时切换角色的互斥和计时。`Game/Navigation/MountHud.cs` 识别骑乘状态。
- `UI/RoutePointList.xaml`、同名后台文件、`UI/MainWindow.RoutePoints.cs` 与 `UI/RouteDragList.cs` 负责路线点位选择、编辑和拖动。
- `Features/KiboFarm/KiboFarmCells.cs` 定义星临图志速刷的小屋栏位与扫描结果。`assets/kibo/layout.sample.json` 提供识别布局示例。
- `Features/Routes/RouteTraceRecording.cs` 收集已确认的导航坐标，`RouteTraceExporter.cs` 导出 PNG 与 JSON。
- `assets/route-trace/valley.jpg` 和 `city.jpg` 分别对应新芽山谷与弗利斯城邦的轨迹底图。来源是游戏地图资源包 `3217420` 的对应 `tex_miniMap` 拼图。两图采用现有 `map-pixel-v1` 坐标，缩至 2048 × 2048，JPEG 质量 85，使用范围与现有导航地图资源相同。

</details>

## 社区贡献

- **o柴v柴o** 负责蔚蓝助手的开发与维护。[GitHub 主页](https://github.com/1848639272)
- **jinitaimei-114514** 贡献了游戏画面缩放与坐标映射，使助手能以统一尺寸识别画面，再将点击位置映射回游戏窗口。[原始贡献](https://github.com/1848639272/AzurAssistant/commit/a03e3fba6ab6165f0bb8767b2dbe6d9ffc8b145e)
- **kiloveice** 修复了家园饱食度、委托体力消耗和孵化桩选蛋等识别与流程问题，并贡献了多日常委托和小游戏辅助。[#9](https://github.com/1848639272/AzurAssistant/pull/9) · [#21](https://github.com/1848639272/AzurAssistant/pull/21) · [#29](https://github.com/1848639272/AzurAssistant/pull/29) · [#25](https://github.com/1848639272/AzurAssistant/pull/25) · [#27](https://github.com/1848639272/AzurAssistant/pull/27)
- **CCND214** 为家园中枢增加了制作和补种功能，并改进了建筑识别。[#24](https://github.com/1848639272/AzurAssistant/pull/24) 同时贡献订单看板和闪亮奇珍。[#55](https://github.com/1848639272/AzurAssistant/pull/55) [#56](https://github.com/1848639272/AzurAssistant/pull/56)
- **Rnbyil** 贡献了云游戏模式的初始实现，并修复了模型文件检出时的校验问题。[云游戏系列 PR](https://github.com/1848639272/AzurAssistant/pull/12) · [#11](https://github.com/1848639272/AzurAssistant/pull/11)
- **pufeng-yi** 修复了日服简中界面的剧情跳过与梗概识别。[#33](https://github.com/1848639272/AzurAssistant/pull/33)
- **MooRKeyun** 贡献了路线定时切换角色功能。[#39](https://github.com/1848639272/AzurAssistant/pull/39)
- **NagiManaka** 补充星临图志速刷的繁体入口与开场横幅识别。[#40](https://github.com/1848639272/AzurAssistant/pull/40)
- **Nero12-hs** 改进星临图志固定栏位、空栏顺延和云游戏恢复。[#41](https://github.com/1848639272/AzurAssistant/pull/41) 同时贡献每日 Boss 速刷的走位、识别与战斗流程。[#48](https://github.com/1848639272/AzurAssistant/pull/48)
- **kiloveice** 改进未购买豪华游记时的任务页识别。[#42](https://github.com/1848639272/AzurAssistant/pull/42)
- **kiloveice** 贡献星临图志扫描、图鉴过滤及速刷进度记录。[#47](https://github.com/1848639272/AzurAssistant/pull/47)
- **kiloveice** 贡献自动磨坊的定时领取和多品级原料选择功能。[#51](https://github.com/1848639272/AzurAssistant/pull/51)
- **CCND214** 贡献孵化词条筛选和订单、闪亮奇珍、制作及买种改进。[#64](https://github.com/1848639272/AzurAssistant/pull/64)
- **guluoshen** 贡献星临图志续刷、路线地图预览，并参与飞行转向、按键续期、断点续跑、脱困记忆和绕圈保护。[#65](https://github.com/1848639272/AzurAssistant/pull/65) [#67](https://github.com/1848639272/AzurAssistant/pull/67) [#69](https://github.com/1848639272/AzurAssistant/pull/69) [#81](https://github.com/1848639272/AzurAssistant/pull/81) [#82](https://github.com/1848639272/AzurAssistant/pull/82) [#83](https://github.com/1848639272/AzurAssistant/pull/83)
- **Nero12-hs** 改进每日 Boss 速刷的飞行、拖图和移动恢复。[#71](https://github.com/1848639272/AzurAssistant/pull/71)
- **kiloveice** 改进祖赞卡之梯的识别与投放预测，贡献自动奇波对决。[#77](https://github.com/1848639272/AzurAssistant/pull/77) [#80](https://github.com/1848639272/AzurAssistant/pull/80)
- **jiahexy** 提供新芽山谷每日随机宝箱路线，并贡献弗利斯城邦宝箱路线的多个路段和点位。[路线 #1](https://github.com/1848639272/AzurAssistant-Routes/pull/1) [路线 #3](https://github.com/1848639272/AzurAssistant-Routes/pull/3) [路线 #4](https://github.com/1848639272/AzurAssistant-Routes/pull/4)
- **qhuwa** 补充邮件附件已全部领取时的提示识别。[#49](https://github.com/1848639272/AzurAssistant/pull/49)

### 角色送礼、捕捉和运行优化

- **RedContritio** 改进多桩孵化时的选蛋顺序和跨桩回绕。[#106](https://github.com/1848639272/AzurAssistant/pull/106)
- **CCND214** 提供角色送礼的偏好、数量设置和执行流程。[#112](https://github.com/1848639272/AzurAssistant/pull/112)
- **Nero12-hs** 贡献首领速刷慢图复核、超时重试和旧帧保护。[#85](https://github.com/1848639272/AzurAssistant/pull/85)
- **guluoshen** 贡献自动捕捉、接近和返航、结算记录、记录蛋设置及取帧和 OCR 优化。[#107](https://github.com/1848639272/AzurAssistant/pull/107) · [#108](https://github.com/1848639272/AzurAssistant/pull/108) · [#109](https://github.com/1848639272/AzurAssistant/pull/109) · [#110](https://github.com/1848639272/AzurAssistant/pull/110) · [#111](https://github.com/1848639272/AzurAssistant/pull/111)
  - 捕捉分支使用的部分飞行、地形解析与恢复能力来自 [#81](https://github.com/1848639272/AzurAssistant/pull/81) · [#83](https://github.com/1848639272/AzurAssistant/pull/83) · [#84](https://github.com/1848639272/AzurAssistant/pull/84) · [#86](https://github.com/1848639272/AzurAssistant/pull/86) · [#87](https://github.com/1848639272/AzurAssistant/pull/87) · [#88](https://github.com/1848639272/AzurAssistant/pull/88) · [#89](https://github.com/1848639272/AzurAssistant/pull/89)。
  - 点位读取、扫描记录和避障复用了部分地图组件。[#91](https://github.com/1848639272/AzurAssistant/pull/91) · [#92](https://github.com/1848639272/AzurAssistant/pull/92) · [#93](https://github.com/1848639272/AzurAssistant/pull/93) · [#94](https://github.com/1848639272/AzurAssistant/pull/94) · [#95](https://github.com/1848639272/AzurAssistant/pull/95) · [#96](https://github.com/1848639272/AzurAssistant/pull/96) · [#97](https://github.com/1848639272/AzurAssistant/pull/97) · [#98](https://github.com/1848639272/AzurAssistant/pull/98) · [#103](https://github.com/1848639272/AzurAssistant/pull/103)

## 许可

[![GNU GPLv3](https://www.gnu.org/graphics/gplv3-127x51.png)](LICENSE)

Copyright © 2026 o柴v柴o、jinitaimei-114514（各自贡献的部分）。

蔚蓝助手的自有程序代码与构建脚本采用 GNU 通用公共许可证第 3 版（`GPL-3.0-only`），包括 jinitaimei-114514 贡献的画面缩放与坐标映射代码。你可以按该许可证使用、研究、修改和再分发这些代码。分发二进制版本时，请依照第 6 条提供对应源码。安装后可在程序目录打开 `LICENSE` 阅读英文原文。[许可证全文](LICENSE)

随程序分发的第三方组件与 OCR 模型沿用各自的许可和版权声明。安装包内的 .NET 运行时使用 MIT 许可，正文和该版本的第三方通知分别见 `DotNetRuntime-MIT.txt` 与 `DotNetRuntime-ThirdPartyNotices.txt`。[第三方许可与通知](AzurAssistant/licenses/)

本项目涉及的游戏素材版权归各自权利人所有，如有侵权，请[联系作者](https://github.com/1848639272/AzurAssistant/issues)处理。
