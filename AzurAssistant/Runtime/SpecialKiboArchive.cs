using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AzurAssistant.Features.Routes;
using AzurAssistant.Features.WorldMap;

namespace AzurAssistant.Runtime;

internal static class SpecialKiboArchive
{
    private static readonly Regex FileName = new(
        @"^(特殊奇波|神秘的蛋)([零一二三四五六七八九十百千万亿]*)([0-9]{2}-[0-9]{2}-[0-9]{2})(-地图)?\.png$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal sealed record Picture(string Path, string? Label);

    /// <summary>一张扫描记录卡片（MapId/PoiId 来自 marker-index 匹配到的刷新点，用于「加入地图追踪」）。</summary>
    internal sealed class Card : INotifyPropertyChanged
    {
        private bool _tracked, _arrived;
        private WorldMapStateStore.KiboResult? _result;

        public Card(string name, string timestamp, IReadOnlyList<Picture> pictures,
            string? mapId, string? poiId, string day, string stem, bool tracked = false, bool arrived = false)
        {
            Name = name;
            Timestamp = timestamp;
            Pictures = pictures;
            MapId = mapId;
            PoiId = poiId;
            Day = day;
            Stem = stem;
            _tracked = tracked;
            _arrived = arrived;
        }

        public string Name { get; }
        public string Timestamp { get; }
        public string ResultText => _result is null ? Timestamp
            : $"{Timestamp} · 已捕获 {_result.Count} 次，最近 {_result.LastAt.ToLocalTime():MM-dd HH:mm:ss}";
        internal void SetResult(WorldMapStateStore.KiboResult? result)
        {
            if (_result == result) return;
            _result = result;
            OnChanged(nameof(ResultText));
        }
        internal WorldMapStateStore.KiboResult? Result => _result;
        public Picture? Settlement => Pictures.FirstOrDefault(p => p.Label == "捕获结算");
        public IEnumerable<Picture> OtherPictures => Pictures.Skip(Settlement is null ? 0 : 1);
        public IReadOnlyList<Picture> Pictures { get; }
        public string? MapId { get; }
        public string? PoiId { get; }
        /// <summary>截图所在日期目录（yyyy-MM-dd）与存储名（如「神秘的蛋一」），「完成追踪」删除索引/截图时用。</summary>
        public string Day { get; }
        public string Stem { get; }
        public bool Trackable => !string.IsNullOrWhiteSpace(PoiId);
        public bool IsTracked => _tracked;
        /// <summary>角色已到达该固定刷新点；显示“已完成 · 重新追踪”。</summary>
        public bool IsArrived => _arrived;
        public string TrackActionText => !Trackable ? "未匹配刷新点" : _arrived ? "已完成 · 重新追踪" : _tracked ? "已在追踪队列 · 点击移出" : "加入地图追踪";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetTracked(bool tracked)
        {
            if (_tracked == tracked) return;
            _tracked = tracked;
            OnChanged(nameof(IsTracked));
            OnChanged(nameof(TrackActionText));
        }

        public void SetArrived(bool arrived)
        {
            if (_arrived == arrived) return;
            _arrived = arrived;
            OnChanged(nameof(IsArrived));
            OnChanged(nameof(TrackActionText));
        }

        private void OnChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed record Shot(string Path, string Name, TimeOnly Time, bool IsMap, bool Numbered, string Kind);

    internal static string SettlementPath(string logDirectory, string mapId, string? markerId, DateTimeOffset at)
    {
        if (!Regex.IsMatch(mapId, @"\A[0-9]+\z") || (markerId is not null && !Regex.IsMatch(markerId, @"\Amarker-kibo-[a-zA-Z0-9-]+\z")))
            throw new ArgumentException("结算图标识无效");
        var local = at.ToLocalTime();
        return Path.Combine(logDirectory, "特殊标记", local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            $"结算_{mapId}_{markerId ?? "single"}_{local.ToString("HHmmssfffffff", CultureInfo.InvariantCulture)}.png");
    }

    internal static IReadOnlyList<Card> History(string logDirectory, WorldMapStateStore store)
    {
        var root = Path.Combine(logDirectory,"特殊标记");
        var records = new Dictionary<(string Map,string Id,DateTimeOffset At),string?>();
        foreach (var (key,at) in store.CatchHistory)
        {
            var parts = key.Split(':',2);
            if (parts.Length == 2 && WorldMapRegion.ByKey(parts[0]) is { } region)
                records[(region.MapId,parts[1].Length==0 ? "single" : parts[1],at)] = null;
        }
        if (Directory.Exists(root))
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            if (ReadDate(Path.GetFileName(folder)) is not { } date) continue;
            foreach (var file in Directory.EnumerateFiles(folder,"结算_*.png"))
            {
                var parts=Path.GetFileNameWithoutExtension(file).Split('_');
                if (parts.Length!=4 || WorldMapRegion.ByMapId(parts[1]) is null
                    || (parts[2]!="single" && !WorldMapMarkerPoi.IsKiboMark(parts[2]))
                    || !TimeOnly.TryParseExact(parts[3],"HHmmssfffffff",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)) continue;
                var at=new DateTimeOffset(date.ToDateTime(time, DateTimeKind.Local));
                records[(parts[1],parts[2],at)]=file;
            }
        }
        return records.OrderByDescending(r=>r.Key.At).Select(r=>new Card(
            $"{WorldMapRegion.ByMapId(r.Key.Map)?.Name} · 特殊奇波",
            $"{r.Key.At.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss} 北京时间"+(r.Value is null ? " · 无结算图" : ""),
            r.Value is null ? [] : [new Picture(r.Value,"捕获结算")],r.Key.Map,null,
            WorldMapStateStore.CaptureDay(r.Key.At).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            $"{r.Key.Map}-{r.Key.Id}-{r.Key.At.UtcTicks}")).ToArray();
    }

    internal static IReadOnlyList<Card> Today(string logDirectory, DateOnly day)
    {
        var start = new DateTimeOffset(day.ToDateTime(new TimeOnly(4,0)),TimeSpan.FromHours(8));
        var cards = new List<Card>();
        for (var d=DateOnly.FromDateTime(start.LocalDateTime); d<=DateOnly.FromDateTime(start.AddDays(1).LocalDateTime); d=d.AddDays(1))
            cards.AddRange(Read(logDirectory,d,day));
        static (string? Map, string? Id) Key(Card card) => (WorldMapRegion.ByMapId(card.MapId)?.Key ?? card.MapId,card.PoiId);
        var settled = cards.Where(c=>c.Settlement!=null && c.PoiId!=null).Select(Key).ToHashSet();
        var shown = new HashSet<(string? Map,string? Id)>();
        return cards.OrderByDescending(c=>c.Timestamp,StringComparer.Ordinal).Where(c=>c.PoiId is null ||
            (c.Settlement!=null ? shown.Add(Key(c)) : !settled.Contains(Key(c)))).ToArray();
    }

    public static IReadOnlyList<Card> Read(string logDirectory, DateOnly? localDay = null, DateOnly? gameDay = null)
    {
        var root = Path.Combine(logDirectory, "特殊标记");
        if (!Directory.Exists(root)) return [];
        var entries = CaptureRouteMarkers.LoadIndex(root)
            .GroupBy(entry => entry.Day + "|" + entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var days = Directory.EnumerateDirectories(root)
            .Select(folder => (Folder: folder, Date: ReadDate(Path.GetFileName(folder))))
            .Where(day => day.Date.HasValue && (localDay is null || day.Date == localDay))
            .OrderByDescending(day => day.Date);
        var results = new List<Card>();
        foreach (var day in days)
        {
            bool Included(TimeOnly time) => gameDay is null || WorldMapStateStore.CaptureDay(
                new DateTimeOffset(day.Date!.Value.ToDateTime(time, DateTimeKind.Local))) == gameDay;
            var cards = ReadDay(day.Folder, day.Date!.Value, entries).Where(card => gameDay is null ||
                TimeOnly.TryParseExact(card.Timestamp[^8..], "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock) && Included(clock)).ToList();
            var shots = Directory.EnumerateFiles(day.Folder, "结算_*.png")
                .Select(path => (Path: path, Parts: Path.GetFileNameWithoutExtension(path).Split('_')))
                .Where(s => s.Parts.Length == 4 && TimeOnly.TryParseExact(s.Parts[3], "HHmmssfffffff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var shotTime) && Included(shotTime))
                .OrderByDescending(s => s.Parts[3], StringComparer.Ordinal)
                .DistinctBy(s => s.Parts[2] == "single" ? s.Path : s.Parts[1] + "_" + s.Parts[2]);
            foreach (var shot in shots)
            {
                var map = shot.Parts[1];
                var id = shot.Parts[2] == "single" ? null : shot.Parts[2];
                // 仅替换同日同图同标记的扫描卡。独立结算没有目标身份，不按位置猜测。
                bool Matches(Card card) => id is not null && card.PoiId == id
                    && (card.MapId == map || card.MapId == WorldMapRegion.ByMapId(map)?.Key);
                var original = cards.Find(Matches);
                if (original is not null) cards.RemoveAll(Matches);
                var date = Path.GetFileName(day.Folder);
                var time = TimeOnly.ParseExact(shot.Parts[3], "HHmmssfffffff", CultureInfo.InvariantCulture);
                results.Add(new Card(original?.Name ?? "特殊奇波 · 捕获结算", $"{date}  {time:HH:mm:ss}",
                    [new Picture(shot.Path, "捕获结算")], map, id, date,
                    original?.Stem ?? Path.GetFileNameWithoutExtension(shot.Path)));
            }
            results.AddRange(cards);
        }
        return results;
    }

    private static DateOnly? ReadDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static IEnumerable<Card> ReadDay(string folder, DateOnly date,
        IReadOnlyDictionary<string, AzurAssistant.Features.Routes.CaptureRouteMarkers.MarkerIndexEntry> entries)
    {
        // Only numbered screenshots identify the two views of a single marker.
        // 同时收录「特殊奇波」与「神秘的蛋」（蛋的截图同样是现场 + 地区地图两张）。
        var groups = Directory.EnumerateFiles(folder, "*.png")
            .Select(Parse).OfType<Shot>()
            .GroupBy(shot => shot.Numbered ? shot.Name : shot.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.Select(items => items.OrderBy(shot => shot.IsMap).ThenBy(shot => shot.Time).ToArray())
                     .OrderByDescending(items => items[0].Time))
        {
            if (group.Length == 2 && !group[1].IsMap && group[1].Time - group[0].Time > TimeSpan.FromHours(12))
                Array.Reverse(group); // The map can be captured just after midnight.
            var pictures = group.Select((shot, index) => new Picture(shot.Path,
                shot.IsMap || index == 1 ? "地图" : group.Length > 1 ? "现场" : null)).ToArray();
            var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            entries.TryGetValue(day + "|" + group[0].Name, out var entry);
            // 超过 100 米时玩家位置不能代表目标位置，隐藏超出范围的世界标记。
            if (entry is not null && CaptureRouteMarkers.IsOutOfRange(entry)) continue;
            var name = entry is not null ? FormatDisplay(entry) : group[0].Kind + "（未匹配）";
            yield return new Card(name, day
                + "  " + group[0].Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), pictures,
                entry?.MapId, entry?.PoiId, day, group[0].Name);
        }
    }

    /// <summary>一条扫描记录「完成追踪」：移出地图追踪队列、删掉它创建的地图标记（未匹配时的已标记蛋/自定义标记）、
    /// 删除两张截图和 marker-index 索引；返回是否确实删了东西，message 给出删除明细或失败原因。</summary>
    internal static bool Complete(string logDirectory, Card card, WorldMapStateStore store, out string message)
    {
        if (card.Settlement is not null)
        {
            message = "已捕获，保留结算原图和扫描记录";
            return true;
        }
        var tracked = 0;
        var marks = 0;
        var region = string.IsNullOrWhiteSpace(card.MapId) ? null
            : WorldMapRegion.ByMapId(card.MapId) ?? WorldMapRegion.ByKey(card.MapId);
        var root = Path.Combine(logDirectory, "特殊标记");
        var entry = CaptureRouteMarkers.LoadIndex(root).FirstOrDefault(e => e.Day == card.Day && e.Name == card.Stem);
        if (region is not null)
        {
            if (!string.IsNullOrWhiteSpace(card.PoiId))
            {
                // 有 ID 的扫描记录按目标本身清理，截图坐标通常是发现时的玩家位置。
                var id = card.PoiId!;
                store.ClearTrackArrived(region.Key, id);
                foreach (var queued in store.Tracked(region.Key).Where(queued => SamePoi(queued, id)).ToList())
                    if (store.RemoveTracked(region.Key, queued)) tracked++;
                if (WorldMapMarkerPoi.IsKiboMark(id) && store.DeleteMarker(region.Key, id)) marks++;
                if (WorldMapEggMarkPoi.IsEggMark(id) && store.DeleteEggMark(region.Key, id)) marks++;
            }
            else if (entry is not null && double.IsFinite(entry.X) && double.IsFinite(entry.Y))
            {
                var (cx, cy) = region.ToCanvas(entry.X, entry.Y);
                if (entry.Kind == "神秘的蛋")
                {
                    foreach (var mark in store.EggMarks(region.Key).ToList())
                        if (Near(mark.X, mark.Y, cx, cy, region.MetersPerPixel) && store.DeleteEggMark(region.Key, mark.Id)) marks++;
                }
                else if (entry.Kind == "特殊奇波")
                {
                    foreach (var marker in store.Markers(region.Key).Where(m => WorldMapMarkerPoi.IsKiboMark(m.Id)).ToList())
                        if (Near(marker.X, marker.Y, cx, cy, region.MetersPerPixel) && store.DeleteMarker(region.Key, marker.Id)) marks++;
                }
            }
        }
        var files = 0;
        foreach (var picture in card.Pictures)
        {
            try
            {
                if (!File.Exists(picture.Path)) continue;
                File.Delete(picture.Path);
                files++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                message = "删除扫描截图失败：" + error.Message;
                return false;
            }
        }
        var indexed = CaptureRouteMarkers.RemoveIndexEntries(logDirectory, card.Day, card.Stem);
        message = $"移出追踪 {tracked} 个、删除地图标记 {marks} 个、删除截图 {files} 张、索引 {indexed} 条";
        return files > 0 || indexed > 0 || tracked > 0 || marks > 0;
    }

    private static bool Near(double x, double y, double cx, double cy, double metersPerPixel) =>
        Math.Sqrt(Math.Pow(x - cx, 2) + Math.Pow(y - cy, 2)) * metersPerPixel <= 5.0;

    private static string? PoiKey(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id[(id.LastIndexOf(':') + 1)..];

    private static bool SamePoi(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || (PoiKey(left) is { } key && key == PoiKey(right));

    /// <summary>索引里有匹配到的刷新点名称就用它；未匹配的用「种类（未匹配） (检测坐标)」，不显示序号名。</summary>
    private static string FormatDisplay(AzurAssistant.Features.Routes.CaptureRouteMarkers.MarkerIndexEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Display)) return entry.Display!;
        var kind = string.IsNullOrWhiteSpace(entry.Kind) ? "标记" : entry.Kind;
        return double.IsFinite(entry.X) && double.IsFinite(entry.Y)
            ? $"{kind}（未匹配） ({entry.X:0}, {entry.Y:0})"
            : $"{kind}（未匹配）";
    }

    private static Shot? Parse(string path)
    {
        var match = FileName.Match(Path.GetFileName(path));
        if (!match.Success || !TimeOnly.TryParseExact(match.Groups[3].Value, "HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) return null;
        var name = match.Groups[1].Value + match.Groups[2].Value;
        return new Shot(path, name, time, match.Groups[4].Success, match.Groups[2].Value.Length > 0, match.Groups[1].Value);
    }
}
