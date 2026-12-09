using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

public enum BuildingCardState { Unknown, Ready, Idle, Working }

public enum BuildingIdentitySource { Template, ListOcr, DetailPage }

public sealed record BuildingIdentity(string Name, bool IsHatchery, BuildingIdentitySource Source);

internal interface IBuildingCardReader
{
    BuildingCardState ReadCardState(FrameSnapshot frame, ClientPoint label);
    BuildingIdentity? TryIdentifyByTemplate(FrameSnapshot frame, ClientPoint label);
    Task<BuildingIdentity?> TryIdentifyByListOcrAsync(FrameSnapshot frame, ClientPoint label, CancellationToken token);
}

/// <summary>Reads the four-column production list in normalized game coordinates.</summary>
public sealed class BuildingNumberReader(TemplateCatalog templates, PpOcrReader ocr) : IBuildingCardReader
{
    internal static PixelRegion CardTitleRegion(ClientPoint label) => new(label.X - 29, label.Y + 14, 124, 28);
    private const int ListTop = 148;
    private const int ListBottom = 932;
    private const int RowPitch = 307;
    private static readonly (string Key, string Name)[] OrdinaryArt =
    [
        ("bench", "工作台"), ("starlight-mine", "星辉矿场"), ("orchard", "林果园"),
        ("resonance", "共鸣石台"), ("pot", "烹饪锅"), ("furnace", "熔炉"),
        ("alchemy", "炼金台"), ("copper-mine", "风铜矿场"), ("forge", "锻造铺"),
        ("elemental-stove", "元素石炉"), ("feeder", "饲养设施"), ("mill", "磨坊"),
        ("workshop", "工作室"), ("tannery", "制革铺"), ("weaving", "纺织铺"),
        ("smelter", "熔炼铺"), ("cooking", "料理铺")
    ];
    private readonly record struct Header(int Column, int Y, int Number);

    public void ReadLayout(FrameSnapshot frame, Dictionary<string, ClientPoint> targets)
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
                var numbered = headers.Count >= 2 || headers.Any(h => h.Number == number);
                ReadCardLayout(frame, targets, number, column, y, numbered);
            }
        }
        if (targets.Keys.Any(k => k.StartsWith("building-no:", StringComparison.Ordinal)))
            targets["shelf"] = new(450, 475);
    }

    public BuildingCardState ReadCardState(FrameSnapshot frame, ClientPoint label)
    {
        if (label.Y + 204 > ListBottom) return BuildingCardState.Unknown;
        var x = label.X + 60;
        var region = new PixelRegion(x - 36, label.Y + 156, 116, 48);
        if (templates.Match(frame, "pile-ready", region) is not null) return BuildingCardState.Ready;
        if (templates.Match(frame, "pile-idle", region) is not null) return BuildingCardState.Idle;
        if (templates.Match(frame, "pile-working", region) is not null) return BuildingCardState.Working;
        return BuildingCardState.Unknown;
    }

    public BuildingIdentity? TryIdentifyByTemplate(FrameSnapshot frame, ClientPoint label)
    {
        if (label.Y + 204 > ListBottom) return null;
        var x = label.X + 60;
        var basket = templates.Match(frame, "pile-basket", new PixelRegion(x - 46, label.Y + 114, 94, 50));
        if (basket is not null || templates.Match(frame, "pile-name", CardTitleRegion(label)) is not null)
            return new("孵化桩", true, BuildingIdentitySource.Template);
        var artwork = new PixelRegion(x - 43, label.Y + 89, 89, 73);
        foreach (var (key, name) in OrdinaryArt)
            if (templates.Match(frame, "building-" + key, artwork) is not null)
                return new(name, false, BuildingIdentitySource.Template);
        return null;
    }

    public Task<BuildingIdentity?> TryIdentifyByListOcrAsync(FrameSnapshot frame, ClientPoint label, CancellationToken token)
        => ReadCardIdentityByOcrAsync(ocr, frame, label, token);

    internal static async Task<BuildingIdentity?> ReadCardIdentityByOcrAsync(PpOcrReader ocr, FrameSnapshot frame,
        ClientPoint label, CancellationToken token)
    {
        if (label.Y + 204 > ListBottom) return null;
        var titleArea = CardTitleRegion(label);
        foreach (var (scale, preprocessing) in new (int, OcrPreprocessing)[]
        {
            (3, OcrPreprocessing.Original),
            (2, OcrPreprocessing.Original),
            (3, OcrPreprocessing.WhiteText)
        })
        {
            var blocks = await ocr.ReadAsync(frame, token, titleArea, scale, preprocessing);
            if (blocks.Count == 0) continue;
            var text = string.Concat(blocks.OrderBy(block => block.Y).ThenBy(block => block.X).Select(block => block.Text));
            var canonical = HomeCraftCatalog.CanonicalName(text);
            if (canonical == "孵化桩")
                return new("孵化桩", true, BuildingIdentitySource.ListOcr);
            if (HomeCraftCatalog.FindBuilding(canonical) is { } known)
                return new(known.Name, false, BuildingIdentitySource.ListOcr);
            foreach (var (_, name) in OrdinaryArt)
                if (canonical == name) return new(name, false, BuildingIdentitySource.ListOcr);
        }
        return null;
    }

    internal static bool IsPlausibleBuildingName(string text)
        => text.Length is >= 2 and <= 8 && text.All(c => c is >= '\u4e00' and <= '\u9fff');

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

    private void ReadCardLayout(FrameSnapshot frame, Dictionary<string, ClientPoint> targets,
        int number, int column, int headerY, bool numbered)
    {
        var x = LabelX(column) + 60;
        var label = new ClientPoint(LabelX(column), headerY);
        var complete = headerY + 204 <= ListBottom;
        var platform = headerY + 151 < ListBottom && HasPlatform(frame, x, headerY);
        if (!platform && (!complete || ReadCardState(frame, label) == BuildingCardState.Unknown))
        {
            // The last row may be clipped just below its yield bubble, which hides the NO. label.
            var top = Math.Max(ListTop, headerY - 41);
            var height = Math.Min(ListBottom, headerY + 18) - top;
            if (height < 37 || templates.Match(frame, "building-yield-edge",
                new PixelRegion(x - 103, top, 59, height)) is null) return;
        }
        targets[numbered ? $"building-no:{number}" : "building-unbound"] = label;
        if (!numbered || !complete || !platform) return;
        // A full numbered grass tile can be opened for title verification even when its name is obscured.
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
