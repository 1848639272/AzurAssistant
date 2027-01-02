using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.StartJourney;

public enum JourneyPage { Unknown, Start, InGame, LoginReward, MonthlyPending, Reward, Menu, UpdatePrompt, Updating, RestartPrompt, PossibleGiftReward, HardwareWarning, MailNotice }
public sealed record JourneyObservation(JourneyPage Page, ClientPoint? StartPoint = null,
    ClientPoint? ClaimPoint = null, int? ClaimCardIndex = null, IReadOnlyList<int>? ClaimedCards = null,
    bool LoginRewardComplete = false, ClientPoint? ClosePoint = null, ClientPoint? ConfirmPoint = null,
    double? InitialPageScore = null, IReadOnlyList<int>? BatchCards = null);
public interface IJourneyRecognizer
{
    Task<JourneyObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, FrameSnapshot? giftPanel = null);
}

public sealed class StartJourneyRecognizer(ImageTemplate ageRating, JourneySettings settings,
    Func<FrameSnapshot, CancellationToken, Task<JourneyPage>> readGamePage, JourneyRewardRecognizer? rewards = null,
    JourneyUpdateRecognizer? updates = null, PpOcrReader? ocr = null,
    TemplateCatalog? dailyTemplates = null) : IJourneyRecognizer, IDisposable
{
    public void Dispose() { }
    public async Task<JourneyObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token, FrameSnapshot? giftPanel = null)
    {
        if (frame.Width != settings.ReferenceWidth || frame.Height != settings.ReferenceHeight)
            throw new InvalidOperationException("进入游戏功能当前仅支持 1920×1080 客户区。");
        token.ThrowIfCancellationRequested();
        if (ocr is not null && MayShowHardwareWarning(frame))
        {
            // 硬件提示的正文也会提及更新和重启。必须同时核对标题和“继续游戏”按钮文案，仅在两者均确认后才返回按钮位置。
            var title = await FindLabelAsync(new(539, 411, 173, 68), "硬件兼容性提示");
            var button = await FindLabelAsync(new(1180, 625, 136, 93), "继续游戏");
            if (title is not null && button is { } continuePoint) return new(JourneyPage.HardwareWarning, ConfirmPoint: continuePoint);
            if (title is not null || button is not null) return new(JourneyPage.Unknown);
        }
        if (updates is not null && await updates.ObserveAsync(frame, token) is { } update) return update;
        // 重要邮件通知会遮住登录奖励和大世界。只复用圆形关闭图标，限定通知区域并核对两处文案。
        if (!frame.IsJapaneseClient && ocr is not null &&
            dailyTemplates?.Match(frame, "home-reward-close", new PixelRegion(1440, 280, 80, 80)) is { } close &&
            await FindLabelAsync(new(797, 356, 195, 47), "收到新邮件", mailNotice: true) is not null)
        {
            return await FindLabelAsync(new(1122, 603, 109, 41), "前往查看", mailNotice: true) is not null
                ? new(JourneyPage.MailNotice, ClosePoint: close.Center)
                : new(JourneyPage.Unknown);
        }
        var reward = rewards?.Observe(frame);
        if (reward is not null && (giftPanel is null || reward.Page != JourneyPage.Unknown)) return reward;
        var roi = settings.AgeSearch;
        var match = OpenCvTemplateMatcher.Match(frame, ageRating, new PixelRegion(roi[0], roi[1], roi[2], roi[3]));
        if (match.Score >= settings.AgeThreshold)
            return reward ?? new JourneyObservation(JourneyPage.Start,
                new ClientPoint(settings.StartClick[0], settings.StartClick[1]), InitialPageScore: match.Score);
        var gamePage = await readGamePage(frame, token);
        if (gamePage is JourneyPage.InGame or JourneyPage.Menu) return reward ?? new(gamePage, InitialPageScore: match.Score);
        if (giftPanel is not null && rewards?.FindSpecialGiftBlank(frame, giftPanel) is { } blank)
            return new(JourneyPage.PossibleGiftReward, ClosePoint: blank);
        return reward ?? new(JourneyPage.Unknown, InitialPageScore: match.Score);

        async Task<ClientPoint?> FindLabelAsync(PixelRegion region, string text, bool mailNotice = false)
        {
            var lines = await ocr!.ReadAsync(frame, token, region, scale: mailNotice ? 2 : 1);
            foreach (var line in lines)
            {
                var label = string.Concat(line.Text.Where(c => !char.IsWhiteSpace(c)));
                if (mailNotice) label = label.TrimEnd('!', '！');
                if (line.Confidence >= (mailNotice ? 0.90 : 0.85) && label == text)
                    return new ClientPoint((int)Math.Round(line.X + line.Width / 2), (int)Math.Round(line.Y + line.Height / 2));
            }
            return null;
        }
    }

    private static bool MayShowHardwareWarning(FrameSnapshot frame)
    {
        // 归一化弹窗两侧浅色留白，长标题墨迹伸出普通“提示”范围，单按钮文字位于右下偏中。
        var pixels = frame.Pixels.Span;
        for (int y = 480; y <= 600; y += 40)
            if (!LightPanel(pixels, y * frame.Stride + 540 * 4) ||
                !LightPanel(pixels, y * frame.Stride + 1380 * 4)) return false;

        static bool LightPanel(ReadOnlySpan<byte> pixels, int i) =>
            pixels[i] >= 190 && pixels[i + 1] >= 190 && pixels[i + 2] >= 190;
        var dark = 0;
        for (int y = 426; y < 474; y += 2)
        for (int x = 605; x < 670; x += 2)
            if (pixels[y * frame.Stride + x * 4 + 1] < 110 && ++dark >= 18) return true;
        // 标题不完整时，按钮区仍可用于阻止点穿，不足以确认硬件提示。
        var bright = 0;
        for (int y = 630; y < 686; y += 2)
        for (int x = 1210; x < 1280; x += 2)
            if (pixels[y * frame.Stride + x * 4 + 1] >= 246 && ++bright >= 24) return true;
        return false;
    }
}
