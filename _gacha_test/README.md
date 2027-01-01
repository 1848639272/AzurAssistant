# 抽卡模块测试

在 Windows x64、.NET SDK 10 下从仓库根目录运行：

```powershell
dotnet build AzurAssistant/AzurAssistant.csproj -c Release
dotnet run --project _gacha_test/GachaTest.csproj -c Release
dotnet run --project _gacha_ui_test/GachaUiTest.csproj -c Release -- ./artifacts
```

核心测试主要使用临时目录、合成像素画面、预设 OCR 文本及假游戏输入；另有三张固定 PNG 经过正式模型推理，见下方语言验证。测试不启动游戏。覆盖 JSON 导入、计数去重、备份、五池统计、自动同步、采集导航和采集结果保存。新增回归验证显式关闭同步不会在发现目录时重新开启，并发 Configure 返回有效结果，同分钟新记录不会因碰到旧指纹而提前结束，UID 未识别时不会写入已选账号，以及 OCR 输入通过官方独占租约。

`Fixtures` 中的 121 组输入都是合成样本：第 0 组手工构造，第 1–120 组使用固定随机种子 `20261207`，随机组合 0–160 条记录、未知星级、缺失字段、同分钟重复与不连续序号。UID 仅为 `123456789`、`987654321` 或空串，未包含私人账号档案。每组包含输入、规则元数据和由 AP-Url 原版 `report.build_stats` / `gacha_probability` 计算的预期值；测试逐字段比较。结果相等只说明与该参考实现的一致性。

UI 验收使用临时合成档案，默认关闭外部目录自动发现。图片写入输出根目录下本次独立的 `gacha-ui-<GUID>` 子目录，不清理既有图片。包含总结、卡片、统计、五池切换、详情显示、深浅主题切换、导入与空档案展示。

离线测试不证明真实客户端的 OCR 准确率、实时输入时序或所有分辨率适配。本轮未进行实机采集。当前 OCR 输入只接入本地 Windows 客户端，云游戏入口会提前说明该限制；记录导入、统计和导出不依赖游戏。参考概率曲线是固定模型，不代表游戏精确概率。

## OCR 语言与词汇配置

沿用 [PP-OCRv5 模型清单](../AzurAssistant/models/ppocr-v5/manifest.json) 中的识别权重和字符字典，没有新增下载或模型切换。[PaddleOCR 官方说明](https://www.paddleocr.ai/main/en/version3.x/algorithm/PP-OCRv5/PP-OCRv5.html) 列出简中、拼音、繁中、英文和日文；模型按既有 Apache-2.0 许可证分发。清单名中的 `zh`、文件名中的 `ch` 不表示仅能识别中文。18,383 项字典覆盖英文字母和数字，但缺少日文 `ゐ`、`ゔ`、`ヱ` 等字，且可能把 `ぺ` 读成 `ペ`、小写 `l` 读成大写 `I`；高置信度也可能误认。不要单独追加字典字符，字典索引须与识别权重一致。

[内置词汇](../AzurAssistant/assets/gacha/ocr-locales.json) 提供中日英通用界面词和概率模板，不是日服正式 UI 译名表。首次读取时直接使用内置配置，不自动创建本地覆盖文件。每次开始 OCR 采集时额外查找用户数据目录下 `data/gacha/settings/ocr-locales.json`；路径由 `GachaStore.OcrLocalesPath` 决定，沿用官方用户数据目录。找到文件后合并 `keywords` 和 `categoryAliases`；文件损坏、字段为 null 或分类不合法时会报出配置错误并停止启动。

覆盖文件示例（`Fixture` 是配置示范，须替换为实际界面读到的文字）：

```json
{
  "schemaVersion": 1,
  "language": "ja",
  "keywords": {
    "history": ["Fixture History"],
    "headerName": ["Fixture Name"]
  },
  "categoryAliases": {
    "Fixture Character Pool": "弦定观测"
  }
}
```

`language` 接受 `auto`、`zh`、`ja`、`en`。默认 `auto` 根据假名、本地化表头等证据保护外文名称；`ja/en` 会对全汉字名称也关闭中文模糊改名，适合页面缺少语言特征的情况。该设置控制解析与纠错，不切换模型。未知角色名保留原文并标为待核验，英文词间空格保留；未知池名不会因为与中文旧池相似就被改名。

可补充的概念为 `history`、`observationDetails`、`probability`、`viewDetails`、`rateUp`、`detailFooter`、`empty`、`headerType`、`headerName`、`headerPool`、`headerTime`、`rate`。`categoryAliases` 的值仅允许内部五池键：弦定观测、羁点观测、新手观测、角色常驻、灵子常驻；默认不预置未经验证的日服五池译名。类别文字未知时，只有已通过表头、空记录提示或时间/星级等表格证据确认历史记录页，才按原五池顺序与布局定位；其他布局和顺序仍需适配。

日期仅识别明确年首格式（含 `yyyy年M月d日 HH:mm` 和 ISO 风格），不猜测 `12/11/2026` 的月日顺序。中日英星级后缀、概率标题与带星级的出率模板有合成输入回归；日英概率组缺少百分比时不借用上一组稀有度。外文采集记录另经合并、导出、导入往返验证原名与指纹。

[固定模型样张](ModelSamples/README.md) 是 WPF 字体生成的清晰 PNG，直接经过正式 `GachaPpOcrEngine`，不依赖本机安装字体。语言页面、导航、表头、五池切换等测试仍用脚本 OCR 和模拟游戏会话。本次没有日服真实游戏截图和 UI 术语证据，未验证日服实机完整采集流程；词汇未命中时需按真实界面补充配置。
