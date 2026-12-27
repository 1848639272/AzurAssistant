using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AzurAssistant.Features.WorldMap;

/// <summary>APbetterMap 的 .apbroute.json 路线里的一条折线（同一文件的 strokes 共用区域与名称）。</summary>
public sealed record WorldMapRouteStroke(string Id, string Color, string? Label, IReadOnlyList<(double X, double Y)> Points);

/// <summary>APbetterMap 路线（跟跑路线）或助手路线库里的路线：区域、名称、多条折线，坐标与 8192 画布一致。</summary>
public sealed record WorldMapRoute(string FileName, string RegionKey, string Name, string? Description,
    IReadOnlyList<WorldMapRouteStroke> Strokes, bool Assistant = false)
{
    public int PointCount => Strokes.Sum(s => s.Points.Count);
    public string Id => FileName;
}

/// <summary>读取、导入 APbetterMap 的路线文件，并解析助手路线的折线。</summary>
public static partial class WorldMapRouteLoader
{
    private const string Extension = ".apbroute.json";
    private const string DefaultColor = "#F2C46D";
    private const string AssistantColor = "#FF5FA2";
    private const string AssistantKeyPrefix = "assistant:";
    private const double CanvasSize = WorldMapRegion.CanvasSize;

    private static string UserRoutesDirectory =>
        Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "data", "map", "routes");

    /// <summary>助手路线库目录（RouteStore 使用同一目录；自动路线只给「路线运行」用，不在地图上显示）。</summary>
    private static string AssistantRoutesDirectory =>
        Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.LibraryDirectory, "routes");

    /// <summary>内置路线目录（assets/map/routes）与用户导入目录。</summary>
    private static IEnumerable<string> Directories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var baseDir in CandidateAssetRoots())
        {
            var dir = Path.Combine(baseDir, "routes");
            if (Directory.Exists(dir) && seen.Add(Path.GetFullPath(dir))) yield return dir;
        }
        var user = UserRoutesDirectory;
        if (Directory.Exists(user) && seen.Add(Path.GetFullPath(user))) yield return user;
    }

    private static IEnumerable<string> CandidateAssetRoots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "assets", "map");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AzurAssistant.csproj")))
                yield return Path.Combine(dir.FullName, "assets", "map");
            else if (File.Exists(Path.Combine(dir.FullName, "AzurAssistant", "AzurAssistant.csproj")))
                yield return Path.Combine(dir.FullName, "AzurAssistant", "assets", "map");
        }
    }

    /// <summary>地图页/悬浮小地图的路线列表：只加载 APbetterMap 原路线，不包含助手路线库里的自动路线。</summary>
    public static IReadOnlyList<WorldMapRoute> LoadAll()
    {
        var byName = new Dictionary<string, WorldMapRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directories())
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*" + Extension, SearchOption.TopDirectoryOnly))
            {
                if (Parse(file, out var route, out _) && route is not null)
                    byName[Path.GetFileName(file)] = route;
            }
        }
        return byName.Values
            .OrderBy(r => r.RegionKey, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>把助手路线库（RouteStore 的 *.json，含「转自动」生成的自动路线）转成折线；不用于地图显示。</summary>
    public static IReadOnlyList<WorldMapRoute> LoadAssistantRoutes(string? directory = null)
    {
        directory ??= AssistantRoutesDirectory;
        var result = new List<WorldMapRoute>();
        if (!Directory.Exists(directory)) return result;
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return result; }
        foreach (var file in files)
            if (TryParseAssistantRoute(file, out var route) && route is not null) result.Add(route);
        return result;
    }

    public static bool TryParseAssistantRoute(string path, out WorldMapRoute? route)
    {
        route = null;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("map", out var mapEl) || !TryString(mapEl, "id", out var mapId)) return false;
            if (WorldMapRegion.ByMapId(mapId) is not { } region) return false;
            var name = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()!.Trim() : "";
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
            if (!root.TryGetProperty("points", out var pointsEl) || pointsEl.ValueKind != JsonValueKind.Array) return false;

            var strokes = new List<WorldMapRouteStroke>();
            var current = new List<(double X, double Y)>();
            void Flush()
            {
                if (current.Count >= 2)
                    strokes.Add(new WorldMapRouteStroke("assistant-" + (strokes.Count + 1).ToString(CultureInfo.InvariantCulture),
                        AssistantColor, (strokes.Count + 1).ToString(CultureInfo.InvariantCulture), current.ToArray()));
                current = [];
            }
            void Add(double localX, double localY)
            {
                var (cx, cy) = region.ToCanvas(localX, localY);
                if (!double.IsFinite(cx) || !double.IsFinite(cy)) return;
                cx = Math.Clamp(cx, 0, CanvasSize);
                cy = Math.Clamp(cy, 0, CanvasSize);
                if (current.Count > 0 && Math.Abs(current[^1].X - cx) < 0.5 && Math.Abs(current[^1].Y - cy) < 0.5) return;
                current.Add((cx, cy));
            }

            foreach (var point in pointsEl.EnumerateArray())
            {
                if (point.ValueKind != JsonValueKind.Object) continue;
                // 传送步骤：断开折线，但不要把落点坐标并进折线——落点与短线起点常有几十到几百像素的偏差，
                // 并入后会多画一段「落点→起点」的连线，导致自动路线看起来和原路线不一样。传送落点只用于执行与轨迹。
                if (point.TryGetProperty("teleportId", out var tp) && tp.ValueKind == JsonValueKind.String && tp.GetString() is { Length: > 0 })
                {
                    Flush();
                    continue;
                }
                // 动作步骤没有坐标，不打断同图折线。
                if (point.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object) continue;
                if (!TryNumber(point, "x", out var x) || !TryNumber(point, "y", out var y)) { Flush(); continue; }
                var pointMapId = point.TryGetProperty("map", out var pm) && TryString(pm, "id", out var pmId) ? pmId : region.MapId;
                if (pointMapId != region.MapId) { Flush(); continue; }
                Add(x, y);
            }
            Flush();
            if (strokes.Count == 0) return false; // 纯传送/动作路线没有可画的折线
            var description = root.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString()!.Trim() : null;
            route = new WorldMapRoute(AssistantKeyPrefix + Path.GetFileName(path), region.Key, name,
                string.IsNullOrEmpty(description) ? null : description, strokes, Assistant: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryString(JsonElement obj, string name, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString() ?? "";
        return value.Length > 0;
    }

    public static bool Parse(string path, out WorldMapRoute? route, out string? error)
    {
        route = null;
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "文件不存在。"; return false; }
            if (new FileInfo(path).Length > 2 * 1024 * 1024) { error = "路线文件超过 2MB。"; return false; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "不是有效的路线 JSON。"; return false; }
            var kind = root.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
            if (kind is not null && !string.Equals(kind, "route", StringComparison.OrdinalIgnoreCase))
            {
                error = "不是 APbetterMap 路线文件。";
                return false;
            }
            var regionKey = root.TryGetProperty("region", out var regionEl) && regionEl.ValueKind == JsonValueKind.String ? regionEl.GetString() : null;
            if (WorldMapRegion.ByKey(regionKey ?? "") is null) { error = "路线所属区域不受支持。"; return false; }
            var name = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()!.Trim() : "";
            if (name.Length == 0) name = Path.GetFileName(path).Replace(Extension, "");
            var description = root.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString()!.Trim() : null;
            if (string.IsNullOrEmpty(description)) description = null;

            var strokes = new List<WorldMapRouteStroke>();
            if (!root.TryGetProperty("strokes", out var strokesEl) || strokesEl.ValueKind != JsonValueKind.Array)
            {
                error = "路线文件缺少 strokes 数组。";
                return false;
            }
            var index = 0;
            foreach (var strokeEl in strokesEl.EnumerateArray())
            {
                index++;
                if (strokeEl.ValueKind != JsonValueKind.Object) continue;
                if (!strokeEl.TryGetProperty("points", out var pointsEl) || pointsEl.ValueKind != JsonValueKind.Array) continue;
                var points = new List<(double X, double Y)>();
                foreach (var pt in pointsEl.EnumerateArray())
                {
                    if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() < 2) continue;
                    if (!TryDouble(pt[0], out var x) || !TryDouble(pt[1], out var y)) continue;
                    if (!double.IsFinite(x) || !double.IsFinite(y)) continue;
                    points.Add((Math.Clamp(x, 0, CanvasSize), Math.Clamp(y, 0, CanvasSize)));
                }
                if (points.Count < 2) continue;
                var id = strokeEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : "stroke-" + index;
                var color = strokeEl.TryGetProperty("color", out var colorEl) && colorEl.ValueKind == JsonValueKind.String && IsHex(colorEl.GetString())
                    ? colorEl.GetString()! : DefaultColor;
                var label = strokeEl.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String ? labelEl.GetString() : null;
                if (string.IsNullOrEmpty(label)) label = index.ToString(CultureInfo.InvariantCulture);
                strokes.Add(new WorldMapRouteStroke(id, color, label, points));
            }
            if (strokes.Count == 0) { error = "路线里没有可用的折线（每条至少 2 个点）。"; return false; }
            route = new WorldMapRoute(Path.GetFileName(path), regionKey!, name, description, strokes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>把用户选择的 .apbroute.json 复制到用户路线目录；成功后返回载入的路线。</summary>
    public static bool Import(string sourcePath, out WorldMapRoute? route, out string? error)
    {
        route = null;
        if (!Parse(sourcePath, out var parsed, out error) || parsed is null) return false;
        try
        {
            var dir = UserRoutesDirectory;
            Directory.CreateDirectory(dir);
            var fileName = Path.GetFileName(sourcePath);
            if (!fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) fileName += Extension;
            var target = Path.Combine(dir, fileName);
            if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourcePath, target, overwrite: true);
            route = parsed with { FileName = fileName };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "复制路线文件失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>导出画布折线，不包含助手动作、传送信息或本地文件名。</summary>
    public static bool Export(string path, WorldMapRoute route, out string? error)
    {
        error = null;
        if (WorldMapRegion.ByKey(route.RegionKey) is null || route.Strokes.Count == 0 ||
            route.Strokes.Any(s => s.Points.Count < 2 || s.Points.Any(p =>
                !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < 0 || p.Y < 0 || p.X > CanvasSize || p.Y > CanvasSize)))
        {
            error = "路线区域或折线坐标无效。";
            return false;
        }
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = "route", region = route.RegionKey, name = route.Name, description = route.Description,
                strokes = route.Strokes.Select(s => new
                {
                    id = s.Id, color = s.Color, label = s.Label,
                    points = s.Points.Select(p => new[] { p.X, p.Y })
                })
            });
            if (bytes.Length > 2 * 1024 * 1024) { error = "路线文件超过 2MB。"; return false; }
            File.WriteAllBytes(path, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryDouble(JsonElement element, out double value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number) return element.TryGetDouble(out value);
        if (element.ValueKind == JsonValueKind.String) return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        return false;
    }

    private static bool TryNumber(JsonElement obj, string name, out double value)
    {
        value = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && TryDouble(el, out value);
    }

    private static bool IsHex(string? text) => text is { Length: 7 } && text[0] == '#'
        && text.Skip(1).All(Uri.IsHexDigit);

}
