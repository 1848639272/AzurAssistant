using AzurAssistant.Features.WorldMap;

var wild = new WorldMapPoi("A / B、A", WorldMapSearch.NormalWildLabel, 1, 2);
var capture = wild with { CategoryLabel = WorldMapSearch.CatchableLabel, X = 1.02 };
var other = wild with { CategoryLabel = "other" };
var distant = wild with { X = 1.1 };
var story = wild with { Story = true };
var groups = WorldMapSearch.Group(new[] { wild, capture, other, distant, story }.Where(WorldMapSearch.IsSearchable));
if (!groups.Select(g => g.Name).SequenceEqual(["A", "B", other.Name, "A", "B"]))
    throw new Exception("Species order, deduplication or category mismatch");
if (!groups.Select(g => g.Points.Single()).SequenceEqual([capture, capture, other, distant, distant]))
    throw new Exception("Unexpected same-spot merging or story filtering");
(double x, double y)[] offsets = [(0,-1),(1,-1),(1,0),(1,1),(0,1),(-1,1),(-1,0),(-1,-1),(0,0)];
if (!offsets.Select(p => WorldMapSearch.Direction(p.x, p.y)).SequenceEqual(
    ["北", "东北", "东", "东南", "南", "西南", "西", "西北", "当前位置"]))
    throw new Exception("Unexpected compass direction");
Console.WriteLine("MapSearch passed");

namespace AzurAssistant.Features.WorldMap
{
    public record WorldMapPoi(string Name, string CategoryLabel, double X, double Y, bool Story = false);
}
