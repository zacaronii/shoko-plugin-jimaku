// SPDX-License-Identifier: GPL-3.0-only
using Moq;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Video.Media;

namespace Shoko.Plugin.Jimaku.Tests;

public class AdapterTests
{
    private static ITextStream Stream(TitleLanguage language, string? code, string codec, bool external = false)
    {
        var codecInfo = new Mock<IStreamCodecInfo>();
        codecInfo.Setup(c => c.Simplified).Returns(codec);
        codecInfo.Setup(c => c.Name).Returns(codec);
        var stream = new Mock<ITextStream>();
        stream.Setup(s => s.Language).Returns(language);
        stream.Setup(s => s.LanguageCode).Returns(code);
        stream.Setup(s => s.Codec).Returns(codecInfo.Object);
        stream.Setup(s => s.IsExternal).Returns(external);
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
}
