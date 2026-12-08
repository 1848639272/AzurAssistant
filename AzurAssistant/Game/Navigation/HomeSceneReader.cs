using System.IO;
using AzurAssistant.Contracts;
using AzurAssistant.Game.Interaction;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

internal sealed class HomeSceneReader(PpOcrReader ocr, InteractionAssets interaction)
{
    internal const string MapId = "701001";
    private readonly TemplateCatalog _home = new(Path.Combine(AppContext.BaseDirectory, "assets", "home-seeds"));
    private readonly TemplateCatalog _portal = new(Path.Combine(AppContext.BaseDirectory, "assets", "tracked-teleport"));

    internal bool HasHud(FrameSnapshot frame) => _home.Match(frame, "home-hud") is not null
        || interaction.FindOptional(frame, "home-leave-label") is not null;

    internal ClientPoint? FindPortalConfirmation(FrameSnapshot frame) => _portal.Match(frame, "enter-home") is not null
        ? _portal.Match(frame, "confirm")?.Center : null;

    internal async Task<bool> HasHudAsync(FrameSnapshot frame, CancellationToken token)
    {
        if (HasHud(frame)) return true;
        var area = new PixelRegion(1735, 668, 142, 155);
        foreach (var preprocessing in new[] { OcrPreprocessing.WhiteText, OcrPreprocessing.Original })
        {
            var labels = await ocr.ReadAsync(frame, token, area, 2, preprocessing);
            if (labels.Any(line => AlignedLabel(line, "家园中枢", 'G', 675, 704))
                && labels.Any(line => AlignedLabel(line, "离开家园", 'H', 784, 818))) return true;
        }
        return false;

        static bool AlignedLabel(TextRegion line, string expected, char shortcut, int top, int bottom)
        {
            var y = line.Y + line.Height / 2;
            return line.Confidence >= .75 && y >= top && y <= bottom
                && string.Concat(line.Text.Where(char.IsLetterOrDigit)).TrimEnd(shortcut) == expected;
        }
    }
}
