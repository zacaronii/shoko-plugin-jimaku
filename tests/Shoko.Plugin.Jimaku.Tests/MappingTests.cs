// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Shoko.Plugin.Jimaku.Tests;

public class MappingTests
{
    // Shaped like anibridge-mappings v3; the IDs are made up.
    private const string Sample = """
        {
          "$meta": { "schema_version": "3.0.3" },
          "anidb:10:R": { "anilist:100": { "1-28": "1-28" }, "mal:100": { "1-28": "1-28" } },
          "anidb:10:S": { "anilist:101": { "1": "1" } },
          "anidb:20:R": { "anilist:200": { "1": "1" }, "anilist:201": { "2": "1" } },
          "anidb:30:R": { "anilist:300": { "1-12": "1-12" }, "anilist:301": { "13-": "1-" } },
          "anidb:40:R": { "anilist:400": { "1-40": "2-41" } },
          "anidb:50:R": { "anilist:500": { "1-2": "1-4|2" }, "anilist:501": { "1-2": "1,3" } },
          "anidb:60:R": { "tmdb_show:1:s1": { "1-10": "1-10" } },
          "anidb:70": null,
          "anilist:100": { "anidb:10:R": { "1-28": "1-28" } }
        }
        """;

    private static readonly AnimeMappings Parsed = AnimeMappings.Parse(Sample);

    [Fact]
    public void SingleTarget()
        => Assert.Equal([new MappingTarget(100, 1, 28, 1)], Parsed.Get(10));

    [Fact]
    public void SpecialsScope_IsLeftOut()
        => Assert.DoesNotContain(Parsed.Get(10), t => t.MediaID == 101);

    [Fact]
    public void SplitIntoSeveralEntries_OrderedByFirstEpisode()
        => Assert.Equal([new MappingTarget(200, 1, 1, 1), new MappingTarget(201, 2, 2, 1)], Parsed.Get(20));

    [Fact]
    public void OpenEndedRange()
    {
        var second = Parsed.Get(30)[1];
        Assert.Equal(new MappingTarget(301, 13, null, 1), second);
        Assert.True(second.Contains(500));
        Assert.False(second.Contains(12));
    }

    [Fact]
    public void Offset()
        => Assert.Equal([new MappingTarget(400, 1, 40, 2)], Parsed.Get(40));

    [Fact]
    public void RatioAndNonContiguousTargets_AreSkipped()
        => Assert.Empty(Parsed.Get(50));

    [Fact]
    public void NoAnilistTarget_OrNull_IsEmpty()
    {
        Assert.Empty(Parsed.Get(60));
        Assert.Empty(Parsed.Get(70));
        Assert.Empty(Parsed.Get(12345));
    }

    [Fact]
    public void Count()
        => Assert.Equal(4, Parsed.Count);

    [Theory]
    [InlineData("1-12", "1-13")]
    [InlineData("1-", "1-12")]
    [InlineData("x", "1")]
    [InlineData("0", "1")]
    [InlineData("5-3", "5-3")]
    public void MismatchedOrBadRanges_DoNotParse(string source, string target)
        => Assert.False(AnimeMappings.TryParseRange(source, target, out _, out _, out _));

    [Fact]
    public async Task Store_DownloadsOnce_ThenUsesTheCache()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var calls = 0;
            var handler = new LambdaHandler(_ =>
            {
                calls++;
                return FakeJimaku.Json(Sample);
            });
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
            var file = Path.Combine(folder.FullName, "mappings.json");

            var store = new MappingStore(factory.Object, () => new JimakuConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.Equal([new MappingTarget(100, 1, 28, 1)], await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal([new MappingTarget(400, 1, 40, 2)], await store.GetAsync(40, TestContext.Current.CancellationToken));
            Assert.Equal(1, calls);

            // A new store finds the fresh file and does not download.
            var again = new MappingStore(factory.Object, () => new JimakuConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await again.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(1, calls);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_OversizedDownload_IsStopped_AndTheOldFileKept()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));

            // Valid JSON, but past the cap: padded with whitespace, sent without a length.
            var body = new PaddedJson("""{ "anidb:99:R": { "anilist:999": { "1": "1" } }""", "}", MappingStore.MaxDownloadBytes + 1);
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));

            var store = new MappingStore(factory.Object, () => new JimakuConfiguration(), file, TimeProvider.System, NullLogger.Instance);

            Assert.Equal([new MappingTarget(100, 1, 28, 1)], await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Empty(await store.GetAsync(99, TestContext.Current.CancellationToken));
            Assert.InRange(body.Served, 1, MappingStore.MaxDownloadBytes + 81920);
            Assert.Equal(Sample, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_FailedDownload_KeepsTheOldFile_AndNeverThrows()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var file = Path.Combine(folder.FullName, "mappings.json");
            await File.WriteAllTextAsync(file, Sample, TestContext.Current.CancellationToken);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30));
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))));

            var store = new MappingStore(factory.Object, () => new JimakuConfiguration(), file, TimeProvider.System, NullLogger.Instance);
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));

            var empty = new MappingStore(factory.Object, () => new JimakuConfiguration(), Path.Combine(folder.FullName, "none.json"), TimeProvider.System, NullLogger.Instance);
            Assert.Empty(await empty.GetAsync(10, TestContext.Current.CancellationToken));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>A store whose downloads are answered by <paramref name="answer"/>, over a cached file of that content and age.</summary>
    private static MappingStore Store(DirectoryInfo folder, ManualTime time, string? cached, TimeSpan age, Func<HttpResponseMessage> answer)
    {
        var file = Path.Combine(folder.FullName, "mappings.json");
        if (cached is not null)
        {
            File.WriteAllText(file, cached);
            File.SetLastWriteTimeUtc(file, (time.Now - age).UtcDateTime);
        }

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new LambdaHandler(_ => answer())));
        return new MappingStore(factory.Object, () => new JimakuConfiguration(), file, time, NullLogger.Instance) { StallLimit = TimeSpan.FromMilliseconds(50) };
    }

    [Fact(Timeout = 20_000)]
    public async Task Store_AStalledDownload_EndsByItself_AndKeepsTheOldFile()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var store = Store(folder, new ManualTime(), Sample, TimeSpan.FromDays(30), () => StalledBody.Response([(byte)'{']));
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(["mappings.json"], folder.GetFiles().Select(f => f.Name));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_ADamagedRecentFile_IsDownloadedAgain()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var time = new ManualTime();
            var (up, downloads) = (false, 0);
            var store = Store(folder, time, Sample[..20], TimeSpan.FromHours(1), () =>
            {
                downloads++;
                return up ? FakeJimaku.Json(Sample) : new HttpResponseMessage(HttpStatusCode.BadGateway);
            });

            // The site is down: nothing known, and it is not asked again for every video.
            Assert.Empty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Empty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(1, downloads);

            up = true;
            time.Advance(TimeSpan.FromMinutes(31));
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(2, downloads);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Store_AnAnswerWithoutMappings_DoesNotReplaceTheOldFile()
    {
        var folder = Directory.CreateTempSubdirectory("jimaku-test");
        try
        {
            var store = Store(folder, new ManualTime(), Sample, TimeSpan.FromDays(30), () => FakeJimaku.Json("""{"message":"down for maintenance"}"""));
            Assert.NotEmpty(await store.GetAsync(10, TestContext.Current.CancellationToken));
            Assert.Equal(Sample, File.ReadAllText(Path.Combine(folder.FullName, "mappings.json")));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}

/// <summary>A JSON document made of a head, any number of spaces and a tail, produced as it is read.</summary>
internal sealed class PaddedJson(string head, string tail, long length) : Stream
{
    private readonly byte[] _head = System.Text.Encoding.UTF8.GetBytes(head);

    private readonly byte[] _tail = System.Text.Encoding.UTF8.GetBytes(tail);

    public long Served { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = 0;
        while (n < count && Served < length)
        {
            var tailStart = length - _tail.Length;
            buffer[offset + n] = Served < _head.Length ? _head[Served] : Served >= tailStart ? _tail[Served - tailStart] : (byte)' ';
            n++;
            Served++;
        }

        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(answer(request));
}

public class TargetTests
{
    [Fact]
    public void ShokoLink_WithMappedRanges_UsesTheRanges()
        => Assert.Equal([new MappingTarget(301, 13, null, 1)], SubtitleService.ResolveTargets([301], [new MappingTarget(300, 1, 12, 1), new MappingTarget(301, 13, null, 1)], useShokoLinks: true));

    [Fact]
    public void ShokoLink_WithoutRanges_IsTheWholeAnime()
        => Assert.Equal([MappingTarget.Identity(500)], SubtitleService.ResolveTargets([500], [new MappingTarget(300, 1, 12, 1)], useShokoLinks: true));

    [Fact]
    public void LinksOff_OrNoLinks_UseTheMappingFile()
    {
        IReadOnlyList<MappingTarget> mapped = [new MappingTarget(300, 1, 12, 1)];
        Assert.Equal(mapped, SubtitleService.ResolveTargets([500], mapped, useShokoLinks: false));
        Assert.Equal(mapped, SubtitleService.ResolveTargets([], mapped, useShokoLinks: true));
    }
}
