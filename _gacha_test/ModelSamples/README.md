# 固定 OCR 语言样张

这三张 PNG 使用 WPF `FormattedText`、`DrawingVisual`、`RenderTargetBitmap` 绘制，是白底黑字合成字体样本，**不是实机游戏截图**。回归直接读取固定 PNG，不重新渲染字体，也不调用假 OCR。

| 文件 | 字体 / 字号（96 DPI） | expected（原审计 actual 完全相同） | 尺寸 |
|---|---|---|---|
| `ja_sentence_32.png` | Yu Gothic / 32 DIP | こんにちは、世界！これは日本語のテストです。 | 781 × 116 |
| `en_sentence_48.png` | Arial / 48 DIP | Hello World! English OCR recognition test. | 984 × 120 |
| `zh_sentence_32.png` | Microsoft YaHei / 32 DIP | 你好世界，这是中文文字识别测试。 | 592 × 107 |

初始能力审计使用正式 `PpOcrReader.ReadAsync`，scale=1、`Original`，三个样张均逐字符精确匹配，包括英文空格、标点和日文全角感叹号。模型来源与许可见[正式清单](../../AzurAssistant/models/ppocr-v5/manifest.json)和[语言配置说明](../README.md#ocr-语言与词汇配置)。

本次回归入口是 `Program.TestLanguages(GachaMappings mappings)`，由主测试入口接入。`TestLanguageModels` 使用 WPF `BitmapDecoder` 解码 PNG，转换为 `Bgra32`，将真实像素放入 `FrameSnapshot`，再调用正式 `GachaPpOcrEngine.ReadAsync`；按文字框顺序拼接后做原文精确断言。期望文本只参与推理后的断言。缺图、缺模型、推理异常和文本差异均记为失败。

样张 SHA-256 固定在测试中：

```text
ja_sentence_32.png  727d1136d95e50d1b2bf054ec64403fc5bb570ab1db7d27a0c8968b6fa4ec1c9
en_sentence_48.png  04b5e74900dd8678cf73864db55653a7706aa78e408af137a802814331329cb0
zh_sentence_32.png  ca7a91041492d7a707b155d90e50a42083b1899be1e82a0cf635442bece44be4
```

这些样张验证既有模型的基础中日英字符能力，不代表游戏 UI 的准确率。其余语言语义测试使用脚本 OCR 与假会话，独立验证配置、文本规整、外文名称保护、表头、空页、导航、侧栏位置和概率模板；测试侧栏 `Fixture Alpha` 等为专用占位别名，未声称官方译名。

运行仓库根目录的 `dotnet run --project _gacha_test/GachaTest.csproj -c Release` 可重放固定模型样张与语言解析回归。
