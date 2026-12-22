# 导航离线回归

从仓库根目录执行：

```powershell
dotnet run --project tests/NavigationRegression/NavigationRegression.csproj -c Release
```

需要 .NET 10 SDK，无第三方测试包，不启动游戏或 WPF，不读取真实用户数据。失败时返回非零退出码。

项目链接真实 `CloudKeyHold`、`FlightNavigationPolicy`、`RouteRecoveryStore`、`RouteDefinition` 和 `NavigationMapCatalog` 源码。云端页面传输、输入宿主、坐标数据结构及资产入口使用显式替身；页面替身用计时器模拟 1200ms 看门狗。64 项回归覆盖超过 2 秒的补键/后退及每键续期、入口/过程中取消与异常松键、陈旧和异视口帧、巡航到点/停滞/转向限幅、跨 mover 的三次脱困止损、高度预算、断点指纹及坐标边界、sidecar 锁冲突和官方 JSON 格式兼容。

断点保存在用户目录 `data/route-resume.json`，脱困步骤保存在 `data/route-autofix.json`。路线文件保持官方格式；路线内容变化后旧记录失效。断点在任务异常、失败或取消时尽力写入，不保证进程崩溃后恢复。只保存正常大世界中已确认、非锚点相对且无待确认坐标的位置。

连续巡航仅合并纯坐标飞行点，设置 3 分钟预算；拾取和标记扫描保持官方逐点及补图流程。巡航受阻最多重新蓄力一次，随后回到有次数限制的逐点恢复。三次后退抬升仍受阻则结束路线并保存断点。

离线测试未覆盖真实游戏中的转向手感、HUD 视觉误识别、坐骑栏位弹轮、前台竞争、云端重连、传送及续跑的端到端交互；本地 Windows 原生输入的取消释放目前仅做源码检查和完整构建，需实机验收。
