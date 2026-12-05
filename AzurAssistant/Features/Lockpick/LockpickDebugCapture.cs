using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Lockpick;

public sealed record LockpickDebugTrace(double TimestampMs, string Kind, string Detail);

public interface ILockpickDebugCapture
{
    void Observe(FrameSnapshot frame);
    void Record(TimeSpan timestamp, string kind, string detail);
    void Reset();
    void SaveOnExit(TaskContext context, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        LockpickPageEvidence gateEvidence);
}

/// <summary>
/// Debug-mode evidence collector for 宝箱开锁: retains recent frames and timing traces,
/// writing PNG screenshots plus a JSON diagnostic report when exiting the minigame.
/// </summary>
public sealed class LockpickDebugCapture(string directory) : ILockpickDebugCapture
{
    private const int MaximumImages = 4;
    private const int MaximumTraces = 200;
    private const int MaximumRetainedExits = 5;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Encoding NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();
    private readonly Queue<FrameSnapshot> _frames = new();
    private readonly Queue<LockpickDebugTrace> _traces = new();
    private readonly SemaphoreSlim _writer = new(1, 1);

    public void Observe(FrameSnapshot frame)
    {
        lock (_gate)
        {
            if (_frames.Count > 0 && _frames.Last().Id == frame.Id) return;
            if (_frames.Count == MaximumImages) _frames.Dequeue();
            _frames.Enqueue(frame);
        }
    }

    public void Record(TimeSpan timestamp, string kind, string detail)
    {
        lock (_gate)
        {
            if (_traces.Count == MaximumTraces) _traces.Dequeue();
            _traces.Enqueue(new(Math.Round(timestamp.TotalMilliseconds, 2), kind, detail));
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _frames.Clear();
            _traces.Clear();
        }
    }

    public void SaveOnExit(TaskContext context, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        LockpickPageEvidence gateEvidence)
    {
        FrameSnapshot[] frames;
        LockpickDebugTrace[] traces;
        lock (_gate)
        {
            if (_frames.Count == 0 || _frames.Last().Id != exitFrame.Id)
            {
                if (_frames.Count == MaximumImages) _frames.Dequeue();
                _frames.Enqueue(exitFrame);
            }
            frames = _frames.ToArray();
            traces = _traces.ToArray();
            _frames.Clear();
            _traces.Clear();
        }

        _ = Task.Run(async () =>
        {
            await _writer.WaitAsync().ConfigureAwait(false);
            try { await SaveAsync(frames, traces, exitFrame, reasonCode, reasonDetail, gateEvidence, context).ConfigureAwait(false); }
            finally { _writer.Release(); }
        });
    }

    private async Task SaveAsync(FrameSnapshot[] frames, LockpickDebugTrace[] traces, FrameSnapshot exitFrame,
        string reasonCode, string reasonDetail, LockpickPageEvidence gateEvidence, TaskContext context)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            var exitId = $"lockpick-exit-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
            var selected = frames.TakeLast(MaximumImages).ToArray();
            var paths = new List<string>(selected.Length);
            for (var i = 0; i < selected.Length; i++)
            {
                var path = Path.Combine(directory, $"{exitId}-{i + 1}.png");
                var frameToSave = selected[i];
                await Task.Run(() => SavePng(frameToSave, path)).ConfigureAwait(false);
                paths.Add(path);
            }

            var jsonPath = Path.Combine(directory, exitId + ".json");
            var payload = new
            {
                SchemaVersion = 1,
                ExitId = exitId,
                SavedAt = now,
                ReasonCode = reasonCode,
                ReasonDetail = reasonDetail,
                Frame = new
                {
                    exitFrame.Id, exitFrame.CapturedAt, exitFrame.SystemTimestamp,
                    exitFrame.Width, exitFrame.Height, exitFrame.NativeWidth, exitFrame.NativeHeight,
                    exitFrame.ViewportVersion, exitFrame.ProcessId, WindowHandle = (long)exitFrame.WindowHandle,
                    exitFrame.ClientLeft, exitFrame.ClientTop
                },
                Gate = new
                {
                    gateEvidence.PageHit,
                    gateEvidence.QuickCheck,
                    gateEvidence.Templates
                },
                Traces = traces,
                Screenshots = paths
            };

            var temporary = jsonPath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(payload, JsonOptions), NoBom).ConfigureAwait(false);
                File.Move(temporary, jsonPath, overwrite: true);
            }
            finally { TryDelete(temporary); }

            PruneOldExits(exitId);
            context.Log($"宝箱开锁退出调试图已保存（原因={reasonDetail}）：{jsonPath}（{string.Join("、", paths)}）");
        }
        catch (Exception ex)
        {
            context.Log("宝箱开锁退出调试图保存失败：" + ex.Message);
        }
    }

    private void PruneOldExits(string current)
    {
        try
        {
            var old = Directory.GetFiles(directory, "lockpick-exit-*.json")
                .Where(path => !string.Equals(Path.GetFileNameWithoutExtension(path), current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .Skip(MaximumRetainedExits - 1)
                .ToArray();
            foreach (var path in old)
            {
                var exitId = Path.GetFileNameWithoutExtension(path);
                TryDelete(path);
                for (var i = 1; i <= MaximumImages; i++)
                    TryDelete(Path.Combine(directory, $"{exitId}-{i}.png"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void SavePng(FrameSnapshot frame, string path)
    {
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32,
            null, frame.Pixels.ToArray(), frame.Stride);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var temporary = path + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                encoder.Save(output);
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
