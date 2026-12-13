// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class RepairTests
{
    /// <summary>A library with written subtitles, and Shoko's view of where each video is now.</summary>
    private sealed class Setup : IDisposable, IVideoFinder
    {
        public const long Size = 734_003_200;

        public TempLibrary Library { get; } = new();

        public ListLogger Log { get; } = new();

        public ManualTime Time { get; } = new();

        public SidecarRecords Records { get; }

        public JimakuConfiguration Config { get; } = new() { Enabled = true, DryRun = false };

        /// <summary>Video ID → its files now; a missing ID is a video Shoko no longer has.</summary>
        public Dictionary<int, List<string>> Shoko { get; } = [];

        /// <summary>Video ID → its ED2K hash (made up).</summary>
        public Dictionary<int, string> Hashes { get; } = [];

        public FoundVideo? ByID(int videoID)
            => Shoko.TryGetValue(videoID, out var paths) ? new(videoID, Hashes.GetValueOrDefault(videoID, string.Empty), Size, [.. paths.Where(File.Exists)]) : null;

        public FoundVideo? ByHash(string ed2k, long size)
            => size == Size && Hashes.FirstOrDefault(h => h.Value == ed2k && Shoko.ContainsKey(h.Key)) is { Value: not null } h ? ByID(h.Key) : null;

        public FoundVideo? ByPath(string path)
            => Shoko.FirstOrDefault(v => v.Value.Contains(path)) is { Value: not null } v ? ByID(v.Key) : null;

        public SubtitleRepair Repair { get; }

        public Setup()
        {
            Records = new SidecarRecords(Path.Combine(Library.Root.FullName, ".plugin", "written.json"), Log);
            Repair = new SubtitleRepair(Records, this, () => Config, Time, Log);
        }

        /// <summary>A video with a subtitle the plugin wrote, as the list records it; without its hash, as versions before 0.4.1 did.</summary>
        public (string Video, string Subtitle) Written(int videoID, string relativeVideo, string content = "テスト", bool hashed = true)
        {
            var video = Library.Video(relativeVideo);
            var subtitle = Sidecars.TargetPath(video, "ja", "ass");
            var bytes = Subs.Ass(content);
            File.WriteAllBytes(subtitle, bytes);
            Records.Add(new SidecarRecord { VideoID = videoID, VideoPath = video, Path = subtitle, Sha256 = Sidecars.Hash(bytes), AnidbAnimeID = 10, SeriesTitle = "Test Show", EpisodeNumber = videoID, Ed2k = hashed ? $"hash-{relativeVideo}" : null, FileSize = hashed ? Size : 0 });
            if (hashed)
                Hashes[videoID] = $"hash-{relativeVideo}";
            Shoko[videoID] = [video];
            return (video, subtitle);
        }

        /// <summary>Another tool renames the video; Shoko finds it on a scan.</summary>
        public string RenameOutside(int videoID, string from, string relativeTo)
        {
            var to = Path.Combine(Library.Root.FullName, relativeTo);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            Shoko[videoID] = [to];
            return to;
        }

        public string Full(string relative) => Path.Combine(Library.Root.FullName, relative);

        public void Dispose() => Library.Dispose();
    }

    [Fact]
    public void DryRun_ListsTheRename_AndChangesNothing()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show/Show - 01.mkv");
        s.RenameOutside(1, video, "Show/Show Renamed - S01E01.mkv");

        var result = s.Repair.RepairAll(dryRun: true);

        var item = Assert.Single(result.Items);
        Assert.Equal((RepairStatus.Repaired, subtitle, s.Full("Show/Show Renamed - S01E01.ja.ass")), (item.Status, item.Path, item.Target));
        Assert.True(result.DryRun);
        Assert.True(File.Exists(subtitle));
        Assert.Equal(video, Assert.Single(s.Records.All).VideoPath);
        Assert.Same(result, s.Repair.Last);
    }

    [Fact]
    public void Repair_RenamesTheSubtitle_ToTheVideosNewName_InItsNewFolder_AndUpdatesTheList()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show/Show - 01.mkv");
        var renamed = s.RenameOutside(1, video, "Show (2024)/Show (2024) - 01 [1080p].mkv");

        var result = s.Repair.RepairAll(dryRun: false);

        Assert.Equal(RepairStatus.Repaired, Assert.Single(result.Items).Status);
        var target = s.Full("Show (2024)/Show (2024) - 01 [1080p].ja.ass");
        Assert.False(File.Exists(subtitle));
        Assert.Equal(Subs.Ass(), File.ReadAllBytes(target));
        var record = Assert.Single(s.Records.All);
        Assert.Equal((renamed, target), (record.VideoPath, record.Path));

        // Run again: all fine.
        Assert.Equal(RepairStatus.Fine, Assert.Single(s.Repair.RepairAll(dryRun: false).Items).Status);
    }

    [Fact]
    public void ATakenTarget_IsAConflict_AndNothingIsOverwritten()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        s.RenameOutside(1, video, "Show - E01.mkv");
        var target = s.Full("Show - E01.ja.ass");
        File.WriteAllText(target, "the user's own subtitle");

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal((RepairStatus.Conflict, target), (item.Status, item.Target));
        Assert.Equal("the user's own subtitle", File.ReadAllText(target));
        Assert.True(File.Exists(subtitle));
    }

    [Fact]
    public void AVideoShokoNoLongerHas_IsOrphaned_AndItsSubtitleIsLeftAlone()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        File.Delete(video);
        s.Shoko.Remove(1);

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal((RepairStatus.Orphaned, subtitle, "Test Show", 1), (item.Status, item.Path, item.Title, item.Episode));
        Assert.True(File.Exists(subtitle));
        Assert.Single(s.Records.All);

        // Known to Shoko but with no file it can reach: orphaned too.
        s.Shoko[1] = [];
        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairAll(dryRun: false).Items).Status);
    }

    [Fact]
    public void AGoneSubtitle_IsMissing_UnlessTheOtherToolRenamedItToo()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        var (video2, subtitle2) = s.Written(2, "Show - 02.mkv", "二");
        s.RenameOutside(1, video, "Show - E01.mkv");
        File.Delete(subtitle);
        s.RenameOutside(2, video2, "Show - E02.mkv");
        File.Move(subtitle2, s.Full("Show - E02.ja.ass"));

        var by = s.Repair.RepairAll(dryRun: false).Items.ToDictionary(i => i.VideoID);

        Assert.Equal(RepairStatus.Missing, by[1].Status);
        Assert.Equal(RepairStatus.Repaired, by[2].Status);
        Assert.Contains("already", by[2].Reason);
        Assert.Equal(s.Full("Show - E02.ja.ass"), s.Records.All.Single(r => r.VideoID == 2).Path);
        Assert.False(File.Exists(s.Full("Show - E01.ja.ass")));
    }

    [Fact]
    public void OnlyTheListsFilesAreTouched()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        var own = s.Full("Show - 01.en.srt");
        File.WriteAllText(own, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        s.RenameOutside(1, video, "Show - E01.mkv");

        s.Repair.RepairAll(dryRun: false);

        Assert.Equal(["Show - 01.en.srt", "Show - E01.ja.ass", "Show - E01.mkv"], s.Library.Files());
    }

    [Fact]
    public void ASrtKeepsItsEnding_AndANameThatDidNotStartWithTheVideosKeepsItsLastTwoParts()
    {
        var record = new SidecarRecord { VideoPath = "/media/Show - 01.mkv", Path = "/media/Show - 01.ja.srt" };
        Assert.Equal(Path.Combine("/media/new", "Show - E01.ja.srt"), SidecarRecords.SidecarPathFor(record, "/media/new/Show - E01.mkv"));

        var odd = new SidecarRecord { VideoPath = "/media/Show - 01.mkv", Path = "/media/something else.jpn.ass" };
        Assert.Equal(Path.Combine("/media", "Show - E01.jpn.ass"), SidecarRecords.SidecarPathFor(odd, "/media/Show - E01.mkv"));
    }

    [Fact]
    public void AVideoWithSeveralFiles_FollowsTheOneWithoutASubtitle_OrIsLeftWhenUnclear()
    {
        using var s = new Setup();
        var (a, subA) = s.Written(1, "one/Show - 01.mkv");
        var b = s.Library.Video("two/Show - 01.mkv");
        var subB = Sidecars.TargetPath(b, "ja", "ass");
        File.WriteAllBytes(subB, Subs.Ass());
        s.Records.Add(new SidecarRecord { VideoID = 1, VideoPath = b, Path = subB, Sha256 = Sidecars.Hash(Subs.Ass()) });
        var renamed = s.RenameOutside(1, a, "one/Show - E01.mkv");
        s.Shoko[1] = [renamed, b];

        var items = s.Repair.RepairAll(dryRun: false).Items;

        Assert.Equal([RepairStatus.Fine, RepairStatus.Repaired], items.Select(i => i.Status).Order());
        Assert.True(File.Exists(s.Full("one/Show - E01.ja.ass")));

        // Two new files in other folders and neither claimed: unclear, left alone.
        using var t = new Setup();
        var (c, subC) = t.Written(5, "x/Show - 05.mkv");
        File.Delete(c);
        t.Shoko[5] = [t.Library.Video("y/Show - 05 v2.mkv"), t.Library.Video("z/Show - 05 v3.mkv")];
        Assert.Equal(RepairStatus.Orphaned, Assert.Single(t.Repair.RepairAll(dryRun: false).Items).Status);
        Assert.True(File.Exists(subC));
    }

    [Fact]
    public void AFileEvent_RepairsThatVideo_FollowingDryRun_AndNothingWhileOff()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        var (video2, subtitle2) = s.Written(2, "Show - 02.mkv", "二");
        s.RenameOutside(1, video, "Show - E01.mkv");
        s.RenameOutside(2, video2, "Show - E02.mkv");

        s.Config.Enabled = false;
        Assert.Empty(s.Repair.RepairVideo(1));
        s.Config.Enabled = true;
        s.Config.DryRun = true;
        Assert.Equal(RepairStatus.Repaired, Assert.Single(s.Repair.RepairVideo(1)).Status);
        Assert.True(File.Exists(subtitle));

        s.Config.DryRun = false;
        Assert.Single(s.Repair.RepairVideo(1));
        Assert.True(File.Exists(s.Full("Show - E01.ja.ass")));
        // The other video is left for its own event or the button.
        Assert.True(File.Exists(subtitle2));
    }

    [Fact]
    public void AVideoShokoImportedAgainUnderANewID_IsFoundByItsHash_AndReLinked()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(3, "Show - 01.mkv", hashed: false);
        s.Hashes[3] = "0123456789ABCDEF0123456789ABCDEF";
        // A first repair fills in the hash and size of a record written before 0.4.1, even in a dry run.
        Assert.Equal(RepairStatus.Fine, Assert.Single(s.Repair.RepairAll(dryRun: true).Items).Status);
        Assert.Equal(("0123456789ABCDEF0123456789ABCDEF", Setup.Size), (s.Records.All[0].Ed2k, s.Records.All[0].FileSize));

        // Renamed outside Shoko; Shoko lost video 3 and imported the file again as video 10512.
        var renamed = s.Library.Root.FullName + "/Show - E01.mkv";
        File.Move(video, renamed);
        s.Shoko.Remove(3);
        s.Shoko[10512] = [renamed];
        s.Hashes[10512] = "0123456789ABCDEF0123456789ABCDEF";

        var dry = Assert.Single(s.Repair.RepairAll(dryRun: true).Items);
        Assert.Equal(RepairStatus.Repaired, dry.Status);
        Assert.Contains("video 10512", dry.Reason);
        Assert.Equal(3, s.Records.All[0].VideoID);

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);
        Assert.Equal((RepairStatus.Repaired, s.Full("Show - E01.ja.ass")), (item.Status, item.Target));
        var record = Assert.Single(s.Records.All);
        Assert.Equal((10512, renamed, s.Full("Show - E01.ja.ass")), (record.VideoID, record.VideoPath, record.Path));
        Assert.False(File.Exists(subtitle));
    }

    [Fact]
    public void ARecordWithoutAHash_IsReLinkedToTheKnownVideoBesideItsSubtitle()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(3, "Show - 01.mkv", hashed: false);
        // Video 3 is lost; the same file is now video 10512 at the same path.
        s.Shoko.Remove(3);
        s.Shoko[10512] = [video];

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal(RepairStatus.Repaired, item.Status);
        Assert.Contains("video 10512", item.Reason);
        Assert.Equal((10512, video, subtitle), (s.Records.All[0].VideoID, s.Records.All[0].VideoPath, s.Records.All[0].Path));
    }

    [Fact]
    public void BothRenamedBackByHand_TheSubtitleIsFoundByItsContent_AndReLinked()
    {
        using var s = new Setup();
        // The list still names the first rename, video 3; the user put both files back under the original name, and Shoko re-imported the video.
        var (video, subtitle) = s.Written(3, "Show - E01.mkv", hashed: false);
        var back = s.Full("Show - 01.mkv");
        File.Move(video, back);
        File.Move(subtitle, s.Full("Show - 01.ja.ass"));
        File.WriteAllText(s.Full("Show - 02.ja.ass"), "another subtitle");
        s.Shoko.Remove(3);
        s.Shoko[10512] = [back];

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal(RepairStatus.Repaired, item.Status);
        var record = Assert.Single(s.Records.All);
        Assert.Equal((10512, back, s.Full("Show - 01.ja.ass")), (record.VideoID, record.VideoPath, record.Path));
        Assert.Equal(["Show - 01.ja.ass", "Show - 01.mkv", "Show - 02.ja.ass"], s.Library.Files());
    }

    [Fact]
    public void AVideoWithNoHashMatchAndNothingBeside_IsStillOrphaned()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(3, "Show - 01.mkv", hashed: false);
        s.Records.Repair(s, dryRun: false, _ => true, s.Log); // fills in no hash: none is known
        File.Delete(video);
        s.Shoko.Remove(3);
        s.Shoko[7] = [s.Library.Video("Other - 01.mkv")];

        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairAll(dryRun: false).Items).Status);
        Assert.True(File.Exists(subtitle));
    }

    [Fact]
    public void TheTimedRepair_LooksOnlyAtStaleRecords_AndRunsAMinuteAfterADetection()
    {
        using var s = new Setup();
        var (video, _) = s.Written(1, "Show - 01.mkv");
        s.Written(2, "Show - 02.mkv", "二");
        s.RenameOutside(1, video, "Show - E01.mkv");

        // Due a minute after start, then hourly.
        Assert.False(s.Repair.RunIfDue());
        s.Time.Advance(SubtitleRepair.AfterDetection);
        Assert.True(s.Repair.RunIfDue());
        Assert.True(File.Exists(s.Full("Show - E01.ja.ass")));
        Assert.Equal(["Show - 02.mkv", "Show - E01.mkv"], s.Records.All.Select(r => Path.GetFileName(r.VideoPath)).Order());

        var (video3, _) = s.Written(3, "Show - 03.mkv", "三");
        s.RenameOutside(3, video3, "Show - E03.mkv");
        s.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(s.Repair.RunIfDue());
        s.Repair.Nudge();
        s.Time.Advance(SubtitleRepair.AfterDetection);
        Assert.True(s.Repair.RunIfDue());
        Assert.True(File.Exists(s.Full("Show - E03.ja.ass")));

        // Only the stale records were looked at.
        Assert.Empty(s.Records.Stale());
        Assert.Empty(s.Repair.RepairStale());

        // Off: nothing.
        var (video4, subtitle4) = s.Written(4, "Show - 04.mkv", "四");
        s.RenameOutside(4, video4, "Show - E04.mkv");
        s.Config.Enabled = false;
        Assert.Empty(s.Repair.RepairStale());
        Assert.True(File.Exists(subtitle4));
    }

    // ---- Shoko's numbers given out anew (its database recreated or an older backup restored)

    /// <summary>Show A's third episode was video 120; Shoko's database was recreated, and 120 is Show B's seventh now.</summary>
    private static (string VideoA, string SubtitleA, string VideoB) Renumbered(Setup s, bool hashed = true)
    {
        var (videoA, subtitleA) = s.Written(120, "A/Show A - 03.mkv", hashed: hashed);
        var videoB = s.Library.Video("B/Show B - 07.mkv");
        s.Shoko[120] = [videoB];
        s.Hashes[120] = "hash-b";
        return (videoA, subtitleA, videoB);
    }

    private static string Listed(Setup s) => File.ReadAllText(s.Full(".plugin/written.json"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANumberThatIsAnotherVideoNow_MovesNothing_AndKeepsTheEntry(bool hashed)
    {
        using var s = new Setup();
        var (_, subtitle, _) = Renumbered(s, hashed);
        var before = Listed(s);
        var files = s.Library.Files();

        // Shoko reports the new video 120 hashed, then the timed repair and the page's button; a day passes.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal((RepairStatus.Orphaned, subtitle), Assert.Single(s.Repair.RepairVideo(120)) is var item ? (item.Status, item.Path) : default);
            s.Repair.RepairStale();
            Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairAll(dryRun: false).Items).Status);
            s.Time.Advance(Day * 2);
        }

        Assert.Equal(files, s.Library.Files());
        Assert.Equal(before, Listed(s));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANumberThatIsAnotherVideoNow_WithTheOldFileGone_MovesNothing_AndKeepsTheEntry(bool hashed)
    {
        using var s = new Setup();
        var (video, subtitle, _) = Renumbered(s, hashed);
        File.Delete(video); // Renamed by another tool, and not imported again yet.
        var before = Listed(s);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairVideo(120)).Status);
            Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
            s.Time.Advance(Day * 2);
        }

        Assert.True(File.Exists(subtitle));
        Assert.Equal(["A/Show A - 03.ja.ass", "B/Show B - 07.mkv"], s.Library.Files());
        Assert.Equal(before, Listed(s));
    }

    [Fact]
    public void ANumberThatIsAnotherVideoNow_IsCorrected_OnceTheRealVideoIsKnownAgain()
    {
        using var s = new Setup();
        var (videoA, subtitleA, videoB) = Renumbered(s);
        s.Repair.RepairVideo(120);

        // Show A's file is imported again as video 500, renamed meanwhile.
        var renamed = s.Full("A/Show A - S01E03.mkv");
        File.Move(videoA, renamed);
        s.Shoko[500] = [renamed];
        s.Hashes[500] = "hash-A/Show A - 03.mkv";

        Assert.Equal(RepairStatus.Repaired, Assert.Single(s.Repair.RepairVideo(120)).Status);

        var record = Assert.Single(s.Records.All);
        Assert.Equal((500, renamed, s.Full("A/Show A - S01E03.ja.ass"), "hash-A/Show A - 03.mkv"), (record.VideoID, record.VideoPath, record.Path, record.Ed2k));
        Assert.Equal(["A/Show A - S01E03.ja.ass", "A/Show A - S01E03.mkv", "B/Show B - 07.mkv"], s.Library.Files());
        Assert.False(File.Exists(subtitleA));
        Assert.True(File.Exists(videoB));
    }

    [Fact]
    public void AnEntryWithoutAHash_IsMatchedByItsPath_WhenItsNumberIsAnotherVideoNow()
    {
        using var s = new Setup();
        var (videoA, subtitleA, _) = Renumbered(s, hashed: false);
        s.Shoko[500] = [videoA];
        s.Hashes[500] = "hash-a";

        Assert.Equal(RepairStatus.Repaired, Assert.Single(s.Repair.RepairVideo(120)).Status);

        var record = Assert.Single(s.Records.All);
        Assert.Equal((500, videoA, subtitleA, "hash-a", Setup.Size), (record.VideoID, record.VideoPath, record.Path, record.Ed2k, record.FileSize));
    }

    [Fact]
    public void AnEntryWithoutAHash_GetsItFromTheTimedRepair_SoALaterRenameIsFollowed()
    {
        using var s = new Setup();
        var (video, _) = s.Written(1, "Show - 01.mkv", hashed: false);
        s.Hashes[1] = "hash-1";
        s.Config.DryRun = true;

        Assert.Empty(s.Repair.RepairStale());
        Assert.Equal(("hash-1", Setup.Size), (s.Records.All[0].Ed2k, s.Records.All[0].FileSize));

        s.Config.DryRun = false;
        s.RenameOutside(1, video, "Show - E01.mkv");
        Assert.Equal(RepairStatus.Repaired, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.Equal(["Show - E01.ja.ass", "Show - E01.mkv"], s.Library.Files());
    }

    [Fact]
    public void AnEntryWithoutAHash_WhoseVideoMoved_IsLeftAlone()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv", hashed: false);
        s.RenameOutside(1, video, "Show - E01.mkv");
        s.Hashes[1] = "hash-1";
        var before = Listed(s);

        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        s.Time.Advance(Day * 2);
        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);

        Assert.True(File.Exists(subtitle));
        Assert.Equal(before, Listed(s));
    }

    [Fact]
    public void AnOrphanWhoseVideoFileIsStillThere_IsNotCleanedUp()
    {
        using var s = new Setup();
        // Shoko's database is recreated and has not read this file yet.
        var (_, subtitle) = s.Written(1, "Show - 01.mkv");
        s.Shoko.Clear();

        s.Repair.RepairAll(dryRun: false);
        s.Time.Advance(Day * 3);
        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal(RepairStatus.Orphaned, item.Status);
        Assert.Contains("still there", item.Reason);
        Assert.True(File.Exists(subtitle));
        Assert.Null(Assert.Single(s.Records.All).OrphanedSince);
    }

    // ---- Orphan cleanup (0.5.0)

    private static readonly TimeSpan Day = SubtitleRepair.OrphanGrace;

    /// <summary>A written subtitle whose video was deleted and that Shoko no longer has.</summary>
    private static (string Video, string Subtitle) Deleted(Setup s, int id = 1, string relative = "Show/Show - 01.mkv")
    {
        var (video, subtitle) = s.Written(id, relative);
        File.Delete(video);
        s.Shoko.Remove(id);
        return (video, subtitle);
    }

    [Fact]
    public void AnOrphan_IsCleanedUp_OnlyOnceItHasBeenOrphanedForADay()
    {
        using var s = new Setup();
        var (_, subtitle) = Deleted(s);

        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.Equal(s.Time.Now, Assert.Single(s.Records.All).OrphanedSince);
        s.Time.Advance(Day - TimeSpan.FromHours(1));
        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.True(File.Exists(subtitle));

        s.Time.Advance(TimeSpan.FromHours(2));
        var item = Assert.Single(s.Repair.RepairStale());

        Assert.Equal((RepairStatus.Cleaned, subtitle), (item.Status, item.Path));
        Assert.False(File.Exists(subtitle));
        Assert.Empty(s.Records.All);
    }

    [Fact]
    public void AChangedOrphan_IsKept()
    {
        using var s = new Setup();
        var (_, subtitle) = Deleted(s);
        s.Repair.RepairStale();
        File.WriteAllText(subtitle, "edited by hand");
        s.Time.Advance(Day * 2);

        var item = Assert.Single(s.Repair.RepairStale());

        Assert.Equal(RepairStatus.Orphaned, item.Status);
        Assert.Contains("changed", item.Reason);
        Assert.Equal("edited by hand", File.ReadAllText(subtitle));
        Assert.Single(s.Records.All);
    }

    [Fact]
    public void AnOrphanWhoseFolderIsGone_IsNotCleanedUp_AndKeepsItsEntry()
    {
        using var s = new Setup();
        Deleted(s, 1, "Offline/Show - 01.mkv");
        s.Repair.RepairStale();
        Directory.Delete(s.Full("Offline"), recursive: true); // as a drive that went away looks
        s.Time.Advance(Day * 2);

        var item = Assert.Single(s.Repair.RepairStale());

        Assert.Equal(RepairStatus.Orphaned, item.Status);
        Assert.Contains("cannot be reached", item.Reason);
        Assert.Single(s.Records.All);
    }

    [Fact]
    public void AVideoWithNoReachableFile_IsNeverCleanedUp()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        File.Delete(video);
        s.Shoko[1] = []; // Shoko still has the video, but cannot reach a file of it (offline)
        s.Repair.RepairStale();
        s.Time.Advance(Day * 3);

        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.True(File.Exists(subtitle));
        Assert.Null(Assert.Single(s.Records.All).OrphanedSince);
    }

    [Fact]
    public void DryRun_ListsTheCleanup_AndDeletesNothing()
    {
        using var s = new Setup();
        var (_, subtitle) = Deleted(s);
        s.Config.DryRun = true;
        s.Repair.RepairStale();
        s.Time.Advance(Day * 2);

        Assert.Equal(RepairStatus.Cleaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.Equal(RepairStatus.Cleaned, Assert.Single(s.Repair.RepairAll(dryRun: true).Items).Status);
        Assert.True(File.Exists(subtitle));
        Assert.Single(s.Records.All);
    }

    [Fact]
    public void WithCleanupOff_OrphansAreOnlyListed()
    {
        using var s = new Setup();
        var (_, subtitle) = Deleted(s);
        s.Config.CleanUpOrphans = false;
        s.Repair.RepairStale();
        s.Time.Advance(Day * 5);

        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.True(File.Exists(subtitle));
    }

    [Fact]
    public void AVideoThatComesBack_StartsTheWaitOver()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv");
        var bytes = File.ReadAllBytes(video);
        File.Delete(video);
        s.Shoko.Remove(1);
        s.Repair.RepairStale();
        s.Time.Advance(TimeSpan.FromHours(20));

        // Back (a drive remounted, a file restored).
        File.WriteAllBytes(video, bytes);
        s.Shoko[1] = [video];
        Assert.Equal(RepairStatus.Fine, Assert.Single(s.Repair.RepairAll(dryRun: false).Items).Status);
        Assert.Null(Assert.Single(s.Records.All).OrphanedSince);

        // Gone again: the day starts from now.
        File.Delete(video);
        s.Shoko.Remove(1);
        s.Repair.RepairStale();
        s.Time.Advance(TimeSpan.FromHours(5));
        Assert.Equal(RepairStatus.Orphaned, Assert.Single(s.Repair.RepairStale()).Status);
        Assert.True(File.Exists(subtitle));
    }

    [Fact]
    public void AVideoShokoImportedAgain_IsReLinked_NotCleanedUp()
    {
        using var s = new Setup();
        var (video, subtitle) = s.Written(1, "Show - 01.mkv", hashed: false);
        s.Hashes[1] = "abc";
        s.Repair.RepairAll(dryRun: false); // fills in the hash
        s.Shoko.Remove(1);
        s.Hashes.Remove(1);
        s.Shoko[7] = [video];
        s.Hashes[7] = "abc";
        s.Time.Advance(Day * 2);

        var item = Assert.Single(s.Repair.RepairAll(dryRun: false).Items);

        Assert.Equal(RepairStatus.Repaired, item.Status);
        Assert.True(File.Exists(subtitle));
        Assert.Equal(7, Assert.Single(s.Records.All).VideoID);
    }

    [Fact]
    public void ARemovedDuplicateFile_WhoseKeptCopyHasItsOwnSubtitle_IsCleanedUp()
    {
        using var s = new Setup();
        var (first, firstSubtitle) = s.Written(1, "Show - 01.mkv", "一");
        // A second file of the same video (same hash to Shoko), with its own subtitle.
        var second = s.Library.Video("Show - 01 copy.mkv");
        var secondSubtitle = Sidecars.TargetPath(second, "ja", "ass");
        File.WriteAllBytes(secondSubtitle, Subs.Ass("二"));
        s.Records.Add(new SidecarRecord { VideoID = 1, VideoPath = second, Path = secondSubtitle, Sha256 = Sidecars.Hash(Subs.Ass("二")), SeriesTitle = "Test Show", EpisodeNumber = 1 });
        // The first file is deleted as a duplicate.
        File.Delete(first);
        s.Shoko[1] = [second];

        s.Repair.RepairStale();
        s.Time.Advance(Day + TimeSpan.FromHours(1));
        var item = Assert.Single(s.Repair.RepairStale());

        Assert.Equal((RepairStatus.Cleaned, firstSubtitle), (item.Status, item.Path));
        Assert.False(File.Exists(firstSubtitle));
        Assert.True(File.Exists(secondSubtitle));
        Assert.Equal(secondSubtitle, Assert.Single(s.Records.All).Path);
    }

    [Fact]
    public void AnotherVideosFileTakenOver_IsAConflict_AndTheRightSubtitleIsKept()
    {
        using var s = new Setup();
        var (first, firstSubtitle) = s.Written(1, "Show - 01.mkv", "古い");
        var (second, secondSubtitle) = s.Written(2, "Show - 01 v2.mkv", "新しい");
        // The first release is deleted, and the second takes its name; the subtitles stay behind.
        File.Delete(first);
        s.Shoko.Remove(1);
        s.Hashes.Remove(1);
        s.RenameOutside(2, second, "Show - 01.mkv");

        for (var i = 0; i < 3; i++)
        {
            Assert.Contains(s.Repair.RepairStale(), r => (r.Status, r.Path, r.Target) == (RepairStatus.Conflict, secondSubtitle, firstSubtitle));
            s.Time.Advance(Day);
        }

        Assert.Equal(Subs.Ass("新しい"), File.ReadAllBytes(secondSubtitle));
        Assert.Equal(Subs.Ass("古い"), File.ReadAllBytes(firstSubtitle));
        Assert.Equal(2, s.Records.All.Count);

        // With the old one out of the way, the right one takes its place.
        File.Delete(firstSubtitle);
        Assert.Contains(s.Repair.RepairStale(), r => r.Status is RepairStatus.Repaired);
        Assert.Equal(Subs.Ass("新しい"), File.ReadAllBytes(firstSubtitle));
    }
}
