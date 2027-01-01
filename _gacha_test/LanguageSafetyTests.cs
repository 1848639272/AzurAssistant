using System.IO;
using System.Text.Json;
using AzurAssistant.Features.Gacha;

namespace GachaTest;

static partial class Program
{
    private static async Task TestLanguageSafety()
    {
        var root = Path.Combine(Path.GetTempPath(), "gacha-language-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var malformed in new[]
            {
                "{", "{\"schemaVersion\":1,\"keywords\":null}",
                "{\"schemaVersion\":1,\"categoryAliases\":null}",
            })
            {
                var path = Path.Combine(root, "bad-locale.json");
                File.WriteAllText(path, malformed);
                var rejected = false;
                try { GachaOcrVocabulary.Load(path); }
                catch (InvalidDataException ex) { rejected = ex.Message.Contains("OCR"); }
                Check(rejected, "语言损坏/null配置给出可读错误：" + malformed);
            }

            var vocabulary = LanguageVocabulary(root, "ja-safety", """
                {"schemaVersion":1,"language":"ja"}
                """);
            var game = BuildFullGame();
            var firstPage = game.Pools["弦定观测"][0];
            firstPage.Rows[0] = new RowSpec("Character", "Moon Light (3 stars)", "Moon Light Banner", "2026/11/28 03:00");
            firstPage.Rows[1] = new RowSpec("種類", "桃笺为要(3星)", "桃笺为要", "2026/11/28 02:59");
            using var session = new FakeGameSession(game);
            using var ocr = new LocaleOcr(new FakeSceneOcr(game), vocabulary, item =>
            {
                var category = GachaCategories.All.ToList().IndexOf(item.Text);
                if (category >= 0) return item with { Text = "未登録ラベル" + category };
                return item with { Text = item.Text switch
                {
                    "类型" => "種類", "名称" => "名前", "卡池名称" => "観測名", "抽卡时间" => "日時",
                    "观测详情" => "観測詳細", "历史记录" => "履歴", "概率说明" => "確率説明",
                    _ => item.Text,
                } };
            });
            var store = new GachaStore(Path.Combine(root, "archive"));
            var mappings = GachaMappings.Load();
            var outcome = await GachaOcrCollector.CollectAsync(store, mappings, "", null, CancellationToken.None,
                session, ocr, FastWalkerOptions(), navigatorOptions: FastNavOptions());
            var archive = store.Load("123456789");
            var english = archive.Records.SingleOrDefault(row => row.Name == "Moon Light");
            var japanese = archive.Records.SingleOrDefault(row => row.Name == "桃笺为要");
            Check(outcome.Added == 21 && outcome.CompletePools.Count == 5
                && archive.Records.Select(row => row.PoolCategory).Distinct().Count() == 5,
                "未知日文侧栏名不靠中文匹配，历史确认后按五池顺序采集21条");
            Check(english is { PoolName: "Moon Light Banner", Suspect: true }
                && japanese is { PoolName: "桃笺为要", Suspect: true },
                "采集与Merge保留英文空格/全汉字日文原名，Suspect标记不阻断保存");
            var exported = JsonSerializer.Serialize(archive);
            var imported = GachaImporter.Parse(exported, mappings);
            Check(imported.Errors.Count == 0 && english is not null && japanese is not null
                && imported.Rows.Any(row => row.Name == english.Name && row.PoolName == english.PoolName && row.Fingerprint == english.Fingerprint)
                && imported.Rows.Any(row => row.Name == japanese.Name && row.PoolName == japanese.PoolName && row.Fingerprint == japanese.Fingerprint),
                "外文OCR采集→Merge→Export→Import保留原名和指纹");

            var probabilityPage = MakeSceneFrame(new PageSpec { NoHeader = true, Current = 1, Total = 8 });
            using var probabilityOcr = new ScriptedOcr
            {
                OnRead = _ =>
                [
                    OcrItem(StagePanel.X + StagePanel.Width * .5, StagePanel.Y + StagePanel.Height * .4, 70, 10, "確率説明", .99),
                    OcrItem(StagePanel.X + StagePanel.Width * .57, StagePanel.Y + StagePanel.Height * .83, 20, 9, "1/8", .99),
                ],
            };
            var clicksBefore = game.Clicks.Count;
            var stopped = false;
            try
            {
                await new GachaWalker(mappings, probabilityOcr, session, FastWalkerOptions()).ScanAllAsync(
                    probabilityPage, StagePanel, null, null, CancellationToken.None);
            }
            catch (InvalidOperationException) { stopped = true; }
            Check(stopped && game.Clicks.Count == clicksBefore,
                "仅概率页+页码不能证明历史记录，不执行五池坐标输入");
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
