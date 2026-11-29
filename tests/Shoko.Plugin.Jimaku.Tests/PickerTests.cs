// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class PickerTests
{
    private static readonly DateTimeOffset Old = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset New = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static JimakuFile F(string name, DateTimeOffset? at = null) => new(name, $"https://jimaku.cc/entry/1/download/{Uri.EscapeDataString(name)}", 1000, at ?? Old);

    private static PickRequest Ep(params int[] episodes) => new(episodes, ["ass", "srt"], []);

    private static string? Best(IReadOnlyList<JimakuFile> files, PickRequest request) => SubtitlePicker.PickFiles(files, request).FirstOrDefault()?.Name;

    [Fact]
    public void PrefersAss_OverSrt()
        => Assert.Equal("Show - 03.ass", Best([F("Show - 03.srt", New), F("Show - 03.ass"), F("Show - 02.ass")], Ep(3)));

    [Fact]
    public void FormatOrder_FollowsTheSetting()
        => Assert.Equal("Show - 03.srt", Best([F("Show - 03.srt"), F("Show - 03.ass")], Ep(3) with { Formats = ["srt", "ass"] }));

    [Fact]
    public void OnlyTheEpisode()
    {
        Assert.Equal("Show - 13.ass", Best([F("Show - 12.ass"), F("Show - 13.ass"), F("Show - 01.ass")], Ep(13)));
        Assert.Null(Best([F("Show - 12.ass"), F("Show - 14.ass")], Ep(13)));
    }

    [Fact]
    public void UnknownFormats_AreNeverPicked()
        => Assert.Null(Best([F("Show - 03.sup"), F("Show - 03.idx"), F("Show - 03.7z")], Ep(3)));

    [Fact]
    public void JapaneseOnly_BeatsDualLanguage_AndOcr()
    {
        Assert.Equal("Show - 03.ja.ass", Best([F("Show - 03.ja-en.ass", New), F("Show - 03 [JPN, ENG].ass", New), F("Show - 03.ja.ass")], Ep(3)));
        Assert.Equal("Show - 03.srt", Best([F("Show - 03 (OCR converted).srt", New), F("Show - 03.srt")], Ep(3)));
    }

    [Fact]
    public void ReleaseGroupMatch_BeatsNewer()
    {
        var files = new[] { F("[Other] Show - 03 [1080p].ass", New), F("[Mine] Show - 03 [1080p].ass") };
        Assert.Equal("[Mine] Show - 03 [1080p].ass", Best(files, Ep(3) with { ReleaseGroup = ["mine"] }));
        Assert.Equal("[Other] Show - 03 [1080p].ass", Best(files, Ep(3)));
    }

    [Fact]
    public void LaterNumbers_OnlyWhenNoFileHasTheFirst()
    {
        // AniList episode 1 of a second season; AniDB numbers it 13.
        Assert.Equal("Show - 01.ass", Best([F("Show - 13.ass"), F("Show - 01.ass")], Ep(1, 13)));
        Assert.Equal("Show - 13.ass", Best([F("Show - 13.ass"), F("Show - 12.ass")], Ep(1, 13)));
    }

    [Fact]
    public void Movie_IgnoresNumbers()
        => Assert.Equal("Show The Movie (2021).ass", Best([F("Show The Movie (2021).srt"), F("Show The Movie (2021).ass")], Ep(1) with { IsMovie = true }));

    [Fact]
    public void AlreadyFiltered_TakesFilesWithNoReadableNumber()
    {
        Assert.Null(Best([F("Show Kanketsu-hen.ass")], Ep(3)));
        Assert.Equal("Show Kanketsu-hen.ass", Best([F("Show Kanketsu-hen.ass")], Ep(3) with { AlreadyFiltered = true }));
    }

    [Fact]
    public void SingleFiles_NeverIncludeArchivesOrRuns()
        => Assert.Null(Best([F("Show - 01-12.zip"), F("Show - 01-02.ass")], Ep(1)));

    [Fact]
    public void Archives_RangeFirst_ThenUnnumbered_NeverOther7z()
    {
        var files = new[] { F("Show [BD].zip", New), F("Show - 01-12.zip"), F("Show - 13-24.zip"), F("Show - 01-12.7z") };
        Assert.Equal(["Show - 01-12.zip", "Show [BD].zip"], SubtitlePicker.PickArchives(files, Ep(5)).Select(f => f.Name));
        Assert.Empty(SubtitlePicker.PickArchives(files, Ep(5) with { UseArchives = false }));
    }

    [Fact]
    public void ArchiveEntries_SameRules()
    {
        var entries = new[] { "Show/Show - 04.srt", "Show/Show - 05.srt", "Show/Show - 05.ass", "Show/fonts/font.ttf" };
        Assert.Equal(["Show/Show - 05.ass", "Show/Show - 05.srt"], SubtitlePicker.PickArchiveEntries(entries, Ep(5)));
    }

    [Theory]
    [InlineData("[Mine] Show - 01.ass", true)]
    [InlineData("[ mine ] Show - 01.ass", true)]
    [InlineData("Show - 01 [Mine].ass", false)]
    [InlineData("[Mined] Show - 01.ass", false)]
    public void GroupMatch(string name, bool matches)
        => Assert.Equal(matches, SubtitlePicker.MatchesGroup(name, ["Mine"]));
}
