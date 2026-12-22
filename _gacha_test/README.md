# 抽卡模块测试

在 Windows x64、.NET SDK 10 下从仓库根目录运行：

```powershell
dotnet build AzurAssistant/AzurAssistant.csproj -c Release
dotnet run --project _gacha_test/GachaTest.csproj -c Release
dotnet run --project _gacha_ui_test/GachaUiTest.csproj -c Release -- ./artifacts
```

核心测试使用临时目录、合成像素画面、预设 OCR 文本及假游戏输入；不启动游戏。覆盖 JSON 导入、计数去重、备份、五池统计、自动同步、采集导航和采集结果保存。新增回归验证显式关闭同步不会在发现目录时重新开启，并发 Configure 返回有效结果，同分钟新记录不会因碰到旧指纹而提前结束，UID 未识别时不会写入已选账号，以及 OCR 输入通过官方独占租约。

`Fixtures` 中的 121 组输入都是合成样本：第 0 组手工构造，第 1–120 组使用固定随机种子 `20261207`，随机组合 0–160 条记录、未知星级、缺失字段、同分钟重复与不连续序号。UID 仅为 `123456789`、`987654321` 或空串，未包含私人账号档案。每组包含输入、规则元数据和由 AP-Url 原版 `report.build_stats` / `gacha_probability` 计算的预期值；测试逐字段比较。结果相等只说明与该参考实现的一致性。

UI 验收使用临时合成档案，默认关闭外部目录自动发现。图片写入输出根目录下本次独立的 `gacha-ui-<GUID>` 子目录，不清理既有图片。包含总结、卡片、统计、五池切换、详情显示、深浅主题切换、导入与空档案展示。

离线测试不证明真实客户端的 OCR 准确率、实时输入时序或所有分辨率适配。本轮未进行实机采集。当前 OCR 输入只接入本地 Windows 客户端，云游戏入口会提前说明该限制；记录导入、统计和导出不依赖游戏。参考概率曲线是固定模型，不代表游戏精确概率。
