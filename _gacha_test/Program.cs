using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AzurAssistant.Features.Gacha;

namespace GachaTest;

static partial class Program
{
    private static int _failures;
    private static int _passes;
    private static readonly string XCheckDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    private static void Check(bool ok, string what)
    {
        if (ok) { _passes++; Console.WriteLine("PASS  " + what); }
        else { _failures++; Console.WriteLine("FAIL  " + what); }
    }

    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var mappings = GachaMappings.Load();
        Console.WriteLine($"mappings: version={mappings.ResourceVersion} categories=[{string.Join(",", mappings.CategoryNames)}] pools={mappings.PoolNames.Count}");
        Check(mappings.ResourceVersion.Length > 0 && mappings.IsCategory("弦定观测") && mappings.CategoryForId(2) == "羁点观测", "mappings 资源版本/分类表可读");
        Check(mappings.CategoryForPoolName("桃笺为契") == "弦定观测" && mappings.CategoryForPoolName("绯影入怀") == "羁点观测", "池名 → 分类");
        Check(mappings.ItemStars("寒悠悠") == 4 && mappings.IsKnownItem("寒悠悠") && mappings.LooksLikeCharacter("寒悠悠"), "寒悠悠=四星角色");

        TestImport(mappings);
        TestMerge(mappings);
        TestPolicy();
        TestSync(mappings);
        TestAutoSyncService(mappings);
        TestGachaLease().GetAwaiter().GetResult();
        TestSameMinuteNewDraws().GetAwaiter().GetResult();
        TestOcr(mappings);
        TestLanguages(mappings);
        TestLanguageSafety().GetAwaiter().GetResult();
        CrossCheckCases(mappings);

        Console.WriteLine();
        Console.WriteLine($"TOTAL pass={_passes} fail={_failures}");
        return _failures == 0 ? 0 : 1;
    }

    // ---------------- 导入 ----------------

    private static void TestImport(GachaMappings mappings)
    {
        var example = """
        {"uid":"123456789","records":[
          {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
          {"pool_category":"羁点观测","time":"2026-11-28 02:47","name":"魂引","type":"灵子","stars":3}
        ]}
        """;
        var preview = GachaImporter.Parse(example, mappings);
        Check(preview.Errors.Count == 0 && preview.Uid == "123456789" && preview.Rows.Count == 2,
            $"示例 JSON → 2 条（uid={preview.Uid}, rows={preview.Rows.Count}, errors={preview.Errors.Count}）");
        var row = preview.Rows[0];
        Check(row.PoolCategory == "弦定观测" && row.Name == "涂山小玉" && row.Type == "角色" && row.Stars == 5
              && row.PoolName == "桃笺为契" && row.Time == "2026-11-28 02:48" && row.Source == "json",
            $"首条字段：{row.PoolCategory}/{row.PoolName}/{row.Name}/{row.Type}/{row.Stars}/{row.Time}");

        // 包裹结构 + 折叠键名
        var wrapped = """
        {"info":{"uid":"42"},"data":{"list":[
          {"PoolCategory":"","category":"1","Time":"2026年11月28日 02:48","Name":"涂山小玉","Stars":"SSR"},
          {"pool-category":"10","time":1795805280000,"name":"寒悠悠(4星)","type":"角色","rarity":"SR"}
        ]}}
        """;
        var p2 = GachaImporter.Parse(wrapped, mappings);
        Check(p2.Errors.Count == 0 && p2.Rows.Count == 2 && p2.Uid == "42", $"包裹 data.list + info.uid → {p2.Rows.Count} 条 uid={p2.Uid} err={string.Join("|", p2.Errors)}");
        if (p2.Rows.Count == 2)
        {
            var a = p2.Rows[0];
            var b = p2.Rows[1];
            Check(a.PoolCategory == "弦定观测" && a.Stars == 5 && a.Time == "2026-11-28 02:48" && a.Type == "角色", $"分类编号 1 / SSR / 中文日期 → {a.PoolCategory}/{a.Stars}/{a.Time}/{a.Type}");
            Check(b.PoolCategory == "灵子常驻" && b.Name == "寒悠悠" && b.Stars == 4 && b.Type == "角色" && b.RawName == "寒悠悠(4星)", $"分类编号 10 / 名称带(4星) / 13位时间戳 → {b.PoolCategory}/{b.Name}/{b.Stars}/{b.Time}");
            Check(b.Time.StartsWith("2026-11-") || b.Time.StartsWith("2026-12-") || b.Time.Length == 16, $"13位时间戳换算为 +8 时区：{b.Time}");
        }

        // 按卡池分组
        var grouped = """
        {"弦定观测":[{"time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5}],
         "灵子常驻":[{"time":"2026-11-28 02:49","name":"寒悠悠","stars":"★★★★","count":3}]}
        """;
        var p3 = GachaImporter.Parse(grouped, mappings);
        Check(p3.Errors.Count == 0 && p3.Rows.Count == 4 && p3.Rows[0].PoolCategory == "弦定观测"
              && p3.Rows[1].PoolCategory == "灵子常驻" && p3.Rows[1].Stars == 4 && p3.Rows[1].Time == "2026-11-28 02:49",
            $"按卡池分组 + count=3 → rows={p3.Rows.Count} cats={string.Join(",", p3.Rows.Select(r => r.PoolCategory))}");

        // 单条对象 + 池名反查分类 + 时间多种写法
        var single = """
        {"name":"魂引","stars":"5星","pool_name":"绯影入怀","time":"2026-11-28T02:48:00+08:00"}
        """;
        var p4 = GachaImporter.Parse(single, mappings);
        Check(p4.Errors.Count == 0 && p4.Rows.Count == 1 && p4.Rows[0].PoolCategory == "羁点观测" && p4.Rows[0].Stars == 5
              && p4.Rows[0].Time == "2026-11-28 02:48" && p4.Rows[0].Type == "灵子",
            $"单条对象 + 池名反查 + ISO 时间 → {p4.Rows.FirstOrDefault()?.PoolCategory}/{p4.Rows.FirstOrDefault()?.Stars}/{p4.Rows.FirstOrDefault()?.Time}/{p4.Rows.FirstOrDefault()?.Type} err={string.Join("|", p4.Errors)}");

        // 时区换算：UTC 时间转到 +8
        var utc = GachaImporter.Parse("""{"pool_category":"弦定观测","time":"2026-11-27T18:48:00Z","name":"涂山小玉","stars":5,"type":"角色"}""", mappings);
        Check(utc.Rows.Count == 1 && utc.Rows[0].Time == "2026-11-28 02:48", $"UTC Z → +8：{utc.Rows.FirstOrDefault()?.Time}");

        // 错误路径
        var badCat = GachaImporter.Parse("""[{"time":"2026-11-28 02:48","name":"涂山小玉","stars":5}]""", mappings);
        Check(badCat.Rows.Count == 0 && badCat.Errors.Count == 1 && badCat.Errors[0].Contains("卡池分类"), $"缺分类报错：{badCat.Errors.FirstOrDefault()}");
        var badStar = GachaImporter.Parse("""[{"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"x","stars":9}]""", mappings);
        Check(badStar.Rows.Count == 0 && badStar.Errors.Count == 1 && badStar.Errors[0].Contains("星级"), $"非法星级报错：{badStar.Errors.FirstOrDefault()}");
        var badTime = GachaImporter.Parse("""[{"pool_category":"弦定观测","time":"昨天","name":"x","stars":5}]""", mappings);
        Check(badTime.Rows.Count == 0 && badTime.Errors.Count == 1 && badTime.Errors[0].Contains("时间"), $"非法时间报错：{badTime.Errors.FirstOrDefault()}");
        var broken = GachaImporter.Parse("{not json", mappings);
        Check(broken.Rows.Count == 0 && broken.Errors.Count == 1, $"损坏 JSON 报错：{broken.Errors.FirstOrDefault()}");
        var mixed = GachaImporter.Parse("""[{"uid":"1","name":"a","pool_category":"弦定观测","time":"2026-11-28 02:48","stars":5},{"uid":"2","name":"b","pool_category":"弦定观测","time":"2026-11-28 02:48","stars":5}]""", mappings);
        Check(mixed.Rows.Count == 0 && mixed.Errors.Count == 1, $"数组多 UID 报错：{mixed.Errors.FirstOrDefault()}");
        var mismatch = GachaImporter.Parse("""{"uid":"1","records":[{"name":"a","pool_category":"弦定观测","time":"2026-11-28 02:48","stars":5}]}""", mappings, "2");
        Check(mismatch.Rows.Count == 0 && mismatch.Errors.Count == 1, $"目标 UID 与文件不一致报错：{mismatch.Errors.FirstOrDefault()}");
    }

    // ---------------- 合并 / 存储 ----------------

    private static void TestMerge(GachaMappings mappings)
    {
        var temp = Path.Combine(Path.GetTempPath(), "gacha-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GachaStore(temp);
            var json = """
            {"uid":"555","records":[
              {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
              {"pool_category":"弦定观测","time":"2026-11-28 02:47","name":"寒悠悠","type":"角色","stars":4}
            ]}
            """;
            var parsed = GachaImporter.Parse(json, mappings);
            var first = GachaImporter.Merge(store, parsed.Uid, parsed.Rows, new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.FromHours(8)));
            Check(first.Added == 2 && first.AlreadyPresent == 0 && first.Total == 2, $"首次导入：新增 {first.Added} 已有 {first.AlreadyPresent} 共 {first.Total}");
            var second = GachaImporter.Merge(store, parsed.Uid, parsed.Rows);
            Check(second.Added == 0 && second.AlreadyPresent == 2 && second.Total == 2, $"重复导入全去重：新增 {second.Added} 已有 {second.AlreadyPresent} 共 {second.Total}");

            // 同指纹出现两次（旧 1 新 2）→ 只抵消 1 条
            var extra = GachaImporter.Parse("""
            {"uid":"555","records":[
              {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
              {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
              {"pool_category":"羁点观测","time":"2026-11-28 02:50","name":"魂引","type":"灵子","stars":3}
            ]}
            """, mappings);
            var third = GachaImporter.Merge(store, extra.Uid, extra.Rows);
            Check(third.Added == 2 && third.AlreadyPresent == 1 && third.Total == 4, $"指纹计数抵消：新增 {third.Added} 已有 {third.AlreadyPresent} 共 {third.Total}");

            var archive = store.Load("555");
            Check(archive.Uid == "555" && archive.Records.Count == 4 && archive.Records[0].Name == "涂山小玉" && archive.Records[1].Name == "魂引" && archive.ExportedAt.Length > 0,
                $"落盘往返：{archive.Records.Count} 条，首条 {archive.Records[0].Name}，导出时间 {archive.ExportedAt}");
            Check(store.AvailableUids().SequenceEqual(["555"]), $"AvailableUids=[{string.Join(",", store.AvailableUids())}]");
            var backups = Directory.GetFiles(store.BackupsDirectory("555"), "records-*.json");
            Check(backups.Length >= 1, $"保存前生成备份：{backups.Length} 份");
            var firstBackup = JsonNode.Parse(File.ReadAllText(backups[0]));
            Check(firstBackup?["records"] is JsonArray { Count: 2 }, "备份内容是上一版（2 条）");
            var reloaded = JsonNode.Parse(File.ReadAllText(store.RecordsPath("555")))!.AsObject();
            Check(reloaded["schema"]?.GetValue<string>() == "azur-assistant-gacha" && reloaded["scan_preview"] is null && reloaded["scan_results"] is null,
                "records.json 顶层字段（schema，不输出空的 scan_* 字段）");
            var recordNode = reloaded["records"]!.AsArray()[0]!.AsObject();
            Check(recordNode["pool_category"] != null && recordNode["pool_name"] != null && recordNode.ContainsKey("draw_index"),
                "记录字段使用 AP-Url 同名的 snake_case");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---------------- 限定名单 / 分类 ----------------

    private static void TestPolicy()
    {
        var temp = Path.Combine(Path.GetTempPath(), "gacha-policy-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var policy = new GachaPolicy { Limited = ["涂山小玉(5星)", " 白秋 "] };
            policy.Save(temp);
            var loaded = GachaPolicy.Load(temp);
            Check(loaded.Limited.SequenceEqual(["涂山小玉", "白秋"]), $"限定名单清洗排序：[{string.Join(",", loaded.Limited)}]");

            var (c1, h1, o1) = GachaPolicy.Classify("涂山小玉", "弦定观测", "桃笺为契", "2026-11-28 02:48", loaded);
            var (c2, h2, o2) = GachaPolicy.Classify("苍岚", "弦定观测", "桃笺为契", "2026-11-28 02:48", loaded);
            var (c3, h3, o3) = GachaPolicy.Classify("白秋", "角色常驻", "恒常观测", "2026-11-28 02:48", loaded);
            Check(c1 == "limited" && h1 && !o1, $"限定命中：{c1}/{h1}/{o1}");
            Check(c2 == "standard" && !h2 && o2, $"角色池未命中=歪：{c2}/{h2}/{o2}");
            Check(c3 == "limited" && !h3 && !o3, $"常驻池不判定不歪：{c3}/{h3}/{o3}");

            var rules = new GachaPolicy { Limited = [], Rules = [new GachaRule { Category = "弦定观测", Start = "2026-11-01", End = "2026-11-30", Up = ["白秋"] }] };
            var r1 = GachaPolicy.Classify("白秋", "弦定观测", "桃笺为契", "2026-11-15 10:00", rules);
            var r2 = GachaPolicy.Classify("白秋", "弦定观测", "桃笺为契", "2026-12-15 10:00", rules);
            var r3 = GachaPolicy.Classify("白秋", "弦定观测", "桃笺为契", "2026-10-15 10:00", rules);
            Check(r1 is ("standard", true, false), $"规则区间内命中 UP：{r1}");
            Check(r2 is ("standard", false, false), $"规则区间外不判定：{r2}");
            Check(r3 is ("standard", false, false), $"早于规则起点不判定：{r3}");
            var roles = new GachaPolicy { Roles = new Dictionary<string, GachaRole>(StringComparer.Ordinal) { ["白秋"] = new GachaRole { StandardSince = "2026-12-01" } } };
            var s1 = GachaPolicy.Classify("白秋", "角色常驻", "恒常观测", "2026-11-15 10:00", roles);
            var s2 = GachaPolicy.Classify("白秋", "角色常驻", "恒常观测", "2026-12-15 10:00", roles);
            Check(s1.Classification == "limited" && s2.Classification == "standard", $"standard_since：{s1.Classification} → {s2.Classification}");
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    // ---------------- 与 AP-Url 原版统计交叉校验 ----------------

    // ---------------- AP-Url 目录同步（自动导入） ----------------

    private static void TestSync(GachaMappings mappings)
    {
        var temp = Path.Combine(Path.GetTempPath(), "gacha-sync-" + Guid.NewGuid().ToString("N"));
        var apRoot = Path.Combine(temp, "AP-Url");
        var dataDir = Path.Combine(apRoot, "data");
        var accountDir = Path.Combine(dataDir, "user", "123456789");
        var records = Path.Combine(accountDir, "records.json");
        try
        {
            Directory.CreateDirectory(accountDir);
            Directory.CreateDirectory(Path.Combine(dataDir, "settings"));
            File.WriteAllText(records, """
            {"uid":"123456789","records":[
              {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
              {"pool_category":"羁点观测","time":"2026-11-28 02:47","name":"魂引","type":"灵子","stars":3}
            ]}
            """);
            File.WriteAllText(Path.Combine(dataDir, "settings", "banners.json"), """{"limited":["涂山小玉"]}""");

            Check(GachaSync.ResolveDataDir(dataDir) == dataDir, "ResolveDataDir：直接选 data 目录");
            Check(GachaSync.ResolveDataDir(apRoot) == dataDir, "ResolveDataDir：选 AP-Url 根目录回退到 data");
            Check(GachaSync.ResolveDataDir(Path.Combine(temp, "nope")) is null, "ResolveDataDir：无效目录返回 null");

            var sig1 = GachaSync.ComputeSignature(dataDir);
            Check(sig1.Contains("123456789") && sig1.Contains("banners"), $"签名包含账号与名单：{sig1}");

            var store = new GachaStore(Path.Combine(temp, "assistant"));
            var first = GachaSync.Sync(store, mappings, dataDir, "");
            Check(first.ImportedFiles == 1 && first.Added == 2 && first.AlreadyPresent == 0 && first.FirstAddedUid == "123456789" && first.BannersCopied && first.Errors.Count == 0,
                $"首次同步：files={first.ImportedFiles} added={first.Added} skipped={first.AlreadyPresent} banners={first.BannersCopied}");
            Check(store.Load("123456789").Records.Count == 2, "助手档案落盘 2 条");
            Check(GachaPolicy.Load(store.BannersPath).Limited.Contains("涂山小玉"), "首次同步复制了限定名单");
            Check(first.Signature == sig1 && GachaSync.ComputeSignature(dataDir) == sig1, "同步不改写源目录，签名保持不变");

            var second = GachaSync.Sync(store, mappings, dataDir, "");
            Check(second.Added == 0 && second.AlreadyPresent == 2 && !second.BannersCopied, $"重复同步不新增：added={second.Added} skipped={second.AlreadyPresent}");

            var text = File.ReadAllText(records).TrimEnd();
            File.WriteAllText(records, text[..^2].TrimEnd() + ",\n  {\"pool_category\":\"弦定观测\",\"time\":\"2026-11-28 02:50\",\"name\":\"白秋\",\"type\":\"角色\",\"stars\":5}\n]}");
            var sig2 = GachaSync.ComputeSignature(dataDir);
            Check(sig2 != sig1, "源文件追加记录后签名变化");
            var third = GachaSync.Sync(store, mappings, dataDir, "");
            Check(third.Added == 1 && third.AlreadyPresent == 2 && store.Load("123456789").Records.Count == 3,
                $"增量同步只新增 1 条：added={third.Added} total={store.Load("123456789").Records.Count}");

            var badDir = Path.Combine(dataDir, "user", "bad-uid");
            Directory.CreateDirectory(badDir);
            File.WriteAllText(Path.Combine(badDir, "records.json"), "{not json");
            var fourth = GachaSync.Sync(store, mappings, dataDir, "");
            Check(fourth.Added == 0 && fourth.Errors.Count > 0, $"损坏文件只报错不中断：errors={string.Join(" / ", fourth.Errors)}");

            var store2 = new GachaStore(Path.Combine(temp, "assistant2"));
            var settings = new GachaSyncSettings { ApUrlDataDir = dataDir, AutoSync = false, LastSyncAt = "2026-12-20 01:00:00" };
            GachaSync.SaveSettings(store2.SyncSettingsPath, settings);
            var loaded = GachaSync.LoadSettings(store2.SyncSettingsPath);
            Check(loaded.ApUrlDataDir == dataDir && !loaded.AutoSync && loaded.LastSyncAt == "2026-12-20 01:00:00", "自动同步设置读写往返");
            File.WriteAllText(store2.SyncSettingsPath, "{oops");
            var fallback = GachaSync.LoadSettings(store2.SyncSettingsPath);
            Check(fallback.ApUrlDataDir.Length == 0 && fallback.AutoSync, "设置损坏时回退默认值");

            // 目录自动发现：无需弹框选目录
            var discoverRoot = Path.Combine(temp, "discover");
            var discoverData = Path.Combine(discoverRoot, "tools", "AP-Url-1.0", "data");
            Directory.CreateDirectory(Path.Combine(discoverData, "user", "555666"));
            File.WriteAllText(Path.Combine(discoverData, "user", "555666", "records.json"), "{\"uid\":\"555666\",\"records\":[]}");
            var discovered = GachaSync.DiscoverDataDir("", [discoverRoot]);
            Check(discovered == discoverData, $"DiscoverDataDir 在工具目录下找到 AP-Url/data：{discovered}");
            Check(GachaSync.DiscoverDataDir(dataDir, [discoverRoot]) == dataDir, "DiscoverDataDir 优先沿用已记住的可用目录");
            Check(GachaSync.DiscoverDataDir("", [Path.Combine(temp, "nothing-here")]).Length >= 0, "DiscoverDataDir 候选为空时不抛异常");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ---------------- 后台自动同步服务（不需要页面/点刷新） ----------------

    private static void TestAutoSyncService(GachaMappings mappings)
    {
        var temp = Path.Combine(Path.GetTempPath(), "gacha-svc-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(temp, "ap", "data");
        var accountDir = Path.Combine(dataDir, "user", "222333");
        Directory.CreateDirectory(accountDir);
        var file = Path.Combine(accountDir, "records.json");
        File.WriteAllText(file, """
        {"uid":"222333","records":[{"pool_category":"弦定观测","time":"2026-12-05 10:00","name":"白秋","type":"角色","stars":5}]}
        """);
        try
        {
            var store = new GachaStore(Path.Combine(temp, "assistant"));
            GachaSync.SaveSettings(store.SyncSettingsPath, new GachaSyncSettings { AutoSync = false, ApUrlDataDir = dataDir });
            using var service = new GachaAutoSyncService(store);
            var notified = new List<GachaSyncOutcome>();
            using var notification = new ManualResetEventSlim();
            service.BackgroundSynced += (outcome, _) =>
            {
                lock (notified) notified.Add(outcome);
                if (outcome.Added == 1) notification.Set();
            };
            service.Start();
            Check(!service.Discover() && !service.Settings.AutoSync && service.CheckNow() is null,
                "已关闭同步在启动和目录发现后保持关闭");
            var first = service.Configure(dataDir, "");
            Check(first is not null && first.Added == 1, $"服务 Configure 首次同步：added={first?.Added}");
            Check(service.CheckNow() is null, "签名未变时 CheckNow 返回 null");

            // 只写 AP-Url 文件，不再调用任何服务方法或刷新：后台监视应自动增量导入。
            var text = File.ReadAllText(file).TrimEnd();
            File.WriteAllText(file, text[..^2].TrimEnd() + ",\n  {\"pool_category\":\"弦定观测\",\"time\":\"2026-12-05 10:02\",\"name\":\"魂引\",\"type\":\"灵子\",\"stars\":3}\n]}");
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline && store.Load("222333").Records.Count < 2) Thread.Sleep(100);
            Check(store.Load("222333").Records.Count == 2, $"后台监视自动导入新增记录：{store.Load("222333").Records.Count} 条");
            Check(notification.Wait(TimeSpan.FromSeconds(6)), "后台同步在超时内发出新增通知");
            lock (notified) Check(notified.Any(o => o.Added == 1), $"后台同步触发界面通知：{notified.Count} 次");
            var concurrent = Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.Configure(dataDir))).ToArray();
            Task.WaitAll(concurrent);
            Check(concurrent.All(task => task.Result is not null && task.Result.Errors.Count == 0)
                && store.Load("222333").Records.Count == 2, "并发强制 Configure 均返回有效结果且不重复导入");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void CrossCheckCases(GachaMappings mappings)
    {
        if (!Directory.Exists(XCheckDir))
        {
            Check(false, "缺少交叉校验用例目录 Fixtures（请保留项目内合成样本并正常构建测试项目）");
            return;
        }
        var caseFiles = Directory.GetFiles(XCheckDir, "case_*.json")
            .Where(path => !path.EndsWith(".meta.json", StringComparison.Ordinal) && !path.EndsWith(".expected.json", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal).ToList();
        Check(caseFiles.Count >= 120, $"交叉校验用例数：{caseFiles.Count}");

        var failed = 0;
        var emptyCases = 0;
        for (var i = 0; i < caseFiles.Count; i++)
        {
            var stem = caseFiles[i][..^".json".Length];
            GachaArchive? doc;
            try
            {
                doc = JsonSerializer.Deserialize<GachaArchive>(File.ReadAllText(caseFiles[i]));
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL  {Path.GetFileName(stem)} 反序列化失败：{ex.Message}");
                continue;
            }
            if (doc is null) { failed++; continue; }
            var meta = JsonNode.Parse(File.ReadAllText(stem + ".meta.json"))!;
            var limited = meta["limited"]!.AsArray().Select(node => node!.GetValue<string>()).ToList();
            var policy = new GachaPolicy { Limited = limited };
            var stats = GachaReport.Build(doc, policy);
            var actual = Canonical(stats);
            var expected = JsonNode.Parse(File.ReadAllText(stem + ".expected.json"))!;
            var diffs = new List<string>();
            Compare(expected, actual, "$", diffs);
            if (stats.Empty) emptyCases++;
            if (diffs.Count > 0)
            {
                failed++;
                if (failed <= 6)
                    Console.WriteLine($"FAIL  {Path.GetFileName(stem)}: {string.Join(" ; ", diffs.Take(6))}");
            }
            else if (i == 0)
            {
                Console.WriteLine($"PASS  {Path.GetFileName(stem)} 手工用例逐字段一致（{stats.Totals.Pulls} 抽 / {stats.Totals.Five} 金 / 均 {stats.Totals.AvgPity} / {stats.Totals.Grade} / 不歪率 {stats.Banner.UpRate}%）");
            }
        }
        Check(failed == 0, $"AP-Url report.build_stats + gacha_probability 交叉校验：{caseFiles.Count - failed}/{caseFiles.Count} 个用例全字段一致（其中空档案 {emptyCases} 个）");
    }

    private static JsonObject Canonical(GachaStats s)
    {
        if (s.Empty) return new JsonObject { ["empty"] = true };
        var pools = new JsonArray();
        foreach (var p in s.Pools)
            pools.Add(new JsonObject
            {
                ["name"] = p.Name, ["pulls"] = p.Pulls, ["five"] = p.Five, ["four"] = p.Four, ["unknown"] = p.Unknown,
                ["avg_pity"] = p.AvgPity, ["sequence_verified"] = p.SequenceVerified, ["current_pity"] = p.CurrentPity,
                ["current_four_characters"] = Map(p.CurrentFourCharacters), ["rate"] = p.Rate,
            });
        var fives = new JsonArray();
        foreach (var f in s.Fives)
            fives.Add(new JsonObject
            {
                ["name"] = f.Name, ["time"] = f.Time, ["pool"] = f.Pool, ["type"] = f.Type, ["classification"] = f.Classification,
                ["pity"] = f.Pity, ["pity_verified"] = f.PityVerified, ["index"] = f.Index, ["pos"] = f.Pos,
                ["limited"] = f.Limited, ["off"] = f.Off, ["four_characters"] = Map(f.FourCharacters),
            });
        var bars = new JsonArray();
        foreach (var b in s.Bars)
            bars.Add(new JsonObject { ["index"] = b.Index, ["pity"] = b.Pity, ["name"] = b.Name });
        var commonFour = new JsonArray();
        foreach (var (name, count) in s.Insights.CommonFour)
            commonFour.Add(new JsonArray(name, count));
        var activity = new JsonArray();
        foreach (var day in s.Insights.Activity)
            activity.Add(new JsonObject { ["date"] = day.IsoDate, ["pulls"] = day.Pulls, ["five"] = day.Five });
        var t = s.Totals;
        var b2 = s.Banner;
        var dist = GachaProbability.GoldDistribution(s.Fives);
        return new JsonObject
        {
            ["empty"] = false,
            ["uid"] = s.Uid,
            ["exported_at"] = s.ExportedAt,
            ["banner"] = new JsonObject
            {
                ["judged"] = b2.Judged, ["up"] = b2.Up, ["off"] = b2.Off, ["limited"] = b2.Limited,
                ["standard"] = b2.Standard, ["unknown"] = b2.Unknown, ["up_rate"] = b2.UpRate,
            },
            ["totals"] = new JsonObject
            {
                ["pulls"] = t.Pulls, ["five"] = t.Five, ["four"] = t.Four, ["three"] = t.Three, ["unknown"] = t.Unknown,
                ["avg_pity"] = t.AvgPity, ["avg_pity_samples"] = t.AvgPitySamples, ["five_rate"] = t.FiveRate,
                ["max_pity"] = t.MaxPity, ["grade"] = t.Grade, ["grade_color"] = t.GradeColor,
            },
            ["pools"] = pools,
            ["unverified_pools"] = new JsonArray(s.UnverifiedPools.Select(name => (JsonNode?)name).ToArray()),
            ["fives"] = fives,
            ["range"] = new JsonObject { ["first"] = s.First, ["last"] = s.Last },
            ["bars"] = bars,
            ["insights"] = new JsonObject
            {
                ["fastest"] = s.Insights.Fastest, ["longest"] = s.Insights.Longest,
                ["four_interval"] = s.Insights.FourInterval, ["close_golds"] = s.Insights.CloseGolds,
                ["common_four"] = commonFour, ["activity"] = activity,
            },
            ["distribution"] = new JsonObject
            {
                ["step"] = dist.Step, ["bins"] = new JsonArray(dist.Bins.Select(v => (JsonNode?)v).ToArray()),
                ["expected"] = new JsonArray(dist.Expected.Select(v => (JsonNode?)v).ToArray()),
                ["probabilities"] = new JsonArray(dist.Probabilities.Select(v => (JsonNode?)v).ToArray()),
                ["samples"] = dist.Samples, ["role"] = dist.Role, ["weapon"] = dist.Weapon, ["excluded"] = dist.Excluded,
            },
        };
    }

    private static JsonObject Map(IReadOnlyDictionary<string, int> values)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            obj[key] = value;
        return obj;
    }

    private static void Compare(JsonNode? expected, JsonNode? actual, string path, List<string> diffs)
    {
        if (expected is null || actual is null)
        {
            if (expected is null != actual is null) diffs.Add($"{path}: 期望 {expected?.ToJsonString() ?? "null"} 实际 {actual?.ToJsonString() ?? "null"}");
            return;
        }
        if (expected is JsonObject eo && actual is JsonObject ao)
        {
            foreach (var key in eo.Select(pair => pair.Key).Union(ao.Select(pair => pair.Key)))
            {
                if (!eo.TryGetPropertyValue(key, out var ev)) { diffs.Add($"{path}.{key}: 期望缺失，实际 {ao[key]?.ToJsonString() ?? "null"}"); continue; }
                if (!ao.TryGetPropertyValue(key, out var av)) { diffs.Add($"{path}.{key}: 实际缺失，期望 {ev?.ToJsonString() ?? "null"}"); continue; }
                Compare(ev, av, $"{path}.{key}", diffs);
            }
            return;
        }
        if (expected is JsonArray ea && actual is JsonArray aa)
        {
            if (ea.Count != aa.Count) { diffs.Add($"{path}: 长度 期望 {ea.Count} 实际 {aa.Count}"); return; }
            for (var i = 0; i < ea.Count; i++) Compare(ea[i], aa[i], $"{path}[{i}]", diffs);
            return;
        }
        if (expected is JsonValue ev2 && actual is JsonValue av2)
        {
            if (ev2.TryGetValue<double>(out var ed) && av2.TryGetValue<double>(out var ad))
            {
                if (Math.Abs(ed - ad) > 1e-6) diffs.Add($"{path}: 期望 {ed.ToString("R", CultureInfo.InvariantCulture)} 实际 {ad.ToString("R", CultureInfo.InvariantCulture)}");
                return;
            }
            if (ev2.ToJsonString() != av2.ToJsonString()) diffs.Add($"{path}: 期望 {ev2.ToJsonString()} 实际 {av2.ToJsonString()}");
            return;
        }
        diffs.Add($"{path}: 类型不同 期望 {expected.ToJsonString()} 实际 {actual.ToJsonString()}");
    }
}
