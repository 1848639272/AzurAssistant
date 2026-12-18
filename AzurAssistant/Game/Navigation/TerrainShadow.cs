using System.Diagnostics;
using System.IO;
using System.Globalization;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

// One bounded diagnostic worker per navigation session. No input, frame capture or navigation result sink.
internal sealed class TerrainShadow(TaskExecution execution, Action<string> log, ClientPoint center,
    IReadOnlyList<NavigationMap> maps)
{
    internal static TerrainShadow? Create(TaskContext context, INavigationRecognizer recognizer) =>
        context.Diagnostic is { } write && Environment.GetEnvironmentVariable("AZUR_TERRAIN_SHADOW") == "1"
            ? new(context.Execution, write, recognizer.Layout.MinimapCenter, recognizer.Maps) : null;

    private readonly Lazy<InteractionAssets> _hud = new(() =>
        InteractionAssets.Load(Path.Combine(AppContext.BaseDirectory, "assets", "realtime")));
    private readonly Lazy<TemplateCatalog> _titles = new(() => new(NavigationLayout.DirectoryPath));
    private readonly string[] _nodes = maps.SelectMany(m => m.Teleports).Where(t => !t.UsesHomePortal)
        .Select(t => t.TitleTemplate).Distinct().ToArray();
    private TerrainComparison? _comparison;
    private int _generation = -1;
    private int _skipped;
    private bool _disabled;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    // Drop the reference instead of mutating state that a previous worker may still own.
    internal void Reset() => Interlocked.Exchange(ref _comparison, null);

    internal async Task<NavigationObservation> ReadAsync(INavigationRecognizer recognizer,
        FrameSnapshot frame, string? step, CancellationToken token)
    {
        int generation = execution.Generation;
        var start = Stopwatch.GetTimestamp();
        NavigationObservation baseline;
        try { baseline = await recognizer.ObserveMinimapAsync(frame, token); }
        catch { Reset(); throw; }
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (!ReferenceEquals(frame, baseline.Frame) || token.IsCancellationRequested)
        {
            Reset();
            return baseline;
        }
        if (!Pending.IsCompleted)
        {
            Reset();
            _skipped++;
        }
        else if (!_disabled)
        {
            if (_generation != generation) Reset();
            _generation = generation;
            var trial = _comparison ??= new(center, maps);
            int skipped = _skipped;
            _skipped = 0;
            Pending = Task.Run(() => Compare(trial, baseline, generation, elapsed, step, skipped, token));
        }
        return baseline;
    }

    private void Compare(TerrainComparison trial, NavigationObservation baseline, int generation,
        TimeSpan elapsed, string? step, int skipped, CancellationToken token)
    {
        var frame = baseline.Frame;
        bool Current() => ReferenceEquals(Volatile.Read(ref _comparison), trial)
            && !token.IsCancellationRequested && execution.Generation == generation
            && execution.IsObservationCurrent(frame) && NavigationSession.Fresh(frame);
        try
        {
            if (!Current()) { Drop(); return; }
            var start = Stopwatch.GetTimestamp();
            var world = !baseline.IsInHome && _hud.Value.HasWorldHud(frame)
                && (baseline.Page == NavigationPage.World || baseline.Page == NavigationPage.Unknown && !Overlay(frame));
            var sample = trial.Compare(trial.Measure(frame, world, token), baseline);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!Current()) { Drop(); return; }
            var fix = baseline.Position;
            var fast = sample.Estimate;
            double? error = fast is not null && fix is not null && fast.SameMap(fix) ? fast.DistanceTo(fix) : null;
            log(string.Create(CultureInfo.InvariantCulture,
                $"地形旁路 step={step ?? "-"} frame={frame.Id} t={frame.SystemTimestamp.TotalMilliseconds:F1} " +
                $"viewport={frame.ViewportVersion} source=capture sourceVerified=false " +
                $"anchor={sample.AnchorId} ageMs={sample.AgeMs:F1} votes={sample.Support} path={sample.Reason} " +
                $"map={fix?.MapId} x={fix?.X:F3} y={fix?.Y:F3} " +
                $"shadowMap={fast?.MapId} sx={fast?.X:F3} sy={fast?.Y:F3} delta={error:F3} " +
                $"originalMs={elapsed.TotalMilliseconds:F3} shadowMs={ms:F3} dropped={skipped}"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Reset(); }
        catch (Exception error)
        {
            Reset();
            _disabled = true;
            try { log($"地形旁路已关闭：{error.GetType().Name}"); }
            catch { /* A diagnostic sink cannot fail the route. */ }
        }

        void Drop()
        {
            if (Interlocked.CompareExchange(ref _comparison, null, trial) == trial && !token.IsCancellationRequested)
                log(FormattableString.Invariant($"地形旁路 frame={frame.Id} path=invalidated originalMs={elapsed.TotalMilliseconds:F3} dropped={skipped}"));
        }
    }

    private bool Overlay(FrameSnapshot frame) =>
        NavigationRecognizer.HasAdventureTitle(_titles.Value, frame, _nodes)
        || _titles.Value.Match(frame, "world-map-title") is not null
        || _titles.Value.Match(frame, "world-map-title-compact") is not null;
}
