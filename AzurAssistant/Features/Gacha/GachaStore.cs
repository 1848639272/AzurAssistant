using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AzurAssistant.Contracts;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;
using SkiaSharp;

namespace AzurAssistant.Features.Gacha;

/// <summary>
/// 抽卡档案存储：data/gacha/user/&lt;UID&gt;/records.json，与 AP-Url 的 data/user/&lt;UID&gt;/records.json 同构，
/// 因此既可以直接读取 AP-Url 数据目录，也可以把自己的档案导出给它以外的地方备份。
/// </summary>
public sealed partial class GachaStore
{
    private const int MaxBackups = 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string Root { get; }

    public GachaStore(string? root = null)
    {
        Root = Path.GetFullPath(root ?? Path.Combine(AssistantPaths.Current.UserDirectory, "data", "gacha"));
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex UidPattern();

    public static string NormalizeUid(string? uid) => string.IsNullOrWhiteSpace(uid) ? "" : uid.Trim();

    private static string FolderName(string uid) => uid.Length == 0 ? "_local" : uid;

    public string AccountDirectory(string uid) => Path.Combine(Root, "user", FolderName(NormalizeUid(uid)));
    public string RecordsPath(string uid) => Path.Combine(AccountDirectory(uid), "records.json");
    public string BackupsDirectory(string uid) => Path.Combine(AccountDirectory(uid), "backups");
    public string BannersPath => Path.Combine(Root, "settings", "banners.json");
    public string SyncSettingsPath => Path.Combine(Root, "settings", "auto-sync.json");
    public string OcrLocalesPath => Path.Combine(Root, "settings", "ocr-locales.json");
    /// <summary>自动读取到的卡池目录（池名 / 分类 / 图标文件名）。</summary>
    public string PoolCatalogPath => Path.Combine(Root, "settings", "banner-catalog.json");
    /// <summary>从游戏观测界面截取的卡池图标 PNG 目录。</summary>
    public string BannerIconsDirectory => Path.Combine(Root, "banner-icons");
    /// <summary>从概率说明页「概率提升对象」截取的 UP 卡片图 PNG 目录（按卡池分文件夹）。</summary>
    public string BannerUpDirectory => Path.Combine(Root, "banner-up");
    /// <summary>从 UP 卡片右侧人像裁出的角色头像：抽卡分析里按角色名优先使用。</summary>
    public string AvatarsDirectory => Path.Combine(Root, "avatars");

    /// <summary>把观测界面截到的卡池图标区域裁切保存为 PNG（文件名由池名派生），返回图标文件名。</summary>
    public string SaveBannerIcon(string poolName, FrameSnapshot frame, PixelRegion region)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (region.Width <= 0 || region.Height <= 0 || region.X < 0 || region.Y < 0
            || region.X + region.Width > frame.Width || region.Y + region.Height > frame.Height)
            throw new ArgumentOutOfRangeException(nameof(region), "卡池图标区域超出截取画面。");
        Directory.CreateDirectory(BannerIconsDirectory);
        var file = SafeFileName(poolName) + ".png";
        SaveRegionPng(frame, region, Path.Combine(BannerIconsDirectory, file));
        return file;
    }

    /// <summary>
    /// 把概率说明页截到的 UP 角色卡片区域裁切保存为 PNG（banner-up/池名/角色名.png），
    /// 返回相对 banner-up 目录的路径（以 / 分隔，如「一刃入鞘/斩尽妖影.png」）。
    /// </summary>
    public string SaveBannerCard(string poolName, string upName, FrameSnapshot frame, PixelRegion region)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (region.Width <= 0 || region.Height <= 0 || region.X < 0 || region.Y < 0
            || region.X + region.Width > frame.Width || region.Y + region.Height > frame.Height)
            throw new ArgumentOutOfRangeException(nameof(region), "UP 卡片区域超出截取画面。");
        var folder = SafeFileName(poolName);
        var directory = Path.Combine(BannerUpDirectory, folder);
        Directory.CreateDirectory(directory);
        var file = SafeFileName(upName) + ".png";
        SaveRegionPng(frame, region, Path.Combine(directory, file));
        return folder + "/" + file;
    }

    /// <summary>
    /// 从概率说明页截到的 UP 卡片区域裁一张人像横幅头像（角色图标），保存到 avatars/角色名.png。
    /// 卡片是横幅（约 750×137），人像占右端约 2×卡片高 的宽度——整段保存（约 2:1 的横幅），
    /// 显示端对横幅图完整缩放，能看到脸和身体（2026-12-20 用户反馈：只裁正方形只能看到脸，要缩小看到人）。
    /// </summary>
    public string SaveBannerAvatar(string upName, FrameSnapshot frame, PixelRegion card)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (card.Width <= 0 || card.Height <= 0 || card.X < 0 || card.Y < 0
            || card.X + card.Width > frame.Width || card.Y + card.Height > frame.Height)
            throw new ArgumentOutOfRangeException(nameof(card), "UP 卡片区域超出截取画面。");
        var side = Math.Min(card.Height, card.Width);
        var width = Math.Min(card.Width, side * 2);
        var x = Math.Clamp(card.X + card.Width - width, card.X, card.X + card.Width - width);
        var y = card.Y;
        Directory.CreateDirectory(AvatarsDirectory);
        var file = SafeFileName(upName) + ".png";
        SaveRegionPng(frame, new PixelRegion(x, y, width, side), Path.Combine(AvatarsDirectory, file));
        return file;
    }

    /// <summary>把整帧画面存到 diag/ 目录，用于离线定位「点击缩略图后池名未切换」这类需要看真实画面的问题。</summary>
    public string SaveDiagFrame(string name, FrameSnapshot frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var dir = Path.Combine(Root, "diag");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SafeFileName(name) + ".png");
        SaveRegionPng(frame, new PixelRegion(0, 0, frame.Width, frame.Height), path);
        return path;
    }

    private static void SaveRegionPng(FrameSnapshot frame, PixelRegion region, string path)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        var stride = frame.Width * 4;
        for (var y = 0; y < region.Height; y++)
        {
            var row = frame.Pixels.Slice((region.Y + y) * stride + region.X * 4, region.Width * 4).ToArray();
            Marshal.Copy(row, 0, bitmap.GetPixels() + y * bitmap.RowBytes, row.Length);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }

    /// <summary>把池名转成安全的文件名：保留中英文、数字、下划线和连字符，其余字符替换为下划线。</summary>
    public static string SafeFileName(string? name)
    {
        var builder = new StringBuilder();
        foreach (var ch in (name ?? "").Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-') builder.Append(ch);
            else builder.Append('_');
            if (builder.Length >= 40) break;
        }
        var result = builder.ToString().Trim('_');
        return result.Length == 0 ? "pool" : result;
    }

    /// <summary>最近写入的账号优先，只列出确实有 records.json 的目录。</summary>
    public IReadOnlyList<string> AvailableUids()
    {
        var user = Path.Combine(Root, "user");
        if (!Directory.Exists(user)) return [];
        var found = new List<(DateTime Stamp, string Uid)>();
        foreach (var folder in Directory.EnumerateDirectories(user))
        {
            var name = Path.GetFileName(folder);
            if (name.StartsWith('.') || name == "_local") continue;
            var file = Path.Combine(folder, "records.json");
            if (!File.Exists(file)) continue;
            found.Add((File.GetLastWriteTimeUtc(file), name));
        }
        return found.OrderByDescending(x => x.Stamp).Select(x => x.Uid).ToList();
    }

    public GachaArchive Load(string uid)
    {
        uid = NormalizeUid(uid);
        var path = RecordsPath(uid);
        if (!File.Exists(path)) return new GachaArchive { Uid = uid };
        GachaArchive? archive;
        try
        {
            archive = JsonSerializer.Deserialize<GachaArchive>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"抽卡档案格式损坏：{path}（{ex.Message}）", ex);
        }
        if (archive is null) throw new InvalidDataException($"抽卡档案为空：{path}");
        archive.Records ??= [];
        archive.Records.RemoveAll(r => r is null);
        RepairOcrNames(archive.Records);
        if (archive.Uid.Length == 0) archive.Uid = uid;
        return archive;
    }

    /// <summary>
    /// 修复旧版 OCR 名称里残留的星级后缀（例如 OCR 漏掉右括号时的「枫糖(4星」）。
    /// 只在解析出的星级与记录星级一致时改名称，避免误改正常条目。
    /// </summary>
    private static void RepairOcrNames(List<GachaRecord> records)
    {
        foreach (var record in records)
        {
            if (!string.Equals(record.Source, "ocr", StringComparison.Ordinal)) continue;
            if (record.Stars is not (3 or 4 or 5)) continue;
            var (name, stars) = GachaOcrText.SplitStars(record.Name);
            if (stars == record.Stars && name.Length > 0 && !string.Equals(name, record.Name, StringComparison.Ordinal))
                record.Name = name;
        }
    }

    public void Save(GachaArchive archive, string uid)
    {
        ArgumentNullException.ThrowIfNull(archive);
        uid = NormalizeUid(uid);
        if (uid.Length > 0 && !UidPattern().IsMatch(uid))
            throw new ArgumentException("UID 只能包含字母、数字、下划线和连字符（最多 64 位）", nameof(uid));
        var directory = AccountDirectory(uid);
        Directory.CreateDirectory(directory);
        var path = RecordsPath(uid);
        archive.Uid = uid;
        if (File.Exists(path)) Backup(uid, path);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(archive, JsonOptions));
        File.Move(temp, path, true);
    }

    private void Backup(string uid, string source)
    {
        try
        {
            var backups = BackupsDirectory(uid);
            Directory.CreateDirectory(backups);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            File.Copy(source, Path.Combine(backups, $"records-{stamp}.json"), overwrite: true);
            var stale = Directory.EnumerateFiles(backups, "records-*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(MaxBackups).ToArray();
            foreach (var file in stale) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 备份失败不阻止保存当前档案（和 AP-Url 的容错一致：不丢新数据）。
        }
    }
}
