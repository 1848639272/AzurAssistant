using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Features.BattlePass;
using AzurAssistant.Features.Commissions;
using AzurAssistant.Features.HomeCenter;
using AzurAssistant.Features.Realtime;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;
using OpenCvSharp;

// Offline replay: runs the assistant's recognizers on saved 1920×1080 screenshots. Nothing is clicked or written.
//
//   OfflineReplay <kind> <png>...      kind: daily | battle-pass | commission | dining | hatchery | notice | restriction | realtime | navigation | all
//   OfflineReplay cloud[:<kind>] <png>...      the same with the cloud-mode tolerances on
//   OfflineReplay settings <settings.json>    print every field as SettingsStore loads it
//   OfflineReplay route <json>...      validate route files like 路线导入 and print the saved form
//   OfflineReplay arrow-extract | arrow-eval | arrow-build ...   minimap facing template (ArrowTemplate.cs)
//   OfflineReplay movement-retry      walk / run toast re-check after a missed toast (OfflineMovementRetry.cs, no files needed)
//   OfflineReplay network-blur <png>... | network-resume   network handling (OfflineNetwork.cs, OfflineResume.cs)

Console.OutputEncoding = System.Text.Encoding.UTF8;
// Decimal points whatever the machine's regional settings: "(1255,6,709,2)" was ambiguous.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
if (args.Length < 2 && !(args.Length == 1 && args[0] is "network-resume" or "movement-retry")) { Console.Error.WriteLine("用法：OfflineReplay <daily|battle-pass|commission|dining|hatchery|notice|restriction|realtime|navigation|all|cloud|settings|route> <文件>..."); return 2; }
var kind = args[0];
#if !UPSTREAM
if (kind == "movement-retry")
{
    var failed = 0;
    await OfflineMovementRetry.RunAsync((ok, message) => { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")} {message}"); if (!ok) failed++; });
    Console.WriteLine(failed == 0 ? "全部通过" : $"{failed} 项失败");
    return failed == 0 ? 0 : 1;
}
#endif
if (kind == "settings") return PrintSettings(args[1]);
if (kind == "route") return OfflineNavigation.PrintRoutes(args.Skip(1));
if (kind == "arrow-extract") return ArrowTemplate.Extract(args[1], args[2], args[3]);
if (kind == "arrow-eval") return ArrowTemplate.Evaluate(args[1]);
if (kind == "arrow-build") return ArrowBuild.Run(args[1], args[2]);
#if !UPSTREAM
if (kind == "network-blur") return OfflineNetwork.Blur(args.Skip(1));
if (kind == "network-resume") return await OfflineResume.RunAsync();
#endif
if (kind == "templates")
{
    // OfflineReplay templates <assets folder name> <id,id,...> <png>...   prints each template's score and threshold result
    var catalog = new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", args[1]));
    foreach (var file in args.Skip(3))
    {
        var frame = Load(file);
        Console.WriteLine($"=== {Path.GetFileName(file)}");
        foreach (var id in args[2].Split(','))
            Console.WriteLine($"  {id}: {(catalog.Match(frame, id, out var score) is { } m ? $"命中 ({m.Center.X},{m.Center.Y})" : "未命中")} 得分 {score:F3}");
    }
    return 0;
}
if (kind == "templates-at")
{
    // OfflineReplay templates-at <assets folder name> <id,id,...> <x,y,w,h> <png>...   same, inside one search region
    var catalog = new TemplateCatalog(Path.Combine(AppContext.BaseDirectory, "assets", args[1]));
    var r = args[3].Split(',').Select(int.Parse).ToArray();
    var region = new PixelRegion(r[0], r[1], r[2], r[3]);
    foreach (var file in args.Skip(4))
    {
        var frame = Load(file);
        Console.WriteLine($"=== {Path.GetFileName(file)}");
        foreach (var id in args[2].Split(','))
            Console.WriteLine($"  {id}: {(catalog.Match(frame, id, out var score, region) is { } m ? $"命中 ({m.Center.X},{m.Center.Y})" : "未命中")} 得分 {score:F3}");
    }
    return 0;
}
if (kind == "ocr-at")
{
    // OfflineReplay ocr-at <x,y,w,h> <scale> <png>...   raw OCR lines (text, confidence, left edge) inside one region
    using var reader = new PpOcrReader();
    var r = args[1].Split(',').Select(int.Parse).ToArray();
    var region = new PixelRegion(r[0], r[1], r[2], r[3]);
    foreach (var file in args.Skip(3))
    {
        var lines = await reader.ReadAsync(Load(file), CancellationToken.None, region, int.Parse(args[2]));
        Console.WriteLine($"{Path.GetFileName(file)}: " + string.Join(" | ", lines.Select(l => $"「{l.Text}」{l.Confidence:0.00} x={l.X:0}")));
    }
    return 0;
}
if (kind == "dining-ocr")
{
    // OfflineReplay dining-ocr <png>...   raw OCR of the 奇波餐桌 crops at every scale and preprocessing step
    using var reader = new PpOcrReader();
    var dining = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "assets", "daily", "dining.json"))).RootElement;
    PixelRegion Region(string name)
    {
        var r = dining.GetProperty(name);
        return new(r.GetProperty("X").GetInt32(), r.GetProperty("Y").GetInt32(), r.GetProperty("Width").GetInt32(), r.GetProperty("Height").GetInt32());
    }
    foreach (var file in args.Skip(1))
    {
        var frame = Load(file);
        Console.WriteLine($"=== {Path.GetFileName(file)}");
        foreach (var (name, region) in new[] { ("整段", Region("SatietyRegion")), ("当前值", Region("CurrentRegion")), ("上限", Region("CapacityRegion")) })
            foreach (var scale in new[] { 3, 2 })
                foreach (var preprocessing in Enum.GetValues<OcrPreprocessing>())
                {
                    var lines = await reader.ReadAsync(frame, CancellationToken.None, region, scale, preprocessing);
                    Console.WriteLine($"  {name} ×{scale} {preprocessing}: " + string.Join(" | ", lines.Select(l => $"「{l.Text}」{l.Confidence:0.00}")));
                }
    }
    return 0;
}

var root = AppContext.BaseDirectory;
TemplateCatalog Catalog(string name) => new(Path.Combine(root, "assets", name));
using var ocr = new PpOcrReader();
var daily = new DailyUiRecognizer(Catalog("daily"), new WorldHudReader(ocr));
var cloud = kind == "cloud" || kind.StartsWith("cloud:");
#if UPSTREAM
// Built against an untouched upstream checkout (-p:ReplayUpstream=true) for the local-mode comparison.
if (cloud) { Console.Error.WriteLine("官方版本没有云模式修正。"); return 2; }
BattlePassRecognizer BattlePass() => BattlePassRecognizer.Load(daily);
DiningSatietyReader Dining() => new(ocr);
CommissionRecognizer Commissions() => new(daily, ocr, Catalog("commissions"), CommissionLayout.Load());
HatcheryRecognizer Hatchery() => new(daily, Catalog("hatchery"), ocr);
#else
var tolerances = cloud ? AzurAssistant.CloudGame.CloudTolerances.Cloud : null;
BattlePassRecognizer BattlePass() => BattlePassRecognizer.Load(daily, tolerances);
DiningSatietyReader Dining() => new(ocr);
CommissionRecognizer Commissions() => new(daily, ocr, Catalog("commissions"), CommissionLayout.Load(), tolerances);
HatcheryRecognizer Hatchery() => new(daily, Catalog("hatchery"), ocr, tolerances);
#endif
var realtimeAssets = new Lazy<InteractionAssets>(() => InteractionAssets.Load(Path.Combine(root, "assets", "realtime")));
var realtimeTemplates = new Lazy<RealtimeTemplate[]>(() => LoadRealtimeTemplates(Path.Combine(root, "assets", "realtime")));
var navigation = new Lazy<OfflineNavigation>(() => new OfflineNavigation(daily, ocr));
var kinds = kind.StartsWith("cloud:") ? [kind[6..]] : kind is "all" or "cloud" ? new[] { "daily", "battle-pass", "commission", "dining", "hatchery", "notice", "restriction", "realtime", "navigation" } : [kind];
var failures = 0;
foreach (var file in args.Skip(1))
{
    var frame = Load(file);
    Console.WriteLine($"=== {Path.GetFileName(file)} {(cloud ? "（云模式修正开）" : "（官方原样）")}");
    foreach (var k in kinds)
    {
        try { Console.WriteLine($"  [{k}] {await ReplayAsync(k, frame)}"); }
        catch (Exception ex) { failures++; Console.WriteLine($"  [{k}] 出错：{ex.GetType().Name}: {ex.Message}"); }
    }
}
return failures == 0 ? 0 : 1;

async Task<string> ReplayAsync(string k, FrameSnapshot frame)
{
    var token = CancellationToken.None;
    switch (k)
    {
        case "daily": return Describe(await daily.ObserveAsync(frame, token));
        case "battle-pass": return Describe(await BattlePass().ObserveAsync(frame, token));
        case "hatchery": return Describe(await Hatchery().ObserveAsync(frame, token));
        case "dining":
            var satiety = await Dining().ReadAsync(frame, token);
            return satiety is null ? "饱腹值：未读出" : $"饱腹值：{satiety.Current}/{satiety.Capacity}";
        case "notice": return "特殊副本提醒：" + (new SpecialDungeonNoticeReader(Catalog("daily")).IsVisible(frame) ? "可见" : "没有");
        case "restriction": return "战斗受限提示：" + (await new CombatRestrictionReader(ocr).ReadAsync(frame, token) ?? "没有");
        case "commission":
            var recognizer = Commissions();
            var parts = new List<string>();
            foreach (var read in Enum.GetValues<CommissionRead>())
            {
                var o = await recognizer.ObserveAsync(frame, read, token);
                parts.Add($"{read}: {o.EvidenceKey} 目标=[{string.Join(",", o.Targets.Keys.Order())}] 体力={o.Stamina?.ToString() ?? "-"} 周本={o.WeeklyRemaining?.ToString() ?? "-"} 蓝钥={o.BlueKeys?.ToString() ?? "-"} 黄钥={o.YellowKeys?.ToString() ?? "-"} {o.Diagnostic}");
            }
            return string.Join("\n      ", parts);
        case "realtime": return await RealtimeAsync(frame, token);
        case "navigation": return await navigation.Value.DescribeAsync(frame, token, cloud);
        default: throw new ArgumentException("未知的识别类型：" + k);
    }
}

// Real-time assist as RealtimeTask asks for it (everything on), then every template's raw score and the pickup row's OCR.
async Task<string> RealtimeAsync(FrameSnapshot frame, CancellationToken token)
{
    var assets = realtimeAssets.Value;
    var recognizer = new RealtimeRecognizer(ocr, assets, () => AzurAssistant.Runtime.PickupPreferences.AllEnabled);
    var o = await recognizer.ObserveAsync(frame, token, autoTeleport: true, readDialogueText: true, readPickup: true);
    var lines = new List<string>
    {
        $"页面={o.Page}" + (o.Page == RealtimePage.Dialogue ? $" 动作={o.Action} 点击=({o.SkipPoint?.X},{o.SkipPoint?.Y}) 文字=「{o.DialogueText}」"
            + (o.LoginReminderChecked ? " 已勾选不再提示" : "") : "")
            + (o.Pickup is { } p ? $" 拾取=「{p.Name}」 种类={p.Kind} 可见行={p.VisibleRows} 图标=({p.Icon.X},{p.Icon.Y})" : "")
            + (o.PickupBlocked ? " 拾取被阻止" : "")
            + (o.Page == RealtimePage.TeleportDetail ? $" 传送按钮=({o.TeleportButton?.X},{o.TeleportButton?.Y}) 目标={o.TeleportTarget ?? "未确认"}" : "")
    };
    lines.Add("模板（得分/阈值，✓=命中）：" + string.Join("，", realtimeTemplates.Value.Select(t =>
    {
        var score = OpenCvTemplateMatcher.Match(frame, t.Template, t.Search).Score;
        return $"{t.Id} {score:F3}/{t.Threshold:F2}{(score >= t.Threshold ? "✓" : "")}";
    })));
    if (assets.FindInteractKey(frame) is { } key)
    {
        lines.Add($"F 键：({key.Center.X},{key.Center.Y}) 得分 {key.Score:F3}");
        var row = new PixelRegion(assets.IconSearchX, key.Center.Y - assets.RowHeight / 2, assets.IconSearchWidth, assets.RowHeight);
        var icon = new[] { "pickup-icon", "mining-icon", "logging-icon", "weave-interaction-icon", "talk-icon" }
            .Select(id => (Id: id, Match: assets.Find(frame, id, row)))
            .FirstOrDefault(m => m.Match is not null && Math.Abs(m.Match.Center.Y - key.Center.Y) <= assets.MaxRowDistance);
        if (icon.Match is { } found)
        {
            var name = new PixelRegion(found.Center.X + assets.NameOffsetX, found.Center.Y - assets.RowHeight / 2, assets.NameWidth, assets.RowHeight);
            var text = await ocr.ReadAsync(frame, token, name, 2);
            lines.Add($"行图标={icon.Id} ({found.Center.X},{found.Center.Y})；名字 OCR：" + (text.Count == 0 ? "（空）"
                : string.Join(" | ", text.Select(t => $"「{t.Text}」置信度 {t.Confidence:F2} x={t.X:0}+{t.Width:0}"))));
        }
        else lines.Add("同一行没有认出采集 / 对话 / 编织图标");
    }
    return string.Join("\n      ", lines);
}

// The manifest's templates with their raw scores; InteractionAssets itself only reports matches above the threshold.
static RealtimeTemplate[] LoadRealtimeTemplates(string directory)
{
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
    var list = new List<RealtimeTemplate>();
    foreach (var item in document.RootElement.GetProperty("Templates").EnumerateArray())
    {
        using var color = Cv2.ImRead(Path.Combine(directory, item.GetProperty("File").GetString()!), ImreadModes.Color);
        using var bgra = new Mat();
        Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
        var pixels = new byte[bgra.Width * bgra.Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
        var s = item.GetProperty("Search");
        list.Add(new(item.GetProperty("Id").GetString()!, OpenCvTemplateMatcher.Create(bgra.Width, bgra.Height, pixels),
            new PixelRegion(s.GetProperty("X").GetInt32(), s.GetProperty("Y").GetInt32(), s.GetProperty("Width").GetInt32(), s.GetProperty("Height").GetInt32()),
            item.TryGetProperty("Threshold", out var threshold) ? threshold.GetDouble() : OpenCvTemplateMatcher.DefaultUiThreshold));
    }
    return [.. list];
}

static string Describe(DailyUiObservation o) => $"{o.Page} 目标=[{string.Join(",", o.Targets.Keys.Order())}] {o.Diagnostic}";

static FrameSnapshot Load(string path)
{
    using var color = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
    if (color.Empty()) throw new InvalidDataException("无法读取图片：" + path);
    using var bgra = new Mat();
    Cv2.CvtColor(color, bgra, ColorConversionCodes.BGR2BGRA);
    if (bgra.Width != 1920 || bgra.Height != 1080) Console.WriteLine($"  注意：图片是 {bgra.Width}×{bgra.Height}，识别基准是 1920×1080");
    var pixels = new byte[bgra.Width * bgra.Height * 4];
    System.Runtime.InteropServices.Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
    return new FrameSnapshot(1, TimeSpan.FromSeconds(1), DateTimeOffset.Now, bgra.Width, bgra.Height, 1, 1, pixels, ProcessId: 1);
}

static int PrintSettings(string path)
{
    // Read a copy so a normalizing save never rewrites the original file.
    var copy = Path.Combine(Path.GetTempPath(), "offline-replay-settings-" + Guid.NewGuid().ToString("N") + ".json");
    File.Copy(path, copy);
    try
    {
        var store = new SettingsStore(copy, p => AzurAssistant.Game.Interaction.PickupAllowlistCatalog.Default.Normalize(p));
        if (store.Error is { } error) { Console.WriteLine("读取失败：" + error); return 1; }
        var original = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        var loaded = JsonDocument.Parse(JsonSerializer.Serialize(store.Current)).RootElement;
        var lost = 0;
        foreach (var property in original.EnumerateObject())
        {
            if (!loaded.TryGetProperty(property.Name, out var now)) { lost++; Console.WriteLine($"丢失：{property.Name}"); continue; }
            var same = property.Value.GetRawText() == now.GetRawText();
            Console.WriteLine($"{(same ? "相同" : "改变")}：{property.Name} = {now.GetRawText()}{(same ? "" : $"（原来 {property.Value.GetRawText()}）")}");
        }
        foreach (var property in loaded.EnumerateObject())
            if (!original.TryGetProperty(property.Name, out _)) Console.WriteLine($"新增（默认值）：{property.Name} = {property.Value.GetRawText()}");
#if !UPSTREAM
        Console.WriteLine($"云游戏模式：{store.Current.IsCloudMode}");
#endif
        Console.WriteLine($"丢失字段 {lost} 个");
        return lost == 0 ? 0 : 1;
    }
    finally { File.Delete(copy); }
}

/// <summary>One real-time manifest template, matched without its threshold so the raw score can be printed.</summary>
sealed record RealtimeTemplate(string Id, ImageTemplate Template, PixelRegion Search, double Threshold);
