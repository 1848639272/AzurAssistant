using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Routes;

public sealed record RouteResumeState(string Route, string Fingerprint, int PointIndex, string MapId,
    int Floor, string CoordinateVersion, double X, double Y, DateTimeOffset SavedAt)
{
    internal bool Matches(RouteDefinition route, IReadOnlyList<NavigationMap> maps)
    {
        if (Route != route.Name || Fingerprint != RouteRecoveryIdentity.Fingerprint(route)
            || (uint)PointIndex >= route.Points.Count || !ValidCoordinates) return false;
        var point = route.Points[PointIndex];
        var owner = point.Map ?? route.Map;
        var map = maps.SingleOrDefault(m => (m.Id, m.Floor, m.CoordinateVersion) == (MapId, Floor, CoordinateVersion));
        if (map is null || X >= map.Width || Y >= map.Height) return false;
        if ((owner.Id, owner.Floor, owner.CoordinateVersion) == (MapId, Floor, CoordinateVersion)) return true;
        // A teleport may already have arrived when its final confirmation fails.
        var source = maps.SingleOrDefault(m => m.Id == owner.Id && m.Floor == owner.Floor);
        return point.TeleportId is { } id && source?.Teleports.SingleOrDefault(t => t.Id == id)?.ArrivalMapId == MapId;
    }

    internal bool ValidCoordinates => !string.IsNullOrWhiteSpace(Route) && Fingerprint is { Length: 64 }
        && PointIndex >= 0 && !string.IsNullOrWhiteSpace(MapId) && !string.IsNullOrWhiteSpace(CoordinateVersion)
        && double.IsFinite(X) && double.IsFinite(Y) && X >= 0 && Y >= 0 && SavedAt != default;
}

internal static class RouteRecoveryIdentity
{
    internal static string Fingerprint(RouteDefinition route) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(route)));
}

internal sealed class RouteRunProgress
{
    internal int Index { get; set; } = -1;
    internal MapPosition? Position { get; set; }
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
    internal void ClearMatching(RouteDefinition route)
    {
        RouteRecoveryFile.Update<RouteResumeState>(path, () =>
        {
            var current = Read();
            return current?.Fingerprint == RouteRecoveryIdentity.Fingerprint(route) ? null : current;
        });
    }
}

/// <summary>Local learning is stored outside route JSON so shared routes keep the official schema.</summary>
internal sealed class RouteAutoFixStore(string path, RouteDefinition route)
{
    private readonly string _fingerprint = RouteRecoveryIdentity.Fingerprint(route);
    internal static RouteAutoFixStore ForCurrentUser(RouteDefinition route) => new(
        Path.Combine(AssistantPaths.Current.UserDirectory, "data", "route-autofix.json"), route);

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
            var records = RouteRecoveryFile.Read<Dictionary<string, Dictionary<int, int>>>(path) ?? [];
            if (!records.TryGetValue(_fingerprint, out var points)) records[_fingerprint] = points = [];
            points[index] = step;
            return records;
        });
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
