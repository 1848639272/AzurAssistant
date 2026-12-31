# 自动奇波对决

单人挑战从大厅开始，沿用统一任务和输入管理。阵容调整需单独启用。遇到未确认的页面时停止，不自动开始下一场。

| 文件 | 用途 |
|---|---|
| `KiboDuelTask.cs`、`IKiboDuelService.cs`、`KiboDuelRunner.cs` | 任务入口、服务接口、对局与重赛流程 |
| `KiboDuelLayout.cs`、`KiboDuelModels.cs` | 布局加载及页面、请求与结果数据 |
| `IKiboDuelRecognizer.cs`、`KiboDuelRecognizer.cs` | 页面、卡牌和结算识别 |
| `IKiboDuelExecutor.cs`、`KiboDuelScreenExecutor.cs` | 操作接口、画面复核与受控输入 |
| `IDuelStrategies.cs`、`DefaultDuelStrategies.cs` | 编队、首发、投放与结算策略 |
| `DuelElements.cs`、`DuelLineupPlanner.cs` | 属性规则与补阵方案 |
| `DuelDeckFingerprinter.cs`、`DuelStateTracker.cs` | 牌组辨识和单局状态跟踪 |
| `KiboDuelDiagnostics.cs` | 可选本地诊断记录 |
| `assets/kibo-duel/layout.json`、`assets/kibo-duel/recognition.json` 及清单所列图片 | 识别区域、模板及校验信息 |

实现和识别素材源自 [kiloveice 的 #80](https://github.com/1848639272/AzurAssistant/pull/80)。
