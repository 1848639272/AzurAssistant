using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.Rhythm;

/// <summary>Temporary debug evidence: keeps the last three rhythm frames and writes three PNGs plus a JSON snapshot.
/// While the game is running it also appends one JSONL line per press/skip/release decision, with a rate-limited
/// screenshot, so a miss can be replayed from the trace instead of guessed from the recording.</summary>
public sealed class RhythmDebugCapture(string directory)
{
    private const int MaximumImages = 3;
    private const int MaximumTraceLines = 2000;
    private const int MaximumEventImages = 100;
    private const double EventImageWindowSeconds = 0.25;
    private const int PendingImageLimit = 6;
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
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _traceWriter = new(1, 1);
    private readonly HashSet<string> _imageSlots = [];
    private readonly HashSet<long> _noteSlots = [];
    private readonly Queue<(string Kind, FrameSnapshot Frame)> _imageQueue = new();
    private bool _imagePumpRunning;
    private int _traceLines;
    private int _noteLines;
    private int _eventImages;
    private readonly string _tracePath = Path.Combine(directory,
        $"rhythm-trace-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");

    public void Observe(FrameSnapshot frame)
    {
        lock (_gate)
        {
            if (_frames.Count > 0 && _frames.Last().Id == frame.Id) return;
            if (_frames.Count == MaximumImages) _frames.Dequeue();
            _frames.Enqueue(frame);
        }
    }

    /// <summary>Appends one decision line (with the session state that produced it) and, for key events, a frame.</summary>
    internal void Record(string kind, string detail, FrameSnapshot frame, RhythmSessionSnapshot session)
    {
        if (Interlocked.Increment(ref _traceLines) > MaximumTraceLines) return;
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                At = DateTimeOffset.Now,
                Kind = kind,
                Detail = detail,
                FrameId = frame.Id,
                FrameCapturedAt = frame.CapturedAt,
                Session = new
                {
                    session.TrackCount,
                    session.ActiveHolds,
                    session.ActiveHoldColors,
                    session.ActiveHoldKeys,
                    Tracks = session.Tracks.Select(track => new
                    {
                        track.Color, track.Kind, track.X, track.TailX, track.Y, track.Pressed,
                        track.HeadClipped, track.TailVisible, track.AgeMilliseconds
                    })
                }
            }, CompactJson);
            _ = Task.Run(() => AppendTraceAsync(line));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException) { }
        SaveEventImage(kind, frame);
    }

    /// <summary>Records what the recognizer actually returned for this frame, so recognition problems can be
    /// diagnosed from the trace alone instead of from a screenshot.</summary>
    internal void RecordNotes(IReadOnlyList<RhythmNote> notes, FrameSnapshot frame, RhythmSessionSnapshot session)
    {
        if (notes.Count == 0) return;
        lock (_gate)
        {
            if (_noteLines >= MaximumTraceLines) return;
            // Throttled to one line per 120 ms; the interesting part is how the tails evolve, not every frame.
            if (!_noteSlots.Add((long)(frame.SystemTimestamp.TotalMilliseconds / 120))) return;
            _noteLines++;
        }
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                At = DateTimeOffset.Now,
                Kind = "notes",
                FrameId = frame.Id,
                Notes = notes.Select(note => new
                {
                    note.Color, note.Kind, note.HeadX, note.TailX, note.Y,
                    note.HeadClipped, note.TailClipped, note.TailVisible, note.Segments
                }),
                Session = new
                {
                    session.TrackCount,
                    session.ActiveHolds,
                    session.ActiveHoldColors,
                    session.ActiveHoldKeys,
                    Tracks = session.Tracks.Select(track => new
                    {
                        track.Color, track.Kind, track.X, track.TailX, track.Y, track.Pressed,
                        track.HeadClipped, track.TailVisible, track.AgeMilliseconds
                    })
                }
            }, CompactJson);
            _ = Task.Run(() => AppendTraceAsync(line));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException) { }
    }

    private async Task AppendTraceAsync(string line)
    {
        await _traceWriter.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(_tracePath, line + Environment.NewLine, NoBom).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally { _traceWriter.Release(); }
    }

    private void SaveEventImage(string kind, FrameSnapshot frame)
    {
        if (kind is not ("hold-start" or "hold-release" or "tap-skip" or "note-late")) return;
        lock (_gate)
        {
            if (_eventImages + _imageQueue.Count >= MaximumEventImages) return;
            var slot = $"{kind}@{Math.Floor(frame.SystemTimestamp.TotalSeconds / EventImageWindowSeconds):F0}";
            if (!_imageSlots.Add(slot)) return;
            // Encoding a 1080p frame costs ~100 ms; keep a short backlog and drop the oldest instead of letting
            // the queue grow without bound or stalling the judgement loop.
            while (_imageQueue.Count >= PendingImageLimit) _imageQueue.Dequeue();
            _imageQueue.Enqueue((kind, frame));
            if (_imagePumpRunning) return;
            _imagePumpRunning = true;
        }
        _ = Task.Run(ImagePumpAsync);
    }

    private async Task ImagePumpAsync()
    {
        while (true)
        {
            (string Kind, FrameSnapshot Frame) item;
            lock (_gate)
            {
                if (_imageQueue.Count == 0) { _imagePumpRunning = false; return; }
                item = _imageQueue.Dequeue();
                _eventImages++;
            }
            var path = Path.Combine(directory,
                $"rhythm-{item.Kind}-{DateTimeOffset.Now:HHmmss-fff}-{item.Frame.Id}.png");
            try
            {
                Directory.CreateDirectory(directory);
                await Task.Run(() => SavePng(item.Frame, path)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    internal void SaveOnExit(TaskContext context, FrameSnapshot exitFrame,
        RhythmPageEvidence evidence, RhythmSessionSnapshot session)
    {
        FrameSnapshot[] frames;
        lock (_gate)
        {
            frames = _frames.ToArray();
            _frames.Clear();
        }
        _ = Task.Run(async () =>
        {
            await _writer.WaitAsync();
            try { await SaveAsync(frames, exitFrame, evidence, session, context); }
            finally { _writer.Release(); }
        });
    }

    public void Reset()
    {
        lock (_gate) _frames.Clear();
    }

    private async Task SaveAsync(FrameSnapshot[] frames, FrameSnapshot exitFrame,
        RhythmPageEvidence evidence, RhythmSessionSnapshot session, TaskContext context)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            var exitId = $"rhythm-exit-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
            var selected = frames.TakeLast(MaximumImages).ToArray();
            var paths = new List<string>();
            for (var i = 0; i < MaximumImages; i++)
            {
                var path = Path.Combine(directory, $"{exitId}-{i + 1}.png");
                if (i < selected.Length)
                {
                    await Task.Run(() => SavePng(selected[i], path));
                    paths.Add(path);
                }
            }

            var jsonPath = Path.Combine(directory, exitId + ".json");
            var payload = new
            {
                SchemaVersion = 1,
                ExitId = exitId,
                SavedAt = now,
                Reason = "rhythm-page-gate-exit",
                Frame = new
                {
                    exitFrame.Id, exitFrame.CapturedAt, exitFrame.SystemTimestamp,
                    exitFrame.Width, exitFrame.Height, exitFrame.NativeWidth, exitFrame.NativeHeight,
                    exitFrame.ViewportVersion, exitFrame.ProcessId, WindowHandle = (long)exitFrame.WindowHandle,
                    exitFrame.ClientLeft, exitFrame.ClientTop
                },
                Gate = new
                {
                    evidence.PageHit, evidence.PauseHit, evidence.PauseScore,
                    evidence.PrimaryThreshold, evidence.FallbackThreshold, evidence.MinimumShapePixels,
                    Rows = evidence.Rows.Select(row => new
                    {
                        row.MarkerId, row.Color, row.MarkerScore, row.PrimaryMarkerHit,
                        row.FallbackShapeHit, row.MarkerHit, row.BadgeHit, row.RowHit,
                        Shape = new
                        {
                            row.Shape.Hit, row.Shape.ColorPixels, row.Shape.Area,
                            row.Shape.X, row.Shape.Y, row.Shape.Width, row.Shape.Height,
                            row.Shape.CenterX, row.Shape.CenterY, row.Shape.WhitePixels
                        },
                        Badges = row.Badges.Select(badge => new { badge.Id, badge.Score, badge.Hit })
                    })
                },
                Session = new
                {
                    session.TrackCount, session.ActiveHolds, session.ActiveHoldColors, session.ActiveHoldKeys,
                    Tracks = session.Tracks.Select(track => new
                    {
                        track.Color, track.Kind, track.X, track.TailX, track.Y,
                        track.Speed, track.Pressed, track.HeadClipped, track.TailClipped,
                        track.TailVisible, track.AgeMilliseconds
                    })
                },
                Trace = _tracePath,
                Screenshots = paths
            };
            var temporary = jsonPath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary,
                    JsonSerializer.Serialize(payload, JsonOptions), NoBom);
                File.Move(temporary, jsonPath, overwrite: true);
            }
            finally { TryDelete(temporary); }
            PruneOldExits(exitId);
            context.Log("音游退出调试图已保存：" + jsonPath + "（" + string.Join("、", paths)
                + "），判定追踪：" + _tracePath);
        }
        catch (Exception ex)
        {
            context.Log("音游退出调试图保存失败：" + ex.Message);
        }
    }

    private void PruneOldExits(string current)
    {
        try
        {
            var old = Directory.GetFiles(directory, "rhythm-exit-*.json")
                .Where(path => !string.Equals(Path.GetFileNameWithoutExtension(path), current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .Skip(2)
                .ToArray();
            foreach (var path in old)
            {
                var exitId = Path.GetFileNameWithoutExtension(path);
                TryDelete(path);
                for (var i = 1; i <= MaximumImages; i++)
                    TryDelete(Path.Combine(directory, $"{exitId}-{i}.png"));
            }
            foreach (var path in Directory.GetFiles(directory, "rhythm-trace-*.jsonl")
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal).Skip(3)) TryDelete(path);
            foreach (var path in Directory.GetFiles(directory, "rhythm-*.png")
                .Where(path => !Path.GetFileName(path).StartsWith("rhythm-exit-", StringComparison.Ordinal))
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(60)) TryDelete(path);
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
