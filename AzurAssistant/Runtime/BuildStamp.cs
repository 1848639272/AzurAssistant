using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace AzurAssistant.Runtime;

/// <summary>Identifies the running build in logs. The label is compiled into the official tree so a checkout without .git still has a source mark; the DLL hash identifies the exact binary.</summary>
internal static class BuildStamp
{
    // Compiled into the official `dotnet build AzurAssistant.sln -c Release` output; do not require git at build time.
    public const string SourceLabel = "c10a5c89-refresh-obs-before-craft-search-drag-workshop-scrolls";

    public static string DescribeRunningAssembly()
    {
        var assembly = typeof(BuildStamp).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
        var location = assembly.Location;
        var hash = TryHashFile(location);
        var path = string.IsNullOrWhiteSpace(location) ? "未知路径" : location;
        var hashText = hash is null ? "未能计算" : hash;
        return $"源码标识 {SourceLabel}；产物 {Path.GetFileName(path)} SHA256 {hashText}；InformationalVersion {version}";
    }

    private static string? TryHashFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
