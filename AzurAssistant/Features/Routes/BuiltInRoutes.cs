using System.IO;
using System.Text.Json;

namespace AzurAssistant.Features.Routes;

public static class BuiltInRoutes
{
    public const string VillageFile = "【内置】夏露露村-采集测试-816f2d3b.json";
    public const string ValleyFile = "【内置】新芽山谷-特殊奇波扫图测试-c3509736.json";
    public const string CityFile = "【内置】弗利斯城邦-特殊奇波扫图测试-7412284e.json";
    private static readonly string[] Files = [VillageFile, ValleyFile, CityFile];
    private static readonly (string File, string Name)[] PreviousVillageRoutes =
    [
        ("夏露露村测试.json", "夏露露村测试"),
        ("【内置】夏露露村采集测试-816f2d3b.json", "【内置】夏露露村采集测试")
    ];

    public static bool IsBuiltIn(string path) =>
        Files.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    public static string ResolveLibraryFile(string directory, string file)
    {
        if (PreviousVillageRoutes.Any(old => old.File.Equals(file, StringComparison.OrdinalIgnoreCase))
            && !File.Exists(Path.Combine(directory, file)))
            return VillageFile;
        return file;
    }

    public static void Install(string assets, string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in Files)
        {
            var bytes = File.ReadAllBytes(Path.Combine(assets, file));
            var target = Path.Combine(directory, file);
            if (File.Exists(target) && new FileInfo(target).Length == bytes.Length
                && bytes.AsSpan().SequenceEqual(File.ReadAllBytes(target))) continue;
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, target, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        // A user may have changed a legacy route's display name while retaining its original file.
        foreach (var old in PreviousVillageRoutes)
        {
            var path = Path.Combine(directory, old.File);
            if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) continue;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(path));
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String && name.GetString() == old.Name)
                    File.Delete(path);
            }
            catch (JsonException) { } // Preserve unrecognized files.
        }
    }
}