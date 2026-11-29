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

    [Fact]
    public void JapaneseAbsoluteNumber_BeatsSeasonEpisode()
    {
        // A long-running entry numbered 1-500 on AniDB, uploaded in TV seasons.
        var files = new[] { F("Show.S12E33.第275話.Title.WEB-DL.ja.srt", New), F("Show.S02E01.第33話.Title.WEB-DL.ja.srt") };
        Assert.Equal("Show.S02E01.第33話.Title.WEB-DL.ja.srt", Best(files, Ep(33)));
        Assert.Equal("Show.S12E33.第275話.Title.WEB-DL.ja.srt", Best(files, Ep(275)));
    }

    [Fact]
    public void LaterSeasons_MixedInOneEntry_AreNotMatched()
    {
        var files = new[] { F("Show.S12E33.WEB-DL.ja.srt"), F("Show.S11E33.WEB-DL.ja.srt"), F("Show.S11E34.WEB-DL.ja.srt") };
        Assert.Null(Best(files, Ep(33)));
        Assert.Null(Best(files, Ep(1, 33)));
    }

    [Fact]
    public void Season1_MatchesAsToday()
    {
        Assert.Equal("Show.S01E07.WEBRip.ja.srt", Best([F("Show.S01E06.WEBRip.ja.srt"), F("Show.S01E07.WEBRip.ja.srt")], Ep(7)));
        // Season 1 files are trusted beside later ones; the later ones are not.
        Assert.Equal("Show.S01E05.ja.srt", Best([F("Show.S01E05.ja.srt"), F("Show.S02E05.ja.srt", New)], Ep(5)));
    }

    [Fact]
    public void OneLaterSeason_InTheWholeEntry_IsMatched()
        // A "Season 2" AniList entry whose files are all S02Eyy.
        => Assert.Equal("Show.S02E05.ja.srt", Best([F("Show.S02E04.ja.srt"), F("Show.S02E05.ja.srt"), F("Show - Notes.txt")], Ep(5)));

    [Fact]
    public void SpecialsSeason_IsNotMatched()
        => Assert.Null(Best([F("Show.S00E01.ja.srt")], Ep(1)));

    [Fact]
    public void AlreadyFiltered_NeverTrustsALaterSeason()
    {
        // Jimaku's filter may answer S12E33 for episode 33 of a show numbered 1-500.
        Assert.Null(Best([F("Show.S12E33.ja.srt")], Ep(33) with { AlreadyFiltered = true }));
        Assert.Equal("Show.S01E33.ja.srt", Best([F("Show.S12E33.ja.srt"), F("Show.S01E33.ja.srt")], Ep(33) with { AlreadyFiltered = true }));
    }

    [Theory]
    [InlineData("[Group] Show - 01 [BD 1080p].ass", "bd")]
    [InlineData("Show.S01E01.1080p.BluRay.x264.srt", "bd")]
    [InlineData("[Group] Show - 01 (BDRip 1080p).ass", "bd")]
    [InlineData("[Group] Show - 01 [DVD 480p].ass", "dvd")]
    [InlineData("Show.S01E01.WEB-DL.Hulu.ja.srt", "web")]
    [InlineData("Show.S01E01.WEBRip.Netflix.ja[cc].srt", "web")]
    [InlineData("Show [035-500] [TV] (Formatting Edit).zip", "tv")]
    [InlineData("Show - 01.ass", null)]
    [InlineData("Show - 01 [BD+WEB].ass", null)]
    [InlineData("/anime/Show [BD]/Show - 01 [WEB].mkv", "web")]
    public void Source(string name, string? source)
        => Assert.Equal(source, SubtitlePicker.SourceOf(name));

    [Fact]
    public void SameSource_BeatsNewer_ButNotTheGroup()
    {
        var files = new[] { F("Show - 03 [TV].ass", New), F("Show - 03 [BD].ass"), F("[Mine] Show - 03 [WEB].ass") };
        Assert.Equal("Show - 03 [BD].ass", Best(files[..2], Ep(3) with { Source = "bd" }));
        Assert.Equal("Show - 03 [TV].ass", Best(files[..2], Ep(3)));
        Assert.Equal("[Mine] Show - 03 [WEB].ass", Best(files, Ep(3) with { Source = "bd", ReleaseGroup = ["Mine"] }));
        // An unmarked file beats one marked for another source.
        Assert.Equal("Show - 03.ass", Best([F("Show - 03 [TV].ass", New), F("Show - 03.ass")], Ep(3) with { Source = "bd" }));
    }

    [Fact]
    public void Archives_SameSourceFirst()
    {
        var files = new[] { F("Show [001-500] [TV].zip"), F("Show [001-500] [BD].zip") };
        Assert.Equal("Show [001-500] [BD].zip", SubtitlePicker.PickArchives(files, Ep(33) with { Source = "bd" })[0].Name);
    }

    [Theory]
    [InlineData("[Mine] Show - 01.ass", true)]
    [InlineData("[ mine ] Show - 01.ass", true)]
    [InlineData("Show - 01 [Mine].ass", false)]
    [InlineData("[Mined] Show - 01.ass", false)]
    public void GroupMatch(string name, bool matches)
        => Assert.Equal(matches, SubtitlePicker.MatchesGroup(name, ["Mine"]));
}
