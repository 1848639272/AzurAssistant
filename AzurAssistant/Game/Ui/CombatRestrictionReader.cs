using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

/// <summary>Reads the top-centre restriction banner immediately after a menu entry attempt.</summary>
public sealed class CombatRestrictionReader(PpOcrReader ocr)
{
    private static readonly PixelRegion MessageBand = new(640, 110, 640, 54);
    private static readonly Regex RestrictedEntry = new(
        @"^(?:当前(?:处于)?)?战斗(?:中|状态[下中]?)(?:暂时|暂)?(?:无法|不能|不可)" +
        @"(?:(?:进入|返回|打开|开启)[\p{IsCJKUnifiedIdeographs}]{1,16}|(?:使用|进行)(?:该功能|此功能|此操作|该操作))$",
        RegexOptions.NonBacktracking);

    public async Task<string?> ReadAsync(FrameSnapshot frame, CancellationToken token)
    {
        var blocks = await ocr.ReadAsync(frame, token, MessageBand, scale: 2);
        foreach (var block in blocks)
        {
            if (block.Confidence >= .80 && Math.Abs(block.X + block.Width / 2 - 960) <= 65 && IsRestriction(block.Text))
                return block.Text.Trim();
        }
        return null;
    }

    internal static bool IsRestriction(string text) =>
        RestrictedEntry.IsMatch(string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c))));
}
