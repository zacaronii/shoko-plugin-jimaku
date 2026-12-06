// SPDX-License-Identifier: GPL-3.0-only
using Moq;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Video.Media;

namespace Shoko.Plugin.Jimaku.Tests;

public class AdapterTests
{
    private static ITextStream Stream(TitleLanguage language, string? code, string codec, bool external = false, int id = 0, string? uid = null, string? title = null)
    {
        var codecInfo = new Mock<IStreamCodecInfo>();
        codecInfo.Setup(c => c.Simplified).Returns(codec);
        codecInfo.Setup(c => c.Name).Returns(codec);
        var stream = new Mock<ITextStream>();
        stream.Setup(s => s.Language).Returns(language);
        stream.Setup(s => s.LanguageCode).Returns(code);
        stream.Setup(s => s.Codec).Returns(codecInfo.Object);
        stream.Setup(s => s.IsExternal).Returns(external);
        stream.Setup(s => s.ID).Returns(id);
        stream.Setup(s => s.UID).Returns(uid);
        stream.Setup(s => s.Title).Returns(title);
        return stream.Object;
    }

    private static IMediaInfo Media(params ITextStream[] streams)
    {
        var media = new Mock<IMediaInfo>();
        media.Setup(m => m.TextStreams).Returns(streams);
        return media.Object;
    }

    [Fact]
    public void EmbeddedJapaneseText_Counts()
    {
        Assert.True(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.English, "en", "ASS"), Stream(TitleLanguage.Japanese, "ja", "ASS"))));
        Assert.True(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.Unknown, "jpn", "SRT"))));
    }

    [Fact]
    public void PictureBased_External_OrOtherLanguages_DoNotCount()
    {
        Assert.False(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.Japanese, "ja", "PGS"))));
        Assert.False(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.Japanese, "ja", "VobSub"))));
        Assert.False(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.Japanese, "ja", "ASS", external: true))));
        Assert.False(ShokoAdapter.HasEmbeddedJapanese(Media(Stream(TitleLanguage.English, "en", "ASS"))));
        Assert.False(ShokoAdapter.HasEmbeddedJapanese(null));
    }

    [Fact]
    public void EmbeddedJapaneseTracks_KeepTheTrackIDsAndTitle_ForTheContentCheck()
    {
        var tracks = ShokoAdapter.EmbeddedJapaneseTracks(Media(
            Stream(TitleLanguage.English, "en", "ASS", id: 3),
            Stream(TitleLanguage.Japanese, "ja", "ASS", id: 4, uid: "1234567890", title: "English"),
            Stream(TitleLanguage.Japanese, "ja", "PGS", id: 5)));

        var track = Assert.Single(tracks);
        Assert.Equal((4, "1234567890", "English"), (track.Number, track.Uid, track.Title));
        Assert.Contains("ass", track.Codec);
        Assert.Empty(ShokoAdapter.EmbeddedJapaneseTracks(null));
    }

    [Theory]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.BluRay, "bd")]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.DVD, "dvd")]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.Web, "web")]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.TV, "tv")]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.Unknown, null)]
    [InlineData(Shoko.Abstractions.Video.Enums.ReleaseSource.VHS, null)]
    public void ReleaseSource_InThePickersTerms(Shoko.Abstractions.Video.Enums.ReleaseSource source, string? expected)
        => Assert.Equal(expected, ShokoAdapter.SourceOf(source));

    [Theory]
    [InlineData(EpisodeType.Episode, 3, "3")]
    [InlineData(EpisodeType.Special, 1, "S1")]
    [InlineData(EpisodeType.Credits, 2, "C2")]
    [InlineData(EpisodeType.Trailer, 1, "T1")]
    public void EpisodeLabel_UsesAniDBsLetters(EpisodeType type, int number, string expected)
        => Assert.Equal(expected, ShokoAdapter.EpisodeLabel(type, number));
}
