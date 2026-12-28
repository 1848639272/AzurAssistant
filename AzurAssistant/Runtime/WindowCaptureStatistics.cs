using System.Diagnostics;
using AzurAssistant.Contracts;

namespace AzurAssistant.Runtime;

// The capture loop is the only writer. Bucket ages in milliseconds instead of retaining frames.
internal sealed class WindowCaptureStatistics(Action<string> write)
{
    private readonly int[] _ages = new int[1001];
    private int _count, _stale, _late;
    private TimeSpan _wait, _copy, _crop, _resize, _delivery, _maxAge;
    private long _start = Stopwatch.GetTimestamp();

    internal void Record(WindowFrameRead read, TimeSpan age)
    {
        _count++;
        _wait += read.Waiting;
        _copy += read.Readback;
        _crop += read.Crop;
        _resize += read.Resize;
        _delivery += read.Delivery;
        _stale += read.SourceDrops;
        _late += read.LateDrops;
        if (age > _maxAge) _maxAge = age;
        _ages[Math.Clamp((int)Math.Ceiling(age.TotalMilliseconds), 0, 1000)]++;
    }

    internal void Flush(bool force = false)
    {
        if (_count == 0 || (!force && Stopwatch.GetElapsedTime(_start) < TimeSpan.FromSeconds(30))) return;
        int threshold = (int)Math.Ceiling(_count * 0.95);
        int p95 = 0;
        while (p95 < 1000 && (threshold -= _ages[p95]) > 0) p95++;
        write($"本地取帧汇总 {_count} 帧，帧龄 P95 ≤ {p95}ms，最大 {_maxAge.TotalMilliseconds:F2}ms，" +
              $"每次成功读取平均等待 {_wait.TotalMilliseconds / _count:F2}ms，表面读回 {_copy.TotalMilliseconds / _count:F2}ms，" +
              $"裁剪 {_crop.TotalMilliseconds / _count:F2}ms，缩放 {_resize.TotalMilliseconds / _count:F2}ms，" +
              $"交付 {_delivery.TotalMilliseconds / _count:F2}ms，源过期 {_stale}，交付过期 {_late}");
        Array.Clear(_ages);
        _count = _stale = _late = 0;
        _wait = _copy = _crop = _resize = _delivery = _maxAge = TimeSpan.Zero;
        _start = Stopwatch.GetTimestamp();
    }
}
