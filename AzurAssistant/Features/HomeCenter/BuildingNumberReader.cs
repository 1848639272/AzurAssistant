using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>Reads the four-column production list in normalized game coordinates.</summary>
internal sealed class BuildingNumberReader(TemplateCatalog templates, PpOcrReader ocr)
{
    private const int ListTop = 148;
    private const int ListBottom = 932;
    private const int RowPitch = 307;
    private static readonly string[] States = ["pile-ready", "pile-idle", "pile-working"];
    private static readonly string[] OrdinaryArt = ["bench", "starlight-mine", "orchard", "resonance", "pot",
        "furnace", "alchemy", "copper-mine", "forge", "elemental-stove", "feeder", "mill"];
    private readonly record struct Header(int Column, int Y, int Number);

    public async Task ReadAsync(FrameSnapshot frame, Dictionary<string, ClientPoint> targets, CancellationToken token)
    {
        var headers = FindHeaders(frame);
        if (headers.Count == 0) return;
        var first = headers[0];
        var firstNumber = first.Number - first.Column;
        // A ready-to-collect bubble can cover both the name and the number. Only extend the
        // numbering when the printed labels agree with each other on row pitch and column order.
        foreach (var header in headers)
        {
            var row = (int)Math.Round((header.Y - first.Y) / (double)RowPitch);
            if (header.Number != firstNumber + 4 * row + header.Column ||
                (header.Number - 1) % 4 != header.Column || Math.Abs(header.Y - first.Y - row * RowPitch) > 3) return;
        }
        foreach (var header in headers.OrderBy(h => h.Number))
            targets[$"building-no:{header.Number}"] = new(LabelX(header.Column), header.Y);
        var top = first.Y;
        while (top - RowPitch >= ListTop + 12) top -= RowPitch;
        for (var y = top; y < ListBottom; y += RowPitch)
        {
            var row = (y - first.Y) / RowPitch;
            for (var column = 0; column < 4; column++)
            {
                var number = firstNumber + row * 4 + column;
                if (number <= 0) continue;
                token.ThrowIfCancellationRequested();
                var numbered = headers.Count >= 2 || headers.Any(h => h.Number == number);
                await ReadCardAsync(frame, targets, number, column, y, numbered, token);
            }
        }
        if (targets.Keys.Any(k => k.StartsWith("building-checked:", StringComparison.Ordinal)))
            targets["shelf"] = new(450, 475);
    }

    private List<Header> FindHeaders(FrameSnapshot frame)
    {
        var headers = new List<Header>();
        for (var column = 0; column < 4; column++)
        for (var top = ListTop; top <= ListBottom - 24; top += 150)
        {
            var region = new PixelRegion(LabelX(column) - 30, top, 61, Math.Min(178, ListBottom - top));
            if (templates.Match(frame, "building-no", region) is not { } prefix ||
                headers.Any(h => h.Column == column && Math.Abs(h.Y - prefix.Center.Y) < 5)) continue;
            var number = ReadDigits(frame, prefix.Center);
            if (number > 0) headers.Add(new(column, prefix.Center.Y, number));
        }
        headers.Sort((a, b) => a.Y.CompareTo(b.Y));
        return headers;
    }

    private static int LabelX(int column) => 243 + (int)Math.Round(347.3 * column);

    internal static PixelRegion CardTitleRegion(ClientPoint label) => new(label.X - 29, label.Y + 14, 124, 28);

    private int ReadDigits(FrameSnapshot frame, ClientPoint prefix)
    {
        var ink = 255;
        var paper = 0;
        var pixels = frame.Pixels.Span;
        for (var y = prefix.Y - 9; y <= prefix.Y + 9; y += 2)
        for (var x = prefix.X - 22; x <= prefix.X + 21; x += 2)
        {
            var green = pixels[y * frame.Stride + x * 4 + 1];
            ink = Math.Min(ink, green);
            paper = Math.Max(paper, green);
        }
        if (paper - ink < 30) return 0;
        var threshold = ink + (paper - ink) * .37;
        var value = 0;
        var start = -1;
        var end = prefix.X + 24;
        for (var x = end + 1; x <= prefix.X + 120; x++)
        {
            var dark = 0;
            for (var y = prefix.Y - 9; y <= prefix.Y + 9; y++)
                if (pixels[y * frame.Stride + x * 4 + 1] < threshold) dark++;
            if (dark >= 2)
            {
                if (start < 0) start = x;
                end = x;
            }
            else if (start >= 0)
            {
                var digit = ReadDigit(frame, start, end, prefix.Y);
                if (digit < 0 || value == 0 && digit == 0) return 0;
                value = checked(value * 10 + digit);
                start = -1;
            }
            else if (x - end > 7) return value;
        }
        return 0;
    }

    private int ReadDigit(FrameSnapshot frame, int left, int right, int y)
    {
        var middle = (left + right) / 2;
        var search = new PixelRegion(middle - 12, y - 14, 25, 29);
        var best = 0d;
        var runnerUp = 0d;
        var result = -1;
        for (var digit = 0; digit <= 9; digit++)
        {
            if (templates.Match(frame, $"building-digit-{digit}", search) is not { } hit ||
                Math.Abs(hit.Center.X - middle) > 2 || Math.Abs(hit.Center.Y - y) > 2) continue;
            if (hit.Score <= best) { runnerUp = Math.Max(runnerUp, hit.Score); continue; }
            runnerUp = best;
            best = hit.Score;
            result = digit;
        }
        return best - runnerUp >= .035 ? result : -1;
    }

    private async Task ReadCardAsync(FrameSnapshot frame, Dictionary<string, ClientPoint> targets,
        int number, int column, int headerY, bool numbered, CancellationToken token)
    {
        var x = LabelX(column) + 60;
        var complete = headerY + 204 <= ListBottom;
        var platform = headerY + 151 < ListBottom && HasPlatform(frame, x, headerY);
        var state = complete ? States.FirstOrDefault(id => templates.Match(frame, id,
            new PixelRegion(x - 36, headerY + 156, 116, 48)) is not null) : null;
        if (!platform && state is null)
        {
            // The last row may be clipped just below its yield bubble, which hides the NO. label.
            var top = Math.Max(ListTop, headerY - 41);
            var height = Math.Min(ListBottom, headerY + 18) - top;
            if (height < 37 || templates.Match(frame, "building-yield-edge",
                new PixelRegion(x - 103, top, 59, height)) is null) return;
        }
        var label = new ClientPoint(LabelX(column), headerY);
        targets[numbered ? $"building-no:{number}" : "building-unbound"] = label;
        if (!numbered || !complete || !platform) return;
        var basket = templates.Match(frame, "pile-basket", new PixelRegion(x - 46, headerY + 114, 94, 50));
        var titleArea = CardTitleRegion(label);
        var pile = basket is not null || templates.Match(frame, "pile-name", titleArea) is not null;
        if (!pile)
        {
            if (state is null) return;
            var artwork = new PixelRegion(x-43, headerY+89, 89, 73);
            if (!OrdinaryArt.Any(kind => templates.Match(frame, "building-" + kind, artwork) is not null))
            {
                // New building types can be classified by a fully legible name without adding a picture.
                var text = await ocr.ReadAsync(frame,token,titleArea,3);
                if (text.Count != 1 || text[0] is not { } name
                    || name.Text.Length is < 2 or > 8 || !name.Text.All(c => c is >= '\u4e00' and <= '\u9fff')
                    || name.Confidence < .85 || name.X < titleArea.X || name.X > titleArea.X + 12)
                {
                    MarkOpen(targets, number, label, x, headerY);
                    return;
                }
                pile = name.Text == "孵化桩";
                if (!pile && name.Text.Any("孵化桩".Contains)) return;
            }
        }
        MarkOpen(targets, number, label, x, headerY);
        if (pile)
            targets[$"{state ?? "pile-unknown"}:{number}"] = basket?.Center ?? new(x, headerY + 142);
    }


    private static void MarkOpen(Dictionary<string, ClientPoint> targets, int number, ClientPoint label, int x, int headerY)
    {
        targets[$"building-checked:{number}"] = label;
        targets[$"building-open:{number}"] = new(x, headerY + 125);
    }

    private static bool HasPlatform(FrameSnapshot frame, int x, int y)
    {
        // All production buildings stand on an isometric grass tile. Empty grid cells do not.
        var pixels = frame.Pixels.Span;
        var greenSamples = 0;
        for (var dy = 103; dy <= 151; dy += 5)
        for (var dx = -90; dx <= 90; dx += 5)
        {
            var i = (y + dy) * frame.Stride + (x + dx) * 4;
            if (pixels[i+1] > pixels[i+2] + 4 && pixels[i+1] > pixels[i] + 18) greenSamples++;
        }
        return greenSamples >= 55;
    }
}
