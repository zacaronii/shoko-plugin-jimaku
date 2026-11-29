// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.Extensions.Logging.Abstractions;

namespace Shoko.Plugin.Jimaku.Tests;

public class RecordsTests
{
    private static (SidecarRecords Records, string Sub) Written(TempLibrary library, string video, byte[]? content = null)
    {
        var records = new SidecarRecords(Path.Combine(library.Root.FullName, ".plugin", "written.json"), NullLogger.Instance);
        content ??= Subs.Ass();
        var sub = Sidecars.TargetPath(video, "ja", "ass");
        File.WriteAllBytes(sub, content);
        records.Add(new SidecarRecord { VideoID = 1, VideoPath = video, Path = sub, Sha256 = Sidecars.Hash(content), JimakuEntryID = 5, JimakuFileName = "x.ass" });
        return (records, sub);
    }

    [Fact]
    public void FollowMove_WhenShokoMovedTheSubtitle_UpdatesTheRecord()
    {
        using var library = new TempLibrary();
        var video = library.Video("drop/show 01.mkv");
        var (records, sub) = Written(library, video);

        // Shoko moves the video and, with it, every subtitle named after it.
        var moved = library.Video("Show/Show - 01.mkv");
        File.Delete(video);
        File.Move(sub, Path.Combine(library.Root.FullName, "Show", "Show - 01.ja.ass"));

        Assert.Equal(1, records.FollowMove(video, moved));
        var record = Assert.Single(records.All);
        Assert.Equal(moved, record.VideoPath);
        Assert.Equal(Path.Combine(library.Root.FullName, "Show", "Show - 01.ja.ass"), record.Path);
    }

    [Fact]
    public void FollowMove_WhenTheSubtitleStayedBehind_MovesItItself()
    {
        using var library = new TempLibrary();
        var video = library.Video("drop/show 01.mkv");
        var (records, sub) = Written(library, video);
        var moved = library.Video("Show/Show - 01.mkv");
        File.Delete(video);

        Assert.Equal(1, records.FollowMove(video, moved));
        Assert.Equal(["Show/Show - 01.ja.ass", "Show/Show - 01.mkv"], library.Files());
        Assert.False(File.Exists(sub));

        // The list survives a restart.
        var reloaded = new SidecarRecords(Path.Combine(library.Root.FullName, ".plugin", "written.json"), NullLogger.Instance);
        Assert.Equal(moved, Assert.Single(reloaded.All).VideoPath);
    }

    [Fact]
    public void FollowMove_NeverOverwritesAFileAtTheNewName()
    {
        using var library = new TempLibrary();
        var video = library.Video("drop/show 01.mkv");
        var (records, sub) = Written(library, video);
        var moved = library.Video("Show/Show - 01.mkv");
        var theirs = Path.Combine(library.Root.FullName, "Show", "Show - 01.ja.ass");
        File.WriteAllText(theirs, "someone else's");

        Assert.Equal(0, records.FollowMove(video, moved));
        Assert.Equal("someone else's", File.ReadAllText(theirs));
        Assert.True(File.Exists(sub));
        Assert.Equal(sub, Assert.Single(records.All).Path);
    }

    [Fact]
    public void FollowMove_OtherVideos_AreLeftAlone()
    {
        using var library = new TempLibrary();
        var video = library.Video("Show/Show - 01.mkv");
        var (records, _) = Written(library, video);
        Assert.Equal(0, records.FollowMove(Path.Combine(library.Root.FullName, "Show", "Show - 02.mkv"), library.Video("Other/Show - 02.mkv")));
        Assert.Equal(video, Assert.Single(records.All).VideoPath);
    }

    [Fact]
    public void UndoAll_DeletesUnchanged_KeepsChanged_CountsMissing()
    {
        using var library = new TempLibrary();
        var (records, first) = Written(library, library.Video("Show/Show - 01.mkv"));
        var second = Sidecars.TargetPath(library.Video("Show/Show - 02.mkv"), "ja", "ass");
        File.WriteAllBytes(second, Subs.Ass("two"));
        records.Add(new SidecarRecord { VideoID = 2, VideoPath = "v2", Path = second, Sha256 = Sidecars.Hash(Subs.Ass("two")) });
        var third = Sidecars.TargetPath(library.Video("Show/Show - 03.mkv"), "ja", "ass");
        records.Add(new SidecarRecord { VideoID = 3, VideoPath = "v3", Path = third, Sha256 = "gone" });

        // The user edited the second one.
        File.AppendAllText(second, "Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,fixed\n");

        var result = records.UndoAll();
        Assert.Equal(new UndoResult(1, 1, 1), result);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Empty(records.All);
    }
}
