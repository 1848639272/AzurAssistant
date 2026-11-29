using AzurAssistant.Contracts;

namespace AzurAssistant.Game.Ui;

internal static class RewardLayers
{
    private const int MaxLayers = 12;
    private static readonly DailyPage[] Overlays = [DailyPage.MailReward, DailyPage.PassLevelUp, DailyPage.PassReward,
        DailyPage.PassSpecialReward, DailyPage.ShopReward];

    // Claiming stays with the caller. Only confirmed dismissal controls can be pressed here.
    public static async Task<ObservedUi> DismissRewardLayersAsync(this UiNavigator nav, ObservedUi current,
        string step, CancellationToken token, bool allowRetry = false,
        Func<ObservedUi, CancellationToken, Task<bool>>? accept = null, params DailyPage[] pages)
    {
        DailyPage[] destinations = [.. Overlays, .. pages];
        for (var layer = 1; layer <= MaxLayers; layer++)
        {
            var source = current;
            var (target, offset) = source.Ui.Page switch
            {
                DailyPage.MailReward => ("mail-dismiss", 80),
                DailyPage.PassLevelUp => ("level-title", 215),
                DailyPage.PassReward => ("reward-dismiss", 80),
                DailyPage.PassSpecialReward => ("special-dismiss", -100),
                DailyPage.ShopReward => ("reward-dismiss", 0),
                _ => throw new UiStepException("未确认可关闭的奖励展示")
            };
            FrameSnapshot? changed = null;
            async Task<bool> NextLayerOrResult(ObservedUi next, CancellationToken ct)
            {
                if (next.Ui.Page != source.Ui.Page)
                    return Overlays.Contains(next.Ui.Page) || accept is null || await accept(next, ct);
                if (nav.ReturnedFromShowcaseSince(source.Frame)) return true;
                if (source.Ui.Page is not (DailyPage.MailReward or DailyPage.PassReward or DailyPage.ShopReward)
                    || !ItemCardsChanged(source.Frame, next.Frame)) { changed = null; return false; }
                // A changed item layout must persist in a second observation after the usual settling time.
                var stable = changed is not null && changed.SameViewport(next.Frame) && !ItemCardsChanged(changed, next.Frame);
                changed = next.Frame;
                return stable;
            }
            current = await nav.TransitionAsync(current, target, layer == 1 ? step : $"{step}（第 {layer} 层）",
                token, offsetY: offset, allowRetry: allowRetry, accept: NextLayerOrResult, pages: destinations);
            if (pages.Contains(current.Ui.Page)) return current;
        }
        throw new UiStepException($"连续关闭 {MaxLayers} 层奖励后仍有展示，已停止");
    }

    // The item strip in the regular 1080p "obtained" panel uses centered, evenly spaced cards.
    // Compare only card art/counts; a moving backdrop or the rays around the cards are not a new reward.
    internal static bool ItemCardsChanged(FrameSnapshot a, FrameSnapshot b)
    {
        if (!a.SameClientSurface(b) || a.Width != 1920 || a.Height != 1080
            || a.Pixels.Length < a.Stride * a.Height || b.Pixels.Length < b.Stride * b.Height) return false;
        var oldPixels = a.Pixels.Span;
        var newPixels = b.Pixels.Span;
        for (var center = 960 - 5 * 84; center <= 960 + 5 * 84; center += 84)
        {
            var oldCard = HasCard(oldPixels, a.Stride, center);
            var newCard = HasCard(newPixels, b.Stride, center);
            if (oldCard != newCard) return true;
            if (!oldCard) continue;
            var changed = 0;
            for (var y = 486; y < 578; y += 4)
            for (var x = center - 40; x <= center + 40; x += 4)
                if (Different(oldPixels, newPixels, y * a.Stride + x * 4)) changed++;
            if (changed >= 45) return true;
            changed = 0;
            for (var y = 595; y <= 614; y += 2)
            for (var x = center - 23; x <= center + 23; x += 2)
                if (Different(oldPixels, newPixels, y * a.Stride + x * 4)) changed++;
            if (changed >= 16) return true;
        }
        return false;
    }

    private static bool HasCard(ReadOnlySpan<byte> pixels, int stride, int center)
    {
        // A card has a horizontal rarity stripe above its dark quantity band on both sides of the number.
        ReadOnlySpan<int> probes = [-44, -32, 32, 44];
        foreach (var dx in probes)
        {
            var x = (center + dx) * 4;
            var stripe = 588 * stride + x;
            var band = 605 * stride + x;
            if (Math.Max(pixels[band], Math.Max(pixels[band + 1], pixels[band + 2])) >= 140
                || Math.Max(pixels[stripe] - pixels[band], Math.Max(pixels[stripe + 1] - pixels[band + 1],
                    pixels[stripe + 2] - pixels[band + 2])) < 48) return false;
        }
        return true;
    }

    private static bool Different(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int offset) =>
        Math.Abs(a[offset] - b[offset]) >= 40 || Math.Abs(a[offset + 1] - b[offset + 1]) >= 40
        || Math.Abs(a[offset + 2] - b[offset + 2]) >= 40;
}
