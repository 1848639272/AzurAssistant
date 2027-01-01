using System.IO;
using System.Security.Cryptography;
using AzurAssistant.Game.Navigation.Terrain;

namespace AzurAssistant.Features.Routes;

internal sealed record TerrainSurface(FlightRegion Region, FlightHeightField Field, FlightSolidObstacles Obstacles)
{
    internal (double Minimum, double Maximum)? Envelope(double x0, double y0, double x1, double y1)
    {
        if (Field.HeightBounds(x0,y0,x1,y1) is not { } h) return null;
        return (h.Minimum, Math.Max(h.Maximum, Obstacles.MaxTop(x0,y0,x1,y1,double.NegativeInfinity) ?? h.Maximum));
    }
}

internal static class TerrainPacks
{
    private static readonly (string Name, long Size, string Hash)[] Files =
    [
        ("terrain/100000.json", 48314, "D47BA691F187EB4A83F334845A59B1EEBEEF5F6ED72DA17C022AAAF9711CAFCA"),
        ("terrain/100000.f32.gz", 689121, "CC0D01B91CA3A929AB3487B72AF82951969DADAAE778441C48CB436AEE42EBA4"),
        ("obstacles/100000.json.gz", 7428825, "7D7D7B96D6FFE9F4FD5DC7DEB8048300AF3CDE4330DE996789EABDE2899F2285"),
        ("terrain/101000.json", 225565, "D740FC9D6C4F64D08CADE083914B9D1BBDF544BD9BC894E3F0D082732C81D18D"),
        ("terrain/101000.f32.gz", 2975491, "DBC6483D7DBD18BB37EF3AA665AC2410C4279E4D3A7AEDF59449020923AD2D14"),
        ("obstacles/101000.json.gz", 4755687, "5848A9674529BFCC431178FCF617B81C6A69422BDF0DB8F1273A19C68C4708D5"),
    ];
    internal static string Root => Path.Combine(AppContext.BaseDirectory, "assets", "map");

    internal static bool Installed(string id) =>
        id is "100000" or "101000" &&
        Files.Where(f => f.Name.Contains(id, StringComparison.Ordinal))
             .All(f => File.Exists(Path.Combine(Root, f.Name)));

    internal static TerrainSurface Open(string id) => Read(Root, id);

    private static TerrainSurface Read(string dir, string id)
    {
        if (id is not ("100000" or "101000")) throw new InvalidDataException("当前区域暂不支持地形导航。");
        foreach (var f in Files.Where(f => f.Name.Contains(id, StringComparison.Ordinal)))
        {
            var path = Path.Combine(dir, f.Name);
            if (!File.Exists(path)) throw new InvalidDataException("缺少内置地形数据，请重新安装助手。");
            using var file = File.OpenRead(path);
            if (file.Length != f.Size || Convert.ToHexString(SHA256.HashData(file)) != f.Hash)
                throw new InvalidDataException("内置地形数据校验失败，请重新安装助手。文件：" + f.Name);
        }
        var region = FlightRegion.ByMapId(id)!;
        return new(region, FlightHeightField.LoadFromDirectory(region, Path.Combine(dir,"terrain"))
            ?? throw new InvalidDataException("地形高度数据不可用。"),
            FlightSolidObstacles.LoadFile(Path.Combine(dir,"obstacles",id+".json.gz"),id));
    }
}
