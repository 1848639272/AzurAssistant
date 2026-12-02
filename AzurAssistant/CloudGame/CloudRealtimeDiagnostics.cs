using System.Diagnostics;
using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>
/// 「实时辅助识别记录」 (cloud mode only): how upstream's real-time recognition does on the video stream. It only looks:
/// every observation is returned unchanged and nothing is clicked.
/// </summary>
internal sealed partial class CloudRealtimeDiagnostics(CloudGameHost host, Func<bool> saveSamples, Action<string> log)
{
    private const int MaxSamples = 40;
    private const int MaxPositiveSamples = 15;
    private static readonly TimeSpan SampleGap = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HudSampleGap = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AnalysisGap = TimeSpan.FromSeconds(1.5);
    private static readonly string[] HudIds = ["world-menu", "world-hud", "world-chat-hud", "home-leave-label", "dungeon-exit-hud"];
    private static readonly string[] DialogueIds = ["dialogue-auto", "dialogue-skip", "dialogue-auto-label", "dialogue-skip-label"];

    private readonly object _gate = new();
    private readonly Lazy<CloudRealtimeTemplates?> _templates = new(() =>
    {
        try { return CloudRealtimeTemplates.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        { log(CloudLog.Prefix + $"实时辅助识别记录：无法读取模板（{ex.Message}），只记录计数"); return null; }
    });
    private readonly Lazy<string[]> _catalogNames = new(() =>
        PickupAllowlistCatalog.Default.Categories.Values.SelectMany(names => names).ToArray());

    private Counters _interval = new();
    private Counters _total = new();
    private readonly HashSet<string> _seenNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<double>> _hud = [];
    private TimeSpan _lastSample = TimeSpan.MinValue / 2;
    private TimeSpan _lastHud = TimeSpan.MinValue / 2;
    private TimeSpan _lastAnalysis = TimeSpan.MinValue / 2;
    private string _lastAnalysisKey = "";
    private int _samples, _positiveSamples;
    // Reaction: from the first frame showing a pickup prompt to the F press.
    private TimeSpan? _promptSince;
    private int _promptFrames;
    private string? _pressedName, _lastPickupName;
    private bool _pressed;
    private int _recording;
    // After F on a mine or tree, upstream waits for the small tool-efficiency badge (2 s to appear, else it gives up).
    // One "episode" per F press: calls closer than 3 s apart belong together.
    private TimeSpan _toolLastCall = TimeSpan.MinValue / 2, _toolEpisodeStart;
    private bool _toolSeen, _toolMissingLogged;
    private int _toolChecks;
    private double _toolBestLabel, _toolBestTool;
    // After picking up 「神秘的蛋」 upstream reads the reward showcase and clicks it away.
    private TimeSpan _eggLastCall = TimeSpan.MinValue / 2;
    private EggPickupPage? _eggLastPage;

    private void CountSkipped(RealtimeObservation o)
    {
        lock (_gate) { _interval.SkippedRecords++; _total.SkippedRecords++; }
    }

    private sealed class Counters
    {
        public readonly Dictionary<string, int> Pages = [];
        public readonly Dictionary<string, int> Outcomes = [];
        public readonly List<(double Total, double Decide, int Frames)> Reactions = [];
        public int Prompts, LockedDialogue, PartialDialogue, SkippedRecords;
        public void Add(Dictionary<string, int> map, string key) => map[key] = map.GetValueOrDefault(key) + 1;
    }

    /// <summary>
    /// Called synchronously for every observation; cheap. The prompt "episode" starts with the first frame that shows a
    /// pickup row (recognised or refused) and ends when the row is gone or another item takes over after a press.
    /// </summary>
    private void Track(FrameSnapshot frame, RealtimeObservation o)
    {
        var page = o.Page switch
        {
            RealtimePage.World => "大世界", RealtimePage.Dialogue => "剧情", RealtimePage.Map => "地图",
            RealtimePage.TeleportDetail => "传送详情", _ => "未知"
        };
        lock (_gate)
        {
            _interval.Add(_interval.Pages, page);
            _total.Add(_total.Pages, page);
            if (o.Page == RealtimePage.Dialogue && host.PointerLocked) { _interval.LockedDialogue++; _total.LockedDialogue++; }
            if (o.Pickup is { } seen) _lastPickupName = seen.Name;
            var prompt = o.Page == RealtimePage.World && (o.Pickup is not null || o.PickupBlocked);
            if (!prompt) { _promptSince = null; _promptFrames = 0; _pressed = false; _pressedName = null; return; }
            if (_pressed && o.Pickup is { } next && next.Name != _pressedName)
            { _promptSince = null; _promptFrames = 0; _pressed = false; _pressedName = null; }
            _promptSince ??= frame.SystemTimestamp;
            _promptFrames++;
        }
    }

    private void OnInteractPressed(FrameSnapshot frame)
    {
        lock (_gate)
        {
            if (_promptSince is not { } since || _pressed) return;
            _pressed = true;
            _pressedName = _lastPickupName;
            var now = Now;
            var reaction = ((now - since).TotalMilliseconds, (now - frame.SystemTimestamp).TotalMilliseconds, _promptFrames);
            _interval.Reactions.Add(reaction);
            _total.Reactions.Add(reaction);
        }
    }

    private static string Reactions(List<(double Total, double Decide, int Frames)> list)
    {
        if (list.Count == 0) return "";
        double P(IEnumerable<double> values, double q) { var s = values.Order().ToArray(); return s[Math.Min(s.Length - 1, (int)(q * s.Length))]; }
        var totals = list.Select(r => r.Total).ToArray();
        var first = list.Count(r => r.Frames <= 1);
        var second = list.Count(r => r.Frames == 2);
        return $"；拾取反应 {list.Count} 次（从截到提示到按下 F）：{P(totals, 0.5):0} / {P(totals, 0.95):0} / {totals.Max():0} 毫秒（中位 / 95% / 最大），"
            + $"第 1 帧就认出 {first} 次、第 2 帧 {second} 次、第 3 帧以后 {list.Count - first - second} 次；"
            + $"识别加发送 {P(list.Select(r => r.Decide), 0.5):0} 毫秒（中位）";
    }

    private static TimeSpan Now => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    public IRealtimeRecognizer Wrap(IRealtimeRecognizer inner, PpOcrReader ocr, InteractionAssets assets) => new Recorder(this, inner, ocr, assets);

    private void Log(string message) => log(CloudLog.Prefix + message);

    public void Begin()
    {
        lock (_gate)
        {
            _interval = new();
            _total = new();
            _seenNames.Clear();
            _hud.Clear();
            _samples = _positiveSamples = 0;
            _lastAnalysisKey = "";
            _promptSince = null; _promptFrames = 0; _pressed = false; _pressedName = null;
        }
        host.InteractPressed -= OnInteractPressed;
        host.InteractPressed += OnInteractPressed;
        if (host.LogDirectory is { } logs) _ = Task.Run(() => PruneSamples(Path.Combine(logs, "cloud")));
    }

    /// <summary>Saved frames kept at most; about 3 MB each, so the folder stays under roughly 350 MB.</summary>
    internal const int KeptSamples = 100;

    /// <summary>Keeps only the newest <see cref="KeptSamples"/> samples, so many runs on one day cannot fill the disk.</summary>
    private void PruneSamples(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var removed = CloudDiagnosticFrames.DeleteOldest(directory, "realtime-*.png", KeptSamples);
            if (removed > 0) Log($"实时辅助识别记录：保存的画面超过 {KeptSamples} 张，已删除最旧的 {removed} 张");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Writes the 30-second line, and on <paramref name="final"/> the run's totals.</summary>
    public void Report(bool final)
    {
        string? line, totals = null;
        lock (_gate)
        {
            line = Describe(_interval, "30 秒", includeHud: true);
            _interval = new();
            _hud.Clear();
            if (final) totals = Describe(_total, "本次运行合计", includeHud: false) + $"；保存疑难画面 {_samples} 张";
        }
        if (line is not null) Log("实时辅助识别（" + line);
        if (totals is not null) Log("实时辅助识别（" + totals);
    }

    private string? Describe(Counters c, string span, bool includeHud)
    {
        if (c.Pages.Count == 0) return null;
        var pages = string.Join("，", c.Pages.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}"));
        var text = $"{span}）：画面 {pages}；拾取提示 {c.Prompts} 帧";
        if (c.Outcomes.Count > 0) text += "（" + string.Join("，", c.Outcomes.OrderByDescending(o => o.Value).Select(o => $"{o.Key} {o.Value}")) + "）";
        if (c.LockedDialogue > 0) text += $"；剧情画面时鼠标处于锁定 {c.LockedDialogue} 帧（锁定中不点击）";
        if (c.PartialDialogue > 0) text += $"；剧情按钮只认出一半 {c.PartialDialogue} 帧";
        text += Reactions(c.Reactions);
        if (c.SkippedRecords > 0) text += $"；识别记录忙、只计数的帧 {c.SkippedRecords}";
        if (includeHud && _hud.Count > 0)
            text += "；大世界模板得分（最低/中位）：" + string.Join("，", _hud.Select(h =>
            {
                var sorted = h.Value.Order().ToArray();
                return $"{h.Key} {sorted[0]:0.000}/{sorted[sorted.Length / 2]:0.000}";
            }));
        return text;
    }

    private void Count(string outcome)
    {
        lock (_gate) { _interval.Add(_interval.Outcomes, outcome); _total.Add(_total.Outcomes, outcome); }
    }

    private static string KindName(PickupKind kind) => kind switch { PickupKind.Mining => "挖矿", PickupKind.Logging => "砍树", _ => "采集" };

    private static string SafeName(string name) => new(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).Take(12).ToArray());

    /// <summary>Saves the frame (UID blacked out) to logs\cloud\realtime-*.png: at most one per 5 s and 40 per run.</summary>
    private void TrySample(FrameSnapshot frame, string reason, bool positive)
    {
        if (!saveSamples() || host.LogDirectory is not { } logs) return;
        var now = Now;
        lock (_gate)
        {
            if (now - _lastSample < SampleGap || _samples >= MaxSamples || positive && _positiveSamples >= MaxPositiveSamples) return;
            _lastSample = now;
            _samples++;
            if (positive) _positiveSamples++;
        }
        var pixels = frame.Pixels.ToArray();
        var stride = frame.Stride;
        _ = Task.Run(() =>
        {
            try
            {
                var path = CloudDiagnosticFrames.Save(pixels, frame.Width, frame.Height, stride, logs, "realtime", reason);
                Log($"实时辅助识别记录：已保存画面 {Path.GetFileName(path)}（UID 已涂黑）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { Log($"实时辅助识别记录：保存画面失败：{ex.Message}"); }
        });
    }
}
