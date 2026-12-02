# 云游戏模式设计说明

这份文档写给维护 AzurAssistant 的开发者：云游戏模式怎么接到原有的任务上、为什么这样做、改了作者的哪些文件以及怎样保证本地模式不变。使用方法见 [cloud-game.md](cloud-game.md)。

云游戏模式的代码集中在 `AzurAssistant/CloudGame/`、`AzurAssistant/assets/cloud/`、`AzurAssistant/UI/Cloud*`、`AzurAssistant/UI/MainWindow.Cloud*.cs` 和 `tools/`。作者的任务、识别器和流程大多一行不改，云模式只换掉「画面从哪里来」「键鼠往哪里发」这两头。

## 总体结构

```mermaid
flowchart LR
    subgraph Page["官方云游戏网页（WebView2 内）"]
        Video["游戏画面元素<br/>WelinkGameVideo"]
        Layer["游戏输入层<br/>gamePlayLayer（Welink SDK）"]
        Bridge["bridge.js<br/>注入的只读脚本"]
    end
    Host["CloudGameHost<br/>浏览器宿主"]
    Frames["CloudFrameSource<br/>实现 IFrameSource"]
    Input["CloudGameInput<br/>实现 IGameInput"]
    Comp["CloudGameComposition<br/>功能名单、控制模式"]
    Ctl["AutomationController"]
    Tasks["作者的任务<br/>TaskSequence、各功能任务"]
    UI["CloudGamePanel<br/>CloudInputShield"]

    Video -- "读像素" --> Bridge
    Bridge -- "共享内存：画面<br/>消息：页面状态（每 500 ms）" --> Host
    Host -- "CDP Input.*：键鼠<br/>CDP Emulation：1080p、焦点" --> Layer
    Host --> Frames
    Frames -- "1920×1080 参考空间的帧" --> Tasks
    Tasks -- "点击、按键、拖动" --> Input
    Input --> Host
    Ctl -- "validateStart" --> Comp
    Comp -- "进入自动模式" --> Host
    Host --> UI
```

- **官方云游戏网页**：https://azurpromilia.manjuu.com/cloudgame ，由 Welink 云游戏 SDK 驱动。游戏画面是一个 id 为 `WelinkGameVideo` 的 `<video>` 或 `<canvas>`，键鼠由输入层 `gamePlayLayer` 接收后转发到云端电脑。这些 id 和网页上的提示文字都写在 `assets/cloud/page-rules.json` 里，网页改版时只改这个文件。
- **bridge.js**：在每个新文档创建时注入顶层页面（`AddScriptToExecuteOnDocumentCreatedAsync`）。它是只读的：不改网页的 DOM、全局变量和原型，也不拦截或修改任何事件。它做两件事：把游戏画面复制进宿主提供的共享内存；每 500 ms 报告一次页面状态（游戏区域位置和码流大小、可见性、焦点、断开提示文字、指针锁定等）。
- **CloudGameHost**：管理 WebView2 和网页。它是一个按功能拆成多个文件的 partial 类：`CloudGameHost.cs`（初始化、导航事件、状态）、`.Browser`（1080p 缩放、控制模式、导航命令）、`.Messages`（网页消息）、`.Frames`（截图）、`.Input`（CDP 键鼠）、`.KeepAlive`（防挂机）。浏览器数据（含云游戏登录状态）保存在数据目录的 `cloudgame-data/`。
- **CloudFrameSource / CloudGameInput**：实现作者的 `IFrameSource` 和 `IGameInput`（另加 `IGameWindowFocus`），所以作者的 `CapturePreviewService`、`InputCoordinator` 和所有任务不需要知道画面来自网页。帧的窗口句柄是 WebView2 宿主窗口、进程号是助手自己，作者对「帧和输入是否属于同一个游戏窗口」的检查照常生效。
- **CloudGameComposition**：云模式的接入点。`Bootstrapper` 在云模式下创建它，把它的 `ValidateStart` 交给 `AutomationController`。它维护云模式能运行的功能名单 `SupportedInCloudMode`，名单之外的功能在启动时被拒绝并提示「云游戏模式暂不支持」，不会走到操作本地客户端的代码。
- **界面**：`CloudGamePanel` 是主窗口右侧的游戏面板；`CloudGameSettingsCard` 是设置页的云游戏卡片；`CloudInputShield` 是任务运行时盖在游戏画面上的遮罩窗口。

运行模式在启动时由设置 `GameMode`（`Local` / `Cloud`，默认 `Local`）决定，运行中不切换，切换后重启生效。

## 云游戏网页的特点

云游戏网页和本地客户端有几处根本的不同，后面的很多设计都由它们决定：

- **码流大小跟着页面大小走。** 页面按面板实际大小显示时，码流约 1282×720；页面固定成 1920×1080 后，约 1 秒码流才跟上到 1920×1080。网络变差时码流也会变小。作者的识别基准、模板和 OCR 区域都按 1920×1080 校准，所以任务运行时页面必须固定在 1920×1080，且要等码流真正跟上。
- **约 5 分钟没有键鼠输入就被踢下线**（网页显示「心跳超时踢出」，串流结束代码 1020）。实测在助手最后一次输入后 5.1 分钟断开，3 分钟没问题。**1 像素的鼠标移动不算操作**（连续移动三次后照样断开）；**短按 Alt 算操作**。长战斗、加载画面和倒计时都可能超过 5 分钟。
- **输入层的焦点规则。** SDK 只有在输入层收到 `focus`（或 `mouseenter`）后才转发按键，收到 `blur` / `mouseleave` 就停止。真实鼠标移出面板就足以关掉按键转发。
- **SDK 逐个事件检查修饰键。** 鼠标或键盘事件里说 Shift / Ctrl / Alt 没按住，SDK 就把它松开。合成的事件如果不带用户真实的修饰键状态，用户按住的 Shift 会变成连按。
- **视频压缩。** 画面是视频流，小字、细描边、半透明按钮会变糊或掉色，模板得分和 OCR 置信度比本地低一些。
- **加载更慢、波动更大。** 从点「开始游戏」到出现画面要几秒到十几秒；游戏里的加载画面普遍比本地长，偶尔长得多（具体数据见末尾「关键实测数据」）。
- **网页自己的提示。** 断开、时长用完、风控验证等都以网页文字出现。`page-rules.json` 把它们分成 `Fatal`（结束，带原因）、`Transient`（例如「网络重连中」，暂时的）和 `NotInGame`（不在游戏里）。宿主只接受 `TrustedOrigins` 里的来源发来的消息。
- **离开页面的确认框。** 网页在离开时会弹浏览器自己的「离开此网站？」对话框，会卡住助手发起的刷新。助手发起导航时先关掉页面的离开提示，导航期间离开类问题自动回答「离开」，其他对话框照常不显示。

## 截图、键鼠和控制模式

### 截图

1. 宿主用 `PostSharedBufferToScript` 给网页一块共享内存。
2. 任务要一帧时，宿主发 `capture` 消息；bridge.js 读出游戏元素的像素写进共享内存，再回一条 `frame` 消息。
3. `CloudFrameSource` 把 RGBA 原地转成 BGRA，交给任务。

读像素有两种方式，由 bridge.js 自己选：

- **worker（默认 "auto"）**：主线程只做 `createImageBitmap`（GPU 快照），交给 Web Worker 读像素。主线程每帧只被占用约 0.5–0.7 ms。
- **主线程（"main"）**：在主线程上画到画布再读回，每帧阻塞页面中位约 15–19 ms、最多约 50 ms（这段时间 SDK 不能画画面、不能转发用户按键）。worker 连续 3 次失败或页面不允许 worker 时永久退回这种方式。

网页读画面连续 3 次失败（例如 WebGL 画布读回全透明）时，宿主改用 CDP `Page.captureScreenshot`，这是最后的备用方式，可能截进网页上的悬浮元素。

**帧大小。** 码流大小会变（见上一节），但 `CloudFrameSource` 一律把帧报告成 1920×1080 参考大小。原因：作者的任务把「帧大小变了」当成换了游戏窗口，委托列表和菜单恢复会因此失败；而码流变化只应该让任务重新观察。页面刚固定到 1080p 时，码流还小的帧最多跳过 5 秒，之后放大使用并记一行日志。判断「码流还没跟上」同时看帧本身和页面报告的码流大小：页面内截图总是按 1920×1080 画，单看帧会把放大的小码流当成已经跟上。

### 1080p 锁定

任务运行时用 CDP `Emulation.setDeviceMetricsOverride` 把页面固定成 1920×1080 CSS 像素、像素比 1，再缩小到面板大小显示（设置 `CloudLock1080p`，默认开）。手动游玩时不锁：页面缩小显示时 Chromium 会把真实鼠标的移动放大 1/缩放比（普通面板约 3 倍），转视角太快，所以手动游玩时按页面实际大小显示，和在 Edge 里玩一样。代价是手动游玩时码流约 1282×720，任务开始后约 1 秒才回到 1920×1080，这就是上面「等码流跟上」的来源。

面板大小改变时，在新的缩放生效之前所有观察都作废，`CloudGameInput` 让任务重新观察。

### 键鼠（CDP）

`CloudGameInput` 通过 CDP `Input.dispatchMouseEvent` / `Input.dispatchKeyEvent` 发送输入。这是浏览器层面的输入，网页收到的是正常的可信事件；不移动系统光标，也不需要窗口在前台。

- **坐标**：CDP 鼠标坐标在缩放后的视图里，不在模拟的 1920×1080 页面里。页面上的点 (x, y) 要发成 (x·scale, y·scale)。实测点击误差最大 0.5 像素。
- **按键**：`CloudKeyMap` 把作者的按键名换成 DOM 的 `key` / `code` / `keyCode`。每个事件都带上用户当前真实的 Shift / Ctrl / Alt 状态（见上一节）。
- **焦点**：发按键前先让输入层 `blur` 再 `focus`，在它已有焦点时也能触发一次新的 `focus`，确保 SDK 转发按键。任务运行时打开 CDP 焦点模拟（`Emulation.setFocusEmulationEnabled`），助手窗口被别的窗口盖住时按键照样有效。
- **拖动**：游戏按松开那一刻的速度计算列表惯性。本地输入松开前停 120 ms；云端最后几次移动可能挤在一起到达，所以停 400 ms，让松开速度接近 0（委托列表两次拖动之间必须有重叠）。
- **画面检查**：帧的新旧和视口版本检查和本地输入一样；游戏元素或码流大小变化都会让观察作废。
- **滚轮**（`ScrollAsync`）：作者的路线自动采集遇到多行交互时用滚轮切换选项。本地输入里 +1 格是 Windows 的 +120（向前推，选项往上走）；CDP 和网页的滚轮方向相反（正数向下），所以云输入 +1 格发 `mouseWheel`、`deltaY = −120`，−1 格发 +120，只发一个事件、不移动指针。位置取用户最后一次指针位置（在游戏区域内时），否则取画面中心；画面要在 500 ms 内，和本地输入一样。**只接受 ±1 格**，和本地输入一致，其他数值直接拒绝，不拆成多格。共存模式下按「按键」处理：用户按着 Alt / Ctrl 或正在打字时拒绝，事件带上用户当前的修饰键。

### 控制模式和防挂机

`CloudControlMode` 表示现在谁在操作网页：

- **Manual**：用户在面板里自己玩，助手不发输入。
- **Automation**：任务在操作。页面锁 1080p、打开焦点模拟；`CloudInputShield` 盖住游戏画面（半透明，接住所有点击并说明原因），键盘焦点移出浏览器。这样任务和用户的手不会同时操作，用户的点击也不会打乱任务。

任务开始时 `AutomationController` 会经过 `ValidateStart`，`CloudGameComposition` 在这里记下下一次运行的模式，任务准备时切过去；没有任务在跑时窗口切回 Manual。

遮罩是一个不激活的无边框窗口：WebView2 是单独的原生窗口，普通 WPF 元素画不到它上面。背景用 alpha=1 的近乎透明色，因为分层窗口只在 alpha 为 0 的地方让点击穿过。

**防挂机**（`CloudGameHost.KeepAlive`）只在 Automation 模式下运行：任务 90 秒没有发出任何输入（在等战斗、加载、倒计时）就短按一次左 Alt。网页像转发任务按键一样转发它；游戏里 Alt 只在按住时显示光标，没有游戏动作。用 Alt 而不是鼠标移动，是因为 1 像素移动不算操作。

云模式下主窗口不收进托盘，游戏面板也不能折叠，因为隐藏的浏览器停止绘制，任务会拿不到画面。

## 本地模式不变的保证

原则：本地客户端模式的行为和作者的版本完全相同。对作者文件的每一处改动，要么只在云模式执行，要么本地模式下传空（`null`、`false`、0），效果和原来一样。需要修正作者的识别器或任务时，只给它加一个可选参数，为空时走原来的代码。设置文件只增加字段，都有默认值，旧设置读进来不丢字段。每一节都列出该部分对作者文件的改动和隔离方式。

这一部分对作者文件的改动：

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 云模式创建 `CloudGameHost`，画面来源换成 `CloudFrameSource`，输入换成 `CloudGameInput`；创建 `CloudGameComposition` 并把 `ValidateStart` 交给 `AutomationController` | `cloud` 为 `null`，每个分支都是原来的对象 |
| `Composition/AutomationController.cs` | 可选参数 `validateStart`：一条龙、实时辅助、导航测试、路线、录制开始前各问一次 | 不传，原样 |
| `Runtime/AssistantSettings.cs` | `GameMode`（默认 `Local`）和云游戏设置字段，都有默认值 | 不读取；旧版程序读到新字段会忽略 |
| `UI/MainWindow.xaml` | 右侧两列（分隔条、游戏面板），首页标题绑定 `TargetLabel`，设置页加云游戏卡片 | 两列宽度为 0、面板折叠；标题仍是 AzurPromilia.exe |
| `UI/MainWindow.Presentation.cs` | 云模式点关闭时不收进托盘 | 条件里加了 `!IsCloudMode`，本地不变 |
| `AzurAssistant.csproj`、`packages.lock.json` | `Microsoft.Web.WebView2` 包；使用系统自带的 Evergreen 运行时，不打包 Chromium | — |
| `.gitignore` | 浏览器数据目录 `cloudgame-data/` | — |

## 启动、关闭和视频画面下的识别修正

这一部分让一条龙在云模式下完整运行（自定义路线除外）：自动「开始游戏」、进入游戏时的重连、关闭游戏、剩余时长检查，以及视频画面下的识别修正。

### 网页按钮和免费按钮名单

云游戏网页上有付费按钮（加速排队、开通、充值等），助手**只点允许名单里的免费按钮**，并且每一次点击都要过三道检查（`CloudPageDriver`）：

1. 目标来自允许名单的查找函数：开始游戏、节点弹窗的「开始游戏(N)」、每日免费时长提示、普通提示的「我知道了」、悬浮球、「退出游戏」和它的确认。
2. 按钮文字和它所在的弹窗里都没有付费字样（`page-rules.json` 的 `DenyWords`：加速、开通、充值、购买、付费、支付、元……）。
3. 点击前一刻再探测一次，确认那个位置最上层确实是这个按钮。

每次点击都写日志。按钮扫描由注入的只读脚本 `pagescan.js` 完成；`page-rules.json` 升到版本 2，加入了网页按钮和弹窗的文字。

### 启动、重连、关闭、剩余时长

- **启动（`CloudGameLauncher`）**：挂在 `AutomationController` 原有的 `launchGame` 钩子上，在一条龙读画面之前运行；可选参数 `launchGameBudget` 给它留时间，并让云模式不检查启动器路径。它只点上面名单里的按钮；排队时不碰任何付费选项；遇到登录、安全验证、实名认证、时长用完、免费时长低于设置值（`CloudMinFreeMinutes`）时停下并说明原因，留给用户处理。
- **进入游戏时的重连（`CloudJourneyReconnect`）**：作者的「进入游戏」确认游戏自己的「重启」提示后，本地版会等新的 AzurPromilia 窗口并通过启动器重新启动。浏览器里游戏窗口不变，所以云模式改为等串流回来：同一个元素原地重启、出现新元素，或者网页回到首页时再通过启动器点一次「开始游戏」。
- **关闭（`CloudGameCloser`）**：悬浮球 → 「退出游戏」 → 弹窗「结束串流并退出云游戏」 → 「确认」，然后确认回到首页，并记录结束前后的剩余时长。悬浮球平时一半在窗口外、鼠标悬停才滑进来，所以先悬停、再看一次、再点它现在的位置。画面卡顿时确认弹窗出现得慢，再点之前多等 2 秒。找不到按钮就刷新网页（会切断串流）并提醒用户检查。作者的 `ExitGameTask` 完成文字可以替换，云模式不说「已确认 AzurPromilia.exe 关闭」。
- **剩余时长（`CloudTimeBalance`）**：网页加载时和每次会话后自己去查余额，助手只读这些响应，不发请求。
- **网页快照（`CloudPageSnapshot`）**：保存每个可见按钮、弹窗、图片说明、输入框的文字、位置和样式名，以及整页截图（`logs/cloud/page-snapshot-*`）。面板按钮手动保存；启动或关闭失败时自动保存，用来排查网页改版。

### 识别修正（`CloudTolerances`）

下面的问题是在云游戏画面上遇到、作者的版本还没有处理的。只在云模式打开；作者如果认为本地也会遇到，可以直接去掉开关。

| 问题 | 修正（开关） | 依据（云画面截图离线重放） |
|---|---|---|
| 委托战斗中「F1」小字在紧框里一个字都读不出 | `WideAutoKeyRetry`：读不出时框每边扩 6 像素（仍只框 F1），先 ×3 再 ×2 重读，判定条件不变 | 原框结果为空，大框读出 F1 |
| 没有豪华版的账号，通行证上「解锁豪华版游记」认不出（按钮半透明） | `DeluxeLockedButton`：奖励页、任务页各一张模板，只用来判断「没有可领取」，任务从不点它 | 原模板 0.39–0.48（门槛 0.80），新模板 0.99–1.00 |
| 离开任何副本都有超过 25 秒的加载画面 | `LongDungeonExit`：第一次等待用加载时限；作者只对往厄残影这样做 | 日常委托离开副本时超时 |
| 孵化桩蛋上的「孵化中 / 排队 / 可收取」小角标略糊 | `HatcheryBadgeThreshold` = 0.75（作者 0.85） | 孵化中 0.840；没有角标的蛋最高 0.42 |
| 点「开始旅程」后云游戏的加载画面可能超过作者的 60 秒 | `EnterGameTimeout` = 3 分钟：`FeatureCatalog` 云模式时把它作为 `StartJourneyTask` 的 `entryTimeout`（上限，不是固定等待；低性能模式照样放大） | 实测一次「进入游戏」60 秒超时；同一天另两次 32、55 秒 |
| 危机讨伐列表的名字丢字（「顺路帮个忙」连续读成「顺路帮个」），作者要求全名相等，于是判「未找到」 | `CrisisNameReread`：一行读得有把握、但读出的名字不是任何难度的危机名称时，照作者处理低把握字的做法把这一行放大 2 倍重读，重读出名单里的名字才采用，否则保持原结果；不按「前几个字相同」算。找不到副本时把当时的列表画面存进 `logs/cloud/crisis-list-*.png`（`SaveDiagnosticFrame`），日志写明位置 | 实测一次（当时没存列表画面）；离线重放里名单内的名字结果不变 |

模板得分在云画面上普遍是 0.94–1.00，大部分识别不需要修正；受影响的是小字 OCR、细描边和半透明按钮。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 云模式用网页版的关闭游戏、进入游戏重连、启动游戏；把 `CloudTolerances` 交给 `FeatureCatalog` | `cloudDaily` 为 `null`，传原来的函数 |
| `Composition/AutomationController.cs` | 可选参数 `launchGameBudget`：有值时不检查启动器路径，并加到总时限里 | 不传，原样 |
| `Composition/FeatureCatalog.cs` | 可选参数 `exitGameMessage`、`cloudTolerances`，转交给下面的识别器和任务；`EnterGameTimeout` | 不传，原样（进入游戏仍 60 秒） |
| `Features/BattlePass/BattlePassRecognizer.cs`（+ `recognition.json` 两个条目、两张图） | `DeluxeLockedButton` | 参数为空；本地代码不查这两个条目 |
| `Features/Commissions/CommissionRecognizer.cs`、`CommissionTask.cs` | `WideAutoKeyRetry`、`LongDungeonExit`、`CrisisNameReread`、找不到危机副本时保存列表画面 | 参数为空，原样 |
| `Features/HomeCenter/HatcheryRecognizer.cs` | `HatcheryBadgeThreshold` | 参数为空，原样 |
| `Features/ExitGame/ExitGameTask.cs` | 完成文字可替换 | 不传，原文字 |
| `Runtime/AssistantSettings.cs` | `CloudMinFreeMinutes` 等字段 | 不读取 |

## 在助手里手动游玩

用户可以在面板里直接玩：鼠标转视角、收起侧栏（默认 F8）、全屏（默认 F11），快捷键可改（`CloudHotkeySet`）。

### 为什么助手自己锁定鼠标

游戏在转视角时请求指针锁定。实测锁定期间，内置浏览器报告的 `movementX/Y` 是 Edge 里同样手部动作的 60–700 倍，单个事件最多约 1000 像素，而且每秒都不一样，镜头乱转，没有任何系数能修正。所以开启修正（设置 `CloudRawMouseFix`）后：

- `mousefix.js` 丢掉浏览器在锁定期间产生的 mousemove。
- 助手用 Windows 原始输入（`CloudRawMouse`）读鼠标设备计数，按 Edge 的方式换算：设备计数 × Windows 指针速度 ÷ devicePixelRatio × 用户速度系数（`CloudMouseSensitivity`，1 = 和 Edge 一样）。换算忽略「提高指针精确度」，因为它随手速变化。结果在锁定元素上作为 mousemove 发给网页。SDK 自己的灵敏度系数保持为 1。
- **虚拟指针锁**：`requestPointerLock` / `exitPointerLock` / `pointerLockElement` 由助手回答。浏览器从不真正锁定，所以不会出现「按 Esc 显示光标」提示条，菜单关闭后重新锁定也不需要点击；Esc 作为普通按键到达游戏。助手把光标固定在原处（网页隐藏它），每个周期重新应用，因为其他程序可能重置光标限制。
- **指针锁辅助**：菜单关闭后游戏不经点击就重新锁定，WebView2 可能拒绝（光标隐藏了但没锁，转到屏幕边缘就停）。助手带着用户手势重发请求：只在手动游玩时、不在点击之后、每秒最多一次、连续最多三次。

生成的鼠标事件同样带上真实的修饰键状态；点击、滚轮和按键原样通过。

### 布局和快捷键

- 三种布局（`MainWindow.CloudLayout`）：普通（侧栏 + 页面 + 游戏面板）、收起侧栏（只有游戏面板和工具栏）、全屏（黑底上的 16:9 画面，盖住整个显示器）。
- F8 / F11 只在助手窗口激活时注册，不抢其他程序的键；键盘在浏览器里时也有效（浏览器是另一个进程）。
- 判断「键盘在不在游戏里」时同时看 WPF 焦点和真实的 Win32 焦点，因为 WPF 不一定把另一个进程的浏览器窗口标为有焦点。
- 单独按下松开 Alt（或 F10）会让窗口进入菜单模式（`SC_KEYMENU`），抢走鼠标、结束游戏的指针锁定，所以主窗口拦掉这一下（Alt+Space 仍可用）。
- 手动游玩时暂停首页预览，因为每次预览截图都会让网页卡一下。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 改快捷键时同步云模式的快捷键（约 15 行） | 只在 `cloud` 不为 `null` 时执行 |
| `Runtime/AssistantSettings.cs` | 手动游玩的设置字段 | 不读取 |

## 实时辅助（边玩边开）

跳过对话、拾取、挖矿砍树、自动传送、隐藏 UID 在云模式下可用，而且**运行时用户可以同时手动游玩**。动作本身就是作者的 `RealtimeTask`、`RealtimeRecognizer`、`PickupRecognizer` 和白名单，一行没改；云模式只在输入和外围做事。

### 共存模式：为什么不屏蔽玩家

实时辅助的意义就是边玩边开，屏蔽玩家等于不能用。所以加了第三种控制模式 **Coexist**：不盖遮罩、不开焦点模拟、取帧不暂停，页面仍固定 1080p（识别基准）。代价是助手和用户可能同时操作，所以每次点击或按键前，`CloudCoexistGuard` 先看用户的状态，不合适就抛作者已有的 `InputUnavailableException`（作者的约定：什么都没发出，`RealtimeTask` 等一会儿重新观察）：

- 助手窗口不在前台，或游戏画面没有键盘焦点（对应本地版的 `RequireForeground`）；
- 用户按住 Alt、Ctrl（点击时还包括鼠标键、Shift）；
- 网页焦点在聊天框或输入法正在组字；
- 鼠标处于锁定（视角模式）时不点击。

共存模式下按键前**绝不让输入层失焦**：`blur` 会关掉 SDK 的按键转发，松开用户正按着的键（例如按 W 跑步时）。暂停 / 停止快捷键在实时辅助期间也占用，和本地版一样。

1080p 锁定期间页面的像素比被模拟成 1，所以锁定时忽略页面上报的像素比；否则在 150% 显示缩放下，共存模式的转视角比手动游玩快 1.5 倍。

### 网页内覆盖层

本地版的 UID 遮罩、状态边框和浮动日志是跟随游戏窗口的点击穿透窗口；云模式没有游戏窗口，所以 `overlay.js` 把它们画在网页里的游戏画面上，不接收鼠标，截图读的是游戏元素本身，不包含覆盖层。官方网页的游戏层压在普通 `z-index` 之上，所以覆盖层放在浏览器的顶层（手动 popover：高于所有 `z-index`，Esc 和点击不会关掉它），不支持时退回最高 `z-index`。覆盖层是 `<html>` 的子元素而不是 `<body>` 的：助手读 `<body>` 文字判断排队、断开、时长消息，覆盖层的日志行不能被当成这些。

### 截图对网页的影响

实时辅助一直在截图，截图对页面主线程的占用直接影响用户的手感，所以默认的 worker 方式（见「截图」）在这里最重要。设置 `CloudCaptureMode` 可以切回 "main" 做对比，开发工具 CaptureBench 可以离线比较两种方式。

### 包装识别器必须转交带默认实现的接口成员

「实时辅助识别记录」（`CloudRealtimeDiagnostics`）包装 `IRealtimeRecognizer`，只记录识别结果（拾取行 OCR 原文、置信度、模板得分，难判断的画面 UID 涂黑后存进 `logs/cloud`），不改变任何观察。它必须显式转交接口里**带默认实现**的成员（`IsToolActive`、`ReadEggPageAsync`、`ReconfirmsSelection`、`ConfirmSelectionAsync`）：漏掉一个时编译不报错，但调用会悄悄走接口的默认实现，而不是作者识别器里的实现。**提醒**：以后给 `IRealtimeRecognizer` 加带默认实现的成员时，这个包装类要同步。

记录在旁边运行，从不排在助手动作之前，否则会拖慢按 F。样本最多保留最新 100 张。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 云模式的实时辅助用网页内 UID 遮罩代替 `UidOverlayTask`（1 行） | `cloudDaily` 为 `null`，原样 |
| `Composition/FeatureCatalog.cs` | `CreateRealtime` 里云模式把识别器交给 `WrapRealtimeRecognizer`（约 3 行） | `_cloud` 为 `null`，原来的识别器 |
| `Runtime/AssistantSettings.cs` | `CloudCaptureMode`、`CloudRealtimeSamples` | 不读取 |

## 导航和路线

导航测试、运行路线、一条龙的自定义路线在云模式下可用。作者的导航、路线、拾取代码不改，云模式提供导航需要的输入（短步、长按 W、二段跳、相对转向），并补两处视频画面上读不准的识别。

### 输入

- **相对转向：直接派发 `movementX`。** SDK 把每个鼠标事件的 `movementX`（限制在 ±127）累加进发给服务器的相对移动计数，锁定与否都一样。所以 `MovePointerRelativeAsync` 在输入层上直接派发带精确 `movementX` 的 mousemove（拆成 ±127 以内的几个事件），由 `mousefix.js` 的 `__azurAssistMove` 发出。这样既不需要指针锁定（内置浏览器的锁定移动量是错的，见「手动游玩」），也不经过浏览器的坐标和缩放换算，1080p 锁定、显示缩放和布局都不影响转多少。作者的 `CoordinateMover` 自己校准每单位转多少度。
- **短步、长按**（`CloudKeyHold`、`CloudGameInput.Navigation`）：和本地输入同样的限制（WASD 之一，40–400 ms，观察不超过 500 ms，所有退出路径都松开）。W 持续按住时同一视口的新帧续期，800 ms 没有新帧就自动松开。网页里另有看门狗：最后一次续期 1.2 秒后网页自己发松开，防止助手界面线程卡住、松开发不出去。按住键时不做防挂机（防挂机会让输入层失焦再获焦，网页会因此松开所有键）。
- **二段跳**（`JumpAsync`）：和作者的 `WindowsGameInput` 一样，两次空格各按 25 ms，按下相隔 50 ms。

### 延迟补偿

云游戏「按键到画面变化」约 0.1–0.2 秒，本地只有一两帧。作者的导航在每次路线开始和传送后按一次空格再等 3 秒；`CloudLatencyProbe` 借这一下：按键前截一次画面中心，然后连续截 1.5 秒，取第一张明显不同的。最近 5 次的中位数（限制在 80–250 ms，测到之前用 150 ms）作为短步和转向发出后的额外等待，让作者后面固定的等待从「效果已经在画面上」开始算。

### 视频画面下的识别

`FeatureCatalog` 在云模式下把导航识别器交给 `WrapNavigationRecognizer`（`CloudNavigationDiagnostics`），它记录识别情况，并替换两项在视频上读不准的结果：

- **小地图朝向：为什么用彩色模板。** 作者的读法对严格橙色像素拟合实心轮廓；画面上 15 像素的箭头又软又淡，常贴着图标或浅色路面，读出率很低，有时读反 180°（离线：33 个读出 4 个，其中 2 个反向）。读不出时每次转向要等 2.6 秒才退回到用短步位移判断方向，路线很慢。只放宽颜色同样读不出。`CloudFacingReader` 改为直接拿彩色画面和模板 `assets/cloud/minimap-arrow.png` 比：模板由 33 个已知朝向的真实画面箭头（含浅色路面和白色地面上的）转到朝北后平均而成，掩码是箭头本体和描边；每 3° 一个旋转，得分 ≥ 0.45 且比相差 45° 以上的所有旋转高至少 0.10 才接受。带掩码的匹配由 `CloudTemplateMatch` 自己算（OpenCV 的带掩码 `CCoeffNormed` 每次约 2.5 ms，一帧要试 120 个旋转），每帧几毫秒。
- **地区地图上的角色箭头**（`CloudMapMarkerReader`）：作者只保留箭头棕色描边（红比绿高至少 20）；画面上细描边掉色，红只比绿高 6–15，什么也找不到。只放宽颜色时真箭头 0.79、其他位置最高 0.70，分不开。现在在亮黄色填充处找候选，周围用作者的箭头图（彩色、只取描边掩码）每 5° 比较：真箭头 0.78，最好的其他位置 0.36；只有一处 ≥ 0.60 且其他都 < 0.50 才接受。只在作者的读法没找到时补认。
- **走跑提示**：作者读不出时，同样的 OCR 结果平均置信度 ≥ 0.70 也接受（作者 0.80），但文字必须正好是「已切换至步行状态」或「已切换至奔跑状态」。

和实时辅助一样，这个包装类实现 `INavigationRecognizer` 的每个成员，包括带默认实现的那些；作者给接口加成员时要同步。

### 流程修正

| 问题 | 修正 | 本地模式 |
|---|---|---|
| 视频小地图在移动窗口内确认不了位置（读取失败或耗时 0.7–1.4 秒），按住 W 在作者的 1.8 秒受阻检查能起跳之前就结束了，被栅栏挡住时停在「连续三次原地重获坐标」 | `LastResortJump`（只用于路线）：停止之前用作者自己的越障动作（按住 W + 二段跳）试一次，之后再卡住照常停止 | `RouteTask` / `CoordinateMover` 参数 `lastResortJump` 为 `false` |
| 云端电脑传送后的加载画面可能超过作者的 60 秒（另一次只要 4 秒），路线停在「验证传送后地图与落点」 | `INavigationRecognizer` 加默认为 `null` 的 `TeleportArrivalTimeout`，`MapTeleporter` 用它代替固定的 60 秒；云模式的包装返回 3 分钟（上限，不是固定等待） | 作者的识别器不实现它，仍是 60 秒 |
| 云游戏的加载画面常超过作者在路线开头「确认传送起点」的 12 秒（实测加载画面 26–77 秒），任务被叫停 | `INavigationRecognizer` 再加默认为 `null` 的 `StartConfirmTimeout`，`MapTeleporter` 的「确认传送起点」用它代替固定的 12 秒；云模式的包装返回 90 秒（上限，不是固定等待） | 作者的识别器不实现它，仍是 12 秒 |

### 导航期间固定布局

作者的导航一旦发现游戏区域大小变化就停止。云模式下收起侧栏、全屏、码流分辨率变化都会改变它，所以导航测试和运行路线（包括带自定义路线的一条龙）在 Automation 模式下运行，期间暂停收起和全屏。面板「跳跃测试」让角色向前走约半秒并做一次二段跳，网页只能确认发出了两次空格，游戏是否跳了两次由用户看。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/FeatureCatalog.cs` | 导航识别器经过 `WrapNavigationRecognizer`；路线传 `lastResortJump` | `_cloud` 为 `null`，原来的识别器、`false` |
| `Features/Routes/RouteTask.cs`、`Game/Navigation/CoordinateMover.cs` | 可选参数 `lastResortJump` | 默认 `false`，原样 |
| `Game/Navigation/MapPosition.cs`（`INavigationRecognizer`）、`MapTeleporter.cs` | `TeleportArrivalTimeout`、`StartConfirmTimeout` | 默认 `null`，60 秒、12 秒 |
| `Runtime/AssistantSettings.cs` | `CloudNavigationSamples` | 不读取 |

## 路线录制

录制和实时辅助一样运行在 Coexist 模式（`CloudRouteRecording`）：用户自己走，按「记录当前点」快捷键（`CloudRecordPointHotkey`，默认 F7）记点。快捷键只在窗口激活且有录制草稿时注册，否则这个键交给游戏；所有布局下都能用。每次记点的结果在游戏画面上显示一行提示（`overlay.js` 的提示行，`CloudGameHost.ShowGameNotice`）。

- **传送步骤的接管**（`CloudGameHost.Takeover`）：录到「前往目标传送点」时，作者的录制任务要自己打开地图、传送、确认落点。这几秒切到 Automation 模式（遮罩、键盘移出游戏、焦点模拟），完成后回到 Coexist，键盘焦点还给游戏。两种模式都锁 1080p，所以游戏区域不变。
- **游戏区域变化时继续录**：作者的定位会话在游戏区域变化（收起、全屏、改窗口大小）时停止；录制时这属于正常游玩，所以包装器立刻开一个新的定位会话继续。恰好在那一刻请求的点会报失败，可以重录。录下的点和作者的版本完全一样（`Id`、`Name` 也一样）。

对作者文件的改动：`Composition/Bootstrapper.cs` 1 行（云模式把录制任务交给 `CloudRouteRecording` 包装，本地仍是 `features.CreateRouteRecording`）；`Runtime/AssistantSettings.cs` 加 `CloudRecordPointHotkey`。

## 网络监测和暂停

只对一条龙、运行路线、导航测试生效：网络严重变差时任务暂停，恢复后从原处继续；串流结束或长时间恢复不了时停止这次运行并通知用户。面板显示网络状态（良好 / 一般 / 很差）。

### 判断依据

- **网页自己的网络行**（`CloudNetworkStats`）：官方网页悬浮球菜单里「网络状态」设为「详细」时，页面上有一行「延迟、丢包率、带宽率、FPS」，bridge.js 每 500 ms 报告一次。菜单里选的画质（超清 / 原画）和帧率也读出来。没设为「详细」时日志会提醒。
- **码流大小**：低于 1920×1080 的帧永远不交给任务。锁定 1080p 后 10 秒内的小码流算正常切换。
- **网页文字**：「网络重连中」等。
- **画面清晰度**（`CloudFrameQuality`）：无参考的「再模糊」法（Crété-Roffet 等，2007）——再做一次 9 像素盒式模糊，看相邻像素差保留多少；已经模糊的帧变化小、值高。另算「纹理」（相隔 8 像素的平均差），加载、黑屏、单色这类平坦画面不做判断。按原分辨率测量（720p 放大到 1080p 必须仍显得模糊），每帧约 1–2 ms。阈值用真实云画面和它们的降级版本校准：正常 0.19–0.37，明显变糊 ≥ 0.42。

### 判断结果

`CloudNetworkMonitor` 把这些合成三档：

- **很差**（暂停任务）：页面显示「网络重连中」；帧率 ≤ 3 持续 2 秒（没有新画面）；延迟 ≥ 500 ms 或丢包 ≥ 15% 持续 5 秒；模糊度 ≥ 0.42 持续 2 秒；截图连续失败 3 秒；码流长时间小于 1080p。另有一类「画面不刷新」（例如助手窗口被最小化）也暂停。
- **一般**（只变慢）：延迟 ≥ 100 ms 持续 3 秒、丢包 ≥ 2%、帧率低于设定的 70%、带宽低于本次中位数的 35%、画面略糊。每次操作后多等一点（最多 600 ms），让作者后面的固定等待从效果出现时开始算。
- **良好**。

结果用于：暂停闸门、面板状态栏（一般为琥珀色，很差为红色）、任务中每分钟一行日志汇总、每 2 秒一行 CSV。带宽只用来推测显示的画质（最近一分钟中位数 ≥ 1.2 MB/s 为原画，≥ 0.7 为超清），不参与判断，因为加载和静止画面时带宽也会降。

### 暂停：为什么借用作者的「画面中断」闸门

作者的 `TaskPauseController.SetFrameInterruption` 已经是一个完整的「暂停后从原处继续」机制（特殊副本横幅在用）：关上时任务时钟停走（每步超时和整个运行的时限都停）、读帧、等待和输入都阻塞；重新打开后旧的观察全部作废，任务从当前画面重新观察。网络暂停需要的正是这些，所以 `CloudNetworkGuard` 只是多了一个关上它的来源，作者的任务完全不用改：

- 只撤销自己关上的中断，不动特殊副本横幅的中断；需要时每一帧都重新设一次。
- 重新打开的条件：所有「很差」原因消失满 3 秒，并且至少来了两帧好画面。
- 暂停 15 秒以上发通知；网络暂停期间不发防挂机。
- 网络暂停累计 90 秒（不算用户自己的暂停）就当作断开处理。

### 断开时停止并通知

`CloudRunSupervisor` 包住一条龙、路线和导航测试：每次运行建一个暂停闸门，并通过任务上下文的日志回调看着运行。串流结束、很差满 90 秒、画面 10 分钟不刷新时，立即停止这次运行，写明原因，发「已停止」通知，而不是一直耗到作者任务的时限。作者「关闭游戏」开始后（日志行以 `[关闭游戏] 开始` 开头，见下一条）网页回到首页是正常结束，不算断开。

`ExitGameTask` 写的是「开始：关闭游戏」，和 `TaskSequence` 其他项目的「开始执行」不同；作者改这行时这里要同步。

### 通知和网络模拟

- **通知**（`CloudNotifier`）：断开、停止、网络暂停、一条龙结束时发 Windows 通知（设置 `CloudNotifications`、`CloudNotificationSound`）。通知身份注册在当前用户下（`HKCU\Software\Classes\AppUserModelId`，微软给无包应用的做法），不改安装程序和快捷方式。通知本身静音，由助手自己播放 Windows 通知音，勿扰模式下也能听到；重要通知响两次。Windows 拒绝时改用托盘气泡。
- **网络模拟**（`CloudNetworkSimulator`，面板「网络模拟」）：测试用，只模拟助手看到的效果（延迟 +300 ms、没有新画面、降到 720p、变糊、网络重连中、断开回到首页），不限制真实网络。不保存，重启就关闭；模拟期间启动器不点网页按钮。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 一条龙、路线、导航测试的创建函数在云模式下包一层 `SuperviseDaily` / `SuperviseRoute` / `SuperviseNavigation` | `cloudDaily` 为 `null`，传同样的函数 |
| `Runtime/AssistantSettings.cs` | `CloudNotifications`、`CloudNotificationSound` | 不读取 |

## 断开后自动重进、从中断处继续

在上一节的基础上，断开不再直接停止：`CloudRunSupervisor` 结束卡住的游戏，通过启动器重新进入（只点免费按钮），再从中断处继续。每次运行最多重进 2 次，超过后按上一节的方式停止。

### 流程

1. 判定断开（串流结束、很差满 90 秒、画面长时间不刷新）。游戏还连着但不能用时先结束游戏。
2. 通过 `CloudGameLauncher` 重新「开始游戏」，跑作者的「进入游戏」。
3. 按已完成的进度重新组装运行：
   - **一条龙**：用作者的 `DailyFeatureChoice.SetSelected` 取消已完成的项目，重新组装一条龙；被打断的那一项重做。
   - **委托**：带上断开前已确认的领取份数（`CloudTolerances.PriorCommissionClaims` 交给 `CommissionTask`），不超过用户设的领取上限；已到上限就跳过。
   - **路线**：用剩下的点组成子路线（和路线页只运行部分点一样），子路线保留原路线文件里的 `AutoPickup`。续跑时的包装和作者一致：单独运行路线时和作者的路线创建一样，路线开了自动采集才包上额外奖励处理；在一条龙里，整条路线都包在额外奖励处理里（作者的一条龙本来就不看路线的自动采集）。起点是**最后到达的那个点**（是传送点就重新传送）：日志记的是正在前往的点，角色实际站在前一个点和它之间，从那里直线走向目标可能离开录制路径。如果这一段本身还在前往它的第一个点，就从那个点继续，否则每次中断都会再往回退一个点。
4. 被网络暂停打断、紧接着失败的路线或导航测试（暂停结束 30 秒内）不重进，直接从中断处继续，每次运行最多 3 次；超过后照作者的规则跳过。作者的一条龙会跳过失败的路线，没有这条规则时被网络打断的路线永远不会续跑。

每一步都发通知，每次断开都记录原因、时间和重进用时。`AutomationController` 加了可选参数 `resumeBudget`（15 分钟），加到一条龙和路线的总时限里，给重进和重复的那一段留时间。

网络模拟里的「断开回到首页」在这里表现为模拟重进：网页上什么都不点，直接继续，靠每个菜单项自己的开始检查和路线的开始检查把游戏带回来。面板「真实断开测试」会真的通过「退出游戏」结束本次云游戏，再真实地重进一次（仍只点免费按钮）。运行结束时模拟的断开一起结束。

### 进度从作者任务的日志行读出

为了不改作者的任务，进度由 `CloudRunProgress` 从作者任务**已经在写**的日志行解析出来（通过任务上下文的日志回调，任务名前缀 `[名字] ` 由 `TaskContext` 加上）。依赖下面这几行，**作者改这些日志的格式时，`CloudGame/CloudRunProgress.cs` 里的正则要同步**：

| 来源 | 日志行（确切文字） | 用途 |
|---|---|---|
| `Runtime/TaskSequence.cs` | `[项目名] 开始执行` | 当前项目 |
| 同上 | `[项目名] 完成：…`、`[项目名] 未完成：…` | 已完成 / 未完成的项目 |
| `Features/ExitGame/ExitGameTask.cs` | `[关闭游戏] 开始：关闭游戏` | 关闭游戏已开始（之后回到首页不算断开） |
| `Features/Routes/RouteTask.cs` | `[运行路线 · 路线名] 路线 路线名：i/n，点名` | 路线进度（第 i 个点，共 n 个） |
| `Features/Commissions/CommissionTask.cs`（单人类委托） | `…；本次已领取 N 份` | 已领取份数 |
| 同上（危机讨伐） | `惊喜副本本次消耗 M 个…；已领取 N 份`、`普通副本本次消耗 M 个…；已领取 N 份` | 按副本类型的已领取份数 |

项目名就是 `DailyFeatureOrder` 里的名字（「进入游戏」「日常委托」「危机讨伐」……），委托类型由任务名对应到 `CommissionKind`。

离线检查 `OfflineReplay network-resume` 用作者**真实的** `TaskSequence` 跑一条龙，所以 `TaskSequence` 的这几行改了会被它发现。路线和委托在检查里是替身任务，日志文字是照抄的；`ExitGameTask` 那一行也是照抄的文字。改这三处的日志时，要同时改 `CloudRunProgress.cs` 和 `tools/OfflineReplay/OfflineResume.cs` 里的替身，再跑一次 `network-resume`。

### 对作者文件的改动

| 文件 | 改动 | 本地模式 |
|---|---|---|
| `Composition/Bootstrapper.cs` | 运行守护拿到重新组装一条龙、路线所需的函数；传 `resumeBudget` | `cloudDaily` 为 `null`，原样 |
| `Composition/AutomationController.cs` | 可选参数 `resumeBudget` | 不传，时限不变 |
| `Features/Commissions/CommissionTask.cs` | 起始份数取断开前已确认的份数，并写一行说明 | `cloud` 为 `null`，起始份数为 0 |

## 开发工具

这些工具都不打进安装包。

### 运行自检和识别诊断

- **运行自检**（面板按钮，`CloudSelfTest`）：打开离线自检页 `assets/cloud/selftest.html`（通过虚拟主机 `azur-selftest.local` 加载，不连云游戏、不消耗时长），在上面检查截图、点击位置、按键（含修饰键）、滚轮（每格只收到一个可信事件、方向正确、一次 2 格被拒绝）、拖动、布局变化和窗口被遮挡时的表现；还检查页面锁 1080p 后帧要等码流跟上，码流大小变化不能被当成另一个游戏窗口。
- **无人值守自检**：在数据目录（`settings.json` 所在目录）放一个 `cloud-selftest.request` 文件再启动助手，它会删掉这个文件、自动跑自检、把结果写进 `cloud-selftest.result.txt` 后关闭。没有这个文件时什么都不发生。
- **识别诊断**（`CloudRecognitionReport`）：保存当前画面和全部模板的最高得分与门槛，用来评估视频压缩对识别的影响。不发任何输入。

### OfflineReplay

在截图上跑助手自己的识别代码，用来分析失败截图，或者和作者的版本逐行对比。

```powershell
dotnet build tools/OfflineReplay/OfflineReplay.csproj
$T = 'tools/OfflineReplay/bin/Debug/net10.0-windows10.0.19041.0/win-x64/OfflineReplay.exe'
& $T all <截图…>                                  # 日常、通行证、委托、餐桌、孵化桩等全部识别器
& $T commission <截图…>                           # 只跑一种：daily、battle-pass、commission、dining、hatchery、notice、restriction
& $T templates battle-pass id1,id2 <截图…>        # 单个模板的得分和门槛
& $T templates-at hatchery id1 x,y,w,h <截图…>    # 同上，限定搜索区域
& $T ocr-at x,y,w,h 2 <截图…>                     # 某个区域的原始 OCR 行
& $T settings <settings.json>                     # 设置兼容：读一份旧设置，列出丢失和变化的字段（不改原文件）
```

**和作者的版本对比**：把作者的版本检出到临时工作区（`git worktree add --detach <目录> <提交>`），复制 `tools/OfflineReplay` 进去，再加一个只含 `[assembly: InternalsVisibleTo("OfflineReplay")]` 的 .cs 文件，用 `-p:ReplayUpstream=true` 编译（定义 `UPSTREAM`，去掉云模式相关的命令），在同一批截图上跑同样的命令后比较两份输出。本地模式和作者的版本逐行相同，就是「本地模式不变」的证据。

### 云模式修正的对比

`cloud` 等于打开云模式修正跑 `all`；`cloud:<类型>` 只跑一种。在同一张截图上分别跑 `<类型>` 和 `cloud:<类型>`，就能看出修正是否还需要：如果作者的版本已经能认出，这条修正就可以删掉。

```powershell
& $T cloud:hatchery <截图…>
```

自检里增加了启动和关闭：模拟的云游戏首页上放着付费诱饵按钮，必须永远不被点击；剩余时长用两份模拟响应（够用、不够）检查。面板「网页快照」见「启动、关闭和视频画面下的识别修正」一节。

### 操作自检

面板「操作自检」（`CloudPlayLab`）打开一个离线操作实验页，用户按提示用真鼠标和键盘检查指针锁定、转视角、Alt、按键、按钮、布局切换和中文输入。它用原始输入测真实鼠标，和普通浏览器（Edge）报告的移动量比较。

### 实时辅助相关

- `OfflineReplay realtime <截图…>`：页面、对话动作、拾取行、每个模板得分、名字 OCR。对话文字、拾取、传送全开，所有拾取名都允许。可以直接用识别记录保存的样本。
- 自检增加共存模式：用户状态（在游戏里、按着的键、鼠标锁定）是模拟的，不依赖真实键盘；自检页放了一个 `z-index` 最高的元素，要求 UID 遮罩仍在最上层。
- **CaptureBench**：`tools/CaptureBench/capture-bench.html` 加载真实的 `bridge.js` 和一个模拟的 WebView2 宿主接口，画一个 1920×1080 的 WebGL 画布，分别用主线程和 worker 截图，报告各自阻塞页面主线程多久、两者读出的像素是否完全相同。用任意 Chromium 浏览器（Edge、内置浏览器）打开。

### 导航相关

- `OfflineReplay navigation <截图…>`：页面、地图、位置和匹配质量、朝向（作者的读法和云模式读法）、走跑提示，地区地图上还有角色箭头。`cloud:navigation` 打开云模式读法。
- `OfflineReplay route <路线文件…>`：像路线导入一样校验路线文件，显示保存格式，从不写入。
- `OfflineReplay movement-retry`（不需要截图）：用替身画面和脚本化的走跑提示跑作者的 `NavigationSession` 切换走跑，检查作者的核对逻辑：提示漏读时先停步，在静止的新画面上核对当前是走还是跑，仍不对才再按一次 Ctrl；本地和云模式结果相同（云模式只放宽提示文字的读法，见「视频画面下的识别」）。
- 朝向模板：`arrow-extract labels.csv <图片目录> <输出目录>` 从真实画面切出小地图中心的箭头样本，`arrow-eval <样本目录>` 做留一法误差，`arrow-build <样本目录> <输出.png>` 生成模板。样本在 `tools/OfflineReplay/arrow-samples`。
- 自检增加转向、短步、看门狗、二段跳的时间（网页按键日志里 W 按住时两次空格各约 25 ms、按下相隔约 50 ms）和延迟测量。
- **NavBench**：`tools/NavBench/nav-bench.html` 加载真实的 `mousefix.js` 和 `overlay.js`，不用助手和云游戏检查：转视角时 `__azurAssistMove` 把要求的移动量以每个不超过 ±127 的事件准确交给输入层，模拟的 SDK 累加器得到总和；按住的键不续期时网页自己松开，按时松开的不会。需要用 http 服务打开仓库根目录（`file://` 加载不了脚本），再打开 `/tools/NavBench/nav-bench.html`。

### 路线录制相关

- 自检增加传送步骤的接管。
- NavBench 增加第 3 项：提示行显示在 `z-index` 最高的页面元素之上。

### 网络相关

- `OfflineReplay network-blur <截图…>`：每张云画面原图和降级版本（720p、模糊、JPEG 压缩）的模糊度，用来校准阈值。只用于云模式，不参与本地模式对比。
- `OfflineReplay network-resume`（不需要截图）：检查网页网络行的解析、模拟效果能被识别、按带宽推测画质，以及从「游戏画面刚出现」开始的冷启动（网络状态栏、判断、截图记录、暂停闸门都不出错）。
- 自检增加网络：每种「很差」效果都让任务暂停（时钟停、按键释放、防挂机暂停），画面好了任务重新观察；延迟变高只会变慢；长时间「网络重连中」交给运行守护；模拟期间启动器不点击；发出 Windows 通知。时间都缩短了。
- 面板「网络模拟」见「网络监测和暂停」一节。

### 断开重进相关

- `network-resume` 增加续做检查，用作者真实的 `TaskSequence` 和替身任务跑运行守护：模拟断开时跳过已完成的项目、重做被打断的那一项、路线从正确的点续走（先回到最后到达的点）、委托带上已领取份数、每次运行最多重进 2 次、续走的一段里再次中断不会写成「从头开始」、「关闭游戏」后回到首页不算断开。
- 自检增加模拟断开：运行守护（假装）重进并继续被打断的项目。

## 已知限制

- 助手窗口不能最小化、不能收进托盘：隐藏的浏览器停止绘制，任务拿不到画面。
- 登录、安全验证、实名认证由用户手动完成。
- 任务运行中直接关掉助手，云游戏不会自动结束，会继续消耗时长。
- 依赖官方网页的元素 id 和提示文字；网页改版时要更新 `page-rules.json`。
- 免费时长只在启动前检查一次；运行中途用完由网页结束会话。遇到登录、验证、时长不足时启动器停止，不尝试处理。
- 「进入游戏」等 3 分钟、危机讨伐名字重读和保存列表画面，是针对实测各一次的失败加的，尚未在真实运行中触发。
- 全屏是无边框铺满；Win 键、Alt+Tab 不交给游戏。
- 实时辅助捡蛋后点掉奖励画面的那一下，如果正好被输入保护拦下（用户正在操作），奖励画面要用户自己关。
- 导航测试和运行路线期间不能收起侧栏、全屏。
- 滚轮已在自检页上验证（事件个数、方向、可信）；真实游戏里网页是否把滚轮原样转给游戏，需要在使用中确认。路线自动采集遇到多行交互时靠它切换选项。
- 录制时恰好在游戏区域变化那一刻记的点会失败，需要重录。
- 网络判断要靠网页「网络状态 = 详细」；没设置时，卡住主要靠「网络重连中」和画面本身发现。勿扰模式下通知横幅不弹，提示音照响。
- 每次运行最多自动重进 2 次、网络暂停后续跑最多 3 次；超过后停止或按作者的规则跳过。
- 进度依赖作者任务的日志文字（见「断开后自动重进、从中断处继续」）。

## 关键实测数据

- **被踢规则**：最后一次输入后约 5 分钟（实测 5.1 分钟）结束串流，代码 1020；3 分钟没问题。1 像素鼠标移动不算操作，短按 Alt 算。助手在任务 90 秒没有操作时按一次。
- **码流**：手动游玩时 1282×720；锁定 1080p 后约 1 秒到 1920×1080。
- **精度和开销**：点击误差最大 0.5 像素；拖动松开前停 400 ms。截图占用页面主线程：主线程方式每帧中位 15–19 ms（最多约 50 ms），worker 方式中位 0.5–0.7 ms。
- **加载**：点「开始游戏」到出现画面约 6–15 秒；离开副本的加载画面超过 25 秒。
- **识别**：云画面上模板得分普遍 0.94–1.00；受影响的是小字 OCR（「F1」）、半透明按钮（豪华版游记 0.39–0.48）、小角标（0.840）。
- **转视角**：锁定时内置浏览器报告的移动量是 Edge 的 60–700 倍，单个事件最多约 1000 像素。
- **延迟**：按键到画面变化约 0.1–0.2 秒；补偿等待限制在 80–250 ms。
- **传送加载**：2–60 秒以上（一次超过 60 秒，一次只要 4 秒）。
- **游戏加载（路线开头）**：云游戏加载画面 26–77 秒，作者的「确认传送起点」只等 12 秒。
- **朝向**：33 个标注箭头留一法全部在 20° 内（30 个在 10° 内）；另外 57 张画面接受 56 张，目视方向都对，被拒的那张不是大世界画面。作者的读法在同样的箭头上 33 个只读出 4 个，其中 2 个反向。
- **地区地图角色箭头**：真箭头 0.78，最好的其他位置 0.36。
- **模糊度**：137 张云画面正常 0.19–0.37；9 像素 σ1.5 模糊后 0.46–0.60（全部 ≥ 0.42）；540p 版本 137 张里 108 张 ≥ 0.42。
- **带宽**：超清约 0.9 MB/s，原画约 1.5 MB/s。
- **重进**：重进后「进入游戏」约 10–80 秒。

---

代码由 Claude 编写。
