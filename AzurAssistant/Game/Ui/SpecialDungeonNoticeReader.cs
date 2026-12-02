using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

/// <summary>Identifies the timed crisis-dungeon banner independently of its name, portrait and countdown.</summary>
public sealed class SpecialDungeonNoticeReader(TemplateCatalog templates)
{
    public bool IsVisible(FrameSnapshot frame) => Locate(frame).HasValue;

    public System.Drawing.Rectangle? Locate(FrameSnapshot frame)
    {
        if (frame.Width != FrameNormalizer.ReferenceWidth || frame.Height != FrameNormalizer.ReferenceHeight) return null;
        var timer = templates.Match(frame, "special-dungeon-notice-timer");
        if (timer is null) return null;
        // Both labels move with the timer as the banner slides in from the left.
        if (!Aligned(templates.Match(frame, "special-dungeon-notice-badge"), timer.Center, 35, -71)
            && !Aligned(templates.Match(frame, "special-dungeon-notice-prompt"), timer.Center, 8, 41)) return null;
        return System.Drawing.Rectangle.Intersect(new(0, 0, frame.Width, frame.Height),
            new(timer.Center.X - 150, timer.Center.Y - 89, 418, 145));
    }

    private static bool Aligned(TemplateMatch? match, ClientPoint timer, int dx, int dy) =>
        match is not null && Math.Abs(match.Center.X - timer.X - dx) <= 3 && Math.Abs(match.Center.Y - timer.Y - dy) <= 3;
}
