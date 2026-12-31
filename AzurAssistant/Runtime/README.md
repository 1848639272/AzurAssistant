# 运行时诊断

- `DailyRunReport.cs` 记录普通与托管一条龙的逐项计时、结果、跳过原因和清理状态，写入 JSON 和中文报告。
- `CombatLibrary.cs` 统一解析模板与高级策略，`CombatStrategy.cs` 定义策略数据，`CombatStrategyFiles.cs` 负责导入导出，`CombatStrategyValidator.cs` 校验策略。

- `DiagnosticBundle.cs` 负责枚举日志、过滤敏感信息、收集系统环境摘要并在桌面生成诊断压缩包。仅写入本地，支持取消和同日重名处理。
