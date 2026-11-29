using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

/// <summary>Identifies the timed crisis-dungeon banner independently of its name, portrait and countdown.</summary>
public sealed class SpecialDungeonNoticeReader(TemplateCatalog templates)
{
    public bool IsVisible(FrameSnapshot frame)
    {
        if (frame.Width != FrameNormalizer.ReferenceWidth || frame.Height != FrameNormalizer.ReferenceHeight) return false;
        var timer = templates.Match(frame, "special-dungeon-notice-timer");
        if (timer is null) return false;
        // Both labels move with the timer as the banner slides in from the left.
        return Aligned(templates.Match(frame, "special-dungeon-notice-badge"), timer.Center, 35, -71)
            || Aligned(templates.Match(frame, "special-dungeon-notice-prompt"), timer.Center, 8, 41);
    }

    private static bool Aligned(TemplateMatch? match, ClientPoint timer, int dx, int dy) =>
        match is not null && Math.Abs(match.Center.X - timer.X - dx) <= 3 && Math.Abs(match.Center.Y - timer.Y - dy) <= 3;
}
