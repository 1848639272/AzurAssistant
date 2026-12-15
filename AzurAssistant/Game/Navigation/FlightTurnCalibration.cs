using System.IO;
using System.Text.Json;

namespace AzurAssistant.Game.Navigation;

/// <summary>Relative mouse units per degree. Only steady, measured flight turns enter the rolling window.</summary>
internal sealed class FlightTurnCalibration
{
    private const int Capacity = 8;
    private readonly string? _file;
    private readonly List<double> _samples = [];
    private double? _suspect;
    private bool _warned;
    private sealed record Profile(int Schema, double[] UnitsPerDegree);

    internal FlightTurnCalibration(string? directory, bool cloud)
    {
        if (directory is null) return;
        _file = Path.Combine(directory, cloud ? "flight-turn-cloud.json" : "flight-turn-local.json");
        try
        {
            if (File.Exists(_file) && new FileInfo(_file).Length <= 4096 &&
                JsonSerializer.Deserialize<Profile>(File.ReadAllBytes(_file)) is
                    { Schema: 1, UnitsPerDegree: { Length: >= 3 and <= Capacity } values } &&
                values.All(Valid) && values.All(x => Close(x, Median(values))))
                _samples.AddRange(values);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    internal int Count => _samples.Count;
    internal double? Gain => Count == 0 ? null : 1 / Median(_samples);
    private static bool Valid(double units) => double.IsFinite(units) && units is >= 1 and <= 32;
    private static bool Close(double value, double center) => Math.Abs(value / center - 1) <= .25;
    private static double Median(IEnumerable<double> values)
    {
        var a = values.Order().ToArray();
        return (a[(a.Length - 1) / 2] + a[a.Length / 2]) * .5;
    }

    // A small probe establishes polarity, but should never scale to an unrestricted large input.
    internal int Plan(double error, double? provisional, bool retry)
    {
        var gain = Gain ?? provisional;
        if (gain is null) return Math.Sign(error) * (retry ? 256 : 160);
        var dx = CameraSteering.MouseDelta(error, gain.Value);
        if (Count >= 2 && _suspect is null) return dx;
        var limit = Count == 0 ? 640 : 960;
        return Math.Clamp(dx, -limit, limit);
    }

    internal void Observe(int sent, double degrees, Action<string> log)
    {
        if (Math.Abs(sent) < 280 || !double.IsFinite(degrees) ||
            Math.Abs(degrees) is < 20 or > 155 || sent * degrees <= 0) return;
        var units = sent / degrees;
        if (!Valid(units)) return;
        if (Count != 0 && !Close(units, Median(_samples)))
        {
            // Reject one outlier. Two consistent large responses can indicate a sensitivity change.
            if (_suspect is not { } previous || !Close(units, previous))
            {
                _suspect = units;
                return;
            }
            _samples.Clear();
            _suspect = null;
            Persist(log);
            log("飞行转向响应已改变，重新标定");
        }
        _suspect = null;
        if (Math.Abs(degrees) < 40) return;
        if (Count == Capacity) _samples.RemoveAt(0);
        _samples.Add(units);
        var center = Median(_samples);
        _samples.RemoveAll(x => !Close(x, center));
        log($"飞行转向标定：{Count} 组，实测 {units:F2}，当前 {Median(_samples):F2} 单位/度");
        if (Count >= 3) Persist(log);
    }

    private void Persist(Action<string> log)
    {
        if (_file is null) return;
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Profile(1, _samples.ToArray())));
            File.Move(temp, _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_warned) log("飞行转向标定未能写入，仅本次运行有效");
            _warned = true;
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
