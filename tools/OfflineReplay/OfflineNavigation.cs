using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Routes;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

/// <summary>The navigation recognizer on saved frames, and route files read like 路线导入. Builds against upstream too.</summary>
sealed class OfflineNavigation(IDailyUiRecognizer daily, PpOcrReader ocr)
{
    private static string Directory => Path.Combine(AppContext.BaseDirectory, "assets", "navigation");
    private readonly Lazy<NavigationRecognizer> _recognizer = new(() => new NavigationRecognizer(daily, ocr, Directory));

    /// <summary>
    /// One frame as a route sees it at its start. Timings go on their own line ("耗时") so two outputs can be compared
    /// without it.
    /// </summary>
    public async Task<string> DescribeAsync(FrameSnapshot frame, CancellationToken token, bool cloud = false)
    {
        var recognizer = _recognizer.Value;
        recognizer.BeginLocalization();
        var watch = Stopwatch.StartNew();
        var o = await recognizer.ObserveAsync(frame, token);
        var observeMs = watch.Elapsed.TotalMilliseconds;
        var lines = new List<string> { Observation("观察", o) };
        double? anchorMs = null;
        if (o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail)
        {
            recognizer.BeginLocalization();
            watch.Restart();
            var anchor = await recognizer.ObserveMapAnchorAsync(frame, token);
            anchorMs = watch.Elapsed.TotalMilliseconds;
            lines.Add(Observation("地图角色", anchor));
#if !UPSTREAM
            if (cloud)
            {
                watch.Restart();
                var marker = AzurAssistant.CloudGame.CloudMapMarkerReader.Find(frame, out var markerDetail);
                lines.Add($"云模式地图角色：{(marker is { } m ? $"({m.Point.X:0},{m.Point.Y:0}) 图上角度 {m.ImageAngle:0}°" : "无")}（{markerDetail}，{watch.Elapsed.TotalMilliseconds:0} ms）");
            }
#endif
        }
        watch.Restart();
        var mode = await recognizer.ReadMovementModeAsync(frame, token);
        var modeMs = watch.Elapsed.TotalMilliseconds;
        lines.Add("移动状态文字：" + mode switch { MovementMode.Walk => "步行", MovementMode.Run => "奔跑", _ => "未读出" });
        if (o.Page == NavigationPage.World) lines.Add(ArrowPixels(frame, recognizer.Layout.MinimapCenter));
#if !UPSTREAM
        // cloud:navigation adds the cloud-only facing reading (CloudFacingReader).
        if (cloud && o.Page == NavigationPage.World)
        {
            var facingWatch = Stopwatch.StartNew();
            var facing = AzurAssistant.CloudGame.CloudFacingReader.Read(frame, recognizer.Layout.MinimapCenter, out var detail);
            lines.Add($"云模式朝向：{(facing is { } f ? $"{f:0}°" : "无")}（{detail}，{facingWatch.Elapsed.TotalMilliseconds:0} ms）");
        }
#endif
        lines.Add($"耗时：观察 {observeMs:0} ms" + (anchorMs is { } a ? $"，地图角色 {a:0} ms" : "") + $"，移动状态 {modeMs:0} ms");
        return string.Join("\n      ", lines);
    }

    /// <summary>
    /// Pixels in the upstream facing reader's 25×25 box that pass its orange test, and the brightest orange-ish one, to
    /// tell a blurred arrow from a missing one. With OFFLINE_REPLAY_CROPS set, the minimap is saved there enlarged ×6.
    /// </summary>
    private static int _crops;
    private static string ArrowPixels(FrameSnapshot frame, ClientPoint center)
    {
        var span = frame.Pixels.Span;
        int strict = 0, loose = 0, maxR = 0;
        for (var y = center.Y - 12; y <= center.Y + 12; y++)
            for (var x = center.X - 12; x <= center.X + 12; x++)
            {
                var i = (y * frame.Width + x) * 4;
                int b = span[i], g = span[i + 1], r = span[i + 2];
                if (r >= 231 && g is >= 101 and <= 240 && b <= 190) strict++;
                if (r >= 190 && r - b >= 60 && g >= 80) { loose++; maxR = Math.Max(maxR, r); }
            }
        if (Environment.GetEnvironmentVariable("OFFLINE_REPLAY_CROPS") is { Length: > 0 } folder)
        {
            System.IO.Directory.CreateDirectory(folder);
            using var mat = OpenCvSharp.Mat.FromPixelData(frame.Height, frame.Width, OpenCvSharp.MatType.CV_8UC4, frame.Pixels.ToArray());
            using var crop = new OpenCvSharp.Mat(mat, new OpenCvSharp.Rect(center.X - 40, center.Y - 40, 80, 80));
            using var big = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.Resize(crop, big, new OpenCvSharp.Size(480, 480), interpolation: OpenCvSharp.InterpolationFlags.Nearest);
            OpenCvSharp.Cv2.ImWrite(Path.Combine(folder, $"minimap-{++_crops:000}.png"), big);
        }
        return $"箭头像素：上游橙色条件 {strict} 个，放宽条件 {loose} 个（最亮 R={maxR}）";
    }

    private static string Observation(string label, NavigationObservation o)
    {
        var parts = new List<string> { $"{label}：页面={o.Page}" };
        if (o.DisplayedMapId is { } shown) parts.Add($"地图={shown}");
        parts.Add(o.Position is { } p ? $"坐标=({p.X:F1},{p.Y:F1}) 所在={p.MapId}" : "坐标=无");
        if (o.Registration is { } r) parts.Add($"匹配 内点 {r.Inliers}/{r.Matches} 误差 {r.MedianError:F2}px 比例 {r.Scale:F4} 覆盖 {r.Coverage:F2}");
        parts.Add(o.FacingDegrees is { } f ? $"朝向={f:F1}°" : "朝向=无");
        if (o.HasPendingPosition) parts.Add("候选待下一帧确认");
        if (o.TeleportIcon is { } icon) parts.Add($"传送图标=({icon.X},{icon.Y})");
        if (o.TeleportButton is { } button) parts.Add($"传送按钮=({button.X},{button.Y})");
        if (o.SelectedName is { } name) parts.Add($"选中「{name}」");
        if (!string.IsNullOrEmpty(o.Diagnostic)) parts.Add("诊断：" + o.Diagnostic);
        return string.Join(" ", parts);
    }

    /// <summary>Reads route files the way 路线导入 does (RouteStore.Read validates), shows the saved form. Never writes.</summary>
    public static int PrintRoutes(IEnumerable<string> files)
    {
        var maps = NavigationMapCatalog.Load(Directory, verifyFiles: true, availableOnly: true).Maps;
        var store = new RouteStore(Path.GetTempPath(), maps);
        var failures = 0;
        foreach (var file in files)
        {
            Console.WriteLine($"=== {Path.GetFileName(file)}");
            RouteDefinition route;
            try { route = store.Read(file); }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or ArgumentException)
            {
                failures++;
                Console.WriteLine($"  校验：失败（{ex.GetType().Name}：{ex.Message}）");
                continue;
            }
            var first = route.Validate(maps);
            Console.WriteLine($"  格式版本 {route.SchemaVersion}，名称「{route.Name}」，地图 {route.Map.Id}/{route.Map.Floor}/{route.Map.CoordinateVersion}（{first.Name}），" +
                $"默认拾取 {(route.AutoPickup is { } pickup ? (pickup ? "是" : "否") : "未设置")}");
            Console.WriteLine("  校验：通过");
            PrintPoints(route, maps, "  ");
            var saved = store.ForSaving(route);
            Console.WriteLine($"  导入后保存为：格式版本 {saved.SchemaVersion}" + (ReferenceEquals(saved, route) ? "（不变）" : ""));
            foreach (var point in saved.Points.Where(p => p.TeleportId is not null))
                Console.WriteLine($"    传送「{point.Name}」：x/y={(point.X is null ? "去掉" : $"({point.X},{point.Y})")}，落点=" +
                    (point.Landing is { } l ? $"({l.X},{l.Y}) 地图 {l.Map.Id}" : "无"));
            saved.Validate(maps);
            Console.WriteLine("  保存后的格式再次校验：通过");
        }
        return failures == 0 ? 0 : 1;
    }

    private static void PrintPoints(RouteDefinition route, IReadOnlyList<NavigationMap> maps, string indent)
    {
        var teleports = route.Points.Count(p => p.TeleportId is not null);
        Console.WriteLine($"{indent}点位 {route.Points.Count} 个：传送 {teleports}，步行 {route.Points.Count - teleports}；" +
            $"名称：{string.Join("、", route.Points.GroupBy(p => p.Name).Select(g => $"{g.Key}×{g.Count()}"))}");
        MapPosition? last = null;
        var total = 0d;
        var longest = 0d;
        for (var i = 0; i < route.Points.Count; i++)
        {
            var point = route.Points[i];
            var owner = maps.Single(m => m.Id == (point.Map ?? route.Map).Id);
            if (point.TeleportId is { } id)
            {
                var node = owner.Teleports.Single(t => t.Id == id);
                var arrival = maps.Single(m => m.Id == node.ArrivalMapId);
                last = point.Landing is { } landing ? arrival.Position(landing.X, landing.Y)
                    : node.LandingX is { } x && node.LandingY is { } y ? arrival.Position(x, y) : null;
                Console.WriteLine($"{indent} {i + 1,2}. 传送 {node.Name} → 落点 {(last is null ? "未知" : $"({last.X:F1},{last.Y:F1})")}" +
                    (point.Landing is null ? "（来自地图目录）" : "（来自路线文件）"));
                continue;
            }
            var target = owner.Position(point.X!.Value, point.Y!.Value);
            var step = last is not null && last.SameMap(target) ? last.DistanceTo(target) : double.NaN;
            if (double.IsFinite(step)) { total += step; longest = Math.Max(longest, step); }
            Console.WriteLine($"{indent} {i + 1,2}. {point.Name} ({target.X:F2},{target.Y:F2}) 朝向 {point.FacingDegrees?.ToString("0.#") ?? "无"}°" +
                (double.IsFinite(step) ? $"，距上一步 {step:F1}" : ""));
            last = target;
        }
        Console.WriteLine($"{indent}步行总距离 {total:F0}，最长一段 {longest:F1}（地图像素）");
    }
}
