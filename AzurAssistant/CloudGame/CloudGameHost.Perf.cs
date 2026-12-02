using System.Text.Json;

namespace AzurAssistant.CloudGame;

/// <summary>What frame capture costs the page while the user plays. Each capture blocks the page's main thread, where the
/// SDK draws the game and forwards keys, so the cost is measured per frame and logged every 30 seconds.</summary>
public sealed partial class CloudGameHost
{
    private readonly object _perfGate = new();
    private readonly List<double> _captureMainMs = [];
    private readonly List<double> _captureTotalMs = [];
    private readonly List<double> _captureRoundTripMs = [];
    private readonly Dictionary<string, int> _captureMethods = [];

    /// <summary>One capture: page main-thread time, page total time, method, and the assistant's round trip.</summary>
    private void NoteCapture(JsonElement m, double roundTripMs)
    {
        var main = m.TryGetProperty("mainMs", out var mm) && mm.ValueKind == JsonValueKind.Number ? mm.GetDouble()
            : m.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetDouble() : double.NaN;
        var total = m.TryGetProperty("ms", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : double.NaN;
        var method = m.TryGetProperty("method", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "main" : "main";
        lock (_perfGate)
        {
            if (!double.IsNaN(main)) _captureMainMs.Add(main);
            if (!double.IsNaN(total)) _captureTotalMs.Add(total);
            if (roundTripMs >= 0) _captureRoundTripMs.Add(roundTripMs);
            _captureMethods[method] = _captureMethods.GetValueOrDefault(method) + 1;
        }
    }

    /// <summary>Writes the capture figures since the last call (the real-time assist calls it every 30 seconds).</summary>
    internal void LogRealtimePerformance(bool final)
    {
        string line;
        lock (_perfGate)
        {
            var count = _captureMethods.Values.Sum();
            if (count == 0) return;
            var methods = string.Join("、", _captureMethods.Select(m => $"{MethodName(m.Key)} {m.Value} 帧"));
            line = $"实时辅助性能（{(final ? "最后一段" : "30 秒")}）：截图 {count} 帧（{methods}）；" +
                $"每帧占用网页主线程 {Stats(_captureMainMs)} 毫秒；网页内截图总耗时 {Stats(_captureTotalMs)} 毫秒；" +
                $"助手取帧往返 {Stats(_captureRoundTripMs)} 毫秒（中位 / 95% / 最大）";
            _captureMainMs.Clear();
            _captureTotalMs.Clear();
            _captureRoundTripMs.Clear();
            _captureMethods.Clear();
        }
        _log(line);
    }

    private static string MethodName(string method) => method switch { "worker" => "后台线程", "main" => "网页主线程", _ => method };

    private static string Stats(List<double> values)
    {
        if (values.Count == 0) return "—";
        var sorted = values.Order().ToArray();
        return $"{sorted[sorted.Length / 2]:0.#} / {sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(sorted.Length * 0.95) - 1)]:0.#} / {sorted[^1]:0.#}";
    }
}
