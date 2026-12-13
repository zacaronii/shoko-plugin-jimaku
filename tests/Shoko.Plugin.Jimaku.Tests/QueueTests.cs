// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class QueueTests
{
    private sealed class Setup : IDisposable
    {
        public Harness H { get; } = new();

        public Dictionary<int, DescribeResult> Videos { get; } = [];

        /// <summary>Runs before each video is looked up.</summary>
        public Action? OnDescribe { get; set; }

        public SubtitleQueue Queue { get; }

        public Setup()
        {
            H.Map[10] = [new MappingTarget(100, 1, 12, 1)];
            H.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("Test Show - 01.ass", Subs.Ass("1")), ("Test Show - 02.ass", Subs.Ass("2")));
            Queue = New();
        }

        /// <summary>A queue over the same library and files, as after a restart of Shoko.</summary>
        public SubtitleQueue New()
        {
            string Data(string name) => Path.Combine(H.Library.Root.FullName, ".plugin", name);
            return new SubtitleQueue(id => { OnDescribe?.Invoke(); return Videos.TryGetValue(id, out var d) ? d : null; }, () => Videos.Keys, H.Service, H.Records, () => H.Config, H.Time, H.Log, new ReportStore(Data("last-scan.json"), H.Time, H.Log), waiting: new WaitingStore(Data("waiting-videos.json"), H.Log));
        }

        public string Ready(int id, string relativePath, int episode, bool awaiting = false)
        {
            var path = H.Library.Video(relativePath);
            Videos[id] = new(DescribeStatus.Ready, Harness.Job(path, episode: episode, awaiting: awaiting) with { VideoID = id }, string.Empty);
            return path;
        }

        public Task Run() => Queue.RunDueAsync(TestContext.Current.CancellationToken);

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task WaitsTheSettleTime_AndEachEventRestartsIt()
    {
        using var s = new Setup();
        s.Ready(1, "Show/Test Show - 01.mkv", 1);
        s.H.Config.SettleSeconds = 120;

        s.Queue.Enqueue(1);
        await s.Run();
        Assert.Empty(s.H.Jimaku.Requests);

        s.H.Time.Advance(TimeSpan.FromSeconds(100));
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromSeconds(100));
        await s.Run();
        Assert.Empty(s.H.Jimaku.Requests);

        s.H.Time.Advance(TimeSpan.FromSeconds(30));
        await s.Run();
        Assert.Equal(["Show/Test Show - 01.ja.ass", "Show/Test Show - 01.mkv"], s.H.Library.Files());
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public void Disabled_QueuesNothingFromEvents()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.H.Config.Enabled = false;

        s.Queue.Enqueue(1);
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task DropFolder_WaitsForTheMove_ThenFollowsIt()
    {
        using var s = new Setup();
        var dropped = s.Ready(1, "drop/test show 01.mkv", 1, awaiting: true);
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Equal(["drop/test show 01.mkv"], s.H.Library.Files());
        Assert.Equal(1, s.Queue.PendingCount);

        // Shoko's renamer moves it; the move event queues it again.
        var moved = Path.Combine(s.H.Library.Root.FullName, "Show", "Test Show - 01.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(dropped, moved);
        s.Videos[1] = new(DescribeStatus.Ready, Harness.Job(moved, episode: 1) with { VideoID = 1 }, string.Empty);
        s.Queue.HandleRelocated(1, dropped, moved);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();

        Assert.Equal(["Show/Test Show - 01.ja.ass", "Show/Test Show - 01.mkv"], s.H.Library.Files());
    }

    [Fact]
    public async Task DropFolder_WithNoMove_IsWrittenAfterAFewTries()
    {
        using var s = new Setup();
        s.Ready(1, "drop/Test Show - 01.mkv", 1, awaiting: true);
        s.Queue.Enqueue(1);
        for (var i = 0; i <= SubtitleQueue.RelocationWaitAttempts; i++)
        {
            s.H.Time.Advance(TimeSpan.FromMinutes(10));
            await s.Run();
        }

        Assert.Equal(["drop/Test Show - 01.ja.ass", "drop/Test Show - 01.mkv"], s.H.Library.Files());
    }

    [Fact]
    public async Task MovedLater_TheWrittenSubtitleFollows()
    {
        using var s = new Setup();
        var first = s.Ready(1, "Show/Test Show - 01.mkv", 1);
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();

        // Renamed outside the drop folder later, and Shoko did not take the subtitle along.
        var renamed = Path.Combine(s.H.Library.Root.FullName, "Show (2026)", "Test Show (2026) - 01.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(renamed)!);
        File.Move(first, renamed);
        s.Videos[1] = new(DescribeStatus.Ready, Harness.Job(renamed, episode: 1) with { VideoID = 1 }, string.Empty);
        s.Queue.HandleRelocated(1, first, renamed);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();

        Assert.Equal(["Show (2026)/Test Show (2026) - 01.ja.ass", "Show (2026)/Test Show (2026) - 01.mkv"], s.H.Library.Files());
        Assert.Single(s.H.Jimaku.Downloads);
        Assert.Equal(renamed, Assert.Single(s.H.Records.All).VideoPath);
    }

    [Fact]
    public async Task NotLinkedYet_IsTriedAgainLater()
    {
        using var s = new Setup();
        s.Videos[1] = new(DescribeStatus.NotLinkedYet, null, "not linked");
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Equal(1, s.Queue.PendingCount);

        s.Ready(1, "Test Show - 02.mkv", 2);
        s.H.Time.Advance(SubtitleQueue.LinkRetryDelay);
        await s.Run();
        Assert.Equal(["Test Show - 02.ja.ass", "Test Show - 02.mkv"], s.H.Library.Files());
    }

    [Fact]
    public async Task AVideoThatMetARefusedKey_IsTriedAgainLater()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.Ready(2, "Test Show - 02.mkv", 2);
        s.H.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
        s.Queue.Enqueue(1);
        s.Queue.Enqueue(2);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Equal(["Test Show - 01.mkv", "Test Show - 02.mkv"], s.H.Library.Files());

        s.H.Time.Advance(SubtitleService.RefusedKeyRest);
        await s.Run();
        Assert.Equal(["Test Show - 01.ja.ass", "Test Show - 01.mkv", "Test Show - 02.ja.ass", "Test Show - 02.mkv"], s.H.Library.Files());
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task ABadKey_DoesNotKeepVideosOrAScanWaitingForEver()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.Ready(2, "Test Show - 02.mkv", 2);
        s.H.Config.ApiKey = "wrong";
        s.Queue.StartBackfill();
        await s.Run();
        Assert.Equal((false, 0), s.Queue.ScanProgress);

        s.Queue.Enqueue(1);
        for (var i = 0; i < SubtitleQueue.MaxFailedAttempts; i++)
        {
            s.H.Time.Advance(SubtitleService.RefusedKeyRest);
            await s.Run();
        }

        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task Backfill_RunsEveryVideo_DryRunFirst_AndCanBeStopped()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.Ready(2, "Test Show - 02.mkv", 2);
        s.Videos[3] = new(DescribeStatus.Unsupported, null, "a special");
        s.H.Config.DryRun = true;
        s.H.Config.Enabled = false; // The button works even when automatic handling is off.

        var (queued, dryRun) = s.Queue.StartBackfill();
        Assert.Equal(3, queued);
        Assert.True(dryRun);
        Assert.Equal(-1, s.Queue.StartBackfill().Queued);

        await s.Run();
        Assert.Equal(["Test Show - 01.mkv", "Test Show - 02.mkv"], s.H.Library.Files());
        Assert.Contains(s.H.Log.Lines, l => l.Message.Contains("Library scan finished: 3 videos; 0 written, 2 would be written"));

        s.H.Config.DryRun = false;
        Assert.Equal(3, s.Queue.StartBackfill().Queued);
        Assert.Equal(3, s.Queue.StopBackfill());
        await s.Run();
        Assert.Equal(["Test Show - 01.mkv", "Test Show - 02.mkv"], s.H.Library.Files());
    }

    [Fact]
    public async Task AScanCutOffByARestart_GoesOn()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.Ready(2, "Test Show - 02.mkv", 2);
        s.H.Config.Enabled = false;
        // Shoko stops while the first video's download is on its way.
        using var stop = new CancellationTokenSource();
        s.H.Jimaku.Interjections.Enqueue(() =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        s.Queue.StartBackfill();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Queue.RunDueAsync(stop.Token));
        await s.Queue.StopAsync(TestContext.Current.CancellationToken);

        var queue = s.New();
        queue.Restore();

        Assert.Equal((true, 2), queue.ScanProgress);
        Assert.Equal(-1, queue.StartBackfill().Queued);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await queue.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["Test Show - 01.ja.ass", "Test Show - 01.mkv", "Test Show - 02.ja.ass", "Test Show - 02.mkv"], s.H.Library.Files());
        var scan = queue.Report.Snapshot()!;
        Assert.Equal((2, 2, false), (scan.Total, scan.Items.Count, scan.Stopped));
        Assert.NotNull(scan.FinishedAt);

        // Nothing is left for the next start.
        var third = s.New();
        third.Restore();
        Assert.Equal(0, third.PendingCount);
    }

    [Fact]
    public async Task ARetry_SurvivesARestart_WithItsTimeAndCount_UnlessThePluginIsOff()
    {
        using var s = new Setup();
        s.Videos[1] = new(DescribeStatus.NotLinkedYet, null, "not linked");
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        for (var i = 1; i < SubtitleQueue.MaxLinkAttempts; i++)
        {
            await s.Run();
            s.H.Time.Advance(SubtitleQueue.LinkRetryDelay);
        }

        s.H.Config.Enabled = false;
        var off = s.New();
        off.Restore();
        Assert.Equal(0, off.PendingCount);

        s.H.Config.Enabled = true;
        var queue = s.New();
        queue.Restore();
        Assert.Equal(1, queue.PendingCount);
        await queue.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, queue.PendingCount); // Not before Shoko had time to start.
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await queue.RunDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, queue.PendingCount); // That was the last attempt.
    }

    [Fact]
    public async Task AStoppedScan_DoesNotComeBack()
    {
        using var s = new Setup();
        s.Ready(1, "Test Show - 01.mkv", 1);
        s.Queue.StartBackfill();
        s.Queue.StopBackfill();
        await s.Run();

        var queue = s.New();
        queue.Restore();
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task GoneVideo_IsDropped()
    {
        using var s = new Setup();
        s.Queue.Enqueue(42);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task ARemovedFileWithAWrittenSubtitle_QueuesTheEpisodesOtherCopies()
    {
        using var s = new Setup();
        var first = s.Ready(1, "Show/Test Show - 01.mkv", 1);
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromHours(1));
        await s.Run();
        Assert.Single(s.H.Records.All);

        // A second copy of the episode; the first is deleted as a duplicate.
        s.Ready(2, "Show/Test Show - 01 [BD].mkv", 1);
        File.Delete(first);

        Assert.Equal(1, s.Queue.HandleDeleted(1, first, [2]));
        s.H.Time.Advance(TimeSpan.FromHours(1));
        await s.Run();

        Assert.Contains("Show/Test Show - 01 [BD].ja.ass", s.H.Library.Files());
    }

    [Fact]
    public void ARemovedFileThePluginNeverWroteFor_QueuesNothing()
    {
        using var s = new Setup();
        s.Ready(2, "Show/Test Show - 01 [BD].mkv", 1);

        Assert.Equal(0, s.Queue.HandleDeleted(1, "/somewhere/else.mkv", [2]));
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task AScanWhileJimakuRefusesEverything_AsksAFewTimesOnly()
    {
        using var s = new Setup();
        for (var i = 1; i <= 100; i++)
            s.Ready(i, $"Show/Test Show - {i:000}.mkv", 1);
        for (var i = 0; i < 1000; i++)
            s.H.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));

        s.Queue.StartBackfill();
        for (var i = 0; i < 180; i++)
        {
            await s.Run();
            s.H.Time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(0, s.Queue.PendingCount);
        Assert.Equal(JimakuClient.MaxForbidden * SubtitleQueue.MaxFailedAttempts, s.H.Jimaku.Requests.Count);

        // Jimaku answers again: the tries still to come get their subtitles, without anyone's doing.
        s.Queue.StartBackfill();
        await s.Run();
        s.H.Jimaku.Interjections.Clear();
        s.H.Time.Advance(SubtitleQueue.FailedRetryDelay);
        await s.Run();
        Assert.Equal(100, s.H.Records.All.Count);
    }

    [Fact]
    public async Task RefusedFiles_DoNotStopTheSearches_AndAnAnswerStartsTheCountOver()
    {
        using var s = new Setup();
        var ct = TestContext.Current.CancellationToken;
        var file = (await s.H.Client.GetFilesAsync(7, null, ct))[0];
        async Task Refused()
        {
            s.H.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
            await Assert.ThrowsAsync<HttpRequestException>(() => s.H.Client.DownloadAsync(file, 1 << 20, ct));
        }

        await Refused();
        await Refused();
        await s.H.Client.DownloadAsync(file, 1 << 20, ct);
        await Refused();
        await Refused();
        await Refused();
        var requests = s.H.Jimaku.Requests.Count;
        Assert.Contains("403", (await Assert.ThrowsAsync<JimakuException>(() => s.H.Client.DownloadAsync(file, 1 << 20, ct))).Message);
        Assert.Equal(requests, s.H.Jimaku.Requests.Count);

        Assert.NotNull(await s.H.Client.FindByAnilistAsync(100, ct));
        s.H.Time.Advance(JimakuClient.ForbiddenRest);
        await s.H.Client.DownloadAsync(file, 1 << 20, ct);
    }

    [Fact]
    public async Task TheReportOfAScan_IsWholeAfterARestart()
    {
        using var s = new Setup();
        for (var i = 1; i <= 9; i++)
            s.Ready(i, $"Show/Test Show - {i}.mkv", 1);
        // Shoko stops at the fourth video, soon after the report was saved last.
        using var stop = new CancellationTokenSource();
        s.Queue.StartBackfill();
        var done = 0;
        s.OnDescribe = () => { if (++done is 4) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Queue.RunDueAsync(stop.Token));
        await s.Queue.StopAsync(TestContext.Current.CancellationToken);
        s.OnDescribe = null;

        var queue = s.New();
        queue.Restore();
        for (var i = 0; i < 3; i++)
        {
            s.H.Time.Advance(SubtitleQueue.FailedRetryDelay);
            await queue.RunDueAsync(TestContext.Current.CancellationToken);
        }

        var scan = queue.Report.Snapshot()!;
        Assert.Equal((9, 9), (scan.Total, scan.Items.Count));
        Assert.NotNull(scan.FinishedAt);
    }
}
