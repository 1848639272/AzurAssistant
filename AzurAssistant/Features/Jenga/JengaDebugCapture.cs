using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Jenga;

public sealed record JengaDebugTrace(double TimestampMs, string Kind, string Detail);

public interface IJengaDebugCapture
{
    void Observe(FrameSnapshot frame);
    void Record(TimeSpan timestamp, string kind, string detail);
    void RecordLive(TimeSpan timestamp, string kind, string detail, FrameSnapshot? snapshot = null, string? snapshotTag = null) { }
    void Reset();
    void SaveOnExit(TaskContext context, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        JengaPageEvidence gateEvidence);
}

/// <summary>
/// Debug-mode evidence collector for 祖赞卡之梯: retains recent frames and structured motion/outcome traces,
/// writes live JSONL trace events with rate-limited diagnostic PNG snapshots, and saves PNG screenshots plus a JSON
/// diagnostic report when exiting the minigame.
/// </summary>
public sealed class JengaDebugCapture(string directory) : IJengaDebugCapture
{
    private const int MaximumImages = 4;
    private const int MaximumTraces = 200;
    private const int MaximumRetainedExits = 5;
    private const int MaximumLiveTraceLines = 2000;
    private const int MaximumLiveSnapshots = 8;
    private const int MaximumAnomalySnapshots = 6;
    private const double LiveSnapshotCooldownSeconds = 5.0;
    private const int MaximumRetainedLiveFiles = 16;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Encoding NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();
    private readonly Queue<FrameSnapshot> _frames = new();
    private readonly Queue<JengaDebugTrace> _traces = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _traceWriter = new(1, 1);
    private readonly Dictionary<string, TimeSpan> _lastSnapshotAt = new(StringComparer.Ordinal);
    private readonly string _tracePath = Path.Combine(directory,
        $"jenga-trace-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");
    private int _liveTraceLines;
    private int _liveSnapshots;
    private int _anomalySnapshots;
    private bool _prunedLiveFiles;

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

    public void RecordLive(TimeSpan timestamp, string kind, string detail, FrameSnapshot? snapshot = null, string? snapshotTag = null)
    {
        string? imagePath = null;
        FrameSnapshot? snapshotToSave = null;
        if (snapshot is not null)
        {
            var tag = SanitizeTag(snapshotTag ?? kind);
            var isAnomaly = IsAnomalyTag(tag);
            lock (_gate)
            {
                var withinBudget = isAnomaly
                    ? _anomalySnapshots < MaximumAnomalySnapshots
                    : _liveSnapshots < MaximumLiveSnapshots;
                if (withinBudget
                    && (!_lastSnapshotAt.TryGetValue(tag, out var lastAt)
                        || (timestamp - lastAt).TotalSeconds >= LiveSnapshotCooldownSeconds))
                {
                    _lastSnapshotAt[tag] = timestamp;
                    if (isAnomaly) _anomalySnapshots++;
                    else _liveSnapshots++;
                    imagePath = Path.Combine(directory, $"jenga-diag-{tag}-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}.png");
                    snapshotToSave = snapshot;
                }
            }
        }

        if (Interlocked.Increment(ref _liveTraceLines) <= MaximumLiveTraceLines)
        {
            var line = JsonSerializer.Serialize(new
            {
                At = DateTimeOffset.Now,
                TimestampMs = Math.Round(timestamp.TotalMilliseconds, 2),
                Kind = kind,
                Detail = detail,
                Snapshot = imagePath
            }, CompactJson);

            _ = Task.Run(async () =>
            {
                await _traceWriter.WaitAsync().ConfigureAwait(false);
                try
                {
                    Directory.CreateDirectory(directory);
                    if (!_prunedLiveFiles)
                    {
                        _prunedLiveFiles = true;
                        PruneOldLiveFiles();
                    }
                    if (snapshotToSave is not null && imagePath is not null)
                    {
                        try { SavePng(snapshotToSave, imagePath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    await File.AppendAllTextAsync(_tracePath, line + Environment.NewLine, NoBom).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                finally { _traceWriter.Release(); }
            });
        }
        else if (snapshotToSave is not null && imagePath is not null)
        {
            _ = Task.Run(async () =>
            {
                await _traceWriter.WaitAsync().ConfigureAwait(false);
                try
                {
                    Directory.CreateDirectory(directory);
                    SavePng(snapshotToSave, imagePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                finally { _traceWriter.Release(); }
            });
        }
    }

    private void PruneOldLiveFiles()
    {
        PruneGlob("jenga-trace-*.jsonl", _tracePath);
        PruneGlob("jenga-diag-*.png", null);
    }

    private void PruneGlob(string pattern, string? keepPath)
    {
        try
        {
            var old = Directory.GetFiles(directory, pattern)
                .Where(p => keepPath is null || !string.Equals(p, keepPath, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => Path.GetFileName(p), StringComparer.Ordinal)
                .Skip(MaximumRetainedLiveFiles - 1)
                .ToArray();
            foreach (var p in old) TryDelete(p);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsAnomalyTag(string tag) =>
        tag.Equals("tracking-stall", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("outcome-miss", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("outcome-unknown", StringComparison.OrdinalIgnoreCase);

    private static string SanitizeTag(string tag)
    {
        Span<char> buf = stackalloc char[Math.Min(tag.Length, 32)];
        var n = 0;
        foreach (var ch in tag)
        {
            if (n >= buf.Length) break;
            buf[n++] = char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-';
        }
        return n == 0 ? "diag" : new string(buf[..n]);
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
        JengaPageEvidence gateEvidence)
    {
        FrameSnapshot[] frames;
        JengaDebugTrace[] traces;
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

    private async Task SaveAsync(FrameSnapshot[] frames, JengaDebugTrace[] traces, FrameSnapshot exitFrame,
        string reasonCode, string reasonDetail, JengaPageEvidence gateEvidence, TaskContext context)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            var exitId = $"jenga-exit-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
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
            context.Log($"祖赞卡之梯退出调试图已保存（原因={reasonDetail}）：{jsonPath}（{string.Join("、", paths)}）");
        }
        catch (Exception ex)
        {
            context.Log("祖赞卡之梯退出调试图保存失败：" + ex.Message);
        }
    }

    private void PruneOldExits(string current)
    {
        try
        {
            var old = Directory.GetFiles(directory, "jenga-exit-*.json")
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
