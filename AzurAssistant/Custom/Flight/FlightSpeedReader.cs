using System.Globalization;
using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

public enum FlightSpeedMode { Horizontal, Ascending, Descending, Mixed }

/// <summary>The HUD integer is hundredths of a metre per second; zero remains a measured zero.</summary>
public sealed record FlightSpeedReading(double DisplayUnits, double MetersPerSecond, long FrameId, TimeSpan SystemTimestamp);

/// <summary>Reads only the green flight-speed HUD, with no distance/OCR-number fallback.</summary>
public sealed class FlightSpeedReader : IDisposable
{
    public static readonly TimeSpan ObservationInterval = TimeSpan.FromMilliseconds(300);
    private readonly PpOcrReader _reader;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _inference = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _pending;
    private TimeSpan? _lastScheduled;
    private bool _disposed;
    // Accessed only under _inference. Keep only binary digit masks, never full captures.
    private readonly (byte[]? Mask, double Units)[] _digits = new (byte[]?, double)[4];
    private int _nextDigit;
    private byte[] _scratch = [], _border = [];
    private FrameSnapshot? _surface;

    public FlightSpeedReader(string? modelDirectory = null) => _reader = new PpOcrReader(modelDirectory);

    /// <summary>Reference HUD bounds; FrameSnapshot normally already uses the 1920x1080 reference viewport.</summary>
    public static PixelRegion SpeedRegion(FrameSnapshot frame) => ScaleRegion(frame, 1120, 776, 76, 40);
    private static PixelRegion IconRegion(FrameSnapshot frame) => ScaleRegion(frame, 1082, 778, 33, 34);

    private static PixelRegion ScaleRegion(FrameSnapshot frame, double x, double y, double width, double height)
    {
        var left = (int)Math.Floor(x * frame.Width / 1920);
        var top = (int)Math.Floor(y * frame.Height / 1080);
        var right = (int)Math.Ceiling((x + width) * frame.Width / 1920);
        var bottom = (int)Math.Ceiling((y + height) * frame.Height / 1080);
        return new PixelRegion(left, top, right - left, bottom - top);
    }

    /// <summary>Strict single candidate parser, also usable by deterministic regression tests.</summary>
    public static bool TryParseDigits(IReadOnlyList<TextRegion>? candidates, out double displayUnits)
    {
        displayUnits = 0;
        if (candidates is not { Count: 1 }) return false;
        var item = candidates[0];
        var value = item.Text.Trim();
        if (value.Length is < 1 or > 4 || value.Any(ch => ch is < '0' or > '9')
            || value.Length > 1 && value[0] == '0'
            || !double.IsFinite(item.Confidence) || item.Confidence < 0.93) return false;
        if (item.CharacterConfidences is { } scores
            && (scores.Count != value.Length || scores.Any(score => !float.IsFinite(score) || score < 0.80))) return false;
        return double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out displayUnits);
    }

    internal static bool TryAgree(IReadOnlyList<TextRegion> first, IReadOnlyList<TextRegion> second, out double units)
    {
        var a = TryParseDigits(first, out units);
        var b = TryParseDigits(second, out var other);
        if (a && b) return units == other;
        // The unpadded single zero sometimes scores below .93. Require both views to read zero.
        static bool Zero(IReadOnlyList<TextRegion> view) => view.Count == 1 && view[0].Text.Trim() == "0"
            && view[0].Confidence is >= .80 and <= 1
            && (view[0].CharacterConfidences is null or [>= .80f and <= 1]);
        return (a || b) && Zero(first) && Zero(second);
    }

    private bool _warmedUp;

    internal async Task WarmUpAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (_warmedUp) return;
        // Preload before key-down without treating the current HUD as a speed measurement.
        await _reader.ReadAsync(frame, token, SpeedRegion(frame)).ConfigureAwait(false);
        _warmedUp = true;
    }

    public Task<FlightSpeedReading?> ReadAsync(FrameSnapshot frame, CancellationToken token) => ReadCoreAsync(frame, null, token);

    private async Task<FlightSpeedReading?> ReadCoreAsync(FrameSnapshot frame, FrameSnapshot? capturedMask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (capturedMask is null && (frame.Width < 320 || frame.Height < 180 || frame.Pixels.Length != (long)frame.Width * frame.Height * 4)) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _inference.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var mask = capturedMask ?? CaptureMask(frame, ref _scratch);
            if (mask is null) return null;
            if (_surface is null || !_surface.SameViewport(frame))
            {
                Array.Clear(_digits);
                _surface = frame with { Pixels = ReadOnlyMemory<byte>.Empty };
            }
            foreach (var entry in _digits)
                if (entry.Mask != null && mask.Pixels.Span.SequenceEqual(entry.Mask))
                    return new FlightSpeedReading(entry.Units, entry.Units / 100, frame.Id, frame.SystemTimestamp);
            var first = await _reader.ReadAsync(mask, linked.Token, scale: 3).ConfigureAwait(false);
            var second = await _reader.ReadAsync(AddBorder(mask, 16), linked.Token, scale: 3).ConfigureAwait(false);
            if (!TryAgree(first, second, out var units)) return null;
            var slot = _digits[_nextDigit].Mask;
            if (slot == null || slot.Length != mask.Pixels.Length) slot = new byte[mask.Pixels.Length];
            mask.Pixels.Span.CopyTo(slot);
            _digits[_nextDigit] = (slot, units);
            _nextDigit = (_nextDigit + 1) % _digits.Length;
            return new FlightSpeedReading(units, units / 100, frame.Id, frame.SystemTimestamp);
        }
        finally { _inference.Release(); }
    }

    /// <summary>Fire-and-observe: one background inference, no queue and no wait on the input renewal path.</summary>
    public void Observe(FrameSnapshot frame, FlightSpeedMode mode, FlightSpeedTracker tracker, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        lock (_gate)
        {
            if (_disposed || token.IsCancellationRequested) return;
            var epoch = tracker.UpdateInput(frame, mode);
            if (epoch < 0 || _pending is { IsCompleted: false }) return;
            var interval = mode is FlightSpeedMode.Ascending or FlightSpeedMode.Descending
                ? TimeSpan.FromMilliseconds(110) : ObservationInterval;
            if (_lastScheduled is { } previous && frame.SystemTimestamp >= previous
                && frame.SystemTimestamp - previous < interval) return;
            _lastScheduled = frame.SystemTimestamp;
            _pending = Task.Run(async () =>
            {
                try
                {
                    var reading = await ReadAsync(frame, token).ConfigureAwait(false);
                    tracker.ObserveIfCurrent(frame, mode, reading, epoch);
                }
                catch (OperationCanceledException) { tracker.ObserveIfCurrent(frame, mode, null, epoch); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { tracker.ObserveIfCurrent(frame, mode, null, epoch); }
            });
        }
    }

    private FrameSnapshot AddBorder(FrameSnapshot frame, int border)
    {
        var width = frame.Width + border * 2;
        var height = frame.Height + border * 2;
        if (_border.Length != width * height * 4) _border = new byte[width * height * 4];
        var pixels = _border;
        Array.Fill(pixels, (byte)255);
        for (var y = 0; y < frame.Height; y++)
            frame.Pixels.Span.Slice(y * frame.Stride, frame.Stride)
                .CopyTo(pixels.AsSpan(((y + border) * width + border) * 4));
        return frame with { Width = width, Height = height, Pixels = pixels };
    }

    private static bool IsGreen(byte b, byte g, byte r) => g >= 100 && g - r >= 32 && g - b >= 10 && b >= 40;

    private static int CountGreen(FrameSnapshot frame, PixelRegion region)
    {
        var count = 0;
        var pixels = frame.Pixels.Span;
        for (var y = region.Y; y < region.Y + region.Height; y++)
        for (var x = region.X; x < region.X + region.Width; x++)
        {
            var index = (y * frame.Width + x) * 4;
            if (IsGreen(pixels[index], pixels[index + 1], pixels[index + 2])) count++;
        }
        return count;
    }

    private static FrameSnapshot? CaptureMask(FrameSnapshot frame, ref byte[] scratch)
    {
        var roi = SpeedRegion(frame);
        if (frame.DeferIfObscured(roi.X, roi.Y, roi.Width, roi.Height)) return null;
        if (CountGreen(frame, IconRegion(frame)) < Math.Max(6, frame.Width * frame.Height / (1920.0 * 1080) * 15)) return null;
        return MakeGreenMask(frame, roi, ref scratch);
    }

    // Hold only the tiny HUD crops. Capture times stay independent of the OCR worker's schedule.
    internal sealed class VerticalSamples
    {
        private readonly List<(FrameSnapshot Frame, FrameSnapshot? Mask)> _samples = new(40);

        internal void Add(FrameSnapshot frame)
        {
            if (_samples.Count >= 40) return;
            byte[] scratch = [];
            var mask = CaptureMask(frame, ref scratch);
            _samples.Add((frame with { Pixels = default, DeferRegion = null }, mask));
        }

        internal async Task<(double Speed, TimeSpan Since, string Details)> VerifyAsync(
            FlightSpeedReader reader, FlightSpeedMode mode, FrameSnapshot end, CancellationToken token)
        {
            var tracker = new FlightSpeedTracker();
            var trace = new List<string>(_samples.Count);
            foreach (var (frame, mask) in _samples)
            {
                token.ThrowIfCancellationRequested();
                if (!frame.SameViewport(end) || frame.Id > end.Id || frame.SystemTimestamp > end.SystemTimestamp)
                    return (0, default, "采样窗口已变化");
                var reading = mask is null ? null : await reader.ReadCoreAsync(frame, mask, token).ConfigureAwait(false);
                tracker.Observe(frame, mode, reading);
                var ms = (frame.SystemTimestamp - _samples[0].Frame.SystemTimestamp).TotalMilliseconds;
                trace.Add($"{ms:0}ms={reading?.DisplayUnits.ToString() ?? "?"}");
            }
            var valid = tracker.TryGetUniform(mode, end, out var speed, out var since);
            return (valid ? speed : 0, since, string.Join(" ", trace));
        }
    }

    private static FrameSnapshot? MakeGreenMask(FrameSnapshot frame, PixelRegion roi, ref byte[] scratch)
    {
        var size = roi.Width * roi.Height * 4;
        if (scratch.Length != size) scratch = new byte[size];
        var pixels = scratch;
        var source = frame.Pixels.Span;
        var green = 0;
        for (var y = 0; y < roi.Height; y++)
        for (var x = 0; x < roi.Width; x++)
        {
            var input = ((y + roi.Y) * frame.Width + x + roi.X) * 4;
            var output = (y * roi.Width + x) * 4;
            var isGreen = IsGreen(source[input], source[input + 1], source[input + 2]);
            var value = (byte)(isGreen ? 0 : 255);
            if (isGreen) green++;
            pixels[output] = pixels[output + 1] = pixels[output + 2] = value;
            pixels[output + 3] = 255;
        }
        if (green < Math.Max(4, roi.Width * roi.Height * .004) || green > roi.Width * roi.Height * .40) return null;
        return new FrameSnapshot(frame.Id, frame.SystemTimestamp, frame.CapturedAt, roi.Width, roi.Height,
            frame.ViewportVersion, frame.WindowHandle, pixels);
    }

    /// <summary>Cancellation is immediate; native session cleanup follows the pending OCR without blocking a held-key loop.</summary>
    public void Dispose()
    {
        Task? pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            pending = _pending;
        }
        _ = DisposeAfterAsync(pending);
    }

    private async Task DisposeAfterAsync(Task? pending)
    {
        if (pending is not null) await pending.ConfigureAwait(false);
        await _inference.WaitAsync().ConfigureAwait(false);
        try { _reader.Dispose(); _lifetime.Dispose(); }
        finally { _inference.Release(); }
    }
}

/// <summary>Pure timestamp/viewport/input-mode validation. Mixed readings are total speed, never vertical speed.</summary>
public sealed class FlightSpeedTracker
{
    public static readonly TimeSpan UniformDuration = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(450);
    private readonly object _gate = new();
    private Viewport? _viewport;
    private FlightSpeedMode _mode;
    private TimeSpan _inputTimestamp;
    private TimeSpan _epoch;
    private FlightSpeedReading? _candidate;
    private FlightSpeedReading? _beforeMiss;
    internal bool InterruptedByMiss(FlightSpeedMode mode, FrameSnapshot current, TimeSpan since)
    {
        lock (_gate)
            return _beforeMiss is { } sample && _uniformSince == since && _mode == mode && _viewport == Viewport.Of(current)
                && current.Id >= _lastResultId && current.SystemTimestamp >= _lastResultTimestamp
                && current.SystemTimestamp - sample.SystemTimestamp <= MaximumAge;
    }

    private TimeSpan _uniformSince;
    private long _generation;
    private TimeSpan? _lastResultTimestamp;
    private long _lastResultId;

    internal long UpdateInput(FrameSnapshot frame, FlightSpeedMode mode)
    {
        lock (_gate) return UpdateInputLocked(frame, mode) ? _generation : -1;
    }

    internal void ObserveIfCurrent(FrameSnapshot frame, FlightSpeedMode mode, FlightSpeedReading? reading, long generation)
    {
        lock (_gate)
        {
            if (generation < 0 || generation != _generation) return;
            Observe(frame, mode, reading);
        }
    }

    private bool UpdateInputLocked(FrameSnapshot frame, FlightSpeedMode mode)
    {
        if (!Enum.IsDefined(mode)) return false;
        var viewport = Viewport.Of(frame);
        if (_viewport is not null && frame.SystemTimestamp < _inputTimestamp) return _viewport == viewport && _mode == mode && frame.SystemTimestamp >= _epoch;
        if (_viewport != viewport || mode != _mode)
        {
            _viewport = viewport;
            _mode = mode;
            _epoch = frame.SystemTimestamp;
            _generation++;
            _lastResultTimestamp = null;
            ClearWindow();
        }
        _inputTimestamp = frame.SystemTimestamp;
        return true;
    }

    public void Observe(FrameSnapshot frame, FlightSpeedMode mode, FlightSpeedReading? reading)
    {
        lock (_gate)
        {
            if (!UpdateInputLocked(frame, mode)) return;
            if (_inputTimestamp - frame.SystemTimestamp > MaximumAge) return;
            if (_lastResultTimestamp is { } lastTimestamp
                && (frame.SystemTimestamp <= lastTimestamp || frame.Id <= _lastResultId)) return;
            _lastResultTimestamp = frame.SystemTimestamp;
            _lastResultId = frame.Id;
            _beforeMiss = reading is null && _candidate is { } valid && valid.DisplayUnits > 0
                && valid.SystemTimestamp - _uniformSince >= UniformDuration ? valid : null;
            if (reading is null || reading.FrameId != frame.Id || reading.SystemTimestamp != frame.SystemTimestamp
                || !double.IsFinite(reading.DisplayUnits) || reading.DisplayUnits is < 0 or > 9999
                || reading.DisplayUnits != Math.Truncate(reading.DisplayUnits)
                || !double.IsFinite(reading.MetersPerSecond) || Math.Abs(reading.MetersPerSecond - reading.DisplayUnits / 100) > .000001)
            {
                _candidate = null;
                return;
            }
            if (_candidate is not { } previous || previous.DisplayUnits != reading.DisplayUnits
                || reading.SystemTimestamp - previous.SystemTimestamp > MaximumAge)
                _uniformSince = reading.SystemTimestamp;
            _candidate = reading;
        }
    }

    public bool TryGet(FlightSpeedMode mode, FrameSnapshot current, out double metersPerSecond)
        => TryGetUniform(mode, current, out metersPerSecond, out _);

    internal bool TryGetUniform(FlightSpeedMode mode, FrameSnapshot current, out double metersPerSecond, out TimeSpan since)
    {
        lock (_gate)
        {
            metersPerSecond = 0;
            since = default;
            // Only new samples advance the uniform interval. Polling a frozen frame cannot confirm it.
            if (_candidate is not { } sample || _mode != mode || _viewport != Viewport.Of(current)
                || current.Id < sample.FrameId || current.SystemTimestamp < sample.SystemTimestamp
                || current.SystemTimestamp - sample.SystemTimestamp > MaximumAge
                || sample.SystemTimestamp - _uniformSince < UniformDuration) return false;
            since = _uniformSince;
            metersPerSecond = sample.DisplayUnits / 100;
            return true;
        }
    }

    internal bool IsStopped(FrameSnapshot current) => TryGet(FlightSpeedMode.Horizontal, current, out var speed) && speed == 0;

    private void ClearWindow()
    {
        _beforeMiss = null;
        _candidate = null;
        _uniformSince = default;
        _lastResultId = 0;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _viewport = null;
            ClearWindow();
            _lastResultTimestamp = null;
            _inputTimestamp = _epoch = TimeSpan.Zero;
        }
    }

    public static double CombineOrthogonal(double horizontalMetersPerSecond, double verticalMetersPerSecond)
    {
        if (!double.IsFinite(horizontalMetersPerSecond) || !double.IsFinite(verticalMetersPerSecond)
            || horizontalMetersPerSecond < 0 || verticalMetersPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(horizontalMetersPerSecond));
        return Math.Sqrt(horizontalMetersPerSecond * horizontalMetersPerSecond + verticalMetersPerSecond * verticalMetersPerSecond);
    }

    private readonly record struct Viewport(long Version, nint Window, int Process, int Width, int Height,
        int NativeWidth, int NativeHeight, int Left, int Top)
    {
        public static Viewport Of(FrameSnapshot frame) => new(frame.ViewportVersion, frame.WindowHandle, frame.ProcessId,
            frame.Width, frame.Height, frame.ContentWidth, frame.ContentHeight, frame.ClientLeft, frame.ClientTop);
    }
}
