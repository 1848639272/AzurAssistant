using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

public sealed record DiningSatiety(int Current, int Capacity);

public interface IDiningSatietyReader
{
    Task<DiningSatiety?> ReadAsync(FrameSnapshot frame, CancellationToken token);
}

public sealed class DiningSatietyReader : IDiningSatietyReader
{
    private readonly PpOcrReader _ocr;
    private readonly Settings _settings;
    private readonly int[] _scales;
    private readonly OcrPreprocessing[] _fullPreprocessings;
    private readonly OcrPreprocessing _currentPreprocessing;

    private sealed record Settings(int SchemaVersion, string AssetVersion, int Width, int Height,
        PixelRegion SatietyRegion, PixelRegion CurrentRegion, PixelRegion CapacityRegion,
        int[] Scales, string[] FullPreprocessings, string CurrentPreprocessing, double MinimumConfidence);

    public DiningSatietyReader(PpOcrReader ocr, string? directory = null)
    {
        _ocr = ocr;
        _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(
            directory ?? Path.Combine(AppContext.BaseDirectory, "assets", "daily"), "dining.json")))
            ?? throw new InvalidDataException("餐桌识别配置为空。");
        if (_settings.SchemaVersion != 2 || _settings.Width != 1920 || _settings.Height != 1080
            || string.IsNullOrWhiteSpace(_settings.AssetVersion)
            || !double.IsFinite(_settings.MinimumConfidence)
            || _settings.MinimumConfidence is <= 0 or > 1)
            throw new InvalidDataException("餐桌识别配置版本或参数不受支持。");
        if (_settings.Scales is not { Length: > 0 } || _settings.Scales.Any(scale => scale is < 1 or > 3)
            || _settings.FullPreprocessings is not { Length: > 0 } || string.IsNullOrWhiteSpace(_settings.CurrentPreprocessing))
            throw new InvalidDataException("餐桌识别倍率或预处理配置无效。");
        _scales = _settings.Scales;
        _fullPreprocessings = _settings.FullPreprocessings.Select(ParsePreprocessing).ToArray();
        _currentPreprocessing = ParsePreprocessing(_settings.CurrentPreprocessing);
        foreach (var region in new[] { _settings.SatietyRegion, _settings.CurrentRegion, _settings.CapacityRegion })
            region.Validate(_settings.Width, _settings.Height);
    }

    public async Task<DiningSatiety?> ReadAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (frame.Width != _settings.Width || frame.Height != _settings.Height)
            throw new InvalidOperationException("餐桌补充仅支持1920×1080客户区。");
        var full = await ReadFullAsync(frame, token);
        // A zero current value is also reported when the red digits are missed. Confirm it through
        // the red-enhanced crop before accepting it, so a successful feeding is not treated as unchanged.
        if (full is { Current: > 0 }) return full;
        var current = await ReadNumberAsync(frame, token, _settings.CurrentRegion, _currentPreprocessing);
        if (current is > 0)
        {
            var capacity = full?.Capacity ?? await ReadNumberAsync(frame, token, _settings.CapacityRegion, OcrPreprocessing.Original);
            if (capacity is > 0 && current <= capacity) return new(current.Value, capacity.Value);
        }
        return full;
    }

    private async Task<DiningSatiety?> ReadFullAsync(FrameSnapshot frame, CancellationToken token)
    {
        foreach (var scale in _scales)
        foreach (var preprocessing in _fullPreprocessings)
        {
            var text = await _ocr.ReadAsync(frame, token, _settings.SatietyRegion, scale, preprocessing);
            var candidates = text.Where(item => item.Confidence >= _settings.MinimumConfidence)
                .Select(item => Regex.Replace(item.Text, @"\s+", "").Replace('／', '/'))
                .Select(value => Regex.Match(value, @"^(\d{1,6})/(\d{1,6})$"))
                .Where(match => match.Success).ToArray();
            if (candidates.Length != 1) continue;
            if (int.TryParse(candidates[0].Groups[1].Value, out var current)
                && int.TryParse(candidates[0].Groups[2].Value, out var capacity)
                && capacity > 0 && current <= capacity)
                return new(current, capacity);
        }
        return null;
    }

    private async Task<int?> ReadNumberAsync(FrameSnapshot frame, CancellationToken token, PixelRegion region, OcrPreprocessing preprocessing)
    {
        foreach (var scale in _scales)
        {
            var text = await _ocr.ReadAsync(frame, token, region, scale, preprocessing);
            var candidates = text.Where(item => item.Confidence >= _settings.MinimumConfidence)
                .Select(item => Regex.Match(Regex.Replace(item.Text, @"\s+", ""), @"^(\d{1,6})"))
                .Where(match => match.Success).ToArray();
            if (candidates.Length != 1) continue;
            if (int.TryParse(candidates[0].Groups[1].Value, out var value)) return value;
        }
        return null;
    }

    private static OcrPreprocessing ParsePreprocessing(string name)
    {
        if (!Enum.TryParse<OcrPreprocessing>(name, true, out var value) || !Enum.IsDefined(value))
            throw new InvalidDataException($"餐桌识别预处理配置无效：{name}");
        return value;
    }
}
