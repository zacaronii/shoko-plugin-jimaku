// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

// The names are made up, in the shapes found on Jimaku.
public class EpisodeParserTests
{
    [Theory]
    // Fansub style.
    [InlineData("[Group] Some Show - 05 [1080p].ass", 5)]
    [InlineData("[Group] Some Show - 05v2 [1080p][ABCD1234].ass", 5)]
    [InlineData("[Group] Some Show - 12 (BD 1080p x265 10bit FLAC) [0F1E2D3C].srt", 12)]
    [InlineData("[Group] Some Show (2019) - 04 [BD 1080p HEVC FLAC 5.1].ass", 4)]
    [InlineData("[Group] Show 2 - 03 [720p].ass", 3)]
    [InlineData("[Group] 86 - 07 [1080p].ass", 7)]
    [InlineData("[Group] Show - Part Two - 09.ass", 9)]
    [InlineData("[Group] Show Season 2 - 05.ass", 5)]
    [InlineData("[Group] Show S2 - 06 [1080p WEB-DL AAC2.0 H.264].ass", 6)]
    [InlineData("[Group] Show 2nd Season - 08.srt", 8)]
    [InlineData("[Group] Show - 1001 [1080p].ass", 1001)]
    [InlineData("[Group] Show - 05 [WEB E-AC3 1080p].ja.ass", 5)]
    // Scene and streaming style.
    [InlineData("Some Show.S01E05.WEBRip.Netflix.ja[cc].srt", 5)]
    [InlineData("Some Show.S02E11.1080p.WEB-DL.DDP5.1.H.264.ja.srt", 11)]
    [InlineData("Some Show S01E03 Amazon ja[sdh].srt", 3)]
    [InlineData("Some.Show.E07.ja.srt", 7)]
    [InlineData("Some Show Episode 10.srt", 10)]
    [InlineData("Some Show Ep 02.srt", 2)]
    [InlineData("Some_Show_EP14.ass", 14)]
    [InlineData("Some Show #03.srt", 3)]
    // Japanese style.
    [InlineData("ある番組 第05話.srt", 5)]
    [InlineData("ある番組　第１２話「タイトル」.ass", 12)]
    [InlineData("ある番組 第2期 第3話.srt", 3)]
    [InlineData("ある番組＃０８.srt", 8)]
    // Bracketed and loose.
    [InlineData("[Subbers][Some_Show][01](idx+sub).7z", 1)]
    [InlineData("[Subbers][Some Show][09][BIG5].ass", 9)]
    [InlineData("Some Show 05.ass", 5)]
    [InlineData("Some Show 05 [BD].ass", 5)]
    [InlineData("some_show_06_jp.srt", 6)]
    [InlineData("folder/inside/Some Show - 04.ass", 4)]
    public void SingleEpisode(string name, int episode)
        => Assert.Equal(new EpisodeRange(episode, episode), EpisodeParser.Parse(name));

    [Theory]
    [InlineData("[Group] Some Show - 01-12 [BD].zip", 1, 12)]
    [InlineData("[Group] Some Show (01-13) [1080p].zip", 1, 13)]
    [InlineData("Some Show S01E01-E02.srt", 1, 2)]
    [InlineData("ある番組 第01話～第12話.zip", 1, 12)]
    [InlineData("[Group] Some Show [01-24].zip", 1, 24)]
    public void Runs(string name, int start, int end)
        => Assert.Equal(new EpisodeRange(start, end), EpisodeParser.Parse(name));

    [Theory]
    [InlineData("[Group] Some Show - 12.5 [1080p].ass")]
    [InlineData("[Group] Some Show - NCOP1 [1080p].ass")]
    [InlineData("[Group] Some Show - NCED [1080p].ass")]
    [InlineData("[Group] Some Show - OP 2.ass")]
    [InlineData("[Group] Some Show - SP01.ass")]
    [InlineData("[Group] Some Show - Specials.zip")]
    [InlineData("[Group] Some Show - Preview 03.ass")]
    [InlineData("[Group] Some Show [BD 1080p].zip")]
    [InlineData("Some Show The Movie (2021).srt")]
    [InlineData("Some Show 1080p.srt")]
    [InlineData("")]
    public void NoClearEpisode(string name)
        => Assert.Null(EpisodeParser.Parse(name));

    [Theory]
    // 第N話 / 第N回 is the absolute number, and beats SxxEyy in the same name.
    [InlineData("SOME－SHOW－.疾風伝.S12E33.第275話.サブタイトル.WEB-DL.Hulu.ja.srt", 275, null)]
    [InlineData("Some Show S03E02 第28回 [WEB].srt", 28, null)]
    [InlineData("ある番組 第3回.srt", 3, null)]
    // SxxEyy alone: the number is within that season.
    [InlineData("Some.Show.S12E33.WEB-DL.ja.srt", 33, 12)]
    [InlineData("Some Show.S01E07.WEBRip.Netflix.ja[cc].srt", 7, 1)]
    [InlineData("Some Show.S00E01.ja.srt", 1, 0)]
    // Other shapes carry no season.
    [InlineData("[Group] Some Show S2 - 06.ass", 6, null)]
    public void Season(string name, int episode, int? season)
    {
        var (range, parsedSeason) = EpisodeParser.ParseWithSeason(name);
        Assert.Equal(new EpisodeRange(episode, episode), range);
        Assert.Equal(season, parsedSeason);
    }

    [Fact]
    public void ManyLooseNumbers_IsNotGuessed()
        => Assert.Null(EpisodeParser.Parse("Show 3 and 4 x 7 extra"));

    [Theory]
    [InlineData("Show - 05.ja.srt", "Show - 05")]
    [InlineData("Show - 05.jpn[cc].srt", "Show - 05")]
    [InlineData("Show_-_05.ass", "Show - 05")]
    [InlineData("Ｓｈｏｗ　０５.ass", "Show 05")]
    public void Normalize(string name, string expected)
        => Assert.Equal(expected, EpisodeParser.Normalize(name));
}
