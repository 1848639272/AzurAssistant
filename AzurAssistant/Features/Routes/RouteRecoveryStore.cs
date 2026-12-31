using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

internal static class RouteRecoveryIdentity
{
    internal static string Fingerprint(RouteDefinition route) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(route)));
}

internal sealed class RouteRunProgress
{
    internal int Index { get; private set; } = -1;
    internal MapPosition? Position { get; set; }
    internal double? EstimatedHeightMeters { get; set; }
    internal RouteEscapePreferences? Escapes { get; set; }
    internal bool UnconfirmedInput { get; set; }

    // Index always denotes the first unfinished step, including while settling or saving screenshots.
    internal void Advance(int index)
    {
        Index = index;
        UnconfirmedInput = false;
    }

    internal RouteResumeState? Checkpoint(RouteDefinition route, IReadOnlyList<NavigationMap> maps)
    {
        if (UnconfirmedInput || (uint)Index >= route.Points.Count || Position is not { } fix) return null;
        var height = EstimatedHeightMeters is { } h && double.IsFinite(h) ? h : (double?)null;
        var state = new RouteResumeState(route.Name, Index, fix.MapId, fix.Floor, fix.X, fix.Y, DateTimeOffset.Now,
            height, fix.CoordinateVersion, RouteResumeState.StableFingerprint(route));
        return state.Matches(route, maps) ? state : null;
    }
}

internal sealed class RouteResumeStore(string path)
{
    internal static RouteResumeStore ForCurrentUser() => new(Path.Combine(AssistantPaths.Current.UserDirectory, "data", "route-resume.json"));
    internal string FilePath => path;
    internal RouteResumeState? Read()
    {
        var state = RouteRecoveryFile.Read<RouteResumeState>(path);
        return state?.ValidCoordinates == true ? state : null;
    }
    internal bool Save(RouteResumeState state) => state.ValidCoordinates && RouteRecoveryFile.Update(path, () => state);
    internal bool ClearMatching(RouteDefinition route)
    {
        if (Read()?.SameRoute(route) != true) return true;
        return RouteRecoveryFile.Update<RouteResumeState>(path, () =>
        {
            var current = Read();
            return current?.SameRoute(route) == true ? null : current;
        });
    }
}

internal sealed class RouteAutoFixStore(string path, RouteDefinition route)
{
    private readonly string _fingerprint = RouteRecoveryIdentity.Fingerprint(route);
    internal static RouteAutoFixStore ForCurrentUser(RouteDefinition route) => new(
        Path.Combine(AssistantPaths.Current.UserDirectory, "data", "route-autofix.json"), route);

    internal Dictionary<int, int> ReadSteps()
    {
        var records = RouteRecoveryFile.Read<Dictionary<string, Dictionary<int, int>>>(path);
        return records?.GetValueOrDefault(_fingerprint) ?? [];
    }

    internal int PreferredStep(int index)
    {
        var records = RouteRecoveryFile.Read<Dictionary<string, Dictionary<int, int>>>(path);
        return records?.GetValueOrDefault(_fingerprint)?.GetValueOrDefault(index, -1) is >= 0 and <= 2 and var step ? step : -1;
    }

    internal bool Remember(int index, int step)
    {
        if ((uint)index >= route.Points.Count || step is < 0 or > 2 || route.Points[index].Action is not null
            || route.Points[index].TeleportId is not null) return false;
        return RouteRecoveryFile.Update(path, () =>
        {
            // The read must be inside the same cross-process lock as the replacement.
            var records = RouteRecoveryFile.Read<Dictionary<string, Dictionary<int, int>>>(path);
            if (records is null && File.Exists(path)) throw new IOException("脱困记录损坏或超出可读大小。");
            records ??= [];
            if (!records.TryGetValue(_fingerprint, out var points) || points is null) records[_fingerprint] = points = [];
            points[index] = step;
            return records;
        });
    }
}

// Avoid file I/O while the motion loop owns the keys. Never learn an approach to a resume position.
internal sealed class RouteEscapePreferences(RouteDefinition route, RouteAutoFixStore store, RouteRunProgress progress)
{
    private readonly Dictionary<int, int> _known = store.ReadSteps();
    private readonly Dictionary<int, int> _pending = [];

    private bool Owns(MapPosition target)
    {
        if ((uint)progress.Index >= route.Points.Count || progress.UnconfirmedInput) return false;
        var point = route.Points[progress.Index];
        var map = point.Map ?? route.Map;
        return point.Action is null && point.TeleportId is null && point.X == target.X && point.Y == target.Y &&
            (map.Id, map.Floor, map.CoordinateVersion) == (target.MapId, target.Floor, target.CoordinateVersion);
    }

    internal int Preferred(MapPosition target)
        => Owns(target) && _known.GetValueOrDefault(progress.Index, -1) is >= 0 and <= 2 and var step ? step : -1;

    internal void Record(MapPosition target, int step)
    {
        if (!Owns(target) || step is < 0 or > 2 || Preferred(target) == step) return;
        _known[progress.Index] = _pending[progress.Index] = step;
    }

    internal void Flush(Action<string> log)
    {
        foreach (var (index, step) in _pending)
        {
            var saved = store.Remember(index, step);
            log($"第 {index + 1} 步脱困方式 {step + 1} {(saved ? "已记录" : "未能写入，仅本次有效")}");
        }
        _pending.Clear();
    }
}

internal static class RouteRecoveryFile
{
    internal static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static bool Update<T>(string path, Func<T?> update) where T : class
    {
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            var value = update();
            if (value is null) { File.Delete(path); return true; }
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temporary, path, true);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return false; }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
