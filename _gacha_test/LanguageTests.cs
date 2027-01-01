using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Gacha;
using AzurAssistant.Vision;

namespace GachaTest;

static partial class Program
{
    // Synthetic OCR inputs test parser semantics; only TestLanguageModels uses actual PNG pixels/model inference.
    // This synchronous entry is intentionally separate from Main so the owner can wire it up after integration.
    private static void TestLanguages(GachaMappings mappings)
    {
        var root = Path.Combine(Path.GetTempPath(), "gacha-languages-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestLanguageText(mappings);
            TestLanguageConfiguration(root);
            TestLanguagePages(mappings, root).GetAwaiter().GetResult();
            TestLanguageNavigation(root).GetAwaiter().GetResult();
            TestLanguageSidebar(mappings, root).GetAwaiter().GetResult();
            TestLanguageProbability(root).GetAwaiter().GetResult();
            TestLanguageModels().GetAwaiter().GetResult();
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class LocaleOcr(IGachaOcrEngine inner, GachaOcrVocabulary vocabulary,
        Func<GachaOcrItem, GachaOcrItem>? translate = null) : IGachaOcrEngine
    {
        public GachaOcrVocabulary Vocabulary { get; } = vocabulary;

        public async Task<IReadOnlyList<GachaOcrItem>> ReadAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token)
        {
            var items = await inner.ReadAsync(frame, region, scale, preprocessing, token).ConfigureAwait(false);
            return translate is null ? items : items.Select(translate).ToArray();
        }

        public Task<string> ReadLineAsync(FrameSnapshot frame, PixelRegion region, int scale,
            OcrPreprocessing preprocessing, CancellationToken token) => inner.ReadLineAsync(frame, region, scale, preprocessing, token);

        public void Dispose() => inner.Dispose();
    }

    private static GachaOcrVocabulary LanguageVocabulary(string root, string id, string json)
    {
        var path = Path.Combine(root, id + ".json");
        File.WriteAllText(path, json);
        return GachaOcrVocabulary.Load(path);
    }

    private static List<GachaOcrItem> LanguagePageItems(PageSpec page, IReadOnlyList<string> headers)
    {
        var items = BuildPageItems(page);
        return items.Select(item =>
        {
            var column = Array.IndexOf(OcrHeaders, item.Text);
            return column >= 0 ? item with { Text = headers[column] } : item;
        }).ToList();
    }

    private static void TestLanguageText(GachaMappings mappings)
    {
        foreach (var suffix in new[] { "(5 stars)", "(5 star)", "(★5)", "(5★)", "(★★★★★)", "（５星）" })
        {
            var result = GachaOcrText.SplitStars("Moon Light " + suffix);
            Check(result == ("Moon Light", 5), $"语言星级后缀 {suffix}：{result.Name}/{result.Stars}");
        }
        foreach (var plain in new[] { "Moon Light", "Area 5", "Star ★ Keeper" })
            Check(GachaOcrText.SplitStars(plain) == (plain, 0), $"名称内部星号或数字保持：{plain}");
        Check(GachaOcrText.NormalizeName("  Moon　 Light  ") == "Moon Light"
              && GachaOcrText.NormalizeName(" 月 光 ") == "月光", "名称规整保留英文词间空格、保留中文既有规整");
        foreach (var time in new[] { "2026年12月11日 09:08", "2026-12-11T09:08:07", "2026/12/11 09:08" })
            Check(GachaOcrText.NormalizeTime(time) == "2026-12-11 09:08", $"语言时间按年首解析：{time}");
        Check(GachaOcrText.NormalizeTime("12/11/2026 09:08") == ""
              && GachaOcrText.NormalizeTime("2026年02月30日 09:08") == "", "歧义日月顺序与不存在日期不接收");

        var chinese = mappings.FixItemName("嘟噜的自我修养甲");
        Check(chinese.Name == "嘟噜的自我修养" && !chinese.Suspect
              && mappings.FixPoolName("桃笺为要", preserveUnknown: false) == "桃笺为契", "中文旧名称及池名纠错保留");
        foreach (var name in new[] { "月夜の旅人", "Moon Light Keeper" })
        {
            var item = mappings.FixItemName(name);
            Check(item.Name == name && item.Suspect && mappings.FixPoolName(name) == name,
                $"未知外文物品及池名原样保留：{name}");
        }
        Check(mappings.FixItemName("嘟噜的自我修养甲", preserveUnknown: true).Name == "嘟噜的自我修养甲"
              && mappings.FixPoolName("桃笺为要", preserveUnknown: true) == "桃笺为要",
            "显式保护未知全汉字近名，避免按中文词典改名");
        Check(mappings.FixItemName("Moon Light Keeper", true).Name == "Moon Light Keeper"
              && mappings.FixPoolName("Moon Light Banner", true) == "Moon Light Banner", "英文物品名及池名保留词间空格");

        var fresh = GachaMappings.Load();
        const string longPool = "月明かりに導かれて巡り会う星たちの観測";
        Check(longPool.Length > 12 && fresh.RegisterPool(longPool, "弦定观测")
              && fresh.CategoryForPoolName(longPool) == "弦定观测" && fresh.PoolNames.Contains(longPool),
            $"超过旧十二字限制的日文新池可登记：{longPool.Length} 字");
        var maxPool = new string('あ', 80);
        Check(fresh.RegisterPool(maxPool, "羁点观测") && !fresh.RegisterPool(maxPool + "あ", "羁点观测"),
            "新池名八十字上限及超长输入边界");
    }

    private static void TestLanguageConfiguration(string root)
    {
        var automatic = GachaOcrVocabulary.Load();
        Check(automatic.Language == "auto" && automatic.PreserveNames(["名前", "月夜の旅人"])
              && automatic.PreserveNames(["Name", "Moon Light"])
              && automatic.PreserveNames(["種類", "時間", "桃笺为要"])
              && !automatic.PreserveNames(["类型", "名称", "桃笺为要"]), "自动语言识别覆盖假名、英文、日文汉字表头及中文");
        var japanese = LanguageVocabulary(root, "ja", """{"schemaVersion":1,"language":"ja"}""");
        var chinese = LanguageVocabulary(root, "zh", """{"schemaVersion":1,"language":"zh"}""");
        var english = LanguageVocabulary(root, "en", """{"schemaVersion":1,"language":"en"}""");
        Check(japanese.Language == "ja" && japanese.PreserveNames(["桃笺为要"])
              && english.PreserveNames(["桃笺为要"]) && !chinese.PreserveNames(["Name", "Moon Light"]),
            "显式 ja/en 保护全汉字未知名、显式 zh 使用中文纠错");
        Check(japanese.Contains("観測履歴", "history") && japanese.Contains("History", "history")
              && japanese.Contains("历史记录", "history"), "覆盖语言选项后仍保留基础中日英关键词");
        Check(automatic.Category("Invented Category") is null, "未配置的外文五池译名不猜测绑定");

        var invalid = new (string Id, string Json)[]
        {
            ("broken", "{not json"),
            ("version", """{"schemaVersion":2,"language":"auto"}"""),
            ("language", """{"schemaVersion":1,"language":"fr"}"""),
            ("blank-keyword", """{"schemaVersion":1,"keywords":{"history":[" "]}}"""),
            ("null-keyword", """{"schemaVersion":1,"keywords":{"history":null}}"""),
            ("bad-category", """{"schemaVersion":1,"categoryAliases":{"Fixture Category":"不存在分类"}}"""),
        };
        foreach (var test in invalid)
        {
            var failed = false;
            try { LanguageVocabulary(root, "invalid-" + test.Id, test.Json); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { failed = true; }
            Check(failed, $"无效语言配置必须报错：{test.Id}");
        }
    }

    private static async Task TestLanguagePages(GachaMappings mappings, string root)
    {
        var automatic = GachaOcrVocabulary.Load();
        var japanese = LanguageVocabulary(root, "pages-ja", """{"schemaVersion":1,"language":"ja"}""");
        var cases = new[]
        {
            (Id: "zh", Vocabulary: automatic, Headers: new[] { "类型", "名称", "卡池名称", "抽卡时间" },
                Row: new RowSpec("灵子", "嘟噜的自我修养甲(3星)", "桃笺为要", "2026年12月11日 09:08"),
                Name: "嘟噜的自我修养", Pool: "桃笺为契", Empty: "暂无记录"),
            (Id: "ja-auto", Vocabulary: automatic, Headers: new[] { "種類", "名前", "観測名", "日時" },
                Row: new RowSpec("キャラクター", "月夜の旅人(★5)", "月夜の観測", "2026年12月11日 09:08"),
                Name: "月夜の旅人", Pool: "月夜の観測", Empty: "履歴がありません"),
            (Id: "en-auto", Vocabulary: automatic, Headers: new[] { "Type", "Name", "Banner Name", "Observation Time" },
                Row: new RowSpec("Character", "Moon Light Keeper(5 stars)", "Moon Light Banner", "2026-12-11T09:08:07"),
                Name: "Moon Light Keeper", Pool: "Moon Light Banner", Empty: "No records"),
            (Id: "ja-explicit-kanji", Vocabulary: japanese, Headers: new[] { "类型", "名称", "卡池名称", "抽卡时间" },
                Row: new RowSpec("灵子", "嘟噜的自我修养甲(3星)", "桃笺为要", "2026年12月11日 09:08"),
                Name: "嘟噜的自我修养甲", Pool: "桃笺为要", Empty: "記録がありません"),
        };
        foreach (var test in cases)
        {
            var page = MakePage(1, 1, test.Row);
            var frame = MakeSceneFrame(page);
            using var ocr = new LocaleOcr(new ScriptedOcr { OnRead = _ => LanguagePageItems(page, test.Headers) }, test.Vocabulary);
            Check(await GachaPageParser.LooksLikeHistoryAsync(frame, StagePanel, ocr, CancellationToken.None),
                $"多语言历史表头确认：{test.Id}");
            var parsed = await GachaPageParser.ParseAsync(frame, StagePanel, mappings, ocr, 1, "弦定观测", CancellationToken.None);
            var row = parsed.Rows.FirstOrDefault();
            Check(parsed.Rows.Count == 1 && !parsed.HeaderFallback && parsed.Position == (1, 1)
                  && row?.Name == test.Name && row.PoolName == test.Pool && row.Time == "2026-12-11 09:08"
                  && row.Stars == (test.Id switch { "zh" => mappings.ItemStars(test.Name), "ja-auto" or "en-auto" => 5, _ => 3 }),
                $"多语言历史行解析 {test.Id}：{row?.Name}/{row?.PoolName}/{row?.Time}/{row?.Stars}");

            var emptyPage = new PageSpec { Empty = true };
            using var emptyOcr = new LocaleOcr(new ScriptedOcr
            {
                OnRead = _ => [OcrItem(StagePanel.X + StagePanel.Width * 0.5, StagePanel.Y + StagePanel.Height * 0.5, 90, 12, test.Empty, 0.99)],
            }, test.Vocabulary);
            var emptyFrame = MakeSceneFrame(emptyPage);
            var empty = await GachaPageParser.ParseAsync(emptyFrame, StagePanel, mappings, emptyOcr, 1, "弦定观测", CancellationToken.None);
            Check(await GachaPageParser.LooksLikeHistoryAsync(emptyFrame, StagePanel, emptyOcr, CancellationToken.None)
                  && empty.Empty && empty.Rows.Count == 0, $"多语言空历史页确认：{test.Id}/{test.Empty}");
        }

        foreach (var labels in new[]
                 {
                     new[] { "概率说明", "概率提升对象", "四星及以上内容 概率 12.000%" },
                     new[] { "確率説明", "ピックアップ対象", "★5排出率の100%" },
                     new[] { "Probability Details", "Rate-Up Targets", "5-star drop rate: 100%" },
                 })
        {
            using var ocr = new LocaleOcr(new ScriptedOcr
            {
                OnRead = _ =>
                [
                    OcrItem(700, 340, 110, 12, labels[0], 0.99),
                    OcrItem(700, 430, 110, 12, labels[1], 0.99),
                    OcrItem(700, 500, 110, 12, labels[2], 0.99),
                    OcrItem(StagePanel.X + StagePanel.Width * 0.847, 590, 95, 12, "2026-12-11 09:08", 0.99),
                ],
            }, automatic);
            Check(!await GachaPageParser.LooksLikeHistoryAsync(MakeSceneFrame(new PageSpec()), StagePanel, ocr, CancellationToken.None),
                $"概率页含单行活动时间仍不当历史表：{labels[0]}");
        }
    }

    private static async Task TestLanguageNavigation(string root)
    {
        var custom = LanguageVocabulary(root, "navigation-custom", """
            {"schemaVersion":1,"language":"auto","keywords":{
              "history":["FIXTURE_ARCHIVE"],"observationDetails":["FIXTURE_OPEN"],
              "headerType":["FIXTURE_KIND"],"headerName":["FIXTURE_ENTITY"],
              "headerPool":["FIXTURE_GROUP"],"headerTime":["FIXTURE_STAMP"]}}
            """);
        var cases = new[]
        {
            (Id: "ja", Vocabulary: GachaOcrVocabulary.Load(), Detail: "観測詳細", History: "観測履歴", Probability: "確率説明",
                Headers: new[] { "種類", "名前", "観測名", "日時" }),
            (Id: "en", Vocabulary: GachaOcrVocabulary.Load(), Detail: "Observation Details", History: "Observation History", Probability: "Probability Details",
                Headers: new[] { "Type", "Name", "Banner", "Time" }),
            (Id: "custom", Vocabulary: custom, Detail: "FIXTURE_OPEN", History: "FIXTURE_ARCHIVE", Probability: "FIXTURE_ODDS",
                Headers: new[] { "FIXTURE_KIND", "FIXTURE_ENTITY", "FIXTURE_GROUP", "FIXTURE_STAMP" }),
        };
        foreach (var test in cases)
        {
            var game = BuildFullGame();
            game.Screen = "gacha";
            using var session = new FakeGameSession(game);
            using var ocr = new LocaleOcr(new FakeSceneOcr(game), test.Vocabulary, item =>
            {
                if (item.Text == "观测详情") return OcrItem(FrameW * 0.23, FrameH * 0.88, 60, 12, test.Detail, item.Score);
                if (item.Text == "历史记录") return OcrItem(FrameW * 0.71, FrameH * 0.32, 60, 12, test.History, item.Score);
                if (item.Text == "概率说明") return item with { Text = test.Probability };
                var column = Array.IndexOf(OcrHeaders, item.Text);
                return column >= 0 ? item with { Text = test.Headers[column] } : item;
            });
            var result = await new GachaNavigator(session, ocr, FastNavOptions()).NavigateAsync(null, CancellationToken.None);
            Check(result.Reached && result.Screen == "history" && game.Screen == "history" && game.Keys.Count == 0
                  && game.Clicks.Any(point => Math.Abs(point.X - FrameW * 0.23) < 2 && Math.Abs(point.Y - FrameH * 0.88) < 2)
                  && game.Clicks.Any(point => Math.Abs(point.X - FrameW * 0.71) < 2 && Math.Abs(point.Y - FrameH * 0.32) < 2),
                $"多语言及自定义关键词驱动实际导航坐标：{test.Id} reached={result.Reached} clicks={game.Clicks.Count}");
        }

        // No times/page fraction: recognition here must come from the configured header aliases.
        var headerPage = new PageSpec { IncludeFraction = false };
        using var headerOcr = new LocaleOcr(new ScriptedOcr
        {
            OnRead = _ => LanguagePageItems(headerPage, ["FIXTURE_KIND", "FIXTURE_ENTITY", "FIXTURE_GROUP", "FIXTURE_STAMP"]),
        }, custom);
        Check(await GachaPageParser.LooksLikeHistoryAsync(MakeSceneFrame(headerPage), StagePanel, headerOcr, CancellationToken.None),
            "自定义四列表头直接参与历史页确认");
    }

    private static async Task TestLanguageSidebar(GachaMappings mappings, string root)
    {
        // These are test-only aliases, not asserted official translations. Deliberately shuffled Y positions rule out fallback indices.
        var aliases = new[] { "Fixture Alpha", "Fixture Beta", "Fixture Gamma", "Fixture Delta", "Fixture Epsilon" };
        double[] expectedY = [0.64, 0.25, 0.55, 0.35, 0.45];
        var config = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            language = "en",
            categoryAliases = aliases.Select((alias, index) => (alias, index))
                .ToDictionary(pair => pair.alias, pair => GachaCategories.All[pair.index]),
        });
        var vocabulary = LanguageVocabulary(root, "sidebar", config);
        var frame = MakeSceneFrame(new PageSpec());
        using var ocr = new LocaleOcr(new ScriptedOcr
        {
            OnRead = _ => aliases.Select((alias, index) => OcrItem(StagePanel.X + 80,
                StagePanel.Y + StagePanel.Height * expectedY[index], 60, 10, alias, 0.99)).ToArray(),
        }, vocabulary);
        using var session = new FakeGameSession(BuildFullGame());
        var positions = await new GachaWalker(mappings, ocr, session, FastWalkerOptions())
            .LocateCategoriesAsync(frame, StagePanel, CancellationToken.None);
        Check(positions.Count == 5 && GachaCategories.All.Select((category, index) =>
                positions.TryGetValue(category, out var y) && Math.Abs(y - expectedY[index]) < 0.001).All(ok => ok),
            $"自定义五池侧栏别名映射实际位置：{string.Join("/", positions.Select(pair => $"{pair.Key}={pair.Value:0.00}"))}");
    }

    private static async Task TestLanguageProbability(string root)
    {
        var frame = MakeSceneFrame(new PageSpec());
        var automatic = GachaOcrVocabulary.Load();
        var cases = new[]
        {
            (Id: "en", Title: "Probability Details", Anchor: "Rate-Up Targets", Pool: "Moon Light Banner",
                Rate: "5-star drop rate: 100%", Name: "Moon Light Keeper", Footer: "Detailed Explanation"),
            (Id: "ja", Title: "確率説明", Anchor: "ピックアップ対象", Pool: "月夜の観測",
                Rate: "★5排出率の100%", Name: "月夜の旅人", Footer: "詳細説明"),
        };
        foreach (var test in cases)
        {
            List<GachaOcrItem> Items(string rate) =>
            [
                OcrItem(345, 273, 65, 17, test.Title, 0.99),
                OcrItem(395, 345, 110, 14, "+" + test.Pool, 0.99),
                OcrItem(439, 390, 105, 14, test.Anchor, 0.99),
                OcrItem(501, 444, 120, 13, rate, 0.99),
                OcrItem(437, 504, 100, 18, test.Name, 0.99),
                OcrItem(350, 680, 100, 14, test.Footer, 0.99),
            ];
            using var ocr = new LocaleOcr(new ScriptedOcr { OnRead = _ => Items(test.Rate) }, automatic);
            var reading = await GachaProbabilityReader.ReadAsync(frame, ocr, CancellationToken.None);
            Check(reading is { Entries.Count: 1, DetailFooterVisible: true } && reading.PoolName == test.Pool
                  && reading.Entries[0].Name == test.Name && reading.Entries[0].Stars == 5 && reading.Entries[0].Rate == "100%",
                $"日英概率模板及名称空格：{test.Id} pool={reading?.PoolName} up={reading?.Entries.FirstOrDefault()?.Name}/{reading?.Entries.FirstOrDefault()?.Stars}/{reading?.Entries.FirstOrDefault()?.Rate}");
            foreach (var ordinaryRate in new[] { "100%", "Drop rate: 100%", "排出率の100%" })
            {
                using var ordinaryOcr = new LocaleOcr(new ScriptedOcr { OnRead = _ => Items(ordinaryRate) }, automatic);
                var ordinary = await GachaProbabilityReader.ReadAsync(frame, ordinaryOcr, CancellationToken.None);
                Check(ordinary is null || ordinary.Entries.Count == 0,
                    $"普通百分比缺少星级时不产生 UP：{test.Id}/{ordinaryRate}");
            }
            var incompleteItems = Items(test.Rate);
            incompleteItems.Add(OcrItem(501, 558, 120, 13,
                test.Id == "en" ? "4-star drop rate" : "★4排出率", 0.99));
            incompleteItems.Add(OcrItem(437, 610, 130, 18, "Unverified Moon Keeper", 0.99));
            var incomplete = GachaProbabilityReader.Interpret(frame, StagePanel, incompleteItems, vocabulary: automatic);
            Check(incomplete is { Entries.Count: 1 } && incomplete.Entries[0].Name == test.Name,
                $"缺百分比的新分组不继承上一组UP星级和出率：{test.Id}");
        }

        var vocabulary = LanguageVocabulary(root, "banner-en", """
            {"schemaVersion":1,"language":"en","categoryAliases":{"Fixture Character":"弦定观测"}}
            """);
        using var bannerOcr = new LocaleOcr(new ScriptedOcr
        {
            OnRead = region => region.X > FrameW * 0.7
                ? [OcrItem(1737, 201, 118, 37, "Moon Light Banner", 0.99),
                   OcrItem(1773, 264, 90, 11, "Fixture Character", 0.99)]
                : [],
        }, vocabulary);
        var banner = await GachaBannerReader.ReadAsync(frame, bannerOcr, CancellationToken.None);
        Check(banner?.Name == "Moon Light Banner" && banner.Category == "弦定观测", "右侧英文池名词间空格与配置类别别名均保留");
    }

    private static async Task TestLanguageModels()
    {
        // Source: artifacts/language-probe/samples. WPF font-rendered black-on-white fixtures, NOT in-game screenshots.
        // Original audit exact matches: ja/Yu Gothic/32 DIP; en/Arial/48 DIP; zh/Microsoft YaHei/32 DIP.
        var samples = new[]
        {
            (File: "ja_sentence_32.png", Expected: "こんにちは、世界！これは日本語のテストです。",
                Sha256: "727d1136d95e50d1b2bf054ec64403fc5bb570ab1db7d27a0c8968b6fa4ec1c9"),
            (File: "en_sentence_48.png", Expected: "Hello World! English OCR recognition test.",
                Sha256: "04b5e74900dd8678cf73864db55653a7706aa78e408af137a802814331329cb0"),
            (File: "zh_sentence_32.png", Expected: "你好世界，这是中文文字识别测试。",
                Sha256: "ca7a91041492d7a707b155d90e50a42083b1899be1e82a0cf635442bece44be4"),
        };
        using var ocr = new GachaPpOcrEngine();
        long id = 30000;
        foreach (var sample in samples)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "ModelSamples", sample.File);
            try
            {
                using var stream = File.OpenRead(path);
                var actualHash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                Check(actualHash == sample.Sha256, $"固定模型 PNG 来源哈希：{sample.File}");
                stream.Position = 0;
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                var stride = checked(bitmap.PixelWidth * 4);
                var pixels = new byte[checked(stride * bitmap.PixelHeight)];
                bitmap.CopyPixels(pixels, stride, 0);
                var frame = new FrameSnapshot(++id, TimeSpan.Zero, DateTimeOffset.UtcNow,
                    bitmap.PixelWidth, bitmap.PixelHeight, 0, 0, pixels);
                var items = await ocr.ReadAsync(frame, new PixelRegion(0, 0, frame.Width, frame.Height), 1,
                    OcrPreprocessing.Original, CancellationToken.None);
                var text = string.Concat(items.OrderBy(item => item.Box.Y0).ThenBy(item => item.Box.X0).Select(item => item.Text));
                Check(text == sample.Expected, $"真实 PP-OCR 固定 PNG 精确识别 {sample.File}：expected=[{sample.Expected}] actual=[{text}]");
            }
            catch (Exception ex)
            {
                Check(false, $"真实 PP-OCR 固定 PNG {sample.File}：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
