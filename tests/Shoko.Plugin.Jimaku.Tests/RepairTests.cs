// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class RepairTests
{
    /// <summary>A library with written subtitles, and Shoko's view of where each video is now.</summary>
    private sealed class Setup : IDisposable
    {
        public TempLibrary Library { get; } = new();

        public ListLogger Log { get; } = new();

        public SidecarRecords Records { get; }

        public JimakuConfiguration Config { get; } = new() { Enabled = true, DryRun = false };

        /// <summary>Video ID → its files now; a missing ID is a video Shoko no longer has.</summary>
        public Dictionary<int, List<string>> Shoko { get; } = [];

        public SubtitleRepair Repair { get; }

        public Setup()
        {
            Records = new SidecarRecords(Path.Combine(Library.Root.FullName, ".plugin", "written.json"), Log);
            Repair = new SubtitleRepair(Records, id => Shoko.TryGetValue(id, out var paths) ? [.. paths.Where(File.Exists)] : null, () => Config, new ManualTime(), Log);
        }

        /// <summary>A video with a subtitle the plugin wrote, as the list records it.</summary>
        public (string Video, string Subtitle) Written(int videoID, string relativeVideo, string content = "テスト")
        {
            var video = Library.Video(relativeVideo);
            var subtitle = Sidecars.TargetPath(video, "ja", "ass");
            var bytes = Subs.Ass(content);
            File.WriteAllBytes(subtitle, bytes);
            Records.Add(new SidecarRecord { VideoID = videoID, VideoPath = video, Path = subtitle, Sha256 = Sidecars.Hash(bytes), AnidbAnimeID = 10, SeriesTitle = "Test Show", EpisodeNumber = videoID });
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
        Assert.Contains("already renamed", by[2].Reason);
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
}
