// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class SidecarTests
{
    [Fact]
    public void TargetPath_IsVideoNameTagExtension()
    {
        var video = Path.Combine("lib", "Show", "Show - 01 [1080p].mkv");
        Assert.Equal(Path.Combine("lib", "Show", "Show - 01 [1080p].ja.ass"), Sidecars.TargetPath(video, "ja", "ass"));
        Assert.Equal(Path.Combine("lib", "Show", "Show - 01 [1080p].jpn.srt"), Sidecars.TargetPath(video, "jpn", ".srt"));
    }

    [Theory]
    [InlineData("Show - 01.ja.ass", true)]
    [InlineData("Show - 01.jpn.srt", true)]
    [InlineData("Show - 01.JA.ASS", true)]
    [InlineData("Show - 01_japanese.ass", true)]
    [InlineData("Show - 01.ja.forced.ass", true)]
    [InlineData("Show - 01 [jp].srt", true)]
    [InlineData("Show - 01.日本語.srt", true)]
    [InlineData("Show - 01.en.ass", false)]
    [InlineData("Show - 01.ass", false)]
    [InlineData("Show - 01.ja.mkv", false)]
    [InlineData("Show - 010.ja.ass", false)]
    [InlineData("Show - 02.ja.ass", false)]
    public void JapaneseSidecarNames(string fileName, bool isJapanese)
        => Assert.Equal(isJapanese, Sidecars.IsJapaneseSidecarName("Show - 01", fileName));

    [Fact]
    public void FindJapaneseSidecar_LooksNextToTheVideo()
    {
        using var library = new TempLibrary();
        var video = library.Video("Show/Show - 01.mkv");
        File.WriteAllText(Path.Combine(library.Root.FullName, "Show", "Show - 01.en.ass"), "x");
        File.WriteAllText(Path.Combine(library.Root.FullName, "Show", "Show - 02.ja.ass"), "x");
        Assert.Null(Sidecars.FindJapaneseSidecar(video));

        File.WriteAllText(Path.Combine(library.Root.FullName, "Show", "Show - 01.jpn.srt"), "x");
        Assert.EndsWith("Show - 01.jpn.srt", Sidecars.FindJapaneseSidecar(video));
    }

    [Fact]
    public void TryWriteNew_NeverReplacesAFile()
    {
        using var library = new TempLibrary();
        var path = Path.Combine(library.Root.FullName, "Show - 01.ja.ass");
        File.WriteAllText(path, "mine");

        Assert.False(Sidecars.TryWriteNew(path, Subs.Ass()));
        Assert.Equal("mine", File.ReadAllText(path));
        Assert.Equal(["Show - 01.ja.ass"], library.Files());
    }

    [Fact]
    public void TryWriteNew_WritesAndLeavesNoTemporaryFile()
    {
        using var library = new TempLibrary();
        var path = Path.Combine(library.Root.FullName, "Show - 01.ja.ass");

        Assert.True(Sidecars.TryWriteNew(path, Subs.Ass()));
        Assert.Equal(Subs.Ass(), File.ReadAllBytes(path));
        Assert.Equal(["Show - 01.ja.ass"], library.Files());
    }

    [Fact]
    public void ALongName_ThatFitsIn255Bytes_IsWritten()
    {
        using var library = new TempLibrary();
        // 82 characters of three bytes each, and the ending: 253 bytes.
        var path = Path.Combine(library.Root.FullName, new string('あ', 82) + ".ja.ass");

        Assert.True(Sidecars.TryWriteNew(path, Subs.Ass()));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(library.Root.FullName)));
    }
}
