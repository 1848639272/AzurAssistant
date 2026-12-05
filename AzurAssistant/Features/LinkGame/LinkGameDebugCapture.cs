using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;

namespace AzurAssistant.Features.LinkGame;

public sealed record LinkGameExitDiagnostics(
    string Stage,
    bool HasTakenControl,
    int PairsCleared,
    int LastObservedTileCount,
    int? CurrentTileCount,
    int LastObservedSelectedCount,
    int? CurrentSelectedCount,
    int FailedPairsCount,
    LinkGridGeometry? CachedGrid,
    LinkPair? PlannedPair,
    ClientPoint? LastBotClientPoint,
    IReadOnlyList<string> SelectedCells);

public interface ILinkGameDebugCapture
{
    void Observe(FrameSnapshot frame);
    void Reset();
    void SaveOnExit(TaskContext context, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        LinkGamePageEvidence gateEvidence, LinkGameExitDiagnostics diagnostics);
}

/// <summary>
/// Debug-mode evidence collector for 奇波好伙伴: keeps the last few frames while active and writes
/// PNG screenshots plus a JSON diagnostic report whenever a non-pointer-contention exit or deadlock occurs.
/// </summary>
public sealed class LinkGameDebugCapture(string directory) : ILinkGameDebugCapture
{
    private const int MaximumImages = 3;
    private const int MaximumRetainedExits = 5;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Encoding NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly object _gate = new();
    private readonly Queue<FrameSnapshot> _frames = new();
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

    public void Reset()
    {
        lock (_gate) _frames.Clear();
    }

    public void SaveOnExit(TaskContext context, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        LinkGamePageEvidence gateEvidence, LinkGameExitDiagnostics diagnostics)
    {
        FrameSnapshot[] frames;
        lock (_gate)
        {
            if (_frames.Count == 0 || _frames.Last().Id != exitFrame.Id)
            {
                if (_frames.Count == MaximumImages) _frames.Dequeue();
                _frames.Enqueue(exitFrame);
            }
            frames = _frames.ToArray();
            _frames.Clear();
        }

        _ = Task.Run(async () =>
        {
            await _writer.WaitAsync().ConfigureAwait(false);
            try { await SaveAsync(frames, exitFrame, reasonCode, reasonDetail, gateEvidence, diagnostics, context).ConfigureAwait(false); }
            finally { _writer.Release(); }
        });
    }

    private async Task SaveAsync(FrameSnapshot[] frames, FrameSnapshot exitFrame, string reasonCode, string reasonDetail,
        LinkGamePageEvidence gateEvidence, LinkGameExitDiagnostics diagnostics, TaskContext context)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            var exitId = $"linkgame-exit-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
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
                Session = new
                {
                    diagnostics.Stage,
                    diagnostics.HasTakenControl,
                    diagnostics.PairsCleared,
                    diagnostics.LastObservedTileCount,
                    diagnostics.CurrentTileCount,
                    diagnostics.LastObservedSelectedCount,
                    diagnostics.CurrentSelectedCount,
                    diagnostics.FailedPairsCount,
                    diagnostics.CachedGrid,
                    PlannedPair = diagnostics.PlannedPair is { } p ? new
                    {
                        First = $"({p.First.Row},{p.First.Col})",
                        Second = $"({p.Second.Row},{p.Second.Col})",
                        p.Turns,
                        p.ManhattanDistance
                    } : null,
                    diagnostics.LastBotClientPoint,
                    diagnostics.SelectedCells
                },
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
            context.Log($"连连看退出调试图已保存（原因={reasonDetail}）：{jsonPath}（{string.Join("、", paths)}）");
        }
        catch (Exception ex)
        {
            context.Log("连连看退出调试图保存失败：" + ex.Message);
        }
    }

    private void PruneOldExits(string current)
    {
        try
        {
            var old = Directory.GetFiles(directory, "linkgame-exit-*.json")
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
