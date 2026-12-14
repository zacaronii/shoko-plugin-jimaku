// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class ReportTests
{
    /// <summary>Two series: AniDB 10 ("Test Show", videos 1 and 2) and AniDB 20 ("Other Show", video 3).</summary>
    private sealed class Setup : IDisposable, ILibraryLookup
    {
        public Harness H { get; } = new();

        public Dictionary<int, DescribeResult> Videos { get; } = [];

        public ReportStore Store { get; }

        public SubtitleQueue Queue { get; }

        public ReportService Report { get; }

        public string StoreFile { get; }

        public int Saves { get; private set; }

        public Setup()
        {
            H.Map[10] = [new MappingTarget(100, 1, 12, 1)];
            H.Map[20] = [new MappingTarget(200, 1, 12, 1)];
            H.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), ("Test Show - 01.ass", Subs.Ass("1")), ("Test Show - 02.ass", Subs.Ass("2")));
            H.Jimaku.Add(new FakeJimaku.Entry(8, 200, "Other Show"), ("Other Show - 01.ass", Subs.Ass("o1")));
            StoreFile = Path.Combine(H.Library.Root.FullName, ".plugin", "last-scan.json");
            Store = new ReportStore(StoreFile, H.Time, H.Log);
            Queue = new SubtitleQueue(id => Videos.TryGetValue(id, out var d) ? d : null, () => Videos.Keys, H.Service, H.Records, () => H.Config, H.Time, H.Log, Store, SeriesVideoIDs);
            Report = new ReportService(Store, H.Records, this, () => H.Config, c => { Saves++; return true; });
        }

        public string Ready(int id, int anidb, string relativePath, int episode, bool awaiting = false, bool embedded = false)
        {
            var path = H.Library.Video(relativePath);
            var title = anidb == 10 ? "Test Show" : "Other Show";
            var job = Harness.Job(path, anidb: anidb, episode: episode, awaiting: awaiting, embedded: embedded) with { VideoID = id, Title = title };
            Videos[id] = new(DescribeStatus.Ready, job, string.Empty, null, anidb, title, episode.ToString());
            return path;
        }

        public void Standard()
        {
            Ready(1, 10, "Test Show/Test Show - 01.mkv", 1);
            Ready(2, 10, "Test Show/Test Show - 02.mkv", 2);
            Ready(3, 20, "Other Show/Other Show - 01.mkv", 1);
        }

        public Task Run() => Queue.RunDueAsync(TestContext.Current.CancellationToken);

        public VideoSeries? SeriesOfVideo(int videoID)
            => Videos.TryGetValue(videoID, out var d) && d.AnidbAnimeID > 0 ? new(d.AnidbAnimeID, d.Title!, d.Episode!, Found.GetValueOrDefault(videoID)) : null;

        /// <summary>The videos themselves, for the tests that check them.</summary>
        public Dictionary<int, FoundVideo> Found { get; } = [];

        public string? SeriesTitle(int anidbAnimeID) => anidbAnimeID switch { 10 => "Test Show", 20 => "Other Show", 30 => "Third Show", _ => null };

        public IReadOnlyList<int> SeriesVideoIDs(int anidbAnimeID) => [.. Videos.Where(v => v.Value.AnidbAnimeID == anidbAnimeID).Select(v => v.Key)];

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task Scan_IsPersisted_WithCountsAndSkipReasons()
    {
        using var s = new Setup();
        s.Standard();
        s.Ready(4, 20, "Other Show/Other Show - 02.mkv", 2, embedded: true);
        s.Videos[5] = new(DescribeStatus.Unsupported, null, "episode 1 is a Special", SkipReason.Special, 20, "Other Show", "S1");
        s.Videos[6] = new(DescribeStatus.Unsupported, null, "the video holds 2 episodes", SkipReason.MultiEpisode, 20, "Other Show", "3-4");
        s.Ready(7, 20, "drop/Other Show - 05.mkv", 5, awaiting: true);
        s.H.Config.DryRun = true;

        s.Queue.StartBackfill();
        await s.Run();

        var scan = new ReportStore(s.StoreFile, s.H.Time, s.H.Log).Snapshot()!;
        Assert.True(scan.DryRun);
        Assert.NotNull(scan.StartedAt);
        Assert.NotNull(scan.FinishedAt);
        Assert.False(scan.Stopped);
        Assert.Equal(7, scan.Total);
        var by = scan.Items.ToDictionary(i => i.VideoID);
        Assert.Equal(ReportStatus.WouldWrite, by[1].Status);
        Assert.Equal("Test Show - 01.ass", by[1].File);
        Assert.Equal(ReportStatus.WouldWrite, by[2].Status);
        Assert.Equal((ReportStatus.Skipped, SkipReason.Embedded), (by[4].Status, by[4].Skip));
        Assert.Equal((ReportStatus.Skipped, SkipReason.Special, "S1", 20), (by[5].Status, by[5].Skip, by[5].Episode, by[5].AnidbAnimeID));
        Assert.Equal((ReportStatus.Skipped, SkipReason.MultiEpisode), (by[6].Status, by[6].Skip));
        // A scan does not wait for Shoko's move; the move event queues it again.
        Assert.Equal((ReportStatus.Skipped, SkipReason.Waiting), (by[7].Status, by[7].Skip));
        Assert.Equal(0, s.Queue.PendingCount);
    }

    [Fact]
    public async Task Scan_NotFoundAndHasJapanese_AreTheirOwnStatuses()
    {
        using var s = new Setup();
        s.Standard();
        var four = s.Ready(4, 10, "Test Show/Test Show - 04.mkv", 4);
        File.WriteAllText(Sidecars.TargetPath(s.Videos[2].Job!.Locations[0].Path, "ja", "srt"), "1\n00:00:01,000 --> 00:00:02,000\nx\n");

        s.Queue.StartBackfill();
        await s.Run();

        var by = s.Store.Snapshot()!.Items.ToDictionary(i => i.VideoID);
        Assert.Equal(ReportStatus.Written, by[1].Status);
        Assert.Equal(ReportStatus.HasJapanese, by[2].Status);
        Assert.Null(by[2].Skip);
        Assert.Equal(ReportStatus.NotFound, by[4].Status);
        Assert.Contains("episode 4", by[4].Reason);
        Assert.True(File.Exists(four));
    }

    [Fact]
    public async Task ExcludedSeries_IsSkipped_WithTheReasonExcluded()
    {
        using var s = new Setup();
        s.Standard();
        Assert.True(s.Report.SetExcluded(20, true));
        Assert.Equal([20], s.H.Config.ExcludedSeries);

        s.Queue.StartBackfill();
        await s.Run();

        Assert.Equal(["Other Show/Other Show - 01.mkv", "Test Show/Test Show - 01.ja.ass", "Test Show/Test Show - 01.mkv", "Test Show/Test Show - 02.ja.ass", "Test Show/Test Show - 02.mkv"], s.H.Library.Files());
        Assert.DoesNotContain(s.H.Jimaku.ApiCalls, c => c.Contains("anilist_id=200"));
        var three = s.Store.Snapshot()!.Items.Single(i => i.VideoID == 3);
        Assert.Equal((ReportStatus.Skipped, SkipReason.Excluded), (three.Status, three.Skip));
        var row = s.Report.Build().Series.Single(r => r.AnidbAnimeID == 20);
        Assert.True(row.Excluded);

        // Excluded again is no change; included again saves.
        var saves = s.Saves;
        Assert.True(s.Report.SetExcluded(20, true));
        Assert.Equal(saves, s.Saves);
        Assert.True(s.Report.SetExcluded(20, false));
        Assert.Empty(s.H.Config.ExcludedSeries);
    }

    [Fact]
    public async Task ExcludedSeries_EventsToo()
    {
        using var s = new Setup();
        s.Standard();
        s.H.Config.ExcludedSeries = [10];
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Empty(s.H.Jimaku.Requests);
        Assert.Null(s.Store.Snapshot());
    }

    [Fact]
    public async Task RecheckSeries_QueuesOnlyThatSeries_FollowingDryRun_AndReplacesItsRows()
    {
        using var s = new Setup();
        s.Standard();
        s.H.Config.DryRun = true;
        s.Queue.StartBackfill();
        await s.Run();
        Assert.All(s.Store.Snapshot()!.Items, i => Assert.Equal(ReportStatus.WouldWrite, i.Status));

        s.H.Config.DryRun = false;
        s.H.Config.Enabled = false; // Like the scan, it works when automatic handling is off.
        var (queued, dryRun) = s.Queue.QueueSeries(10);
        Assert.Equal(2, queued);
        Assert.False(dryRun);
        Assert.Equal(2, s.Queue.ReportPending);
        await s.Run();

        Assert.Equal(["Other Show/Other Show - 01.mkv", "Test Show/Test Show - 01.ja.ass", "Test Show/Test Show - 01.mkv", "Test Show/Test Show - 02.ja.ass", "Test Show/Test Show - 02.mkv"], s.H.Library.Files());
        var by = s.Store.Snapshot()!.Items.ToDictionary(i => i.VideoID);
        Assert.Equal(ReportStatus.Written, by[1].Status);
        Assert.Equal(ReportStatus.Written, by[2].Status);
        Assert.Equal(ReportStatus.WouldWrite, by[3].Status);
        Assert.Equal(0, s.Queue.ReportPending);
    }

    [Fact]
    public async Task UndoSeries_LeavesOtherSeriesAlone_AndKeepsChangedFiles()
    {
        using var s = new Setup();
        s.Standard();
        s.Queue.StartBackfill();
        await s.Run();
        Assert.Equal(3, s.H.Records.All.Count);

        // The user edited episode 2's subtitle.
        var two = Sidecars.TargetPath(s.Videos[2].Job!.Locations[0].Path, "ja", "ass");
        File.AppendAllText(two, "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,fixed\n");

        var result = s.Report.UndoSeries(10);

        Assert.Equal(new UndoResult(1, 1, 0), result);
        Assert.Equal(["Other Show/Other Show - 01.ja.ass", "Other Show/Other Show - 01.mkv", "Test Show/Test Show - 01.mkv", "Test Show/Test Show - 02.ja.ass", "Test Show/Test Show - 02.mkv"], s.H.Library.Files());
        Assert.Equal(20, Assert.Single(s.H.Records.All).AnidbAnimeID);
        var by = s.Store.Snapshot()!.Items.ToDictionary(i => i.VideoID);
        Assert.Equal(ReportStatus.Skipped, by[1].Status);
        Assert.Equal(ReportStatus.Written, by[2].Status); // kept: the user changed it
        Assert.Equal(ReportStatus.Written, by[3].Status);
    }

    [Fact]
    public void UndoSeries_FindsTheSeriesOfOldRecords_ThroughShoko()
    {
        using var s = new Setup();
        s.Standard();
        var one = Sidecars.TargetPath(s.Videos[1].Job!.Locations[0].Path, "ja", "ass");
        var other = Sidecars.TargetPath(s.Videos[3].Job!.Locations[0].Path, "ja", "ass");
        File.WriteAllBytes(one, Subs.Ass("1"));
        File.WriteAllBytes(other, Subs.Ass("o1"));
        // Records written before 0.2.0 have no series.
        s.H.Records.Add(new SidecarRecord { VideoID = 1, VideoPath = s.Videos[1].Job!.Locations[0].Path, Path = one, Sha256 = Sidecars.Hash(Subs.Ass("1")) });
        s.H.Records.Add(new SidecarRecord { VideoID = 3, VideoPath = s.Videos[3].Job!.Locations[0].Path, Path = other, Sha256 = Sidecars.Hash(Subs.Ass("o1")) });

        Assert.Equal(new UndoResult(1, 0, 0), s.Report.UndoSeries(10));
        Assert.False(File.Exists(one));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void UndoSeries_LeavesAnOldRecordAlone_WhoseVideoNumberIsAnotherVideoNow()
    {
        using var s = new Setup();
        s.Standard();
        var written = s.H.Library.Video("Third Show/Third Show - 01.mkv");
        var subtitle = Sidecars.TargetPath(written, "ja", "ass");
        File.WriteAllBytes(subtitle, Subs.Ass("t1"));
        s.H.Records.Add(new SidecarRecord { VideoID = 1, VideoPath = written, Path = subtitle, Sha256 = Sidecars.Hash(Subs.Ass("t1")) });
        // Video 1 is an episode of series 10 now.
        s.Found[1] = new(1, "hash-1", 1000, [s.Videos[1].Job!.Locations[0].Path]);

        Assert.Equal(new UndoResult(0, 0, 0), s.Report.UndoSeries(10));
        Assert.True(File.Exists(subtitle));
        Assert.DoesNotContain(s.Report.Build().Series, r => r.AnidbAnimeID == 10 && r.PluginFiles > 0);
    }

    [Fact]
    public async Task Report_ListsWhatWasWrittenEarlier_AndExcludedSeries()
    {
        using var s = new Setup();
        s.Standard();
        // Written by an import, before any scan.
        s.Queue.Enqueue(1);
        s.H.Time.Advance(TimeSpan.FromMinutes(3));
        await s.Run();
        Assert.Null(s.Store.Snapshot());
        s.H.Config.ExcludedSeries = [30];

        var rows = s.Report.Build().Series;
        var test = rows.Single(r => r.AnidbAnimeID == 10);
        Assert.Equal("Test Show", test.Title);
        Assert.Equal(1, test.PluginFiles);
        var episode = Assert.Single(test.Episodes);
        Assert.Equal((ReportStatus.Written, true, "1", "Test Show - 01.ass"), (episode.Status, episode.Earlier, episode.Episode, episode.File));
        var third = rows.Single(r => r.AnidbAnimeID == 30);
        Assert.Equal(("Third Show", true), (third.Title, third.Excluded));
        Assert.Empty(third.Episodes);

        // A later dry-run scan finds the plugin's own file: still shown as written.
        s.H.Config.DryRun = true;
        s.Queue.StartBackfill();
        await s.Run();
        rows = s.Report.Build().Series;
        test = rows.Single(r => r.AnidbAnimeID == 10);
        Assert.Equal([("1", ReportStatus.Written), ("2", ReportStatus.WouldWrite)], test.Episodes.Select(e => (e.Episode, e.Status)));
        Assert.Equal(ReportStatus.HasJapanese, s.Store.Snapshot()!.Items.Single(i => i.VideoID == 1).Status);
    }

    [Fact]
    public async Task FetchAnyway_PutsTheSeriesOnTheAlwaysFetchList_AndTheReportNotesIt()
    {
        using var s = new Setup();
        s.Standard();
        s.Ready(4, 20, "Other Show/Other Show - 02.mkv", 2, embedded: true);
        s.H.Jimaku.Files[8]["Other Show - 02.ass"] = Subs.Ass("o2");
        s.Queue.StartBackfill();
        await s.Run();
        Assert.Equal(SkipReason.Embedded, s.Store.Snapshot()!.Items.Single(i => i.VideoID == 4).Skip);

        Assert.True(s.Report.SetAlwaysFetch(20, true));
        Assert.Equal([20], s.H.Config.AlwaysFetchSeries);
        s.Queue.QueueSeries(20);
        await s.Run();

        var four = s.Store.Snapshot()!.Items.Single(i => i.VideoID == 4);
        Assert.Equal((ReportStatus.Written, SubtitleService.AlwaysFetchNote), (four.Status, four.Note));
        var row = s.Report.Build().Series.Single(r => r.AnidbAnimeID == 20);
        Assert.True(row.AlwaysFetch);
        Assert.Equal(SubtitleService.AlwaysFetchNote, row.Episodes.Single(e => e.VideoID == 4).Note);
        Assert.False(s.Report.Build().Series.Single(r => r.AnidbAnimeID == 10).AlwaysFetch);

        // On again is no change; off again saves.
        var saves = s.Saves;
        Assert.True(s.Report.SetAlwaysFetch(20, true));
        Assert.Equal(saves, s.Saves);
        Assert.True(s.Report.SetAlwaysFetch(20, false));
        Assert.Empty(s.H.Config.AlwaysFetchSeries);
    }

    [Fact]
    public void AlwaysFetchSeries_HaveARow_EvenWithoutVideos()
    {
        using var s = new Setup();
        s.H.Config.AlwaysFetchSeries = [30];

        var row = Assert.Single(s.Report.Build().Series);
        Assert.Equal(("Third Show", true, false), (row.Title, row.AlwaysFetch, row.Excluded));
    }

    [Fact]
    public async Task StoppedScan_IsMarkedStopped()
    {
        using var s = new Setup();
        s.Standard();
        s.Queue.StartBackfill();
        s.Queue.StopBackfill();
        await s.Run();
        var scan = s.Store.Snapshot()!;
        Assert.True(scan.Stopped);
        Assert.NotNull(scan.FinishedAt);
        Assert.Empty(scan.Items);
    }

    [Fact]
    public void Episodes_AreSortedRegularFirst_ByNumber()
    {
        var scan = new ScanRecord
        {
            Items =
            [
                new() { VideoID = 1, AnidbAnimeID = 10, Title = "T", Episode = "S1" },
                new() { VideoID = 2, AnidbAnimeID = 10, Title = "T", Episode = "10" },
                new() { VideoID = 3, AnidbAnimeID = 10, Title = "T", Episode = "2" },
                new() { VideoID = 4, AnidbAnimeID = 10, Title = "T", Episode = "C1" },
            ],
        };
        var row = Assert.Single(SeriesReport.Build(scan, [], [], null));
        Assert.Equal(["2", "10", "S1", "C1"], row.Episodes.Select(e => e.Episode));
    }
}
