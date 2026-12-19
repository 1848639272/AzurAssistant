using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Interaction;

internal sealed class InteractionAssets
{
    public bool HasWorldHud(FrameSnapshot frame)
    {
        var menu = Find(frame, "world-menu") is not null;
        return menu && (Find(frame, "world-hud") is not null || HasHomeHud && Find(frame, "home-leave-label") is not null)
            || HasAdditionalHud && (menu || Find(frame, "dungeon-exit-hud") is not null) && Find(frame, "world-chat-hud") is not null;
    }

    public int SchemaVersion { get; set; }
    public string Version { get; set; } = "";
    public bool HasDialogueEdges => Version == "1.3" || HasHomeHud;
    public bool HasHomeHud => Version == "1.4" || HasAdditionalHud;
    public bool HasAdditionalHud => Version is "1.5" or "1.6" or "1.7" || HasLoginReminder;
    public bool HasSummaryReminder => Version == "1.10";
    public bool HasToolActivity => Version == "1.9" || HasSummaryReminder;
    public bool HasLoginReminder => Version == "1.8" || HasToolActivity;
    public int Width { get; set; }
    public int Height { get; set; }
    public PixelRegion DialogueTextRegion { get; set; }
    public int IconSearchX { get; set; }
    public int IconSearchWidth { get; set; }
    public int RowHeight { get; set; }
    public int MaxRowDistance { get; set; }
    public int NameOffsetX { get; set; }
    public int NameWidth { get; set; }
    public int FirstRowY { get; set; }
    public int RowSpacing { get; set; }
    public int MaxVisibleRows { get; set; }
    public Asset[] Templates { get; set; } = [];
    private readonly Dictionary<string, (Asset Asset, ImageTemplate Template)> _templates = [];
    private ImageTemplate? _interactKeyStrokes;

    public static InteractionAssets Load(string directory)
    {
        var assets = JsonSerializer.Deserialize<InteractionAssets>(File.ReadAllText(Path.Combine(directory, "manifest.json")))
            ?? throw new InvalidOperationException("实时辅助素材清单为空。");
        // Older bundled manifests also listed name-exclusion images. They have no role in recognition.
        if (assets.Version is "1.2" or "1.3" or "1.4" or "1.5" or "1.6")
            assets.Templates = assets.Templates.Where(template => !template.Id.StartsWith("blocked-", StringComparison.Ordinal)).ToArray();
        var templateCount = assets.Version switch { "1.1" => 11, "1.2" => 14, "1.3" => 18, "1.4" => 19,
            "1.5" or "1.6" or "1.7" => 26, "1.8" => 31, "1.9" => 36, "1.10" => 40, _ => -1 };
        if (assets.SchemaVersion != 2 || assets.Width != 1920 || assets.Height != 1080
            || assets.Templates.Count(template => !IsJapaneseDialogueVariant(template.Id)) != templateCount
            || assets.RowHeight < 32 || assets.RowHeight > 50
            || assets.MaxRowDistance is < 1 or > 10 || assets.MaxVisibleRows is < 1 or > 6
            || assets.RowSpacing < assets.RowHeight || assets.NameOffsetX < 20 || assets.NameWidth < 20)
            throw new InvalidOperationException("实时辅助素材清单版本或参数无效。");
        assets.DialogueTextRegion.Validate(assets.Width, assets.Height);
        for (var index = 0; index < assets.MaxVisibleRows; index++)
            new PixelRegion(assets.IconSearchX, assets.FirstRowY + index * assets.RowSpacing - assets.RowHeight / 2,
                assets.IconSearchWidth, assets.RowHeight).Validate(assets.Width, assets.Height);
        foreach (var item in assets.Templates)
        {
            if (Path.GetFileName(item.File) != item.File || item.Threshold is < 0.75 or > 1)
                throw new InvalidOperationException("实时辅助模板文件名或阈值无效。");
            item.Search.Validate(assets.Width, assets.Height);
            using var stream = File.OpenRead(Path.Combine(directory, item.File));
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"实时辅助模板校验失败：{item.File}");
            stream.Position = 0;
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var image = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            var pixels = new byte[checked(image.PixelWidth * image.PixelHeight * 4)];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            var template = OpenCvTemplateMatcher.Create(image.PixelWidth, image.PixelHeight, pixels);
            assets._templates.Add(item.Id, (item, template));
            if (item.Id is "dialogue-login-reminder-selected" or "dialogue-login-reminder-unselected"
                or "dialogue-summary-reminder-selected" or "dialogue-summary-reminder-unselected")
            {
                // The circle expands on hover. Use the same verified empty and checked artwork across the hover animation.
                double[] scales = item.Id.StartsWith("dialogue-summary-", StringComparison.Ordinal)
                    ? [32d / 30, 34d / 30] : [1.09, 1.18, 1.27];
                assets._reminderSizes[item.Id] = scales.Select(scale =>
                {
                    var scaled = new TransformedBitmap(image, new ScaleTransform(scale, scale));
                    var data = new byte[scaled.PixelWidth * scaled.PixelHeight * 4];
                    scaled.CopyPixels(data, scaled.PixelWidth * 4, 0);
                    return OpenCvTemplateMatcher.Create(scaled.PixelWidth, scaled.PixelHeight, data);
                }).ToArray();
            }

            if (item.Id == "interact-key" && assets.HasAdditionalHud && template is { Width: 12, Height: 17 })
            {
                // All strokes of F occupy the middle eight columns. The two columns on each side show the scene.
                var strokes = new byte[8 * template.Height];
                for (var y = 0; y < template.Height; y++)
                    template.ChannelPixels.AsSpan(y * template.Width + 2, 8).CopyTo(strokes.AsSpan(y * 8, 8));
                assets._interactKeyStrokes = new(8, template.Height, strokes);
            }
        }
        if (assets.Version != "1.1" && (!assets._templates.ContainsKey("dialogue-prompt-confirm-hover")
            || !assets._templates.ContainsKey("mining-icon") || !assets._templates.ContainsKey("logging-icon")))
            throw new InvalidDataException("实时辅助交互图标配置不完整。");
        foreach (var id in new[] { "dialogue-auto", "dialogue-skip", "world-menu", "world-hud", "interact-key", "pickup-icon", "talk-icon",
                     "dialogue-summary-title", "dialogue-summary-confirm", "dialogue-prompt-question", "dialogue-prompt-confirm" })
            if (!assets._templates.ContainsKey(id)) throw new InvalidOperationException($"缺少实时辅助模板：{id}");
        if (assets.HasAdditionalHud)
        {
            foreach (var id in new[] { "interact-key-bright", "world-chat-hud", "dungeon-exit-hud", "weave-interaction-icon", "teleport-star-header", "teleport-basic-header", "teleport-ruin-header" })
                if (!assets._templates.ContainsKey(id)) throw new InvalidDataException($"缺少实时辅助模板：{id}");
        }
        if (assets.HasHomeHud && !assets._templates.ContainsKey("home-leave-label"))
            throw new InvalidDataException("缺少家园场景的离开家园标志。");
        if (assets.HasDialogueEdges)
            foreach (var id in new[] { "dialogue-summary-continue", "dialogue-summary-skip-edge", "dialogue-prompt-cancel", "dialogue-prompt-confirm-edge" })
                if (!assets._templates.ContainsKey(id)) throw new InvalidDataException($"缺少剧情按钮模板：{id}");
        if (assets.HasLoginReminder)
            foreach (var id in new[] { "dialogue-auto-label", "dialogue-skip-label", "dialogue-login-reminder-label",
                         "dialogue-login-reminder-unselected", "dialogue-login-reminder-selected" })
                if (!assets._templates.ContainsKey(id)) throw new InvalidDataException($"缺少剧情控件模板：{id}");
        if (assets.HasToolActivity)
            foreach (var id in new[] { "logging-active-tool", "mining-active-tool", "tool-efficiency-label", "narration-play-controls", "narration-skip" })
                if (!assets._templates.ContainsKey(id)) throw new InvalidDataException($"缺少交互素材：{id}");
        if (assets.HasSummaryReminder)
            foreach (var id in new[] { "dialogue-summary-reminder-label", "dialogue-summary-reminder-unselected",
                         "dialogue-summary-reminder-selected", "dialogue-summary-confirm-hover" })
                if (!assets._templates.ContainsKey(id)) throw new InvalidDataException($"缺少剧情梗概控件模板：{id}");
        return assets;
    }

    private readonly Dictionary<string, ImageTemplate[]> _reminderSizes = [];

    public TemplateMatch? FindReminderState(FrameSnapshot frame, string id, PixelRegion? region = null)
    {
        var (asset, normal) = _templates[id];
        var search = region ?? asset.Search;
        var match = OpenCvTemplateMatcher.Match(frame, normal, search);
        if (match.Score >= asset.Threshold) return match;
        foreach (var size in _reminderSizes[id])
        {
            var hover = OpenCvTemplateMatcher.Match(frame, size, search);
            if (hover.Score >= asset.Threshold) return hover;
        }
        return null;
    }

    public TemplateMatch? FindInteractKey(FrameSnapshot frame)
    {
        var (key, template) = _templates["interact-key"];
        var whole = OpenCvTemplateMatcher.Match(frame, template, key.Search);
        if (whole.Score >= key.Threshold) return whole;
        if (!HasAdditionalHud) return null;
        if (Find(frame, "interact-key-bright") is { } bright) return bright;
        if (_interactKeyStrokes is not { } strokes || whole.Score < .76) return null;

        // Highlights behind the translucent button can disturb its margins. Check the exact same glyph
        // position and retain both the outer-shape support and the existing fixed key column.
        var column = _templates["interact-key-bright"].Asset.Search;
        var x = whole.Center.X - strokes.Width / 2;
        var y = whole.Center.Y - strokes.Height / 2;
        if (x < column.X || x + strokes.Width > column.X + column.Width) return null;
        var inner = OpenCvTemplateMatcher.Match(frame, strokes, new(x, y, strokes.Width, strokes.Height));
        return inner.Score >= OpenCvTemplateMatcher.DefaultUiThreshold ? inner : null;
    }

    public bool HasTeleportHeader(FrameSnapshot frame) => HasAdditionalHud &&
        (Find(frame, "teleport-star-header") is not null || Find(frame, "teleport-basic-header") is not null
            || Find(frame, "teleport-ruin-header") is not null);

    private static bool IsJapaneseDialogueVariant(string id) => id is
        "dialogue-jp-auto-label" or "dialogue-jp-skip-label" or "dialogue-jp-summary-title"
        or "dialogue-jp-summary-confirm" or "dialogue-jp-summary-continue";

    public TemplateMatch? FindOptional(FrameSnapshot frame, string id) =>
        _templates.ContainsKey(id) ? Find(frame, id) : null;

    public TemplateMatch? Find(FrameSnapshot frame, string id, PixelRegion? region = null, bool allowInvertedContrast = false)
    {
        var (asset, template) = _templates[id];
        var match = OpenCvTemplateMatcher.Match(frame, template, region ?? asset.Search, allowInvertedContrast);
        return match.Score >= asset.Threshold ? match : null;
    }
    public sealed record Asset(string Id, string File, string Sha256, PixelRegion Search,
        double Threshold = OpenCvTemplateMatcher.DefaultUiThreshold);
}
