using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

internal sealed class RouteMarkerFound(NavigationObservation world, FrameSnapshot detected, bool egg, bool kibo,
    MapPosition? detectedPosition = null) : Exception
{
    public NavigationObservation World { get; } = world;
    public FrameSnapshot Detected { get; } = detected;
    public bool Egg { get; } = egg;
    public bool Kibo { get; } = kibo;
    public MapPosition? DetectedPosition { get; } = detectedPosition ?? world.Position;
}

internal sealed class RouteMarkers(bool eggs, bool kibo, string? logDirectory,
    Func<RouteMarkerFound, RouteMarkerFound?>? onConfirmed = null, RouteMarkers.Counter? specialCount = null,
    TaskExecution? execution = null, CancellationToken token = default) : IDisposable
{
    internal sealed class Counter(TimeSpan clearDelay)
    {
        private int _confirmed, _candidate = -1;
        private TimeSpan _since, _last;
        private readonly object _gate = new();
        private FrameSnapshot? _prior;
        private int _generation;

        internal bool Confirm(int count, FrameSnapshot sample, int generation)
        {
            lock (_gate)
            {
                var reset = _prior is null || generation != _generation || !_prior.SameViewport(sample);
                if (!reset && (sample.Id <= _prior!.Id || sample.SystemTimestamp <= _prior.SystemTimestamp ||
                    sample.Pixels.Span.SequenceEqual(_prior.Pixels.Span))) return false;
                _prior = sample;
                _generation = generation;
                return Observe(count, sample.SystemTimestamp, reset);
            }
        }

        public bool Observe(int current, TimeSpan time, bool newObservationSeries = false)
        {
            lock (_gate)
            {
                if (time <= _last && _candidate >= 0) return false;
                var interrupted = time - _last >= TimeSpan.FromSeconds(2);
                _last = time;
                if (_candidate != current || interrupted || newObservationSeries)
                {
                    _candidate = current;
                    _since = time;
                    return false;
                }
                if (current < _confirmed && time - _since < clearDelay) return false;
                var rose = current > _confirmed;
                _confirmed = current;
                return rose;
            }
        }
    }
    private readonly Counter _eggs = new(TimeSpan.Zero), _kibo = specialCount ?? new(TimeSpan.FromSeconds(10));
    private readonly WorldMarkerReader _reader = new(eggs, kibo);
    private TimeSpan _last;
    private int _generation;
    private readonly TaskExecution _execution = execution ?? TaskExecution.Uncontrolled;
    private Task<(int Eggs, int Kibo)>? _reading;
    private NavigationObservation? _sample;
    public void Observe(NavigationObservation world)
    {
        token.ThrowIfCancellationRequested();
        if (_reading is { IsCompleted: false }) return;
        if (_reading is not null)
        {
            var result = _reading.GetAwaiter().GetResult();
            _reading = null;
            var previous = _sample!;
            if (_generation == _execution.Generation && _execution.IsObservationCurrent(world.Frame) &&
                previous.Frame.SameViewport(world.Frame) && world.Frame.SystemTimestamp > previous.Frame.SystemTimestamp &&
                world.Frame.SystemTimestamp - previous.Frame.SystemTimestamp < TimeSpan.FromSeconds(2))
            {
                var egg = _eggs.Observe(result.Eggs, previous.Frame.SystemTimestamp);
                var special = kibo && _kibo.Confirm(result.Kibo, previous.Frame, _generation);
                if (egg || special)
                {
                    var found = new RouteMarkerFound(world, previous.Frame, egg, special, previous.Position);
                    if (onConfirmed is null) throw found;
                    if (onConfirmed(found) is { } action) throw action;
                }
            }
        }
        if (world.Frame.SystemTimestamp - _last < TimeSpan.FromMilliseconds(450)) return;
        _last = world.Frame.SystemTimestamp;
        var frame = world.Frame;
        _sample = world;
        var generation = _generation = _execution.Generation;
        _reading = Task.Run(() => _reader.Count(frame, generation, token));
    }
    internal sealed record Pictures(string Folder, string[] Stems);
    private readonly string _root = Path.GetFullPath(logDirectory ?? Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "logs"));

    public Pictures SaveWorld(RouteMarkerFound found) => SaveWorldIn(_root, found);

    internal static Pictures SaveWorld(string? logDirectory, RouteMarkerFound found)
        => SaveWorldIn(Path.GetFullPath(logDirectory ?? Path.Combine(AzurAssistant.Runtime.AssistantPaths.Current.UserDirectory, "logs")), found);

    private static Pictures SaveWorldIn(string root, RouteMarkerFound found)
    {
        var clock = found.Detected.CapturedAt.ToLocalTime();
        var folder = Path.Combine(root, "特殊标记", clock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        var stems = new List<string>(2);
        var image = Encode(found.Detected);
        foreach (var kind in new[] { found.Egg ? "神秘的蛋" : null, found.Kibo ? "特殊奇波" : null }.OfType<string>())
        {
            var stem = Reserve(folder, kind);
            SaveImage(image, folder, stem, clock, isMap: false);
            stems.Add(stem);
        }
        return new(folder, stems.ToArray());
    }

    public void SaveMap(Pictures pictures, FrameSnapshot map, Action<string>? saved = null)
    {
        var image = Encode(map);
        foreach (var stem in pictures.Stems)
        {
            SaveImage(image, pictures.Folder, stem, map.CapturedAt.ToLocalTime(), isMap: true);
            saved?.Invoke(stem);
        }
        new DailyLogStore(_root).Maintain();
    }

    // The monitor saves the scene. Only the route owner may use the map, after releasing action inputs.
    internal sealed class PendingScreenshots
    {
        private readonly object _gate = new();
        private List<Pending> _pending = [];
        private TimeSpan _departedAt;

        public Pictures SaveScene(string? directory, RouteMarkerFound found, int generation)
        {
            lock (_gate)
            {
                var scene = SaveWorld(directory, found);
                if (found.Detected.SystemTimestamp > _departedAt)
                    _pending.Add(new(scene, found.Detected, generation));
                return scene;
            }
        }

        public List<Pending>? Take()
        {
            lock (_gate)
            {
                if (_pending.Count == 0) return null;
                var saved = _pending;
                _pending = [];
                return saved;
            }
        }

        // A delayed observation from the departure must never be paired with the landing.
        public int Depart()
        {
            lock (_gate)
            {
                _departedAt = System.Diagnostics.Stopwatch.GetElapsedTime(0);
                var count = _pending.Count;
                _pending.Clear();
                return count;
            }
        }
    }

    internal sealed record Pending(Pictures Scene, FrameSnapshot Frame, int Generation)
    {
        public bool Matches(TaskContext context, FrameSnapshot current) =>
            Generation == context.Execution.Generation && Frame.SystemTimestamp <= current.SystemTimestamp &&
            Frame.SameViewport(current) && context.Execution.IsObservationCurrent(Frame);
    }

    internal void SavePendingMaps(TaskContext context, IReadOnlyList<Pending> saved, FrameSnapshot map, CancellationToken token)
    {
        foreach (var entry in saved)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.Matches(context, map) || !context.Execution.IsObservationCurrent(map))
            {
                context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
                continue;
            }
            try
            {
                SaveMap(entry.Scene, map);
                context.Log($"已补拍特殊奇波地图：{string.Join("、", entry.Scene.Stems)}（大世界、地区地图）");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { context.Log("特殊奇波的地区地图截图保存失败：" + e.Message); }
        }
    }

    internal async Task CapturePendingMapAsync(TaskContext context, NavigationSession session,
        INavigationRecognizer recognizer, string mapId, IReadOnlyList<Pending> saved, CancellationToken token)
    {
        if (saved.Count == 0) return;
        token.ThrowIfCancellationRequested();
        var generation = context.Execution.Generation;
        NavigationObservation world;
        try
        {
            world = await session.WaitAsync(o => o.Page == NavigationPage.World, "标记后确认大世界", token,
                4, 0, NavigationStability.Page, requestFreshFrame: true, observe: session.WorldPageReader);
        }
        catch (NavigationWaitTimeoutException)
        {
            context.Log("未确认大世界，仅保留特殊奇波现场截图");
            return;
        }
        if (generation != context.Execution.Generation || !saved.Any(entry => entry.Matches(context, world.Frame)))
        {
            context.Log("任务或视口已变化，仅保留特殊奇波现场截图");
            return;
        }

        bool SamePage(NavigationObservation o) => world.Frame.SameViewport(o.Frame) && generation == context.Execution.Generation;
        bool Map(NavigationObservation o) => SamePage(o) && o.DisplayedMapId == mapId
            && o.Page is NavigationPage.LocalMap or NavigationPage.TeleportDetail;
        await session.ActAsync(world, o => SamePage(o) && o.Page == NavigationPage.World,
            (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Map, ct), "打开特殊奇波标记地图", token,
            NavigationStability.Page, observeForInput: session.WorldPageReader);
        var page = await session.WaitAsync(Map, "等待特殊奇波标记地图稳定", token, 7,
            RouteTask.SpecialKiboMapSettle.TotalMilliseconds, NavigationStability.Page,
            observationOnly: true, observe: recognizer.ObserveMapAnchorAsync);
        SavePendingMaps(context, saved, page.Frame, token);

        // The retained detail panel, if present, closes before the map itself.
        for (var i = 0; i < 2; i++)
        {
            var source = page.Page;
            await session.ActAsync(page, o => Map(o) && o.Page == source,
                (o, ct) => context.Input.PressKeyAsync(o.Frame, GameKey.Escape, ct), "关闭特殊奇波标记地图", token,
                NavigationStability.Page, observeForInput: recognizer.ObserveTeleportAsync);
            page = await session.WaitAsync(o => SamePage(o) && (o.Page == NavigationPage.World ||
                source == NavigationPage.TeleportDetail && o.Page == NavigationPage.LocalMap && Map(o)),
                "确认标记后返回大世界", token, 4, 300, NavigationStability.Page, observationOnly: true,
                observe: source == NavigationPage.LocalMap ? recognizer.ObserveWorldPageAsync : recognizer.ObserveMapAnchorAsync);
            if (page.Page == NavigationPage.World) return;
        }
        throw new NavigationException("未确认特殊奇波标记地图已关闭。");
    }

    private static string Reserve(string folder, string kind)
    {
        // Both a resumed route and another assistant using this log directory share the daily counter.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant() + kind)));
        using var mutex = new Mutex(false, @"Local\AzurAssistant.Marker." + key);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("标记截图目录正忙"); }
        catch (AbandonedMutexException) { /* The previous writer exited. The counter is replaced atomically. */ }
        try
        {
            var counter = Path.Combine(folder, kind + ".seq");
            var last = File.Exists(counter) && int.TryParse(File.ReadAllText(counter), out var value) ? Math.Max(0,value) : 0;
            string stem;
            do { stem = kind + Ordinal(checked(++last)); }
            while (Directory.EnumerateFiles(folder, stem + "*.png").Any(p =>
                Path.GetFileName(p).Length > stem.Length && char.IsAsciiDigit(Path.GetFileName(p)[stem.Length])));
            var temp = counter + ".tmp";
            File.WriteAllText(temp, last.ToString(CultureInfo.InvariantCulture));
            File.Move(temp, counter, overwrite: true);
            return stem;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static string Ordinal(int n)
    {
        const string digits = "零一二三四五六七八九";
        if (n < 10) return digits[n].ToString();
        var (value, unit) = n >= 100000000 ? (100000000, "亿") : n >= 10000 ? (10000, "万")
            : n >= 1000 ? (1000, "千") : n >= 100 ? (100, "百") : (10, "十");
        var remainder = n % value;
        var left = n is >= 10 and < 20 ? unit : Ordinal(n / value) + unit;
        if (remainder == 0) return left;
        var right = remainder is >= 10 and < 20 ? "一" + Ordinal(remainder) : Ordinal(remainder);
        return left + (remainder < value / 10 ? "零" : "") + right;
    }

    private static byte[] Encode(FrameSnapshot frame)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.Pixels.ToArray(), frame.Stride);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void SaveImage(byte[] image, string folder, string stem, DateTimeOffset time, bool isMap)
    {
        var path = Path.Combine(folder, stem + time.ToString("HH-mm-ss", CultureInfo.InvariantCulture) + ".png");
        if (isMap && File.Exists(path)) path = Path.ChangeExtension(path, null) + "-地图.png";
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, image);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose()
    {
        try { _reading?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _reader.Dispose(); }
    }
}

/// <summary>Samples gameplay independently of localization and reports a confirmed match to the route owner.</summary>
internal sealed class RouteKiboMonitor(TaskContext context, Func<FrameSnapshot, bool> worldHud, Action<RouteMarkerFound> onFound)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(450);
    internal RouteMarkers.Counter Counter { get; } = new(TimeSpan.FromSeconds(10));
    // In screenshot-only mode normal travel owns the observation so it can also capture the map.
    internal volatile bool NavigationCapturesMap;

    internal async Task RunAsync(CancellationToken token)
    {
        using var reader = new WorldMarkerReader(false, true);
        var after = System.Diagnostics.Stopwatch.GetElapsedTime(0);
        try
        {
            while (true)
            {
                await context.Execution.WaitAsync(token);
                if (!NavigationCapturesMap)
                {
                    var frame = await context.Frames.ReadAfterAsync(after, token);
                    after = frame.SystemTimestamp;
                    var current = context.Execution.Generation;
                    if (!NavigationCapturesMap && NavigationSession.Fresh(frame) && context.Execution.IsObservationCurrent(frame)
                        && worldHud(frame))
                    {
                        var result = reader.Count(frame, current, token).Kibo;
                        token.ThrowIfCancellationRequested();
                        if (current == context.Execution.Generation && !NavigationCapturesMap &&
                            context.Execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame))
                        {
                            if (Counter.Confirm(result, frame, current))
                                onFound(new RouteMarkerFound(new NavigationObservation(frame, NavigationPage.World), frame, false, true));
                        }
                    }
                }
                await context.Execution.DelayAsync(Interval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
