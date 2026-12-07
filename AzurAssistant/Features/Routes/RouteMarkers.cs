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

internal sealed class RouteMarkerFound(NavigationObservation world, FrameSnapshot detected, bool egg, bool kibo) : Exception
{
    public NavigationObservation World { get; } = world;
    public FrameSnapshot Detected { get; } = detected;
    public bool Egg { get; } = egg;
    public bool Kibo { get; } = kibo;
}

internal sealed class RouteMarkers(bool eggs, bool kibo, string? logDirectory) : IDisposable
{
    internal sealed class Counter(TimeSpan clearDelay)
    {
        private int _confirmed, _candidate = -1;
        private TimeSpan _since, _last;
        public bool Observe(int current, TimeSpan time)
        {
            if (time <= _last && _candidate >= 0) return false;
            var interrupted = time - _last >= TimeSpan.FromSeconds(2);
            _last = time;
            if (_candidate != current || interrupted)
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
    private readonly Counter _eggs = new(TimeSpan.Zero), _kibo = new(TimeSpan.FromSeconds(10));
    private readonly WorldMarkerReader _reader = new(eggs, kibo);
    private TimeSpan _last;
    private Task<(int Eggs, int Kibo)>? _reading;
    private FrameSnapshot? _sample;
    public void Observe(NavigationObservation world)
    {
        if (_reading is { IsCompleted: false }) return;
        if (_reading is not null)
        {
            var result = _reading.GetAwaiter().GetResult();
            _reading = null;
            if (_sample!.SameViewport(world.Frame) && world.Frame.SystemTimestamp - _sample.SystemTimestamp < TimeSpan.FromSeconds(2))
            {
                var egg = _eggs.Observe(result.Eggs, _sample.SystemTimestamp);
                var special = _kibo.Observe(result.Kibo, _sample.SystemTimestamp);
                if (egg || special) throw new RouteMarkerFound(world, _sample, egg, special);
            }
        }
        if (world.Frame.SystemTimestamp - _last < TimeSpan.FromMilliseconds(450)) return;
        _last = world.Frame.SystemTimestamp;
        var frame = world.Frame;
        _sample = frame;
        _reading = Task.Run(() => _reader.Count(frame));
    }
    internal sealed record Pictures(string Folder, string[] Stems);
    private readonly string _root = Path.GetFullPath(logDirectory ?? Path.Combine(AppContext.BaseDirectory, "logs"));

    public Pictures SaveWorld(RouteMarkerFound found)
    {
        var clock = found.Detected.CapturedAt.ToLocalTime();
        var folder = Path.Combine(_root, "特殊标记", clock.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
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

    public void SaveMap(Pictures pictures, FrameSnapshot map)
    {
        var image = Encode(map);
        foreach (var stem in pictures.Stems)
            SaveImage(image, pictures.Folder, stem, map.CapturedAt.ToLocalTime(), isMap: true);
        new DailyLogStore(_root).Maintain();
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
    public void Dispose() { try { _reading?.GetAwaiter().GetResult(); } finally { _reader.Dispose(); } }
}
