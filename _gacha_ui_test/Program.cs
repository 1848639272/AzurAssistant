using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Gacha;
using AzurAssistant.Runtime;
using AzurAssistant.UI;
using AzurAssistant.Vision;

namespace GachaUiTest;

static class Program
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int _failures;
    private static int _passes;

    private static void Check(bool ok, string what)
    {
        if (ok) { _passes++; Console.WriteLine("PASS  " + what); }
        else { _failures++; Console.WriteLine("FAIL  " + what); }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var outputRoot = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(AppContext.BaseDirectory, "artifacts");
        var outDir = Path.Combine(outputRoot, "gacha-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        var temp = Path.Combine(Path.GetTempPath(), "gacha-ui-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new GachaStore(temp);
            GachaSync.SaveSettings(store.SyncSettingsPath, new GachaSyncSettings { AutoSync = false });
            Seed(store, "10086");

            var app = new Application();
            var theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/AzurAssistant;component/UI/Theme.xaml") };
            app.Resources.MergedDictionaries.Add(theme);

            var page = new GachaPage();
            SetField(page, "_store", store);
            // 模拟主窗口 FeatureCard：助手主题卡片 + 页面自带滚动
            var host = new Border { Padding = new Thickness(22, 18, 22, 18) };
            host.SetResourceReference(Border.BackgroundProperty, "CardBackground");
            host.Child = page;
            var window = new Window { Width = 1260, Height = 1040, Content = host, Title = "GachaPage 渲染验收" };
            window.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
            ThemePalette.Apply(window, true);
            window.Show();
            Pump(600);
            page.EnsureInit();
            Pump(500);

            var stack = (FrameworkElement)page.FindName("RootStack");
            var stats = GachaReport.Build(store.Load("10086"), GachaPolicy.Load(store.BannersPath));
            Check(!stats.Empty && stats.Totals.Pulls > 400 && stats.Fives.Count >= 18, $"种子数据：{stats.Totals.Pulls} 抽 / {stats.Fives.Count} 金 / 平均 {stats.Totals.AvgPity} / {stats.Totals.Grade}");
            Check(GetField(page, "_currentUid") as string == "10086"
                  && Find<RadioButton>(page).Any(r => r.GroupName == "GachaAccount" && r.IsChecked == true
                      && (r.Content as string)?.Contains("10086") == true),
                "启动未指定 UID 时自动选中最近写入的账号档案并显示记录（重启不再空白）");

            // ---------- 深色：抽卡总结 ----------
            Check(DarkColorOf(page, "GachaAccent") == ColorOf("#F2C46D"), "深色主题页面使用 ThemePalette 深色 GachaAccent");
            SaveTall(window, stack, Path.Combine(outDir, "dark_summary_full.png"));
            SaveWindow(window, Path.Combine(outDir, "dark_summary_viewport.png"));
            var texts = AllTexts(page).ToList();
            Check(texts.Contains(stats.Totals.Grade), $"总结页显示评级「{stats.Totals.Grade}」");
            Check(texts.Contains("抽卡总结") && texts.Contains("卡片模式") && texts.Contains("数据统计"), "三种模式切换按钮齐全");
            Check(texts.Any(t => t.StartsWith("已获得五星")), "五星汇总行存在");
            Check(texts.Any(t => t.StartsWith("最新 UP")), "最新 UP 卡片存在");
            var avatarBorders = Find<Border>(page).Where(b => b.Background is ImageBrush && b.Width is >= 18 and <= 130).ToList();
            var loadedAvatars = avatarBorders.Count(b => (b.Background as ImageBrush)?.ImageSource is BitmapImage { PixelWidth: > 0 });
            Check(loadedAvatars >= 3, $"角色头像加载本地图标（ImageBrush）：{loadedAvatars} 个头像已解码");
            var loadAvatar = typeof(GachaPage).GetMethod("LoadAvatarImage", BindingFlags.Static | BindingFlags.NonPublic);
            var itemAvatar = loadAvatar?.Invoke(null, ["花之舞"]) as BitmapImage;
            Check(itemAvatar is { PixelWidth: > 0 }, $"灵子道具图标也可加载（花之舞）：{(itemAvatar?.PixelWidth.ToString() ?? "null")}px");

            // 查看详情页裁出的角色头像（data/gacha/avatars）优先于随程序附带的头像资源
            var learnedName = "测试新角色头像";
            Directory.CreateDirectory(store.AvatarsDirectory);
            var learnedPath = Path.Combine(store.AvatarsDirectory, learnedName + ".png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "assets", "gacha", "avatars", "花之舞.png"), learnedPath, true);
            SetField(typeof(GachaPage), "_avatarRoot", store.AvatarsDirectory);
            var learnedAvatar = loadAvatar?.Invoke(null, [learnedName]) as BitmapImage;
            Check(learnedAvatar is { PixelWidth: > 0 }
                  && learnedAvatar.UriSource.LocalPath.StartsWith(store.AvatarsDirectory, StringComparison.OrdinalIgnoreCase),
                $"裁出的角色头像优先用于抽卡分析：{learnedAvatar?.UriSource?.LocalPath ?? "null"}");

            // 卡池 tab：切到羁点观测
            var poolTab = Find<RadioButton>(page).FirstOrDefault(r => r.GroupName == "GachaPoolTab" && (string)r.Content == "羁点观测");
            Check(poolTab is not null, "总结页五池 tab 可找到羁点观测");
            if (poolTab is not null)
            {
                poolTab.IsChecked = true;
                Pump(300);
                var pool = stats.Pools.First(p => p.Name == "羁点观测");
                var detailTexts = AllTexts(page).ToList();
                Check(detailTexts.Contains($"共 {pool.Pulls} 抽 · {pool.Five} 金    平均 {pool.AvgPity:0.0} 抽"), $"切池后明细：共 {pool.Pulls} 抽 · {pool.Five} 金 · 平均 {pool.AvgPity:0.0}");
                var bars = Find<GachaPityBar>(page).ToList();
                Check(bars.Count == pool.Five + 1, $"羁点池出金条数 = 五星 {pool.Five} + 当前垫 {1}（实际 {bars.Count}）");
                var pending = bars.FirstOrDefault();
                Check(pending is not null && pending.Pending && pending.Count == pool.CurrentPity && pool.CurrentPity is > 0, $"待出金行显示已垫 {pending?.Count} 抽（统计 {pool.CurrentPity}）");
                SaveTall(window, stack, Path.Combine(outDir, "dark_summary_pool_jidian.png"));
            }

            // 条目详情三态
            var detailButton = (Button)page.FindName("DetailButton");
            detailButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(300);
            Check((string)detailButton.Content == "显示出金详情", $"详情按钮第一次点击 → {detailButton.Content}");
            SaveTall(window, stack, Path.Combine(outDir, "dark_summary_detail_gold.png"));
            detailButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(300);
            Check((string)detailButton.Content == "显示四星角色数", $"详情按钮第二次点击 → {detailButton.Content}");
            SaveTall(window, stack, Path.Combine(outDir, "dark_summary_detail_four.png"));
            detailButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(200);
            Check((string)detailButton.Content == "隐藏条目小字", $"详情按钮第三次点击回到 → {detailButton.Content}");

            // ---------- 深色：卡片模式 ----------
            var cardsRadio = Find<RadioButton>(page).First(r => r.GroupName == "GachaMode" && (string)r.Content == "卡片模式");
            cardsRadio.IsChecked = true;
            Pump(400);
            SaveTall(window, stack, Path.Combine(outDir, "dark_cards_full.png"));
            var cardTexts = AllTexts(page).ToList();
            Check(cardTexts.Contains("全部卡池 · 五星从新到旧") && cardTexts.Contains("总抽数") && cardTexts.Contains("每金花费") && cardTexts.Contains("五星数"),
                "卡片模式表头齐全");
            Check(Find<FrameworkElement>(page).Count(e => (e.ToolTip as string) == "当前已垫抽数") == 5, "卡片模式五个卡池各有一张当前垫卡片（tooltip=当前已垫抽数）");
            Check(Find<TextBlock>(page).Count(t => stats.Pools.Any(p => t.Text == $"垫{p.CurrentPity}")) >= 4, "卡片模式当前垫数字来自统计 current_pity");

            // ---------- 深色：数据统计 ----------
            var statRadio = Find<RadioButton>(page).First(r => r.GroupName == "GachaMode" && (string)r.Content == "数据统计");
            statRadio.IsChecked = true;
            Pump(500);
            SaveTall(window, stack, Path.Combine(outDir, "dark_statistics_full.png"));
            var statTexts = AllTexts(page).ToList();
            Check(statTexts.Contains("卡池统计") && statTexts.Contains("出金分布") && statTexts.Contains("观测节奏"), "数据统计四个分区齐全");
            Check(Find<GachaDistributionChart>(page).Count() == 1 && Find<GachaActivityChart>(page).Count() == 1, "出金分布图与观测节奏图各 1 个");
            Check(statTexts.Any(t => t.StartsWith("不歪率") && t.Contains("%")), "不歪率行存在：" + statTexts.FirstOrDefault(t => t.StartsWith("不歪率")));
            Check(statTexts.Any(t => t.StartsWith("五星率")), "五星率行存在：" + statTexts.FirstOrDefault(t => t.StartsWith("五星率")));
            Check(Find<Border>(page).Count(b => AllTexts(b).Contains("十抽内连金") && AllTexts(b).Any(t => t.EndsWith("抽") || t == "0")) >= 1, "四格指标卡存在（含十抽内连金）");

            // ---------- 运行时切换浅色主题（不重建页面，验证 DynamicResource 生效） ----------
            ThemePalette.Apply(window, false);
            Pump(500);
            Check(DarkColorOf(page, "GachaAccent") == ColorOf("#A9761B"), "切换到浅色后文字颜色变为浅色 GachaAccent");
            var heroBorders = Find<Border>(page).Where(b => ReferenceEquals(b.Style, page.Resources["GachaHero"])).ToList();
            var heroGradient = heroBorders.FirstOrDefault()?.Background as LinearGradientBrush;
            Check(heroGradient is not null && heroGradient.GradientStops.Count == 2
                  && heroGradient.GradientStops[0].Color == ColorOf("#E7F1EF") && heroGradient.GradientStops[1].Color == ColorOf("#FFFFFF"),
                $"浅色下评级卡渐变已更新：{heroGradient?.GradientStops[0].Color} → {heroGradient?.GradientStops[1].Color}");
            statRadio = Find<RadioButton>(page).First(r => r.GroupName == "GachaMode" && (string)r.Content == "数据统计");
            statRadio.IsChecked = true;
            Pump(400);
            SaveTall(window, stack, Path.Combine(outDir, "light_statistics_full.png"));

            cardsRadio = Find<RadioButton>(page).First(r => r.GroupName == "GachaMode" && (string)r.Content == "卡片模式");
            cardsRadio.IsChecked = true;
            Pump(400);
            SaveTall(window, stack, Path.Combine(outDir, "light_cards_full.png"));

            var summaryRadio = Find<RadioButton>(page).First(r => r.GroupName == "GachaMode" && (string)r.Content == "抽卡总结");
            summaryRadio.IsChecked = true;
            Pump(400);
            SaveTall(window, stack, Path.Combine(outDir, "light_summary_full.png"));
            SaveWindow(window, Path.Combine(outDir, "light_summary_viewport.png"));

            // 切回深色，确认可逆
            ThemePalette.Apply(window, true);
            Pump(300);
            Check(DarkColorOf(page, "GachaAccent") == ColorOf("#F2C46D"), "切回深色后颜色恢复");

            // ---------- 导入：AP-Url 目录（走页面私有 ImportSingle 路径） ----------
            var apurlDir = Path.Combine(temp, "ap-url-data");
            var account = Path.Combine(apurlDir, "user", "123456789");
            Directory.CreateDirectory(account);
            var examplePath = Path.Combine(account, "records.json");
            File.WriteAllText(examplePath, """
            {"uid":"123456789","records":[
              {"pool_category":"弦定观测","time":"2026-11-28 02:48","name":"涂山小玉","type":"角色","stars":5},
              {"pool_category":"羁点观测","time":"2026-11-28 02:47","name":"魂引","type":"灵子","stars":3}
            ]}
            """);
            var importSingle = typeof(GachaPage).GetMethod("ImportSingle", AnyInstance)!;
            var errors = new List<string>();
            var outcome = importSingle.Invoke(page, [examplePath, "123456789", errors]);
            Check(outcome is not null && errors.Count == 0, $"私有 ImportSingle 从 AP-Url 目录导入：errors={errors.Count}");
            var imported = store.Load("123456789");
            Check(imported.Records.Count == 2 && imported.Records.Any(r => r.Name == "涂山小玉" && r.PoolCategory == "弦定观测"),
                $"导入后落盘到 data/gacha/user/123456789/records.json：{imported.Records.Count} 条");
            var again = importSingle.Invoke(page, [examplePath, "123456789", errors]);
            var againStore = store.Load("123456789");
            Check(againStore.Records.Count == 2 && again is not null, $"重复导入不新增：仍 {againStore.Records.Count} 条，返回值 {again}");

            page.RefreshAll();
            Pump(300);
            var accountRadios = Find<RadioButton>(page).Where(r => r.GroupName == "GachaAccount").ToList();
            Check(accountRadios.Count >= 3, $"账号切换按钮：{string.Join(" / ", accountRadios.Select(r => r.Content))}");

            // ---------- 一键「刷新抽卡记录」+ 后台自动同步（不弹目录选择框） ----------
            var syncApRoot = Path.Combine(temp, "ap-url-sync");
            var syncDataDir = Path.Combine(syncApRoot, "data");
            var syncAccount = Path.Combine(syncDataDir, "user", "987654321");
            Directory.CreateDirectory(syncAccount);
            var syncFile = Path.Combine(syncAccount, "records.json");
            File.WriteAllText(syncFile, """
            {"uid":"987654321","records":[
              {"pool_category":"弦定观测","time":"2026-12-01 10:00","name":"白秋","type":"角色","stars":5},
              {"pool_category":"弦定观测","time":"2026-12-01 09:58","name":"魂引","type":"灵子","stars":3}
            ]}
            """);
            var refreshButton = (Button)page.FindName("RefreshButton");
            Check(refreshButton is not null && (string)refreshButton.Content == "刷新抽卡记录"
                  && page.FindName("ImportApUrlButton") is null && page.FindName("AutoSyncButton") is null,
                "顶部只有「刷新抽卡记录」按钮，选目录/自动同步开关已移除");
            Check((refreshButton?.ToolTip as string)?.Contains("AP-Url") == true, "刷新按钮提示说明后台会自动同步 AP-Url");
            var ocrButton = (Button)page.FindName("OcrCollectButton");
            var ocrTip = ocrButton?.ToolTip as string ?? "";
            var ocrStatus = (TextBlock)page.FindName("OcrStatusText");
            Check(ocrButton is not null && (string)ocrButton.Content == "OCR 采集…" && ocrTip.Contains("观测详情") && ocrTip.Contains("F3")
                  && ocrTip.Contains("卡池") && ocrTip.Contains("停止")
                  && ocrTip.Contains("只读屏幕") && ocrTip.Contains("重叠") && ocrTip.Contains("F10") && ocrButton.Style == page.Resources["GachaPill"],
                $"顶部有「OCR 采集…」按钮并说明自动导航/卡池读取/只读屏幕/增量/可停止：{(ocrButton?.Content)} tip={ocrTip.Length}字");
            Check(ocrStatus is not null && ocrStatus?.FontSize == 12 && ocrStatus?.Text == "", "OCR 状态行存在且初始为空");

            var configure = typeof(GachaPage).GetMethod("ConfigureDataDirectory", AnyInstance)!;
            var configured = configure.Invoke(page, [syncApRoot]) as GachaSyncOutcome;
            Pump(250);
            Check(configured is not null && configured!.Added == 2 && store.Load("987654321").Records.Count == 2,
                $"配置 AP-Url 根目录后规范化到 data 并导入 2 条：added={configured?.Added} count={store.Load("987654321").Records.Count}");
            Check((refreshButton?.ToolTip as string)?.Contains(syncDataDir) == true, $"刷新按钮提示显示已记住的 AP-Url 目录：{refreshButton?.ToolTip}");

            // 点一下「刷新抽卡记录」：无新增也立即刷新并给出提示（不弹任何对话框）
            refreshButton!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(350);
            var noticeNoNew = ((TextBlock)page.FindName("NoticeText")).Text;
            Check(store.Load("987654321").Records.Count == 2 && noticeNoNew.Contains("已刷新抽卡记录"),
                $"点「刷新抽卡记录」无新增时提示：{noticeNoNew}");
            SaveWindow(window, Path.Combine(outDir, "dark_refresh_records.png"));

            // AP-Url 写入 1 条新记录 → 再点一下立即导入
            var syncText = File.ReadAllText(syncFile).TrimEnd();
            File.WriteAllText(syncFile, syncText[..^2].TrimEnd() + ",\n  {\"pool_category\":\"弦定观测\",\"time\":\"2026-12-01 10:02\",\"name\":\"苍岚\",\"type\":\"角色\",\"stars\":5}\n]}");
            refreshButton!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(400);
            var noticeAfterSync = ((TextBlock)page.FindName("NoticeText")).Text;
            Check(store.Load("987654321").Records.Count == 3, $"点「刷新抽卡记录」增量导入 1 条：共 {store.Load("987654321").Records.Count} 条");
            Check(noticeAfterSync.Contains("已刷新抽卡记录") && noticeAfterSync.Contains("新增 1 条"), $"刷新抽卡记录提示：{noticeAfterSync}");
            Check(AllTexts(page).Any(t => t.Contains("苍岚")), "刷新后页面直接显示新五星记录");

            // 不点按钮、页面也不可见：后台监视仍自动导入新增记录
            page.Visibility = Visibility.Collapsed;
            Pump(150);
            var syncText2 = File.ReadAllText(syncFile).TrimEnd();
            File.WriteAllText(syncFile, syncText2[..^2].TrimEnd() + ",\n  {\"pool_category\":\"弦定观测\",\"time\":\"2026-12-01 10:05\",\"name\":\"白秋\",\"type\":\"角色\",\"stars\":4}\n]}");
            var bgDeadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < bgDeadline && store.Load("987654321").Records.Count < 4) Pump(100);
            Check(store.Load("987654321").Records.Count == 4, $"页面不可见时后台自动导入新增记录：{store.Load("987654321").Records.Count} 条");
            page.Visibility = Visibility.Visible;
            Pump(400);
            var noticeBg = ((TextBlock)page.FindName("NoticeText")).Text;
            Check(noticeBg.Contains("自动同步") && noticeBg.Contains("新增 1 条"), $"后台同步提示：{noticeBg}");
            Check(AllTexts(page).Any(t => t.Contains("白秋")), "后台同步后页面显示新记录");

            // 设置持久化：重新进入页面（新实例）自动沿用已记住的目录
            var page2 = new GachaPage();
            SetField(page2, "_store", store);
            var host2 = new Border { Padding = new Thickness(22, 18, 22, 18), Child = page2 };
            host2.SetResourceReference(Border.BackgroundProperty, "CardBackground");
            var window2 = new Window { Width = 1260, Height = 700, Content = host2, Title = "刷新抽卡记录持久化" };
            window2.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
            ThemePalette.Apply(window2, true);
            window2.Show();
            Pump(300);
            page2.EnsureInit();
            Pump(300);
            var page2Refresh = (Button)page2.FindName("RefreshButton");
            Check(GachaSync.LoadSettings(store.SyncSettingsPath).ApUrlDataDir == syncDataDir
                  && page2Refresh.ToolTip is string tip2 && tip2.Contains(syncDataDir),
                "新页面实例自动沿用已记住的 AP-Url 数据目录");
            SaveWindow(window2, Path.Combine(outDir, "dark_page2_remembered.png"));
            window2.Close();

            // 导航模型
            var viewModel = new MainViewModel(new CapturePreviewService(() => null!));
            viewModel.SelectedPage = "gacha";
            Check(viewModel.IsGachaPage && viewModel.PageTitle == "抽卡分析" && !viewModel.IsHomePage, $"MainViewModel 导航：IsGachaPage={viewModel.IsGachaPage} PageTitle={viewModel.PageTitle}");

            // ---------- 空档案（深/浅） ----------
            var emptyStore = new GachaStore(Path.Combine(temp, "empty"));
            GachaSync.SaveSettings(emptyStore.SyncSettingsPath, new GachaSyncSettings { AutoSync = false });
            var emptyPage = new GachaPage();
            SetField(emptyPage, "_store", emptyStore);
            var emptyHost = new Border { Padding = new Thickness(22, 18, 22, 18), Child = emptyPage };
            emptyHost.SetResourceReference(Border.BackgroundProperty, "CardBackground");
            var emptyWindow = new Window { Width = 1260, Height = 520, Content = emptyHost, Title = "空档案" };
            emptyWindow.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
            ThemePalette.Apply(emptyWindow, true);
            emptyWindow.Show();
            Pump(400);
            emptyPage.EnsureInit();
            Pump(400);
            SaveWindow(emptyWindow, Path.Combine(outDir, "dark_empty.png"));
            var emptyTexts = AllTexts(emptyPage).ToList();
            Check(emptyTexts.Contains("还没有观测记录") && emptyTexts.Any(t => t.Contains("OCR 采集…") && t.Contains("历史记录") && t.Contains("观测详情")),
                "空档案提示说明任意界面点 OCR 采集会自动打开观测详情→历史记录（也保留 JSON 导入/后台同步说明）");
            ThemePalette.Apply(emptyWindow, false);
            Pump(300);
            SaveWindow(emptyWindow, Path.Combine(outDir, "light_empty.png"));

            // ---------- 自动读取到的卡池名称与截图图标展示 ----------
            var iconFrame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, 16, 16, 0, 0, Enumerable.Repeat((byte)128, 16 * 16 * 4).ToArray());
            var iconFile = store.SaveBannerIcon("一刃入鞘", iconFrame, new PixelRegion(0, 0, 16, 16));
            var catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
            catalog.Note("一刃入鞘", "羁点观测", iconFile, "2026-12-20T13:00:00+08:00");
            catalog.Save(store.PoolCatalogPath);
            page.RefreshAll();
            Pump(300);
            var bannerPanel = (WrapPanel)page.FindName("BannerPanel");
            var bannerTexts = AllTexts(bannerPanel).ToList();
            Check(bannerPanel.Visibility == Visibility.Visible && bannerTexts.Any(t => t.Contains("一刃入鞘")) && bannerTexts.Any(t => t.Contains("羁点观测"))
                  && Find<Image>(bannerPanel).Any(img => img.Source is BitmapImage && img.Height <= 40),
                $"自动读取的卡池条展示名称+分类+截图图标：{string.Join(" | ", bannerTexts)}");
            SaveWindow(window, Path.Combine(outDir, "dark_banner_strip.png"));

            // ---------- 概率说明页同步的「概率提升对象」UP 卡片图与名单展示 ----------
            var upFrame = new FrameSnapshot(1, TimeSpan.Zero, DateTimeOffset.Now, 32, 16, 0, 0, Enumerable.Repeat((byte)210, 32 * 16 * 4).ToArray());
            var up5Image = store.SaveBannerCard("一刃入鞘", "斩尽妖影", upFrame, new PixelRegion(0, 0, 32, 16));
            var up4Image = store.SaveBannerCard("一刃入鞘", "庭有时雨", upFrame, new PixelRegion(0, 0, 32, 16));
            catalog = GachaBannerCatalog.Load(store.PoolCatalogPath);
            catalog.NoteProbability("一刃入鞘",
                [new GachaUpInfo { Name = "斩尽妖影", Rate = "100%", Image = up5Image }],
                [new GachaUpInfo { Name = "庭有时雨", Rate = "50%", Image = up4Image },
                 new GachaUpInfo { Name = "汁石就是力量", Rate = "50%", Image = "" }],
                "2026-12-20T15:00:00+08:00");
            catalog.Save(store.PoolCatalogPath);
            page.RefreshAll();
            Pump(300);
            var upImages = Find<Image>(bannerPanel).ToList();
            var upTips = upImages.Where(img => img.ToolTip is string).Select(img => (string)img.ToolTip).ToList();
            Check(up5Image.Length > 0 && up4Image.Length > 0 && upImages.Count(img => img.Source is BitmapImage && Math.Abs(img.Height - 34) < 0.01) == 2
                  && upTips.Any(t => t.Contains("斩尽妖影") && t.Contains("100%")) && upTips.Any(t => t.Contains("庭有时雨") && t.Contains("50%"))
                  && AllTexts(bannerPanel).Any(t => t.Contains("汁石就是力量")),
                $"概率说明 UP 同步后卡片条展示卡片图+缺失时退回文字标签：tips={string.Join(" | ", upTips)}");
            SaveWindow(window, Path.Combine(outDir, "dark_banner_up.png"));
            ThemePalette.Apply(window, false);
            Pump(300);
            SaveWindow(window, Path.Combine(outDir, "light_banner_up.png"));

            page.DisposeBackgroundSync();
            page2.DisposeBackgroundSync();
            emptyPage.DisposeBackgroundSync();
            window.Close();
            emptyWindow.Close();
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine();
        Console.WriteLine($"TOTAL pass={_passes} fail={_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private static Color ColorOf(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color? DarkColorOf(FrameworkElement scope, string key) =>
        scope.TryFindResource(key) is SolidColorBrush brush ? brush.Color : null;

    private static void SetField(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, AnyInstance) ?? throw new MissingFieldException(target.GetType().Name, name);
        field.SetValue(target, value);
    }

    private static void SetField(Type type, string name, object value)
    {
        var field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    ?? throw new MissingFieldException(type.Name, name);
        field.SetValue(null, value);
    }

    private static object? GetField(object target, string name)
    {
        var field = target.GetType().GetField(name, AnyInstance) ?? throw new MissingFieldException(target.GetType().Name, name);
        return field.GetValue(target);
    }

    // ---------------- 种子数据 ----------------

    private static void Seed(GachaStore store, string uid)
    {
        var rng = new Random(20261207);
        var rows = new List<GachaRecord>();
        var time = new DateTime(2026, 10, 20, 19, 30, 0);
        string NextTime() { time = time.AddMinutes(rng.Next(1, 90)); return time.ToString("yyyy-MM-dd HH:mm"); }
        string[] fourNames = ["寒悠悠", "枫糖", "法兰塔", "青羽", "白露"];
        void Pool(string category, string poolName, string fiveType, string[] fiveNames, int[] gaps, int tail)
        {
            var fourIndex = 0;
            var fiveIndex = 0;
            foreach (var gap in gaps)
            {
                for (var k = 0; k < gap - 1; k++)
                {
                    var isFour = k % 6 == 3;
                    rows.Add(new GachaRecord
                    {
                        PoolCategory = category, PoolName = poolName, Time = NextTime(),
                        Name = isFour ? fourNames[fourIndex++ % fourNames.Length] : "魂引",
                        Type = isFour ? "角色" : "灵子", Stars = isFour ? 4 : 3, Source = "json",
                    });
                }
                rows.Add(new GachaRecord
                {
                    PoolCategory = category, PoolName = poolName, Time = NextTime(),
                    Name = fiveNames[fiveIndex++ % fiveNames.Length], Type = fiveType, Stars = 5, Source = "json",
                });
                time = time.AddHours(rng.Next(2, 30));
            }
            for (var k = 0; k < tail; k++)
            {
                var isFour = k % 5 == 2;
                rows.Add(new GachaRecord
                {
                    PoolCategory = category, PoolName = poolName, Time = NextTime(),
                    Name = isFour ? fourNames[fourIndex++ % fourNames.Length] : "魂引",
                    Type = isFour ? "角色" : "灵子", Stars = isFour ? 4 : 3, Source = "json",
                });
            }
        }
        Pool("弦定观测", "桃笺为契", "角色", ["涂山小玉", "白秋", "苍岚", "涂山小玉", "白秋"], [58, 44, 71, 36, 63, 49, 55, 42, 67], 27);
        Pool("羁点观测", "绯影入怀", "灵子", ["魂引", "微光", "魂引", "灵韵"], [41, 33, 47, 29, 52, 38], 14);
        Pool("新手观测", "始源观测", "角色", ["涂山小玉", "白秋"], [6, 11], 0);
        Pool("角色常驻", "恒常观测", "角色", ["苍岚", "白秋", "苍岚"], [73, 82, 65], 31);
        Pool("灵子常驻", "恒常灵子", "灵子", ["微光", "灵韵", "微光"], [46, 53, 39], 18);
        rows.Reverse(); // 新记录在前，与 AP-Url records.json 一致
        var outcome = GachaImporter.Merge(store, uid, rows, new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(8)));
        Console.WriteLine($"seed: {rows.Count} rows -> added {outcome.Added} total {outcome.Total}");
        var policy = new GachaPolicy { Limited = ["涂山小玉", "苍岚"] };
        policy.Save(store.BannersPath);
    }

    // ---------------- 视觉树工具 ----------------

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<string> AllTexts(DependencyObject root) =>
        Find<TextBlock>(root).Select(tb => tb.Text).Where(t => !string.IsNullOrEmpty(t));

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private static void SaveWindow(Window window, string path)
    {
        window.UpdateLayout();
        var width = (int)Math.Max(1, window.ActualWidth);
        var height = (int)Math.Max(1, window.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        Write(bitmap, path);
    }

    /// <summary>整页长图：临时把窗口拉高到内容所需高度，再整窗截图（不改变页面本身的布局与滚动）。</summary>
    private static void SaveTall(Window window, FrameworkElement stack, string path)
    {
        var original = window.Height;
        window.Height = Math.Min(2800, Math.Max(original, stack.ActualHeight + 140));
        window.UpdateLayout();
        Pump(200);
        SaveWindow(window, path);
        Console.WriteLine($"saved {Path.GetFileName(path)} {window.ActualWidth:0}x{window.ActualHeight:0}");
        window.Height = original;
        window.UpdateLayout();
        Pump(120);
    }

    private static void Write(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
