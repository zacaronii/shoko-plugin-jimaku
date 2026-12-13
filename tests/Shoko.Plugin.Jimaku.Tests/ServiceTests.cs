// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku.Tests;

public class ServiceTests
{
    private static Harness WithShow(params (string Name, byte[] Content)[] files)
    {
        var h = new Harness();
        h.Map[10] = [new MappingTarget(100, 1, 12, 1)];
        h.Jimaku.Add(new FakeJimaku.Entry(7, 100, "Test Show"), files);
        return h;
    }

    [Fact]
    public async Task WritesTheEpisodesAss_NextToTheVideo_AndRecordsIt()
    {
        using var h = WithShow(("[G] Test Show - 01.srt", Subs.Srt()), ("[G] Test Show - 02.ass", Subs.Ass("two")), ("[G] Test Show - 01.ass", Subs.Ass("one")));
        var video = h.Library.Video("Test Show/Test Show - 01.mkv");

        var result = await h.Run(Harness.Job(video));

        Assert.Equal(Outcome.Written, result.Outcome);
        Assert.Equal(["Test Show/Test Show - 01.ja.ass", "Test Show/Test Show - 01.mkv"], h.Library.Files());
        Assert.Equal(Subs.Ass("one"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
        Assert.Equal(["[G] Test Show - 01.ass"], h.Jimaku.Downloads);
        var record = Assert.Single(h.Records.All);
        Assert.Equal(video, record.VideoPath);
        Assert.Equal(7, record.JimakuEntryID);
        Assert.Equal(Sidecars.Hash(Subs.Ass("one")), record.Sha256);
    }

    [Fact]
    public async Task TheRecordKeepsTheVideosHashAndSize()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");

        await h.Run(Harness.Job(video) with { Ed2k = "FEDCBA9876543210FEDCBA9876543210", FileSize = 123_456_789 });

        var record = Assert.Single(h.Records.All);
        Assert.Equal(("FEDCBA9876543210FEDCBA9876543210", 123_456_789L), (record.Ed2k, record.FileSize));
    }

    [Fact]
    public async Task DryRun_WritesNothing_AndDownloadsNothing()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        h.Config.DryRun = true;
        var video = h.Library.Video("Test Show/Test Show - 01.mkv");

        var result = await h.Run(Harness.Job(video));

        Assert.Equal(Outcome.DryRun, result.Outcome);
        Assert.Equal(["Test Show/Test Show - 01.mkv"], h.Library.Files());
        Assert.Empty(h.Jimaku.Downloads);
        Assert.Empty(h.Records.All);
        Assert.Contains(h.Log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("Dry run: would download [G] Test Show - 01.ass") && l.Message.Contains("Test Show - 01.ja.ass"));
    }

    [Fact]
    public async Task DryRun_WithAnArchive_DownloadsNothing()
    {
        using var h = WithShow(("[G] Test Show - 01-12.zip", Subs.Zip(("Test Show - 01.ass", Subs.Ass()))));
        h.Config.DryRun = true;
        var video = h.Library.Video("Test Show - 01.mkv");

        Assert.Equal(Outcome.DryRun, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Empty(h.Jimaku.Downloads);
        Assert.Equal(["Test Show - 01.mkv"], h.Library.Files());
    }

    [Fact]
    public async Task NeverOverwrites_AFileAtTheTarget()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        // Not named as Japanese, so the plugin looks; but the target name is taken.
        var target = Sidecars.TargetPath(video, "ja", "ass");
        File.WriteAllText(target, "not a subtitle the plugin wrote");
        h.Config.LanguageTag = "ja";

        // A file at the exact target counts as a Japanese sidecar, so nothing is fetched.
        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal("not a subtitle the plugin wrote", File.ReadAllText(target));
        Assert.Empty(h.Jimaku.ApiCalls);
    }

    [Fact]
    public async Task NeverOverwrites_EvenWhenAFileAppearsAtTheLastMoment()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        var target = Sidecars.TargetPath(video, "ja", "ass");
        // Something writes the target while the plugin downloads.
        h.Jimaku.Interjections.Enqueue(() =>
        {
            File.WriteAllText(target, "raced");
            return FakeJimaku.Json("""[{"id":7,"name":"Test Show","anilist_id":100,"flags":{"anime":true}}]""");
        });

        var result = await h.Run(Harness.Job(video));

        Assert.Equal(Outcome.Skipped, result.Outcome);
        Assert.Equal("raced", File.ReadAllText(target));
        Assert.Empty(h.Records.All);
    }

    [Fact]
    public async Task ExistingJapaneseSidecar_SkipsWithoutAskingJimaku()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        File.WriteAllText(Path.Combine(h.Library.Root.FullName, "Test Show - 01.jpn.srt"), "x");

        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Empty(h.Jimaku.Requests);
    }

    [Fact]
    public async Task EmbeddedJapanese_SkipsWhenSet()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");

        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video, embedded: true))).Outcome);
        h.Config.SkipIfEmbeddedJapanese = false;
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, embedded: true))).Outcome);
    }

    [Fact]
    public async Task EmbeddedTrackLabelledJapanese_WithEnglishText_IsFetchedFor_WithANote()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        var lines = new[] { "Where are you going?", "I told you, it's not like that.", "We have to hurry.", "Is that what you think?", "Don't worry about it.", "The festival is tomorrow.", "What are you doing here?", "You forgot your umbrella.", "Let's go, we're late.", "I can't believe it." };
        File.WriteAllBytes(video, Mkv.File([new(2, 222, "S_TEXT/ASS")], lines.Select((l, i) => new Mkv.Line(2, TimeSpan.FromSeconds(10 * i), Mkv.Ass(i, l)))));
        var track = new EmbeddedTrack(2, "222", null, "ass ass s_text/ass");

        var result = await h.Run(Harness.Job(video, tracks: [track]));

        Assert.Equal(Outcome.Written, result.Outcome);
        Assert.Equal("embedded track is labelled Japanese but its text is English", result.Note);
        Assert.True(File.Exists(Sidecars.TargetPath(video, "ja", "ass")));
    }

    [Fact]
    public async Task EmbeddedTrackWithJapaneseText_OrUnreadable_StillSkips()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        var track = new EmbeddedTrack(2, null, null, "ass ass s_text/ass");

        // The library's stand-in video is no real Matroska file: the label is trusted.
        var result = await h.Run(Harness.Job(video, tracks: [track]));

        Assert.Equal((Outcome.Skipped, SkipReason.Embedded), (result.Outcome, result.Skip));
        Assert.Null(result.Note);
        Assert.Empty(h.Jimaku.Requests);
    }

    [Fact]
    public async Task EmbeddedTrackTitledEnglish_IsFetchedFor()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        h.Config.DryRun = true;
        var video = h.Library.Video("Test Show - 01.mkv");

        var result = await h.Run(Harness.Job(video, tracks: [new EmbeddedTrack(3, null, "English", "pgs?")]));

        Assert.Equal(Outcome.DryRun, result.Outcome);
        Assert.Equal(EmbeddedTrackCheck.TitleNote, result.Note);
    }

    [Fact]
    public async Task AlwaysFetchSeries_IgnoresTheEmbeddedTrack_ButNotTheNeverFetchList()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        h.Config.AlwaysFetchSeries = [10];

        var result = await h.Run(Harness.Job(video, embedded: true));
        Assert.Equal(Outcome.Written, result.Outcome);
        Assert.Equal(SubtitleService.AlwaysFetchNote, result.Note);

        // Another series is still skipped.
        var other = h.Library.Video("Other - 01.mkv");
        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(other, anidb: 11, embedded: true))).Outcome);

        // Excluded wins.
        h.Config.ExcludedSeries = [10];
        Assert.Equal(SkipReason.Excluded, (await h.Run(Harness.Job(video, embedded: true))).Skip);
    }

    [Fact]
    public async Task DeletedByTheUser_IsNotFetchedAgain()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video))).Outcome);
        File.Delete(Sidecars.TargetPath(video, "ja", "ass"));

        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal(["Test Show - 01.mkv"], h.Library.Files());
    }

    [Fact]
    public async Task InADropSourceFolder_WaitsForTheMove_UnlessToldNotTo()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("drop/Test Show - 01.mkv");

        Assert.Equal(Outcome.Retry, (await h.Run(Harness.Job(video, awaiting: true))).Outcome);
        Assert.Equal(["drop/Test Show - 01.mkv"], h.Library.Files());
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, awaiting: true), ignoreRelocation: true)).Outcome);
    }

    [Fact]
    public async Task SecondCour_UsesTheMappingOffset()
    {
        using var h = new Harness();
        // AniDB 20 episodes 13- are AniList 200 episodes 1-.
        h.Map[20] = [new MappingTarget(100, 1, 12, 1), new MappingTarget(200, 13, null, 1)];
        h.Jimaku.Add(new FakeJimaku.Entry(8, 200, "Test Show Part 2"), ("Test Show Part 2 - 01.ass", Subs.Ass("p2e1")), ("Test Show Part 2 - 02.ass", Subs.Ass("p2e2")));
        var video = h.Library.Video("Test Show - 14.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, anidb: 20, episode: 14))).Outcome);
        Assert.Equal(Subs.Ass("p2e2"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
        Assert.Contains(h.Jimaku.ApiCalls, c => c.Contains("anilist_id=200"));
    }

    [Fact]
    public async Task ShokoLink_IsUsedFirst()
    {
        using var h = new Harness();
        h.Jimaku.Add(new FakeJimaku.Entry(9, 300, "Linked"), ("Linked - 03.srt", Subs.Srt("linked")));
        var video = h.Library.Video("Linked - 03.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, anidb: 99, episode: 3, linked: [300]))).Outcome);
        Assert.True(File.Exists(Sidecars.TargetPath(video, "ja", "srt")));
    }

    [Fact]
    public async Task NoMapping_OrNoEntry_IsNotFound()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        Assert.Equal(Outcome.NotFound, (await h.Run(Harness.Job(video, anidb: 55))).Outcome);
        Assert.Empty(h.Jimaku.Requests);

        h.Map[56] = [MappingTarget.Identity(999)];
        Assert.Equal(Outcome.NotFound, (await h.Run(Harness.Job(video, anidb: 56))).Outcome);
        Assert.Equal(["Test Show - 01.mkv"], h.Library.Files());
    }

    [Fact]
    public async Task NoLocalMatch_FallsBackToJimakusOwnEpisodeFilter()
    {
        using var h = WithShow(("Test Show Kanketsu-hen.ass", Subs.Ass("final")), ("Test Show - 01.ass", Subs.Ass()));
        h.Jimaku.EpisodeFilter[(7, 12)] = ["Test Show Kanketsu-hen.ass"];
        var video = h.Library.Video("Test Show - 12.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, episode: 12))).Outcome);
        Assert.Equal(Subs.Ass("final"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
        Assert.Contains(h.Jimaku.ApiCalls, c => c.EndsWith("/files?episode=12"));
    }

    [Fact]
    public async Task Archive_TakesTheEpisodeOutOfTheZip()
    {
        var zip = Subs.Zip(("Show/Test Show - 04.ass", Subs.Ass("four")), ("Show/Test Show - 05.ass", Subs.Ass("five")), ("Show/Test Show - 05.srt", Subs.Srt("five")));
        using var h = WithShow(("[G] Test Show - 01-12 [BD].zip", zip), ("[G] Test Show - 01-12 [BD].7z", [1, 2, 3]));
        var video = h.Library.Video("Test Show - 05.mkv");

        var result = await h.Run(Harness.Job(video, episode: 5));

        Assert.Equal(Outcome.Written, result.Outcome);
        Assert.Equal(Subs.Ass("five"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
        Assert.Equal("Show/Test Show - 05.ass", Assert.Single(h.Records.All).ArchiveEntry);
        Assert.Equal(["[G] Test Show - 01-12 [BD].zip"], h.Jimaku.Downloads);
    }

    [Fact]
    public async Task Archive_WithADuplicateEntryName_UsesTheFirst()
    {
        var zip = Subs.Zip(("Show/Test Show - 05.ass", Subs.Ass("first")), ("Show/Test Show - 05.ass", Subs.Ass("second")), ("Show/Test Show - 06.ass", Subs.Ass("six")));
        using var h = WithShow(("[G] Test Show - 01-12 [BD].zip", zip));
        var video = h.Library.Video("Test Show - 05.mkv");

        var result = await h.Run(Harness.Job(video, episode: 5));

        Assert.Equal(Outcome.Written, result.Outcome);
        Assert.Equal(Subs.Ass("first"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
    }

    [Fact]
    public async Task SingleFile_BeatsArchive()
    {
        using var h = WithShow(("[G] Test Show - 01-12.zip", Subs.Zip(("Test Show - 05.ass", Subs.Ass("zip")))), ("Test Show - 05.srt", Subs.Srt("single")));
        var video = h.Library.Video("Test Show - 05.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, episode: 5))).Outcome);
        Assert.True(File.Exists(Sidecars.TargetPath(video, "ja", "srt")));
        Assert.Equal(["Test Show - 05.srt"], h.Jimaku.Downloads);
    }

    [Fact]
    public async Task ArchivesOff_AreNeverDownloaded()
    {
        using var h = WithShow(("[G] Test Show - 01-12.zip", Subs.Zip(("Test Show - 05.ass", Subs.Ass()))));
        h.Config.UseArchives = false;
        var video = h.Library.Video("Test Show - 05.mkv");

        Assert.Equal(Outcome.NotFound, (await h.Run(Harness.Job(video, episode: 5))).Outcome);
        Assert.Empty(h.Jimaku.Downloads);
    }

    [Fact]
    public async Task NotASubtitle_IsNotWritten()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Encoding.UTF8.GetBytes("<html>error</html>")));
        var video = h.Library.Video("Test Show - 01.mkv");

        Assert.Equal(Outcome.Failed, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal(["Test Show - 01.mkv"], h.Library.Files());
    }

    [Fact]
    public async Task EveryLocation_GetsItsOwnSidecar()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var a = h.Library.Video("A/Test Show - 01.mkv");
        var b = h.Library.Video("B/Copy - 01.mkv");
        var job = Harness.Job(a) with { Locations = [new(a, false), new(b, false)] };

        Assert.Equal(Outcome.Written, (await h.Run(job)).Outcome);
        Assert.Equal(["A/Test Show - 01.ja.ass", "A/Test Show - 01.mkv", "B/Copy - 01.ja.ass", "B/Copy - 01.mkv"], h.Library.Files());
        Assert.Single(h.Jimaku.Downloads);
        Assert.Equal(2, h.Records.All.Count);
    }

    [Fact]
    public async Task LanguageTag_IsUsedInTheName()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        h.Config.LanguageTag = "jpn";
        var video = h.Library.Video("Test Show - 01.mkv");

        await h.Run(Harness.Job(video));
        Assert.Equal(["Test Show - 01.jpn.ass", "Test Show - 01.mkv"], h.Library.Files());
    }

    [Fact]
    public async Task NoKey_DoesNothing()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        h.Config.ApiKey = " ";
        var video = h.Library.Video("Test Show - 01.mkv");

        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Empty(h.Jimaku.Requests);
    }

    [Fact]
    public async Task RefusedKey_IsLoggedOnce_AndNotTriedAgainUntilChanged()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        h.Config.ApiKey = "wrong";
        var video = h.Library.Video("Test Show - 01.mkv");

        Assert.Equal(Outcome.Failed, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Single(h.Jimaku.Requests);
        Assert.Single(h.Log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("refused the API key"));

        h.Config.ApiKey = FakeJimaku.Key;
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video))).Outcome);
    }

    [Fact]
    public async Task ARefusedKey_IsTriedAgainAfterAnHour()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        h.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)); // One odd answer to a good key.

        Assert.Equal(Outcome.Failed, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal(Outcome.Skipped, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Single(h.Jimaku.Requests);

        h.Time.Advance(SubtitleService.RefusedKeyRest);
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video))).Outcome);
    }

    [Theory]
    [InlineData(0)] // the search
    [InlineData(2)] // the file itself
    public async Task AForbiddenAnswer_FailsThatVideoOnly(int request)
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass("1")), ("[G] Test Show - 02.ass", Subs.Ass("2")));
        var one = h.Library.Video("Test Show - 01.mkv");
        var two = h.Library.Video("Test Show - 02.mkv");
        if (request is 2)
        {
            // The search and the file list are in the cache by then.
            await h.Client.FindByAnilistAsync(100, TestContext.Current.CancellationToken);
            await h.Client.GetFilesAsync(7, null, TestContext.Current.CancellationToken);
        }

        h.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var result = await h.Run(Harness.Job(one));
        Assert.Equal((Outcome.Failed, false), (result.Outcome, result.KeyRefused));
        Assert.Contains("403", result.Message);
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(two, episode: 2))).Outcome);
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(one))).Outcome);
    }

    [Fact]
    public async Task SecondCour_OfWhichShokoLinksOnlyTheFirst_UsesTheMapping()
    {
        using var h = new Harness();
        h.Map[20] = [new MappingTarget(100, 1, 12, 1), new MappingTarget(200, 13, null, 1)];
        h.Jimaku.Add(new FakeJimaku.Entry(8, 200, "Test Show Part 2"), ("Test Show Part 2 - 02.ass", Subs.Ass("p2e2")));
        var video = h.Library.Video("Test Show - 14.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(video, anidb: 20, episode: 14, linked: [100]))).Outcome);
        Assert.Equal(Subs.Ass("p2e2"), File.ReadAllBytes(Sidecars.TargetPath(video, "ja", "ass")));
    }

    [Fact]
    public async Task ServerErrors_AreRetried_ThenReportedWithoutThrowing()
    {
        using var h = WithShow(("[G] Test Show - 01.ass", Subs.Ass()));
        var video = h.Library.Video("Test Show - 01.mkv");
        for (var i = 0; i < JimakuClient.MaxAttempts; i++)
            h.Jimaku.Interjections.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));

        Assert.Equal(Outcome.Failed, (await h.Run(Harness.Job(video))).Outcome);
        Assert.Equal(JimakuClient.MaxAttempts, h.Jimaku.Requests.Count);
        Assert.Equal(["Test Show - 01.mkv"], h.Library.Files());
    }

    private static Harness WithArchive()
    {
        var zip = Subs.Zip(("Show/Test Show - 01.ass", Subs.Ass("one")), ("Show/Test Show - 02.ass", Subs.Ass("two")), ("Show/Test Show - 03.ass", Subs.Ass("three")));
        return WithShow(("[G] Test Show - 01-12 [TV].zip", zip));
    }

    [Fact]
    public async Task Archive_IsDownloadedOnce_ForSeveralEpisodes()
    {
        using var h = WithArchive();
        var one = h.Library.Video("Test Show - 01.mkv");
        var two = h.Library.Video("Test Show - 02.mkv");

        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(one, episode: 1))).Outcome);
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(two, episode: 2))).Outcome);

        Assert.Equal(["[G] Test Show - 01-12 [TV].zip"], h.Jimaku.Downloads);
        Assert.Equal(Subs.Ass("two"), File.ReadAllBytes(Sidecars.TargetPath(two, "ja", "ass")));
    }

    [Fact]
    public async Task Archive_ChangedOnJimaku_IsDownloadedAgain()
    {
        using var h = WithArchive();
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(h.Library.Video("Test Show - 01.mkv"), episode: 1))).Outcome);

        h.Jimaku.Modified["[G] Test Show - 01-12 [TV].zip"] = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        h.Client.ClearCache();
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(h.Library.Video("Test Show - 02.mkv"), episode: 2))).Outcome);

        Assert.Equal(2, h.Jimaku.Downloads.Count);
    }

    [Fact]
    public async Task Archive_ExpiredCopy_IsDownloadedAgain()
    {
        using var h = WithArchive();
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(h.Library.Video("Test Show - 01.mkv"), episode: 1))).Outcome);

        h.Time.Advance(TimeSpan.FromDays(8));
        h.Client.ClearCache();
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(h.Library.Video("Test Show - 02.mkv"), episode: 2))).Outcome);

        Assert.Equal(2, h.Jimaku.Downloads.Count);
    }

    [Fact]
    public async Task DryRun_SaysWhetherTheArchiveIsCached()
    {
        using var h = WithArchive();
        h.Config.DryRun = true;
        Assert.Equal(Outcome.DryRun, (await h.Run(Harness.Job(h.Library.Video("Test Show - 01.mkv"), episode: 1))).Outcome);
        Assert.Contains(h.Log.Lines, l => l.Message.Contains("Dry run: would download the archive [G] Test Show - 01-12 [TV].zip"));

        h.Config.DryRun = false;
        Assert.Equal(Outcome.Written, (await h.Run(Harness.Job(h.Library.Video("Test Show - 02.mkv"), episode: 2))).Outcome);

        h.Config.DryRun = true;
        Assert.Equal(Outcome.DryRun, (await h.Run(Harness.Job(h.Library.Video("Test Show - 03.mkv"), episode: 3))).Outcome);
        Assert.Contains(h.Log.Lines, l => l.Message.Contains("Dry run: would use the cached copy of the archive [G] Test Show - 01-12 [TV].zip"));
        Assert.Single(h.Jimaku.Downloads);
    }
}
