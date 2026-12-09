using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AzurAssistant.Contracts;
using AzurAssistant.Features.KiboFarm;
using AzurAssistant.Game.Kibo;
using AzurAssistant.Vision;

if (args.Length != 2)
    throw new ArgumentException("Usage: AzurAssistant.Tests <traditional-main-menu.png> <traditional-level-intro.png>");

var directory = Path.Combine(AppContext.BaseDirectory, "assets", "kibo");
var layout = KiboFarmLayout.Load(directory);
var catalog = new TemplateCatalog(directory);
Assert(layout.MissingTemplates(catalog).Count == 0, "All configured variants are present and hashed");
var driver = new KiboFarmScreenDriver(null!, catalog, layout, null!);
var menu = ReadFrame(args[0], 1);
var intro = ReadFrame(args[1], 2);
Assert(driver.DetectPage(menu) == KiboFarmPage.World, "Traditional main menu reaches the commission entry path");
Assert(!driver.IsLevelIntroVisible(menu), "Main menu is not an intro");
Assert(driver.IsLevelIntroVisible(intro), "Traditional intro is recognized");
Assert(driver.DetectPage(intro) != KiboFarmPage.World, "Intro is not a main menu");
var blank = menu with { Id = 3, Pixels = new byte[1920 * 1080 * 4] };
Assert(driver.DetectPage(blank) is null && !driver.IsLevelIntroVisible(blank), "Blank/loading frames do not match");
var legacy = layout with { Templates = layout.Templates.Where(pair => !pair.Key.Contains('.')).ToDictionary() };
Assert(legacy.Validate() is null, "Existing layouts do not need optional locale keys");
Assert(legacy.TemplateVariants("world").SequenceEqual(new[] { layout.TemplateId("world") }), "Legacy layout uses only its original template");
var missing = layout with { Templates = new(layout.Templates) { ["world.missing"] = "missing-variant" } };
Assert(missing.MissingTemplates(catalog).Contains("missing-variant"), "Missing optional assets are caught at startup");
foreach (var (frame, key, variant) in new[] { (menu, "world", "commission-entry-zh-tw"), (intro, "levelIntro", "inlevel-intro-zh-tw") })
{
    catalog.Match(frame, layout.TemplateId(key), out var before);
    catalog.Match(frame, variant, out var after);
    Console.WriteLine($"{key}: original={before:F4}, locale={after:F4}");
}

static void Assert(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    Console.WriteLine("PASS: " + message);
}

static FrameSnapshot ReadFrame(string path, long id)
{
    var bitmap = new BitmapImage(new Uri(Path.GetFullPath(path)));
    var scaled = new TransformedBitmap(bitmap, new ScaleTransform(1920d / bitmap.PixelWidth, 1080d / bitmap.PixelHeight));
    var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
    var pixels = new byte[1920 * 1080 * 4];
    bgra.CopyPixels(pixels, 1920 * 4, 0);
    return new(id, TimeSpan.Zero, DateTimeOffset.UtcNow, 1920, 1080, 0, 0, pixels);
}
