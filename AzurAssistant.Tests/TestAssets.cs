using System.IO;

namespace AzurAssistant.Tests;

/// <summary>测试用的临时目录与素材路径。</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "azur-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class TestAssets
{
    /// <summary>被测工程把 <c>assets/</c> 作为内容复制到输出目录，测试直接复用同一份素材。</summary>
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "assets");

    public static string Navigation => Path.Combine(Directory, "navigation");
}
