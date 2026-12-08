using System.IO;
using AzurAssistant.Runtime;

namespace AzurAssistant.Tests;

/// <summary>
/// 速刷设置在 <see cref="SettingsStore"/> 里的保存与校验：坏配置不能落盘，
/// 但也不能影响其它字段的读写。
/// </summary>
public sealed class KiboSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private string Path => _dir.File("settings.json");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void 非法区间应保存失败()
    {
        var store = new SettingsStore(Path);
        var bad = store.Current with { KiboFarmEnabled = true, KiboStartPage = 3, KiboEndPage = 1, KiboRounds = 3 };

        Assert.False(store.Save(bad));
        Assert.NotNull(store.Error);
    }

    [Fact]
    public void 合法配置应保存成功并可重新读取()
    {
        var store = new SettingsStore(Path);
        var good = store.Current with
        {
            KiboFarmEnabled = true, KiboStartPage = 1, KiboStartSlot = 5, KiboEndPage = 3, KiboEndSlot = 12,
            KiboRounds = 10, KiboResumePage = 2, KiboResumeSlot = 7,
        };

        Assert.True(store.Save(good), store.Error);

        var reloaded = new SettingsStore(Path);
        Assert.Null(reloaded.Error);
        Assert.True(reloaded.Current.KiboFarmEnabled);
        Assert.Equal(1, reloaded.Current.KiboStartPage);
        Assert.Equal(5, reloaded.Current.KiboStartSlot);
        Assert.Equal(3, reloaded.Current.KiboEndPage);
        Assert.Equal(12, reloaded.Current.KiboEndSlot);
        Assert.Equal(10, reloaded.Current.KiboRounds);
        Assert.Equal(2, reloaded.Current.KiboResumePage);
        Assert.Equal(7, reloaded.Current.KiboResumeSlot);
    }

    [Fact]
    public void 未启用时坏参数不应阻塞保存()
    {
        // 只校验启用的功能，未启用功能的残留值不拦保存。
        var store = new SettingsStore(Path);
        var disabled = store.Current with { KiboFarmEnabled = false, KiboStartPage = 9, KiboEndPage = 1 };

        Assert.True(store.Save(disabled), store.Error);
    }

    [Fact]
    public void 断点只给一半应失败()
    {
        var store = new SettingsStore(Path);
        var good = store.Current with
        {
            KiboFarmEnabled = true, KiboStartPage = 1, KiboStartSlot = 1, KiboEndPage = 2, KiboEndSlot = 30, KiboRounds = 3,
        };
        Assert.True(store.Save(good), store.Error);

        var reloaded = new SettingsStore(Path);
        var half = reloaded.Current with { KiboResumePage = 2, KiboResumeSlot = 0 };
        Assert.False(reloaded.Save(half));
        Assert.NotNull(reloaded.Error);
    }
}
