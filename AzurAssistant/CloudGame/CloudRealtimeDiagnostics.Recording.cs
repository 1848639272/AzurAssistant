using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.Realtime;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Navigation;
using AzurAssistant.UI;
using AzurAssistant.Vision;

namespace AzurAssistant.CloudGame;

/// <summary>Recording and analysing what upstream's recognizer saw: pickup rows, tool activity, egg pages, the wrapping recognizer.</summary>
internal sealed partial class CloudRealtimeDiagnostics
{
    private async Task RecordAsync(FrameSnapshot frame, RealtimeObservation o, bool readPickup, Recorder r, CancellationToken token)
    {
        var now = Now;
        var templates = _templates.Value;
        if (templates is null || frame.Width != 1920 || frame.Height != 1080) return;

        if (o.Page == RealtimePage.World && now - _lastHud >= HudSampleGap)
        {
            _lastHud = now;
            lock (_gate)
                foreach (var id in HudIds)
                {
                    if (!_hud.TryGetValue(id, out var list)) _hud[id] = list = [];
                    list.Add(templates.Score(frame, id));
                }
        }
        if (o.Page == RealtimePage.Unknown)
        {
            // Story controls with only one of the two buttons recognised: the assist will not click.
            var hits = DialogueIds.Count(id => templates.Score(frame, id) >= templates.Threshold(id));
            if (hits == 1)
            {
                lock (_gate) { _interval.PartialDialogue++; _total.PartialDialogue++; }
                TrySample(frame, "dialogue-partial", positive: false);
            }
            return;
        }
        if (o.Page != RealtimePage.World || !readPickup || r.Assets.FindInteractKey(frame) is not { } key) return;
        lock (_gate) { _interval.Prompts++; _total.Prompts++; }
        if (o.Pickup is { } item)
        {
            Count($"按 F（{KindName(item.Kind)}）");
            bool first;
            lock (_gate) first = _seenNames.Add(item.Name);
            if (first)
            {
                Log($"实时辅助识别记录：新物品「{item.Name}」（{KindName(item.Kind)}），白名单允许，已交给上游按 F");
                TrySample(frame, "ok-" + SafeName(item.Name), positive: true);
            }
            return;
        }
        if (!o.PickupBlocked) return;
        // Upstream refused this row; find out why (rate-limited: icon search and one OCR of the name).
        var analysisKey = $"{key.Center.Y / 10}";
        if (analysisKey == _lastAnalysisKey && now - _lastAnalysis < AnalysisGap) return;
        _lastAnalysisKey = analysisKey;
        _lastAnalysis = now;
        var (outcome, name, detail, sample) = await AnalyseAsync(frame, key, r, token);
        Count(outcome);
        bool firstName;
        lock (_gate) firstName = _seenNames.Add(outcome + "|" + name);
        if (firstName) Log($"实时辅助识别记录：{outcome}{(name.Length > 0 ? $"「{name}」" : "")}；{detail}");
        if (sample) TrySample(frame, outcome switch { "名字读不出" => "name-unread", "图标认不出" => "icon-unknown", _ => "not-allowed" }, positive: false);
    }

    private async Task<(string Outcome, string Name, string Detail, bool Sample)> AnalyseAsync(FrameSnapshot frame, TemplateMatch key,
        Recorder r, CancellationToken token)
    {
        var a = r.Assets;
        var row = new PixelRegion(a.IconSearchX, key.Center.Y - a.RowHeight / 2, a.IconSearchWidth, a.RowHeight);
        if (a.Find(frame, "talk-icon", row) is not null) return ("对话或其他交互（按设计不拾取）", "", $"F 键 ({key.Center.X},{key.Center.Y})", false);
        if (a.HasAdditionalHud && a.Find(frame, "weave-interaction-icon", row) is not null) return ("编织交互（按设计不拾取）", "", $"F 键 ({key.Center.X},{key.Center.Y})", false);
        var icon = new[] { "pickup-icon", "mining-icon", "logging-icon" }
            .Select(id => (Id: id, Match: a.Find(frame, id, row))).FirstOrDefault(m => m.Match is not null);
        if (icon.Match is not { } found)
        {
            var scores = _templates.Value is { } t ? string.Join("，", new[] { "pickup-icon", "mining-icon", "logging-icon", "talk-icon" }
                .Select(id => $"{id} {OpenCvTemplateMatcher.Match(frame, Template(t, id), row).Score:0.000}")) : "";
            return ("图标认不出", "", $"F 键 ({key.Center.X},{key.Center.Y}) 得分 {key.Score:0.000}；这一行的图标得分：{scores}", true);
        }
        var region = new PixelRegion(found.Center.X + a.NameOffsetX, found.Center.Y - a.RowHeight / 2, a.NameWidth, a.RowHeight);
        var lines = await r.Ocr.ReadAsync(frame, token, region, 2);
        var name = string.Concat(lines.OrderBy(l => l.Y).ThenBy(l => l.X).Select(l => string.Concat(l.Text.Where(c => !char.IsWhiteSpace(c)))));
        var ocrText = lines.Count == 0 ? "OCR 没有读出文字" : "OCR：" + string.Join(" | ", lines.Select(l => $"「{l.Text}」置信度 {l.Confidence:0.00}"));
        if (!name.Any(char.IsLetterOrDigit)) return ("名字读不出", "", $"图标 {found.Center.X},{found.Center.Y}（{icon.Id}）；{ocrText}", true);
        if (r.AllowsPickup(name))
            return ("名字在白名单但上游未确认（置信度不足或结尾还有字）", name, $"{icon.Id}；{ocrText}", true);
        var (nearest, distance) = Nearest(name);
        var official = PickupAllowlistCatalog.Default.IsOfficial(name);
        var hint = official ? "白名单里有这个名字，但你在白名单设置里关掉了它" : nearest is null ? "白名单里没有相近的名字"
            : $"最接近的白名单名字「{nearest}」（差 {distance} 个字；只记录，不据此拾取）";
        // A name one or two characters from an allowlist entry is probably misread: worth a sample.
        return ("不在白名单", name, $"{icon.Id}；{ocrText}；{hint}", !official && distance is > 0 and <= 2);
    }

    private static ImageTemplate Template(CloudRealtimeTemplates t, string id) => t.All.First(e => e.Id == id).Template;

    private (string? Name, int Distance) Nearest(string name)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        foreach (var candidate in _catalogNames.Value)
        {
            var d = Levenshtein(name, candidate);
            if (d < bestDistance) { best = candidate; bestDistance = d; }
        }
        return best is not null && bestDistance <= Math.Max(1, best.Length / 2) ? (best, bestDistance) : (null, 0);
    }

    private static int Levenshtein(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }

    /// <summary>Records when upstream's tool-efficiency badge appears after an F press, or that it was still missing after 2 s.</summary>
    private void NoteToolActivity(FrameSnapshot frame, PickupKind kind, bool active)
    {
        var templates = _templates.Value;
        var label = templates?.Score(frame, "tool-efficiency-label") ?? double.NaN;
        var tool = templates?.Score(frame, kind == PickupKind.Logging ? "logging-active-tool" : "mining-active-tool") ?? double.NaN;
        string? line = null, sample = null;
        var now = Now;
        lock (_gate)
        {
            if (now - _toolLastCall > TimeSpan.FromSeconds(3))
            {
                _toolEpisodeStart = now;
                _toolSeen = _toolMissingLogged = false;
                _toolChecks = 0;
                _toolBestLabel = _toolBestTool = 0;
            }
            _toolLastCall = now;
            _toolChecks++;
            if (label > _toolBestLabel) _toolBestLabel = label;
            if (tool > _toolBestTool) _toolBestTool = tool;
            var elapsed = (now - _toolEpisodeStart).TotalSeconds;
            if (active && !_toolSeen)
            {
                _toolSeen = true;
                line = $"{KindName(kind)}：第 {_toolChecks} 次检查（{elapsed:0.0} 秒）看到工具效率标记（标记 {label:0.00}、工具 {tool:0.00}，门槛 0.85）";
                sample = "tool-seen";
            }
            else if (!active && !_toolSeen && !_toolMissingLogged && elapsed >= 1.8)
            {
                _toolMissingLogged = true;
                line = $"{KindName(kind)}：按 F 后 {elapsed:0.0} 秒仍未看到工具效率标记（{_toolChecks} 次检查，最高：标记 {_toolBestLabel:0.00}、工具 {_toolBestTool:0.00}，门槛 0.85）";
                sample = "tool-missing";
            }
        }
        if (line is not null) Log("实时辅助识别记录：" + line);
        if (sample is not null) TrySample(frame, sample, positive: sample == "tool-seen");
    }

    /// <summary>Records each change of the 「神秘的蛋」 reward page upstream reads (showcase, world, or not recognized).</summary>
    private void NoteEggPage(FrameSnapshot frame, EggPickupPage page)
    {
        var now = Now;
        bool changed;
        lock (_gate)
        {
            if (now - _eggLastCall > TimeSpan.FromSeconds(3)) _eggLastPage = null;
            _eggLastCall = now;
            changed = _eggLastPage != page;
            _eggLastPage = page;
        }
        if (!changed) return;
        var name = page switch { EggPickupPage.Showcase => "奖励展示", EggPickupPage.World => "已回到大世界", _ => "未认出" };
        Log($"实时辅助识别记录：神秘的蛋奖励画面：{name}");
        if (page != EggPickupPage.World) TrySample(frame, page == EggPickupPage.Showcase ? "egg-showcase" : "egg-unknown", positive: page == EggPickupPage.Showcase);
    }
    /// <summary>Passes every call to upstream's recognizer and records what came back.</summary>
    private sealed class Recorder(CloudRealtimeDiagnostics owner, IRealtimeRecognizer inner, PpOcrReader ocr, InteractionAssets assets) : IRealtimeRecognizer
    {
        public PpOcrReader Ocr => ocr;
        public InteractionAssets Assets => assets;
        public bool AllowsPickup(string name) => inner.AllowsPickup(name);
        public Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) => inner.ObserveAsync(frame, token);
        public Task<RealtimeObservation> ObserveDialogueControlAsync(FrameSnapshot frame, CancellationToken token)
            => inner.ObserveDialogueControlAsync(frame, token);

        // Interface members with default bodies: every one must reach upstream's recognizer, or the defaults (false / Unknown)
        // would silently change the assist (no tool badge, no egg showcase, no fresh-frame recheck).
        Task<TeleportOverlap?> IRealtimeRecognizer.ReadTeleportListAsync(FrameSnapshot frame, CancellationToken token)
            => inner.ReadTeleportListAsync(frame, token);
        public bool ReconfirmsSelection(FrameSnapshot previous, FrameSnapshot current, PickupItem item)
            => inner.ReconfirmsSelection(previous, current, item);
        public Task<bool> ConfirmSelectionAsync(FrameSnapshot previous, FrameSnapshot current, PickupItem item, CancellationToken token)
            => inner.ConfirmSelectionAsync(previous, current, item, token);

        public bool IsToolActive(FrameSnapshot frame, PickupKind kind)
        {
            var active = inner.IsToolActive(frame, kind);
            try { owner.NoteToolActivity(frame, kind, active); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { owner.Log($"实时辅助识别记录出错（不影响实时辅助）：{ex.Message}"); }
            return active;
        }

        public async Task<EggPickupPage> ReadEggPageAsync(FrameSnapshot frame, CancellationToken token)
        {
            var page = await inner.ReadEggPageAsync(frame, token);
            owner.NoteEggPage(frame, page);
            return page;
        }

        public async Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, bool autoTeleport,
            bool readDialogueText = true, bool readPickup = true)
        {
            var observation = await inner.ObserveAsync(frame, token, autoTeleport, readDialogueText, readPickup);
            owner.Track(frame, observation);
            // The record's own scores and OCR run beside the assist, never before it acts; frames own their pixels, so
            // they stay valid in the background. One record at a time; frames arriving meanwhile are only counted.
            if (Interlocked.CompareExchange(ref owner._recording, 1, 0) == 0)
                _ = Task.Run(async () =>
                {
                    try { await owner.RecordAsync(frame, observation, readPickup, this, token); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    { owner.Log($"实时辅助识别记录出错（不影响实时辅助）：{ex.GetType().Name}：{ex.Message}"); }
                    finally { Volatile.Write(ref owner._recording, 0); }
                }, CancellationToken.None);
            else owner.CountSkipped(observation);
            return observation;
        }
    }
}
