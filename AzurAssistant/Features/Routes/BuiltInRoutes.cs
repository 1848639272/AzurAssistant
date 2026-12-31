using System.IO;
using System.Security.Cryptography;

namespace AzurAssistant.Features.Routes;

public static class BuiltInRoutes
{
    public const string VillageFile = "【内置】夏露露村-采集测试-816f2d3b.json";
    public const string ValleyFile = "【内置】新芽山谷-特殊奇波扫图测试-c3509736.json";
    public const string CityFile = "【内置】弗利斯城邦-特殊奇波扫图测试-7412284e.json";
    // 沿用首次安装时的路线文件名，队列和任务组按此路径引用。显示名称取自路线内容。
    public const string TreasureFile = "【内置】新芽山谷-每日随机宝箱（31个点位）-7a08b1e8.json";
    public const string CityTreasureFile = "【内置】弗利斯城邦-每日随机宝箱-5ce55d87.json";
    public const string CityEggFile = "【内置】弗利斯城邦-采蛋测试-3f28f8e9.json";
    // Only known shipped bytes may be replaced. The file name or display name alone is not proof of ownership.
    private static readonly Dictionary<string, string[]> PreviousFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        [VillageFile] =
        [
            "78620C421EEDD57E4D67C4502798B123E1F4202074E8B992905D30EE4D09B5EB",
            "48A67C85BC478A43F46D2FEC49E1F5855BAA3A9E0D64EA19D2CDA4758C902138",
            "D5AB7235B622747240E0C874804056F27287FCF6C932C5D4E6878ADAAE7133D4",
            "84FBBBD77B143B79A8BAAA80315B29F9E5E21BCAE7B62ED64B31EDCFA0985F10",
            "656FB347DF84AD2C8B39A23A28FCDBAB5A3191A60703AE87AEB8990770E421C7",
            "1638B86084468E3D9D3542B8F177E2831E49BE8F00F96BB8DF5853F15B6B64FF"
        ],
        [ValleyFile] =
        [
            "B0DB10B611E82CF5DC497C00E14D69678C7EC827D9A3115AA6F3B1AB5ECA8885",
            "7F115763FA8237A6D7822F1F4AFCF0AA488C500D9AC4FC28502E69AE092ABDD5",
            "BF10CE297A1E8FC5AB3F4D888D83D4DDB23C5F50B26EE8CDF0EAF1829070B19C",
            "51DE553E22EEBAEC9CF701A9231CB3B890E9CAA67AA9C1A32564BF4D3ED6D9CD"
        ],
        [CityFile] =
        [
            "34EB2DDAB1DD744374953173E19C5102438068C917B4E5BFD4332F9FFAC78390",
            "B11C234C17CE9A91416C162A992CB60B43AE0594C163D4FA55AB0CAFA2A1C13A"
        ],
        [TreasureFile] =
        [
            "108AC29C99FC865AF89C7E05006EDD5869C2E729519761EB0BC02D53ABC44140",
            "95D06158E106E8D217573DDA01FD2E6F85D7D5D368D09FBCC9E4A7E0F9A584D8",
            "B65C049696FF8CCE3FB4F82421F995B5705A1D59E7296E68C36601B31448CCDF",
            "53AB871A5E62AFB025FA203F2292DF951A2BFF84C4DF2E348BE0CA0458B6AB15",
            "682F28875DFE6A9CA44D56F7D5468B53A80ED7876C2907B1571BB3C467093B80",
            "DA2E52972C612152647DCF7A622AC716F4A206FC5E83BB9A8E3FC47787E28F95",
            "FE7FF4BAFB5B5FA4CBC88E3AEA9981182551652E1695FC04E7F9031C8D2569FB"
        ],
        [CityTreasureFile] = ["4A994E20FC0EE7C69BDF2973C0D0F987E8160E3E384C3139157170AFB944B55E", "A3532394B062450738EB1A2531E2E8F0EBC404C09DE59D3A692C33CE4603B85D", "2F7C8E375C2EC3D01FE1214789EC4B33973AE4B251030041AD1B904CA1C827C4"],
        [CityEggFile] =
        [
            "B88D41AB84587D8E1AB4C0F5FF91C076F51DD087414797EFB3D49433C04D2052",
            "435E47273CFDE85E6322BB87E53FD733EFF850CC7CA56B26FFA0BCE450CE5CC5",
            "C34F91A63001FB1643911BBAA056A5B66FAC3E74A9B51B10104A1348521E4E54",
            "88592B47A61E283E807F42F5FA404347FB2998E84B552D591FB769E0BE6A254A"
        ]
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
