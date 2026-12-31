using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Runtime;

namespace AzurAssistant.Features.Realtime;

public enum RealtimePage { Unknown, World, Dialogue, Map, TeleportDetail }
public enum DialogueAction { SkipArrow, ConfirmSummary, ConfirmPrompt, CheckLoginReminder }
public sealed record RealtimeObservation(RealtimePage Page, ClientPoint? SkipPoint = null,
    string DialogueText = "", PickupItem? Pickup = null, bool PickupBlocked = false,
    DialogueAction Action = DialogueAction.SkipArrow, ClientPoint? TeleportButton = null, string? TeleportTarget = null,
    bool LoginReminderChecked = false);

public interface IRealtimeRecognizer : IPickupSelection
{
    internal Task<TeleportOverlap?> ReadTeleportListAsync(FrameSnapshot frame, CancellationToken token) =>
        Task.FromResult<TeleportOverlap?>(null);
    RealtimeObservation? TrackedTeleportConfirmation(FrameSnapshot frame) => null;
    bool IsToolActive(FrameSnapshot frame, PickupKind kind) => false;
    bool AllowsPickup(string name) => true;
    Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token);
    Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, bool autoTeleport, bool readDialogueText = true, bool readPickup = true)
        => ObserveAsync(frame, token);
    Task<RealtimeObservation> ObserveDialogueControlAsync(FrameSnapshot frame, CancellationToken token)
        => ObserveAsync(frame, token);
}

public sealed class RealtimeRecognizer : IRealtimeRecognizer
{
    private readonly Lazy<TemplateCatalog> _tracked = new(() => new(Path.Combine(AppContext.BaseDirectory, "assets", "tracked-teleport")));
    public RealtimeObservation? TrackedTeleportConfirmation(FrameSnapshot frame)
    {
        if (frame.Width != _assets.Width || frame.Height != _assets.Height) return null;
        var ui = _tracked.Value;
        if ((ui.Match(frame,"nearby") ?? ui.Match(frame,"target")) is null || ui.Match(frame,"confirm") is not { } confirm) return null;
        return new(RealtimePage.TeleportDetail, TeleportButton: confirm.Center, TeleportTarget: "tracked-confirm");
    }
    private readonly PpOcrReader _ocr;
    private readonly InteractionAssets _assets;
    private readonly PickupRecognizer _pickup;
    private readonly Lazy<TemplateCatalog> _map = new(() => new(NavigationLayout.DirectoryPath));
    private static readonly Lazy<NavigationTeleport[]> Nodes = new(() => NavigationMapCatalog.Load(verifyFiles: false).Maps
        .SelectMany(map => map.Teleports).Where(node => !node.UsesHomePortal).ToArray());
    private readonly Lazy<string[]> _nodeTitles = new(() => Nodes.Value.Select(node => node.TitleTemplate).Distinct().ToArray());

    Task<TeleportOverlap?> IRealtimeRecognizer.ReadTeleportListAsync(FrameSnapshot frame, CancellationToken token) =>
        TeleportOverlap.ReadAsync(frame, _map.Value, _ocr, Nodes.Value, token);

    private string? _lastNodeTitle;
    private PixelRegion? _titleRegion;
    private byte[]? _previousTitlePixels;
    internal RealtimeRecognizer(PpOcrReader ocr, InteractionAssets assets, Func<PickupPreferences>? preferences = null)
    { _ocr = ocr; _assets = assets; _pickup = new(ocr, assets, preferences); }

    public static RealtimeRecognizer Load(PpOcrReader ocr, string? directory = null, Func<PickupPreferences>? preferences = null) =>
        new(ocr, InteractionAssets.Load(directory ?? Path.Combine(AppContext.BaseDirectory, "assets", "realtime")), preferences);

    public bool ReconfirmsSelection(FrameSnapshot previous, FrameSnapshot current, PickupItem item) => _pickup.ReconfirmsSelection(previous, current, item);
    public Task<bool> ConfirmSelectionAsync(FrameSnapshot previous, FrameSnapshot current, PickupItem item, CancellationToken token) =>
        _pickup.ConfirmSelectionAsync(previous, current, item, token);
    public Task<EggPickupPage> ReadEggPageAsync(FrameSnapshot frame, CancellationToken token) => _pickup.ReadEggPageAsync(frame, token);
    public bool IsToolActive(FrameSnapshot frame, PickupKind kind) => _pickup.IsToolActive(frame, kind);

    public bool AllowsPickup(string name) => _pickup.AllowsPickup(name);

    public Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
        => ObserveAsync(frame, token, false);

    public async Task<RealtimeObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, bool autoTeleport, bool readDialogueText = true, bool readPickup = true)
    {
        token.ThrowIfCancellationRequested();
        if (autoTeleport && frame.Width == _assets.Width && frame.Height == _assets.Height
            && _tracked.Value.Match(frame, "enter-home") is not null && _tracked.Value.Match(frame, "confirm") is { } home)
            return new(RealtimePage.TeleportDetail, TeleportButton: home.Center, TeleportTarget: "enter-home");
        if (autoTeleport && frame.Width == _assets.Width && frame.Height == _assets.Height
            && _tracked.Value.Match(frame,"go") is { } go && _tracked.Value.Match(frame,"tracking") is not null)
            return new(RealtimePage.TeleportDetail, TeleportButton: go.Center, TeleportTarget: "tracked-go");
        if (autoTeleport && frame.Width == _assets.Width && frame.Height == _assets.Height
            && NavigationRecognizer.HasAdventureTitle(_map.Value, frame, _nodeTitles.Value))
        {
            if (!_assets.HasTeleportHeader(frame))
                return new(_map.Value.Match(frame, "world-map-button") is not null ? RealtimePage.Map : RealtimePage.Unknown);
            var button = NavigationRecognizer.FindTeleportButton(_map.Value, frame);
            return new(RealtimePage.TeleportDetail, TeleportButton: button?.Center, TeleportTarget: button is null ? null : ReadNodeTitle(frame));
        }
        var control = FindDialogueControl(frame, token);
        if (readDialogueText && control is { Page: RealtimePage.Dialogue, Action: DialogueAction.SkipArrow })
            return control with { DialogueText = JoinText(await _ocr.ReadAsync(frame, token, _assets.DialogueTextRegion, 2)) };
        if (control is not null) return control;
        if (!_assets.HasWorldHud(frame)) return new(RealtimePage.Unknown);

        if (!readPickup) return new(RealtimePage.World);
        var result = await _pickup.ReadAsync(frame, token);
        return new(RealtimePage.World, Pickup: result.Candidate,
            PickupBlocked: result.Blocked);
    }

    private string? ReadNodeTitle(FrameSnapshot frame)
    {
        if (TitlePixelsUnchanged(frame) && _lastNodeTitle is not null)
            return _lastNodeTitle;
        string? title = null;
        double best = 0, second = 0;
        foreach (var id in _nodeTitles.Value)
        {
            if (_map.Value.Match(frame, id, out var score) is not { } match
                || !IsCompleteTitle(frame, _map.Value.GetMatchBounds(id, match))) continue;
            if (score > best) { second = best; best = score; title = id; }
            else second = Math.Max(second, score);
        }
        return _lastNodeTitle = best - second >= .04 ? title : null;
    }

    private bool TitlePixelsUnchanged(FrameSnapshot frame)
    {
        if (_titleRegion is null)
        {
            var regions = _nodeTitles.Value.Select(_map.Value.SearchRegion).ToArray();
            var left = regions.Min(r => r.X);
            var top = regions.Min(r => r.Y);
            // Include the suffix strip read by IsCompleteTitle as well as every candidate region.
            var right = Math.Min(frame.Width, regions.Max(r => r.X + r.Width) + 30);
            var bottom = regions.Max(r => r.Y + r.Height);
            _titleRegion = new(left, top, right - left, bottom - top);
        }
        var area = _titleRegion.Value;
        var stride = area.Width * 4;
        var unchanged = _previousTitlePixels is not null;
        _previousTitlePixels ??= new byte[stride * area.Height];
        for (var y = 0; y < area.Height; y++)
        {
            var current = frame.Pixels.Span.Slice((area.Y + y) * frame.Stride + area.X * 4, stride);
            var previous = _previousTitlePixels.AsSpan(y * stride, stride);
            if (current.SequenceEqual(previous)) continue;
            current.CopyTo(previous);
            unchanged = false;
        }
        return unchanged;
    }

    private static bool IsCompleteTitle(FrameSnapshot frame, PixelRegion bounds)
    {
        // A shorter destination name can exactly match the beginning of a longer one.
        // Another dark glyph on the light title strip rules out this candidate, including cached matches.
        var start = bounds.X + bounds.Width + 2;
        var end = Math.Min(start + 28, frame.Width);
        var pixels = frame.Pixels.Span;
        var inkColumns = 0;
        for (var x = start; x < end; x++)
        {
            var dark = 0;
            for (var y = bounds.Y + 5; y < bounds.Y + bounds.Height - 5; y++)
            {
                var i = y * frame.Stride + x * 4;
                if (pixels[i] + 2 * pixels[i + 1] + pixels[i + 2] < 4 * 145 && ++dark >= 2) break;
            }
            if (dark >= 2 && ++inkColumns >= 4) return false;
        }
        return true;
    }

    public Task<RealtimeObservation> ObserveDialogueControlAsync(FrameSnapshot frame, CancellationToken token)
        => Task.FromResult(FindDialogueControl(frame, token) ?? new RealtimeObservation(RealtimePage.Unknown));

    private RealtimeObservation? FindDialogueControl(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (frame.Width != _assets.Width || frame.Height != _assets.Height) return new(RealtimePage.Unknown);
        var summary = _assets.Find(frame, "dialogue-summary-title");
        var summaryConfirm = _assets.Find(frame, "dialogue-summary-confirm");
        if (summary is not null)
        {
            if (_assets.HasSummaryReminder)
            {
                // The original title search starts at y=320 with a 36px template. The higher title
                // belongs to the layout with a required reminder, even while its row is fading.
                var label = _assets.Find(frame, "dialogue-summary-reminder-label");
                if (summary.Center.Y < 338 || label is not null)
                {
                    summaryConfirm ??= _assets.Find(frame, "dialogue-summary-confirm-hover");
                    if (label is null || summaryConfirm is null) return new(RealtimePage.Unknown);
                    var skipButton = summaryConfirm.Center with { X = summaryConfirm.Center.X + 90 };
                    return ReadReminder(frame, "剧情梗概", skipButton, DialogueAction.ConfirmSummary);
                }
            }
            var point = summaryConfirm is not null ? summaryConfirm.Center with { X = summaryConfirm.Center.X + 90 } :
                ButtonFromEdge(frame, "dialogue-summary-continue", "dialogue-summary-skip-edge", 878, -9, -112);
            if (point is not null) return new(RealtimePage.Dialogue, point, "剧情梗概", Action: DialogueAction.ConfirmSummary);
        }

        var question = _assets.Find(frame, "dialogue-prompt-question");
        var promptConfirm = _assets.Find(frame, "dialogue-prompt-confirm")
            ?? (question is not null && _assets.Version != "1.1" ? _assets.Find(frame, "dialogue-prompt-confirm-hover") : null);
        if (question is not null)
        {
            var point = promptConfirm is not null ? promptConfirm.Center with { X = promptConfirm.Center.X + 68 } :
                ButtonFromEdge(frame, "dialogue-prompt-cancel", "dialogue-prompt-confirm-edge", 422, -12, -59);
            return point is { } confirm ? ReadPrompt(frame, question.Center, confirm) : new(RealtimePage.Unknown);
        }
        if (promptConfirm is not null)
            return new(RealtimePage.Unknown);

        if (summary is null && summaryConfirm is null && _assets.HasToolActivity && _assets.Find(frame, "narration-play-controls") is not null
            && _assets.Find(frame, "narration-skip") is { } narration)
            return new(RealtimePage.Dialogue, narration.Center);
        var auto = _assets.Find(frame, "dialogue-auto");
        var skip = _assets.HasLoginReminder ? _assets.Find(frame, "dialogue-skip-label") : null;
        if (_assets.HasLoginReminder)
            auto ??= _assets.Find(frame, "dialogue-auto-label");
        if (summary is null && summaryConfirm is null && auto is not null && skip is not null)
            return new(RealtimePage.Dialogue, skip.Center);

        if (frame.IsJapaneseClient && _assets.HasLoginReminder)
        {
            var jpTitle = _assets.FindOptional(frame, "dialogue-jp-summary-title");
            var jpConfirm = _assets.FindOptional(frame, "dialogue-jp-summary-confirm");
            if (jpTitle is not null)
            {
                var point = jpConfirm?.Center ??
                    ButtonFromEdge(frame, "dialogue-jp-summary-continue", "dialogue-summary-skip-edge", 878, -9, -112);
                if (point is not null)
                    return new(RealtimePage.Dialogue, point, "剧情梗概", Action: DialogueAction.ConfirmSummary);
            }
            if (jpTitle is not null || jpConfirm is not null) return new(RealtimePage.Unknown);
            auto ??= _assets.FindOptional(frame, "dialogue-jp-auto-label");
            skip ??= _assets.FindOptional(frame, "dialogue-jp-skip-label");
        }
        if (summary is not null || summaryConfirm is not null) return new(RealtimePage.Unknown);
        if (auto is not null && skip is not null) return new(RealtimePage.Dialogue, skip.Center);
        // Partial dialogue evidence blocks world interaction on this frame.
        return auto is not null || skip is not null ? new(RealtimePage.Unknown) : null;
    }

    private RealtimeObservation ReadPrompt(FrameSnapshot frame, ClientPoint question, ClientPoint confirm)
    {
        const string prompt = "是否确认跳过本段剧情";
        if (!_assets.HasLoginReminder)
            return new(RealtimePage.Dialogue, confirm, prompt, Action: DialogueAction.ConfirmPrompt);

        // The modal can move. Register the optional row against its question on this frame.
        var boxRegion = new PixelRegion(question.X - 218, question.Y + 20, 30, 30);
        var labelRegion = new PixelRegion(question.X - 190, question.Y + 20, 132, 31);
        var label = _assets.Find(frame, "dialogue-login-reminder-label", labelRegion);
        if (label is not null)
            return ReadReminder(frame, prompt, confirm, DialogueAction.ConfirmPrompt, boxRegion);
        if (IsBlankReminderRow(frame, question))
            return new(RealtimePage.Dialogue, confirm, prompt, Action: DialogueAction.ConfirmPrompt);
        return new(RealtimePage.Unknown);
    }

    private RealtimeObservation ReadReminder(FrameSnapshot frame, string prompt, ClientPoint confirm,
        DialogueAction action, PixelRegion? boxRegion = null)
    {
        var summary = action == DialogueAction.ConfirmSummary;
        var empty = _assets.FindReminderState(frame, summary ? "dialogue-summary-reminder-unselected" : "dialogue-login-reminder-unselected", boxRegion);
        var tick = _assets.FindReminderState(frame, summary ? "dialogue-summary-reminder-selected" : "dialogue-login-reminder-selected", boxRegion);
        if (empty is not null && tick is null)
            return new(RealtimePage.Dialogue, empty.Center, prompt, Action: DialogueAction.CheckLoginReminder);
        if (tick is not null && empty is null)
            return new(RealtimePage.Dialogue, confirm, prompt, Action: action, LoginReminderChecked: true);
        return new(RealtimePage.Unknown);
    }

    private static bool IsBlankReminderRow(FrameSnapshot frame, ClientPoint question)
    {
        // A light, unmarked strip matching the adjoining modal background is evidence of an absent option.
        var pixels = frame.Pixels.Span;
        for (var y = question.Y + 21; y <= question.Y + 49; y++)
        {
            var row = y * frame.Stride;
            var background = pixels[row + (question.X - 51) * 4 + 1];
            if (background < 185) return false;
            for (var x = question.X - 219; x < question.X - 57; x++)
                if (Math.Abs(pixels[row + x * 4 + 1] - background) > 12) return false;
        }
        return true;
    }

    // A pointer or hover animation may obscure the label. Verify both controls on this dialog before using its right edge.
    private ClientPoint? ButtonFromEdge(FrameSnapshot frame, string otherId, string edgeId, int spacingX, int spacingY, int inset)
    {
        if (!_assets.HasDialogueEdges) return null;
        var other = _assets.FindOptional(frame, otherId)?.Center;
        var edge = _assets.Find(frame, edgeId, allowInvertedContrast: true)?.Center;
        if (other is not { } left || edge is not { } right || Math.Abs(right.X - left.X - spacingX) > 7
            || Math.Abs(right.Y - left.Y - spacingY) > 7) return null;
        return new(right.X + inset, right.Y + 12);
    }

    private static string JoinText(IReadOnlyList<TextRegion> text) => string.Concat(text
        .Where(line => line.Confidence >= 0.7).OrderBy(line => line.Y).ThenBy(line => line.X)
        .Select(line => string.Concat(line.Text.Where(character => !char.IsWhiteSpace(character)))));

}
