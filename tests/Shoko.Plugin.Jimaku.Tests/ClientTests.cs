// SPDX-License-Identifier: GPL-3.0-only
using System.Net;

namespace Shoko.Plugin.Jimaku.Tests;

public class ClientTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SendsTheKeyAsIs_OnApiCallsOnly()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("Test Show - 01.ass", Subs.Ass()));

        var entry = await h.Client.FindByAnilistAsync(100, Token);
        var files = await h.Client.GetFilesAsync(entry!.ID, null, Token);
        var content = await h.Client.DownloadAsync(files[0], 1 << 20, Token);

        Assert.Equal(Subs.Ass(), content);
        Assert.Equal(FakeJimaku.Key, h.Jimaku.Requests[0].Headers.GetValues("Authorization").Single());
        Assert.Contains("anilist_id=100", h.Jimaku.Requests[0].RequestUri!.Query);
        Assert.False(h.Jimaku.Requests[2].Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task SearchAndFiles_AreCached()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("Test Show - 01.ass", Subs.Ass()));

        await h.Client.FindByAnilistAsync(100, Token);
        await h.Client.FindByAnilistAsync(100, Token);
        Assert.Null(await h.Client.FindByAnilistAsync(555, Token));
        Assert.Null(await h.Client.FindByAnilistAsync(555, Token));
        await h.Client.GetFilesAsync(7, null, Token);
        await h.Client.GetFilesAsync(7, null, Token);
        Assert.Equal(3, h.Jimaku.Requests.Count);

        h.Time.Advance(TimeSpan.FromHours(7));
        await h.Client.FindByAnilistAsync(100, Token);
        Assert.Equal(4, h.Jimaku.Requests.Count);
    }

    [Fact]
    public async Task RateLimited_WaitsAsTheHeadersSay_ThenRetries()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"));
        var waits = new List<TimeSpan>();
        var gate = new RequestGate(() => 25, h.Time, (wait, _) =>
        {
            waits.Add(wait);
            h.Time.Advance(wait);
            return Task.CompletedTask;
        });
        var client = new JimakuClient(() => new HttpClient(h.Jimaku, disposeHandler: false), () => FakeJimaku.Key, gate, h.Time, (_, _) => Task.CompletedTask);
        h.Jimaku.Interjections.Enqueue(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset-after", "30");
            return response;
        });

        Assert.NotNull(await client.FindByAnilistAsync(100, Token));
        Assert.Equal(2, h.Jimaku.Requests.Count);
        Assert.Contains(waits, w => w >= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Gate_SpacesRequestsToThePerMinuteLimit()
    {
        var time = new ManualTime();
        var waits = new List<TimeSpan>();
        var gate = new RequestGate(() => 20, time, (wait, _) =>
        {
            waits.Add(wait);
            time.Advance(wait);
            return Task.CompletedTask;
        });

        for (var i = 0; i < 3; i++)
            await gate.WaitAsync(Token);
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)], waits);
    }

    [Fact(Timeout = 20_000)]
    public async Task AStalledDownload_EndsByItself_AndIsTriedAgain()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("Test Show - 01.ass", Subs.Ass()));
        var client = new JimakuClient(() => new HttpClient(h.Jimaku, disposeHandler: false), () => FakeJimaku.Key, new RequestGate(() => 25, h.Time, (_, _) => Task.CompletedTask), h.Time, (_, _) => Task.CompletedTask) { StallLimit = TimeSpan.FromMilliseconds(50) };
        var files = await client.GetFilesAsync(7, null, Token);

        // Once: the retry gets it.
        h.Jimaku.Interjections.Enqueue(() => StalledBody.Response(Subs.Ass()[..10]));
        Assert.Equal(Subs.Ass(), await client.DownloadAsync(files[0], 1 << 20, Token));

        // Every time: an error, not a wait without end.
        for (var i = 0; i < JimakuClient.MaxAttempts; i++)
            h.Jimaku.Interjections.Enqueue(() => StalledBody.Response(Subs.Ass()[..10]));
        Assert.Contains("stalled", (await Assert.ThrowsAsync<IOException>(() => client.DownloadAsync(files[0], 1 << 20, Token))).Message);
    }

    [Fact]
    public async Task Download_OutsideJimaku_IsRefused()
    {
        using var h = new Harness();
        var file = new JimakuFile("x.ass", "https://example.invalid/x.ass", 10, DateTimeOffset.UnixEpoch);
        await Assert.ThrowsAsync<JimakuException>(() => h.Client.DownloadAsync(file, 1 << 20, Token));
        Assert.Empty(h.Jimaku.Requests);
    }

    [Fact]
    public async Task Download_TooLarge_IsRefused()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("big.ass", new byte[5000]));
        var files = await h.Client.GetFilesAsync(7, null, Token);
        await Assert.ThrowsAsync<JimakuException>(() => h.Client.DownloadAsync(files[0], 1000, Token));
    }
}
