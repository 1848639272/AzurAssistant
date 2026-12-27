using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AzurAssistant.Features.WorldMap;

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}

CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
var root = Path.Combine(AppContext.BaseDirectory, "assets", "map");
var poi = Directory.CreateDirectory(Path.Combine(root, "poi")).FullName;
File.WriteAllText(Path.Combine(root, "layers.json"), """
{"groups":[{"name":"test","color":"#102030","labels":"A"}],
 "categories":[{"label":"A","icon":"sample","color":"#909090","landmark":true,"defaultVisible":false}]}
""");
const string json = """
{"points":[{"id":12,"map":{"lng":"4.5","lat":20},"categoryLabel":"A","xyz":[0,70,2],"raw":{"isstory":1}},
 {"id":"x","markerType":"spawner","map":{"lng":0,"lat":0}},null,
 {"id":"bad","map":{"lng":"NaN","lat":2}}, {"id":"b","map":{"lng":5,"lat":20},"categoryLabel":"B"}]}
""";
using var bytes = new MemoryStream();
using (var gzip = new GZipStream(bytes, CompressionMode.Compress, true)) gzip.Write(Encoding.UTF8.GetBytes(json));
foreach (var region in WorldMapRegion.All)
{
    Check(WorldMapRegion.ByKey(region.Key) == WorldMapRegion.ByMapId(region.MapId), "catalog");
    var (x, y) = region.ToCanvas(1, 2);
    Check(region.FromCanvas(x, y) == (1, 2), "round trip");
    var stem = "tc-" + region.MapId;
    if (region.Tiles) File.WriteAllText(Path.Combine(poi, stem + ".json"), json);
    else File.WriteAllText(Path.Combine(poi, stem + ".js"), $"window.TCMapData.receive(\"{stem}\",\"{Convert.ToBase64String(bytes.ToArray())}\");");
    var points = WorldMapPoiLoader.Load(region);
    Check(points.Count == 2 && points[0] is { Id: "12", Story: true, Height: 70, Landmark: true, DefaultVisible: false }, "fields");
    Check((points[0].X, points[0].Y) == (region.Tiles ? (4.5, 8172d) : (3076.5, 5100d)), "projection");
    Check(WorldMapGroups.Of(WorldMapPoiLoader.CategoryOf("A")).Name == "test", "layers");
    Check(WorldMapGroups.All.Contains(WorldMapGroups.Of(WorldMapPoiLoader.CategoryOf("B"))), "fallback");
    Check(WorldMapPoiMatch.Nearest(points, region, points[0].X, points[0].Y, ["A", "B"], 1, out _) == points[1], "story");
}
Check(WorldMapPoiLoader.Load(new("test", "missing", "test", true, 0, 8192)).Count == 0, "absent");
Check(WorldMapPoiLoader.FindAsset("poi", "..", "layers.json") == null, "asset traversal");
Console.WriteLine("MapCore passed");

namespace AzurAssistant.Game.Navigation
{
    public sealed record MapPosition(string MapId, int Floor, string CoordinateVersion, double X, double Y);
}
