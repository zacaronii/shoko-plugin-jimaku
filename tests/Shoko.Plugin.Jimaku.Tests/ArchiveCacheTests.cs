// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public sealed class ArchiveCacheTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("jimaku-archives");

    private readonly ManualTime _time = new();

    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static JimakuFile F(string name, int size = 400, DateTimeOffset? at = null) => new(name, $"https://jimaku.cc/entry/1/download/{name}", size, at ?? At);

    private ArchiveCache Cache(long maxBytes = ArchiveCache.DefaultMaxBytes) => new(Path.Combine(_root.FullName, "archives"), _time, maxBytes);

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void KeepsACopy_ByEntryNameSizeAndDate()
    {
        var cache = Cache();
        var file = F("a.zip");
        Assert.Null(cache.TryGet(1, file));

        var path = cache.Store(1, file, new byte[400]);
        Assert.Equal(path, cache.TryGet(1, file));
        Assert.True(cache.Contains(1, file));

        Assert.False(cache.Contains(2, file));
        Assert.False(cache.Contains(1, F("b.zip")));
        Assert.False(cache.Contains(1, F("a.zip", size: 401)));
        Assert.False(cache.Contains(1, F("a.zip", at: At.AddDays(1))));
    }

    [Fact]
    public void ACopyOfTheWrongSize_IsNotUsed()
    {
        var cache = Cache();
        cache.Store(1, F("a.zip"), new byte[100]);
        Assert.Null(cache.TryGet(1, F("a.zip")));
    }

    [Fact]
    public void Copies_ExpireAfterSevenDays()
    {
        var cache = Cache();
        var path = cache.Store(1, F("a.zip"), new byte[400]);
        _time.Advance(TimeSpan.FromDays(6));
        Assert.NotNull(cache.TryGet(1, F("a.zip")));
        _time.Advance(TimeSpan.FromDays(1));
        Assert.Null(cache.TryGet(1, F("a.zip")));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void PastTheCap_TheLeastRecentlyUsedGo()
    {
        var cache = Cache(maxBytes: 1000);
        cache.Store(1, F("a.zip"), new byte[400]);
        _time.Advance(TimeSpan.FromMinutes(1));
        cache.Store(1, F("b.zip"), new byte[400]);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(cache.TryGet(1, F("a.zip")));
        _time.Advance(TimeSpan.FromMinutes(1));

        cache.Store(1, F("c.zip"), new byte[400]);

        Assert.True(cache.Contains(1, F("a.zip")));
        Assert.False(cache.Contains(1, F("b.zip")));
        Assert.True(cache.Contains(1, F("c.zip")));
    }

    [Fact]
    public void TheNewCopy_IsKept_EvenAloneOverTheCap()
    {
        var cache = Cache(maxBytes: 100);
        cache.Store(1, F("a.zip"), new byte[400]);
        Assert.True(cache.Contains(1, F("a.zip")));
    }
}
