using System.IO;
using System.Security.Cryptography;

namespace AzurAssistant.Features.Routes;

public static class BuiltInRoutes
{
    public const string VillageFile = "【内置】夏露露村-采集测试-816f2d3b.json";
    public const string ValleyFile = "【内置】新芽山谷-特殊奇波扫图测试-c3509736.json";
    public const string CityFile = "【内置】弗利斯城邦-特殊奇波扫图测试-7412284e.json";
    public const string CityEggFile = "【内置】弗利斯城邦-采蛋测试-3f28f8e9.json";
    // Only known shipped bytes may be replaced. The file name or display name alone is not proof of ownership.
    private static readonly Dictionary<string, string[]> PreviousFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        [VillageFile] =
        [
            "78620C421EEDD57E4D67C4502798B123E1F4202074E8B992905D30EE4D09B5EB",
            "48A67C85BC478A43F46D2FEC49E1F5855BAA3A9E0D64EA19D2CDA4758C902138",
            "D5AB7235B622747240E0C874804056F27287FCF6C932C5D4E6878ADAAE7133D4"
        ],
        [ValleyFile] =
        [
            "B0DB10B611E82CF5DC497C00E14D69678C7EC827D9A3115AA6F3B1AB5ECA8885",
            "7F115763FA8237A6D7822F1F4AFCF0AA488C500D9AC4FC28502E69AE092ABDD5",
            "BF10CE297A1E8FC5AB3F4D888D83D4DDB23C5F50B26EE8CDF0EAF1829070B19C"
        ],
        [CityFile] = ["34EB2DDAB1DD744374953173E19C5102438068C917B4E5BFD4332F9FFAC78390"],
        [CityEggFile] = ["B88D41AB84587D8E1AB4C0F5FF91C076F51DD087414797EFB3D49433C04D2052"]
    };
    private static readonly Dictionary<string, string[]> PreviousVillageRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["夏露露村测试.json"] =
        [
            "6D06C9551D2CB05B693E838C190A03400AA5E434EF1C6488D2DE2B0CCF67AA6E",
            "AC650C531B609B16944440BB0444A2A8D470C6FD72BE10E58882A70CE0DE1A82",
            "AF94773808B90B87E44D8DA6AD2EBE2B6A0015466E299CA81C2355766F0F5D48",
            "CA9496034BC1D1C946DB2620C68C1C45A58079908C0BEFAE1F29135E2A678946"
        ],
        ["【内置】夏露露村采集测试-816f2d3b.json"] = ["51134B9E7A75E69B9C5FF4A8AC7FB113F5A3DF13CC60C8FD8041F92F1DAE189B"]
    };

    public static bool IsBuiltIn(string path)
    {
        var file = Path.GetFileName(path);
        if (!PreviousFiles.TryGetValue(file, out var previous) || !File.Exists(path)) return false;
        var asset = Path.Combine(AppContext.BaseDirectory, "assets", "routes", file);
        return Matches(path, previous) || (File.Exists(asset) && Matches(path, Digest(asset)));
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool Matches(string path, params string[] hashes) => new FileInfo(path).Length <= 2 * 1024 * 1024
        && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) && hashes.Contains(Digest(path), StringComparer.Ordinal);

    public static string ResolveLibraryFile(string directory, string file)
    {
        if (PreviousVillageRoutes.ContainsKey(file)
            && !File.Exists(Path.Combine(directory, file)))
            return VillageFile;
        return file;
    }

    public static void Install(string assets, string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var (file, previous) in PreviousFiles)
        {
            var asset = Path.Combine(assets, file);
            var target = Path.Combine(directory, file);
            var replace = File.Exists(target);
            if (replace && (!Matches(target, previous) || Matches(target, Digest(asset)))) continue;
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(asset, temp);
                if (!replace || Matches(target, previous)) File.Move(temp, target, overwrite: replace);
            }
            finally { File.Delete(temp); }
        }
        foreach (var (file, hash) in PreviousVillageRoutes)
        {
            var path = Path.Combine(directory, file);
            if (File.Exists(path) && Matches(path, hash)) File.Delete(path);
        }
    }
}