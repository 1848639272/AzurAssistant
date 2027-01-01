using System.IO;
using System.Text.Json;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.Routes;

// Shared by all terrain routes and rounds of one run. A new Start creates another run.
internal sealed class RouteMountSpeeds(bool reuse = true, string? profilePath = null)
{
    private sealed record Profile(int Version, double Horizontal, double Vertical);
    private string FilePath => profilePath ?? Path.Combine(AssistantPaths.Current.UserDirectory, "data", "route-mount-speed.json");
    private bool _prepared, _measured;
    internal bool Checked { get; private set; }
    internal FlightVelocity Speed { get; private set; } = RouteTerrainFlight.DefaultSpeed;
    private static bool Valid(double value) => double.IsFinite(value) && value is > 0 and <= 99.99;

    private FlightVelocity? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var p = JsonSerializer.Deserialize<Profile>(File.ReadAllBytes(FilePath));
            if (p is { Version: 1 } && Valid(p.Horizontal) && Valid(p.Vertical)) return new(p.Horizontal, p.Vertical);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private double? _savedCruise;
    internal double CruiseSpeedForSteering()
    {
        if (_prepared || !reuse) return Speed.HorizontalMetersPerSecond;
        return _savedCruise ??= Load()?.HorizontalMetersPerSecond ?? Speed.HorizontalMetersPerSecond;
    }

    internal void UseForResume()
    {
        if (_prepared) return;
        if (reuse && Load() is { } saved)
        {
            Speed = saved;
            _measured = true;
        }
        _prepared = true;
    }

    private void Save(Action<string> log)
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new Profile(1, Speed.HorizontalMetersPerSecond, Speed.VerticalMetersPerSecond)));
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { log("坐骑速度仅本次使用，保存失败：" + ex.Message); }
    }

    internal async Task PrepareAsync(Func<CancellationToken, Task<FlightVelocity>> test, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_prepared) return;
        var saved = reuse ? Load() : null;
        if (saved is { } previous)
        {
            Speed = previous;
            _measured = true;
            log("沿用上次坐骑速度，跳过试飞");
        }
        else
        {
            log("传送前试飞一次，分别测量纯上升和水平速度");
            FlightVelocity result = default;
            try
            {
                try { result = await test(token); }
                catch (ObservationInvalidatedException) when (!token.IsCancellationRequested)
                {
                    log("试飞画面失效，重新确认窗口和坐骑后再测速一次");
                    result = await test(token);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { log("试飞超时，继续路线"); }
            catch (Exception ex) when (ex is NavigationException or ObservationInvalidatedException or IOException or InvalidDataException)
            { log("试飞未完成，继续路线：" + ex.Message); }
            token.ThrowIfCancellationRequested();
            var h = Valid(result.HorizontalMetersPerSecond);
            var v = Valid(result.VerticalMetersPerSecond);
            Speed = new(h ? result.HorizontalMetersPerSecond : Speed.HorizontalMetersPerSecond,
                v ? result.VerticalMetersPerSecond : Speed.VerticalMetersPerSecond);
            _measured = h && v;
            if (_measured) Save(log);
            else log("部分速度未测出，缺失项本次采用默认值，保留上次完整记录");
        }
        _prepared = true;
        log($"本次坐骑巡航 {Speed.HorizontalMetersPerSecond:0.##}m/s，升降 {Speed.VerticalMetersPerSecond:0.##}m/s");
    }

    internal void CheckOnce(double? measured, Action<string> log)
    {
        if (Checked) return;
        Checked = true;
        if (measured is not { } value || !Valid(value))
        {
            log("巡航核对未取得连续一秒的匀速，沿用原速度继续运行");
            return;
        }
        var old = Speed.HorizontalMetersPerSecond;
        Speed = Speed with { HorizontalMetersPerSecond = value };
        if (_measured && old != value) Save(log);
        log($"本次巡航速度已核对：{old:0.##} → {value:0.##}m/s，升降速度保持不变");
    }
}

// A single bounded window, only during actual cruise. Never wait for OCR in a movement callback.
internal sealed class RouteCruiseSpeedCheck(RouteMountSpeeds run, Action<string> log, CancellationToken token) : IDisposable
{
    private readonly FlightSpeedTracker _tracker = new();
    private FlightSpeedReader? _reader;
    private TimeSpan? _started;
    private FrameSnapshot? _previous;

    internal void Observe(FrameSnapshot frame)
    {
        if (run.Checked || token.IsCancellationRequested) return;
        _started ??= frame.SystemTimestamp;
        if (_previous is not null && (!_previous.SameViewport(frame) || frame.SystemTimestamp - _previous.SystemTimestamp > FlightSpeedTracker.MaximumAge))
        {
            Finish(null);
            return;
        }
        _previous = frame with { Pixels = default, DeferRegion = null };
        if (_tracker.TryGet(FlightSpeedMode.Horizontal, frame, out var speed) && speed > 0) { Finish(speed); return; }
        if (frame.SystemTimestamp - _started.Value >= TimeSpan.FromSeconds(3)) { Finish(null); return; }
        _reader ??= new FlightSpeedReader();
        _reader.Observe(frame, FlightSpeedMode.Horizontal, _tracker, token);
    }

    private void Finish(double? speed)
    {
        _reader?.Dispose();
        _reader = null;
        run.CheckOnce(speed, log);
    }

    public void Dispose()
    {
        _reader?.Dispose();
        if (_started.HasValue && !token.IsCancellationRequested && !run.Checked) run.CheckOnce(null, log);
    }
}
