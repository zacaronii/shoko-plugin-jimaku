// SPDX-License-Identifier: GPL-3.0-only
namespace Shoko.Plugin.Jimaku.Tests;

public class EmbeddedTrackTests
{
    private static readonly string[] English =
    [
        "Where do you think you're going?", "I told you, it's not like that.", "We have to get to the station before the last train.",
        "Is that what you really think of me?", "Don't worry about it. I'll handle the rest.", "The festival starts tomorrow night.",
        "What are you doing here so late?", "You forgot your umbrella again.", "Let's go. We're going to be late.",
        "I can't believe this is happening.", "Thank you for the meal.", "It's been a long time, hasn't it?",
    ];

    private static readonly string[] Japanese =
    [
        "どこへ行くつもり？", "だから、そういうことじゃないって。", "終電までに駅に着かなきゃ。", "本当にそう思ってるの？",
        "気にしないで。あとは私がやるから。", "お祭りは明日の夜からだよ。", "こんな遅くに何してるの？", "また傘を忘れたでしょ。",
        "行こう。遅れちゃうよ。", "信じられない…", "いただきます。", "久しぶりだね。",
    ];

    private static EmbeddedTrack Track(int number = 2, string codec = "ass ass s_text/ass", string? title = null, string? uid = null)
        => new(number, uid, title, codec);

    private static IEnumerable<Mkv.Line> AssLines(int track, IEnumerable<string> texts, int startSeconds = 0)
        => texts.Select((text, i) => new Mkv.Line(track, TimeSpan.FromSeconds(startSeconds + 5 * i), Mkv.Ass(i, $"{{\\i1}}{text}{{\\i0}}")));

    private static IEnumerable<Mkv.Line> SrtLines(int track, IEnumerable<string> texts, Func<byte[], byte[]>? encode = null)
        => texts.Select((text, i) => new Mkv.Line(track, TimeSpan.FromSeconds(5 * i), (encode ?? (b => b))(Mkv.Text($"<i>{text}</i>"))));

    private static EmbeddedVerdict Judge(TempLibrary library, byte[] file, params EmbeddedTrack[] tracks)
    {
        var path = Path.Combine(library.Root.FullName, $"video-{Guid.NewGuid():N}.mkv");
        File.WriteAllBytes(path, file);
        return new EmbeddedTrackCheck(new ListLogger()).Judge(tracks, [path], TestContext.Current.CancellationToken);
    }

    [Fact]
    public void AnAssTrackLabelledJapanese_WithEnglishText_IsMislabelled()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English));

        var verdict = Judge(library, file, Track());

        Assert.False(verdict.Japanese);
        Assert.Equal("embedded track is labelled Japanese but its text is English", verdict.Note);
    }

    [Fact]
    public void AnAssTrackWithJapaneseText_IsJapanese()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, Japanese));

        Assert.True(Judge(library, file, Track()).Japanese);
    }

    [Fact]
    public void ZlibCompressedSrt_IsRead()
    {
        using var library = new TempLibrary();
        var english = Mkv.File([new(3, 333, "S_TEXT/UTF8", CompAlgo: 0)], SrtLines(3, English, Mkv.Zlib));
        var japanese = Mkv.File([new(3, 333, "S_TEXT/UTF8", CompAlgo: 0)], SrtLines(3, Japanese, Mkv.Zlib));

        Assert.False(Judge(library, english, Track(3, "srt utf-8 s_text/utf8")).Japanese);
        Assert.True(Judge(library, japanese, Track(3, "srt utf-8 s_text/utf8")).Japanese);
    }

    [Fact]
    public void HeaderStrippedSrt_IsRead()
    {
        using var library = new TempLibrary();
        // Every frame starts with "<i>"; the muxer kept it once in the track header.
        var file = Mkv.File([new(2, 222, "S_TEXT/UTF8", CompAlgo: 3, CompSettings: Mkv.Text("<i>"))], SrtLines(2, English, b => b[3..]));

        Assert.Equal(EmbeddedTrackCheck.ContentNoteEnglish, Judge(library, file, Track(codec: "srt s_text/utf8")).Note);
    }

    [Fact]
    public void UnknownSizedSegmentAndClusters_AreRead()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English), unknownSizes: true);

        Assert.False(Judge(library, file, Track()).Japanese);
    }

    [Fact]
    public void TheTrackIsFoundByItsUid_WhenTheNumberDoesNotMatch()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS"), new(3, 333, "S_TEXT/ASS")], [.. AssLines(2, Japanese), .. AssLines(3, English)]);

        Assert.False(Judge(library, file, Track(number: 9, uid: "333")).Japanese);
        Assert.True(Judge(library, file, Track(number: 9, uid: "222")).Japanese);
        Assert.True(Judge(library, file, Track(number: 2)).Japanese);
    }

    [Fact]
    public void OneRealJapaneseTrack_IsEnough()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS"), new(3, 333, "S_TEXT/ASS")], [.. AssLines(2, English), .. AssLines(3, Japanese)]);

        Assert.True(Judge(library, file, Track(2), Track(3)).Japanese);
    }

    [Fact]
    public void KaraokeDrawingsAndEffectLines_AreNotCounted()
    {
        using var library = new TempLibrary();
        // A romaji karaoke opening and sign drawings first, then Japanese dialogue.
        var karaoke = Enumerable.Range(0, 30).Select(i => new Mkv.Line(2, TimeSpan.FromSeconds(i), Mkv.Ass(i, "{\\k20}ka{\\k30}ze {\\k25}no {\\k40}naka")));
        var drawings = Enumerable.Range(0, 10).Select(i => new Mkv.Line(2, TimeSpan.FromSeconds(30 + i), Mkv.Ass(100 + i, "{\\p1}m 0 0 l 100 0 100 100 0 100{\\p0}")));
        var effects = Enumerable.Range(0, 10).Select(i => new Mkv.Line(2, TimeSpan.FromSeconds(40 + i), Mkv.Ass(200 + i, $"sing along line {i}", effect: "fx")));
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS")], [.. karaoke, .. drawings, .. effects, .. AssLines(2, Japanese, startSeconds: 60)]);

        Assert.True(Judge(library, file, Track()).Japanese);
    }

    [Fact]
    public void TooFewLines_OrLinesTooLate_TrustTheLabel()
    {
        using var library = new TempLibrary();
        var few = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English.Take(3)));
        var late = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English, startSeconds: 25 * 60));

        Assert.True(Judge(library, few, Track()).Japanese);
        Assert.True(Judge(library, late, Track()).Japanese);
    }

    [Fact]
    public void FilesThatAreNotMatroska_OrCutOff_TrustTheLabel()
    {
        using var library = new TempLibrary();
        var file = Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English));

        Assert.True(Judge(library, [0x1A, 0x45, 0xDF, 0xA3], Track()).Japanese);
        Assert.True(Judge(library, "not a video at all"u8.ToArray(), Track()).Japanese);
        Assert.True(Judge(library, Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English), docType: "other"), Track()).Japanese);
        // Cut off after the first few lines: what was read is too little.
        Assert.True(Judge(library, file[..(file.Length / 6)], Track()).Japanese);
        // A missing file is not read.
        Assert.True(new EmbeddedTrackCheck(new ListLogger()).Judge([Track()], [Path.Combine(library.Root.FullName, "gone.mkv")], TestContext.Current.CancellationToken).Japanese);
    }

    [Fact]
    public void AnEnglishTitle_IsEnough_WithoutReadingTheFile()
    {
        var check = new EmbeddedTrackCheck(new ListLogger());

        var verdict = check.Judge([Track(codec: "ttxt", title: "English Subtitles")], ["/nowhere/video.mp4"], TestContext.Current.CancellationToken);

        Assert.False(verdict.Japanese);
        Assert.Equal(EmbeddedTrackCheck.TitleNote, verdict.Note);
        // A track that cannot be read and whose title says nothing is trusted.
        Assert.True(check.Judge([Track(codec: "ttxt", title: "Subtitles")], ["/nowhere/video.mp4"], TestContext.Current.CancellationToken).Japanese);
        Assert.True(check.Judge([], ["/nowhere/video.mp4"], TestContext.Current.CancellationToken).Japanese);
    }

    [Theory]
    [InlineData("English", true)]
    [InlineData("Eng", true)]
    [InlineData("[ENG] Full subs", true)]
    [InlineData("english signs & songs", true)]
    [InlineData("Japanese", false)]
    [InlineData("Japanese / English", false)]
    [InlineData("日本語 (English)", false)]
    [InlineData("Engrish", false)]
    [InlineData("Lengthy", false)]
    [InlineData(null, false)]
    public void TitleSaysEnglish(string? title, bool expected)
        => Assert.Equal(expected, EmbeddedTrackCheck.TitleSaysEnglish(title));

    [Fact]
    public void Classify_UsesTheShareOfJapaneseLetters()
    {
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.Japanese, EmbeddedTrackCheck.Classify(Japanese));
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.English, EmbeddedTrackCheck.Classify(English));
        // English with a few Japanese signs is still not Japanese.
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.English, EmbeddedTrackCheck.Classify([.. English, "駅", "東京"]));
        // Japanese with some romaji lines still is.
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.Japanese, EmbeddedTrackCheck.Classify([.. Japanese, "Arigatou", "Sayonara"]));
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.Other, EmbeddedTrackCheck.Classify(["Wo gehst du hin?", "Ich habe es dir gesagt.", "Wir müssen zum Bahnhof.", "Denkst du das wirklich?", "Mach dir keine Sorgen.", "Das Fest beginnt morgen.", "Was machst du hier so spät?", "Du hast deinen Schirm vergessen.", "Gehen wir, sonst kommen wir zu spät."]));
        Assert.Equal(EmbeddedTrackCheck.TextLanguage.Unknown, EmbeddedTrackCheck.Classify(["Hi.", "Yes."]));
    }

    [Fact]
    public void TextOf_TakesTheAssTextField_WithoutTags()
    {
        Assert.Equal("Hello there, friend.", MatroskaSubtitles.TextOf("S_TEXT/ASS", Mkv.Ass(1, "{\\an8}Hello\\Nthere, {\\i1}friend.{\\i0}")));
        Assert.Equal(string.Empty, MatroskaSubtitles.TextOf("S_TEXT/ASS", Mkv.Ass(1, "{\\p1}m 0 0 l 1 1{\\p0}")));
        Assert.Equal(string.Empty, MatroskaSubtitles.TextOf("S_TEXT/ASS", Mkv.Ass(1, "{\\kf20}ka{\\kf20}ze")));
        Assert.Equal("Hello friend.", MatroskaSubtitles.TextOf("S_TEXT/UTF8", Mkv.Text("<i>Hello</i>\nfriend.")));
    }

    [Fact]
    public void TheVerdictIsKeptUntilTheFileChanges()
    {
        using var library = new TempLibrary();
        var path = Path.Combine(library.Root.FullName, "video.mkv");
        File.WriteAllBytes(path, Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, English)));
        var check = new EmbeddedTrackCheck(new ListLogger());

        Assert.False(check.Judge([Track()], [path], TestContext.Current.CancellationToken).Japanese);
        File.WriteAllBytes(path, Mkv.File([new(2, 222, "S_TEXT/ASS")], AssLines(2, [.. Japanese, "もう一行。"])));
        Assert.True(check.Judge([Track()], [path], TestContext.Current.CancellationToken).Japanese);
    }
}
