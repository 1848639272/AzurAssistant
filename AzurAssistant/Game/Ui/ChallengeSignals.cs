using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Collections.Concurrent;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;
using OpenCvSharp;

namespace AzurAssistant.Game.Ui;

internal static class ChallengeSignals
{
    private static readonly ConcurrentDictionary<string,Lazy<Mat>> Templates = new();
    private sealed record Entry(string Id, string File, string Sha256);
    private sealed record Manifest(int SchemaVersion, Entry[] Templates);
    private static string DirectoryName => Path.Combine(AppContext.BaseDirectory, "assets", "boss", "signals");
    private static readonly Lazy<Manifest> Index = new(() =>
        JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(Path.Combine(DirectoryName, "manifest.json")))
            is { SchemaVersion: 1, Templates: not null } manifest ? manifest :
            throw new InvalidDataException("Boss 识别素材清单无效"));

    private static Mat LoadSignal(string id)
    {
        var entry = Index.Value.Templates.Single(item => item.Id == id);
        if (entry.File != id + ".png") throw new InvalidDataException($"Boss 识别素材名称错误 {id}");
        var bytes = File.ReadAllBytes(Path.Combine(DirectoryName, entry.File));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Boss 识别素材校验失败 {id}");
        return Cv2.ImDecode(bytes, ImreadModes.Grayscale);
    }

    internal static ClientPoint? Match(FrameSnapshot f, string name, int x, int y, int w, int h, double threshold=.72)
    {
        if (Math.Abs(f.Width-1920)>8 || Math.Abs(f.Height-1080)>8 || f.Pixels.Length<f.Stride*f.Height) return null;
        var template = Templates.GetOrAdd(name, key => new Lazy<Mat>(() => LoadSignal(key))).Value;
        if (template.Empty()) return null;
        using var region=MapImageMatcher.ReadRegion(f,new(x,y,w,h));
        using var gray=new Mat();
        Cv2.CvtColor(region,gray,ColorConversionCodes.BGRA2GRAY);
        using var result=new Mat();
        Cv2.MatchTemplate(gray,template,result,TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(result,out _,out var score,out _,out var at);
        return score >= threshold ? new(x+at.X+template.Width/2,y+at.Y+template.Height/2) : null;
    }

    public static ClientPoint? Revive(FrameSnapshot f) =>
        Match(f,"revive",883,750,155,120) is { } button && Match(f,"failed",660,235,605,145,.64)!=null ? button : null;
}
