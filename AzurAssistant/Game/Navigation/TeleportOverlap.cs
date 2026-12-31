using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Navigation;

// null 表示没有可靠的列表信号。列表存在时保留未读出的行，让调用方根据是否有指定目标决定。
internal sealed record TeleportOverlap(IReadOnlyList<TeleportOverlap.Row> Rows, bool HasTeleportIcon = false)
{
    internal sealed record Row(ClientPoint Point, string Text, NavigationTeleport? Node)
    {
        internal bool KnownOther => Text is "标记点" or "奇波对决";
    }

    internal Row? ForTarget(string targetId)
    {
        var matches = Rows.Where(r => r.Node?.Id == targetId).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal Row? Unambiguous => Rows.Count >= 2 && Rows.All(r => r.Node is not null || r.KnownOther)
        && Rows.Count(r => r.Node is not null) == 1 ? Rows.First(r => r.Node is not null) : null;

    private const string DividerId = "overlap-row-divider";

    internal static ClientPoint? FindAnchor(FrameSnapshot frame, TemplateCatalog templates, out bool hasTeleportIcon)
    {
        var icon = templates.MatchWithCandidate(frame, "overlap-teleport-icon", out var candidate);
        ClientPoint? anchor = null;
        if (candidate.Score >= .80)
        {
            var x = candidate.Center.X + 23;
            var y = candidate.Center.Y;
            templates.MatchWithCandidate(frame, DividerId, out var divider, new(x - 12, y - 24, 24, 48));
            if (divider.Score >= .75 && Math.Abs(divider.Center.X - x) <= 3 && Math.Abs(divider.Center.Y - y) <= 3)
                anchor = divider.Center;
            else if (icon is not null) anchor = new(x, y);
        }
        hasTeleportIcon = anchor.HasValue;
        return anchor ?? templates.Match(frame, DividerId)?.Center;
    }

    internal static async Task<TeleportOverlap?> ReadAsync(FrameSnapshot frame, TemplateCatalog templates, PpOcrReader ocr,
        IEnumerable<NavigationTeleport> teleports, CancellationToken token)
    {
        if (FindAnchor(frame, templates, out var hasTeleportIcon) is not { } origin) return null;

        var nodes = teleports.Where(t => !t.UsesHomePortal).ToArray();
        var rows = new List<Row>();
        // 未选中行相对于高亮行向右缩进约 10 px，背景也更透明，不能套用首行分隔线阈值。
        for (int direction = -1; direction <= 1; direction += 2)
        {
            for (var offset = direction < 0 ? 0 : 1; ; offset++)
            {
                token.ThrowIfCancellationRequested();
                var y = origin.Y + direction * offset * 54;
                if (y < 85 || y > frame.Height - 75)
                {
                    rows.Add(new(new(origin.X, y), "", null));
                    break;
                }
                var point = origin with { Y = y };
                if (offset != 0)
                {
                    templates.MatchWithCandidate(frame, DividerId, out var d, new(origin.X - 22, y - 23, 44, 46));
                    var aligned = Math.Abs(d.Center.Y - y) <= 3;
                    if ((!aligned || d.Score < .90) && !HasRowBand(frame, point)) break;
                    if (aligned && d.Score >= .40) point = d.Center;
                }
                var x = point.X + 6;
                var click = new ClientPoint(x + 75, point.Y);
                if (x + 200 > frame.Width || frame.DeferIfObscured(x - 46, point.Y - 22, 246, 45))
                {
                    rows.Add(new(click, "", null));
                    continue;
                }
                var roi = new PixelRegion(x, point.Y - 22, 200, 45);
                var label = nodes.FirstOrDefault(n => n.OverlapTemplate is { } key && templates.Match(frame, key, roi) is not null);
                if (label is not null)
                {
                    rows.Add(new(click, label.Name, label));
                    continue;
                }
                var words = await ocr.ReadAsync(frame, token, roi, 2);
                var text = words.Any(w => w.Confidence < .80 && w.Text.Any(char.IsLetterOrDigit))
                    ? "" : Letters(string.Concat(words.OrderBy(w => w.X).Select(w => w.Text)));
                var matches = nodes.Where(t => Letters(t.Name) == text).Take(2).ToArray();
                rows.Add(new(click, text, matches.Length == 1 ? matches[0] : null));
            }
        }
        return new(rows.OrderBy(r => r.Point.Y).ToArray(), hasTeleportIcon);
    }

    private static string Letters(string value) => string.Concat(value.Where(char.IsLetterOrDigit));

    private static bool HasRowBand(FrameSnapshot frame, ClientPoint axis)
    {
        int brighter = 0;
        for (int i = 15; i <= 135; i += 3)
        {
            var x = axis.X + i;
            if (x >= frame.Width) break;
            if (Light(axis.Y - 17) > Light(axis.Y - 24) + 20 &&
                Light(axis.Y + 17) > Light(axis.Y + 24) + 20) brighter++;

            int Light(int y)
            {
                var row = frame.Pixels.Span;
                var p = y * frame.Stride + x * 4;
                return (row[p] + 2 * row[p + 1] + row[p + 2]) / 4;
            }
        }
        return brighter >= 20;
    }
}
