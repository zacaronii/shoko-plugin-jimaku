// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// A text subtitle track inside a video file that Shoko's media info labels
/// Japanese.
/// </summary>
/// <param name="Number">The track's ID in the media info: Matroska's track number.</param>
/// <param name="Uid">The track's unique ID in the media info: Matroska's track UID, when known.</param>
/// <param name="Title">The track's title, when it has one.</param>
/// <param name="Codec">The codec as the media info names it (Shoko's name, MediaInfo's name and the codec ID), lower case.</param>
public sealed record EmbeddedTrack(int Number, string? Uid, string? Title, string Codec);

/// <summary>
/// Whether a file's embedded Japanese tracks really are Japanese.
/// </summary>
/// <param name="Japanese">At least one is, or cannot be checked and is trusted.</param>
/// <param name="Note">Why none is, for the log and the report.</param>
public sealed record EmbeddedVerdict(bool Japanese, string? Note = null);

/// <summary>
/// Checks the embedded text subtitle tracks labelled Japanese: a track whose
/// title says English, or whose text (a sample of its lines, read out of a
/// Matroska file) has almost no kana or kanji, is judged mislabelled. A track
/// that cannot be read (another container, an unknown codec, too few lines)
/// is trusted. Verdicts are kept per file, size and change time.
/// </summary>
public sealed class EmbeddedTrackCheck
{
    /// <summary>The share of letters that must be kana or kanji for a track to count as Japanese.</summary>
    internal const double MinJapaneseShare = 0.2;

    /// <summary>Fewer letters than this decide nothing.</summary>
    internal const int MinLetters = 60;

    /// <summary>Fewer lines than this decide nothing.</summary>
    internal const int MinLines = 8;

    /// <summary>The most lines read per track.</summary>
    internal const int SampleLines = 60;

    /// <summary>How far into the video lines are read.</summary>
    internal static readonly TimeSpan SampleSpan = TimeSpan.FromMinutes(20);

    internal const string ContentNoteEnglish = "embedded track is labelled Japanese but its text is English";

    internal const string ContentNoteOther = "embedded track is labelled Japanese but its text is not Japanese";

    internal const string TitleNote = "embedded track is labelled Japanese but its title says English";

    private const int MaxCached = 10_000;

    private static readonly Regex EnglishTitle = new(@"(?<![a-z])(eng|english)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex JapaneseTitle = new(@"(?<![a-z])(jpn?|japanese)(?![a-z])|日本語", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> EnglishWords = new(["the", "you", "i", "a", "to", "and", "is", "it", "that", "what", "of", "in", "this", "we", "me", "my", "don't", "i'm", "your", "are", "be", "do", "not", "have", "it's", "no", "for", "he", "she", "on", "with", "was"], StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<(string Path, long Length, DateTime Changed), EmbeddedVerdict> _cache = new();

    private readonly ILogger _logger;

    /// <summary>Creates the check.</summary>
    public EmbeddedTrackCheck(ILogger logger) => _logger = logger;

    /// <summary>
    /// Judges a video's embedded Japanese text tracks. The file is read only
    /// when a track's title does not already settle it.
    /// </summary>
    /// <param name="tracks">The tracks labelled Japanese.</param>
    /// <param name="paths">The video's files; the first that exists is read.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    public EmbeddedVerdict Judge(IReadOnlyList<EmbeddedTrack> tracks, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        if (tracks.Count is 0)
            return new(true);

        string? note = null;
        var toRead = new List<EmbeddedTrack>();
        foreach (var track in tracks)
        {
            if (TitleSaysEnglish(track.Title))
                note ??= TitleNote;
            else if (IsReadableText(track.Codec))
                toRead.Add(track);
            else
                return new(true);
        }

        if (toRead.Count is 0)
            return new(false, note);

        var file = paths.Select(p => new FileInfo(p)).FirstOrDefault(f => f.Exists);
        if (file is null)
            return new(true);

        var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        EmbeddedVerdict verdict;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
            var lines = MatroskaSubtitles.ReadLines(stream, toRead, SampleLines, SampleSpan, cancellationToken);
            verdict = Decide(toRead, lines, note);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
        {
            _logger.LogDebug("Unable to read the embedded subtitle tracks of {Path}, so their label is trusted: {Message}", file.FullName, ex.Message);
            return new(true);
        }

        if (_cache.Count >= MaxCached)
            _cache.Clear();
        _cache[key] = verdict;
        if (!verdict.Japanese)
            _logger.LogInformation("{Path}: the {Note}.", file.FullName, verdict.Note);
        return verdict;
    }

    private static EmbeddedVerdict Decide(IReadOnlyList<EmbeddedTrack> tracks, IReadOnlyDictionary<EmbeddedTrack, List<string>>? lines, string? note)
    {
        if (lines is null)
            return new(true);
        foreach (var track in tracks)
        {
            var language = lines.TryGetValue(track, out var sample) ? Classify(sample) : TextLanguage.Unknown;
            switch (language)
            {
                case TextLanguage.Japanese or TextLanguage.Unknown:
                    return new(true);
                case TextLanguage.English:
                    note = note is null or TitleNote ? ContentNoteEnglish : note;
                    break;
                default:
                    note = note is null or TitleNote ? ContentNoteOther : note;
                    break;
            }
        }

        return new(false, note);
    }

    /// <summary>Whether a track's title calls it English (and not also Japanese).</summary>
    internal static bool TitleSaysEnglish(string? title)
        => !string.IsNullOrWhiteSpace(title) && EnglishTitle.IsMatch(title) && !JapaneseTitle.IsMatch(title);

    /// <summary>Whether the codec is one whose lines can be read: ASS, SSA, SRT or WebVTT.</summary>
    internal static bool IsReadableText(string codec)
        => codec.Contains("ass", StringComparison.OrdinalIgnoreCase) || codec.Contains("ssa", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("srt", StringComparison.OrdinalIgnoreCase) || codec.Contains("subrip", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("utf8", StringComparison.OrdinalIgnoreCase) || codec.Contains("utf-8", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("vtt", StringComparison.OrdinalIgnoreCase);

    /// <summary>The language of a sample of subtitle lines, as far as this check needs it.</summary>
    internal enum TextLanguage
    {
        /// <summary>Too little text to say.</summary>
        Unknown,

        /// <summary>Enough kana and kanji.</summary>
        Japanese,

        /// <summary>Not Japanese, and reads as English.</summary>
        English,

        /// <summary>Not Japanese.</summary>
        Other,
    }

    /// <summary>
    /// Japanese when at least <see cref="MinJapaneseShare"/> of the letters
    /// are kana or kanji; unknown when the sample is too small.
    /// </summary>
    internal static TextLanguage Classify(IReadOnlyCollection<string> lines)
    {
        int letters = 0, japanese = 0, words = 0, english = 0;
        foreach (var line in lines)
        {
            foreach (var c in line)
            {
                if (IsJapanese(c))
                {
                    japanese++;
                    letters++;
                }
                else if (char.IsLetter(c))
                {
                    letters++;
                }
            }

            foreach (var word in line.Split([' ', ',', '.', '!', '?', '"', '-', '…', ':', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries))
            {
                words++;
                if (EnglishWords.Contains(word.Replace('’', '\'')))
                    english++;
            }
        }

        if (lines.Count < MinLines || letters < MinLetters)
            return TextLanguage.Unknown;
        if (japanese >= MinJapaneseShare * letters)
            return TextLanguage.Japanese;
        return words > 0 && english >= 0.1 * words ? TextLanguage.English : TextLanguage.Other;
    }

    /// <summary>Hiragana, katakana (also half-width), kanji and Japanese punctuation.</summary>
    internal static bool IsJapanese(char c)
        => c is >= '\u3000' and <= '\u30FF' or >= '\u31F0' and <= '\u31FF' or >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF66' and <= '\uFF9F';
}

/// <summary>
/// Reads the first lines of text subtitle tracks out of a Matroska (MKV,
/// WebM) file, without any outside tool: walks the EBML elements, reads the
/// track list, then the clusters' blocks of the wanted tracks only, skipping
/// the rest. Understands zlib and header-stripping compression.
/// </summary>
internal static class MatroskaSubtitles
{
    private const uint EbmlHeaderID = 0x1A45DFA3;
    private const uint DocTypeID = 0x4282;
    private const uint SegmentID = 0x18538067;
    private const uint InfoID = 0x1549A966;
    private const uint TimestampScaleID = 0x2AD7B1;
    private const uint TracksID = 0x1654AE6B;
    private const uint TrackEntryID = 0xAE;
    private const uint TrackNumberID = 0xD7;
    private const uint TrackUidID = 0x73C5;
    private const uint CodecIdID = 0x86;
    private const uint ContentEncodingsID = 0x6D80;
    private const uint ContentEncodingID = 0x6240;
    private const uint ContentEncodingScopeID = 0x5032;
    private const uint ContentCompressionID = 0x5034;
    private const uint ContentCompAlgoID = 0x4254;
    private const uint ContentCompSettingsID = 0x4255;
    private const uint ContentEncryptionID = 0x5035;
    private const uint ClusterID = 0x1F43B675;
    private const uint ClusterTimestampID = 0xE7;
    private const uint BlockGroupID = 0xA0;
    private const uint BlockID = 0xA1;
    private const uint SimpleBlockID = 0xA3;

    private const int MaxHeaderBytes = 1 << 20;
    private const int MaxBlockBytes = 64 << 10;
    private const long MaxBlocks = 2_000_000;

    private static readonly Regex AssTags = new(@"\{[^}]*\}", RegexOptions.CultureInvariant);
    private static readonly Regex AssDrawingOrKaraoke = new(@"\\(p[1-9]|[kK][fo]?\d)", RegexOptions.CultureInvariant);
    private static readonly Regex HtmlTags = new(@"<[^>]*>", RegexOptions.CultureInvariant);

    private sealed class Track
    {
        public ulong Number;
        public ulong Uid;
        public string CodecID = string.Empty;
        public int CompAlgo = -1;
        public byte[] CompSettings = [];
        public bool Encrypted;
    }

    /// <summary>
    /// The lines of each wanted track found in the file, up to
    /// <paramref name="maxLines"/> each and no further than
    /// <paramref name="span"/> into the video; null when the file is not
    /// Matroska. A wanted track missing from the result could not be read.
    /// </summary>
    public static IReadOnlyDictionary<EmbeddedTrack, List<string>>? ReadLines(Stream stream, IReadOnlyList<EmbeddedTrack> wanted, int maxLines, TimeSpan span, CancellationToken cancellationToken)
    {
        var r = new EbmlReader(stream);
        if (r.ReadID() != EbmlHeaderID)
            return null;
        var headerSize = r.ReadSize();
        if (headerSize is null or > MaxHeaderBytes)
            return null;
        var headerEnd = r.Position + (long)headerSize.Value;
        string? docType = null;
        while (r.Position < headerEnd)
        {
            var (id, size) = r.ReadHeader();
            if (size is null or > MaxHeaderBytes)
                return null;
            if (id == DocTypeID)
                docType = Encoding.ASCII.GetString(r.ReadBytes((int)size.Value)).TrimEnd('\0');
            else
                r.Skip((long)size.Value);
        }

        if (docType is not ("matroska" or "webm"))
            return null;

        // Up to the segment (past any Void elements).
        long end;
        while (true)
        {
            if (r.Position >= stream.Length)
                return null;
            var (id, size) = r.ReadHeader();
            if (id == SegmentID)
            {
                end = size is { } known ? Math.Min(stream.Length, r.Position + (long)known) : stream.Length;
                break;
            }

            if (size is null)
                return null;
            r.Skip((long)size.Value);
        }

        var result = new Dictionary<EmbeddedTrack, List<string>>();
        try
        {
            ReadClusters(r, end, wanted, maxLines, span, result, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            // A damaged or cut-off file: what was read so far still counts.
        }

        return result;
    }

    private static void ReadClusters(EbmlReader r, long end, IReadOnlyList<EmbeddedTrack> wanted, int maxLines, TimeSpan span, Dictionary<EmbeddedTrack, List<string>> result, CancellationToken cancellationToken)
    {
        var seen = new Dictionary<EmbeddedTrack, HashSet<string>>();
        Dictionary<ulong, (EmbeddedTrack Wanted, Track Track)>? reading = null;
        ulong scale = 1_000_000;
        long blocks = 0;
        while (r.Position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (end - r.Position < 2)
                break;
            var (id, size) = r.ReadHeader();
            if (size is null && id is not ClusterID)
                break;
            if (size is { } s && (long)s > end - r.Position)
                break;
            switch (id)
            {
                case InfoID:
                    foreach (var (childID, child) in Children(r, (long)size!.Value))
                    {
                        if (childID == TimestampScaleID && child.Length is > 0 and <= 8)
                            scale = Math.Max(1, UInt(child));
                    }

                    break;
                case TracksID:
                    if (size > MaxHeaderBytes)
                        return;
                    var tracks = ReadTracks(r, (long)size!.Value);
                    reading = Match(wanted, tracks);
                    if (reading.Count is 0)
                        return;
                    foreach (var (w, _) in reading.Values)
                    {
                        result[w] = [];
                        seen[w] = [];
                    }

                    break;
                case ClusterID or BlockGroupID:
                    // Read on into its children.
                    if (reading is null)
                        return;
                    break;
                case ClusterTimestampID:
                    var timestamp = UInt(r.ReadBytes((int)Math.Min(size!.Value, 8)));
                    if (TimeSpan.FromTicks((long)Math.Min((double)timestamp * scale / 100, TimeSpan.MaxValue.Ticks)) > span)
                        return;
                    break;
                case SimpleBlockID or BlockID:
                    if (reading is null || ++blocks > MaxBlocks)
                        return;
                    var blockSize = (long)size!.Value;
                    var start = r.Position;
                    var number = r.ReadSize();
                    if (number is { } n && reading.TryGetValue(n, out var match) && blockSize <= MaxBlockBytes && result[match.Wanted].Count < maxLines)
                    {
                        var headerLength = (int)(r.Position - start) + 3;
                        if (headerLength > blockSize)
                            return;
                        r.Seek(start);
                        var block = r.ReadBytes((int)blockSize);
                        var lacing = (block[headerLength - 1] >> 1) & 3;
                        if (lacing is 0 && Decode(match.Track, block.AsSpan(headerLength)) is { } payload
                            && TextOf(match.Track.CodecID, payload) is { Length: > 0 } text && seen[match.Wanted].Add(text))
                        {
                            result[match.Wanted].Add(text);
                            if (result.Values.All(l => l.Count >= maxLines))
                                return;
                        }
                    }
                    else
                    {
                        r.Seek(start + blockSize);
                    }

                    break;
                default:
                    r.Skip((long)size!.Value);
                    break;
            }
        }
    }

    private static List<Track> ReadTracks(EbmlReader r, long size)
    {
        var tracks = new List<Track>();
        foreach (var (id, entry) in Children(r, size))
        {
            if (id != TrackEntryID)
                continue;
            var track = new Track();
            foreach (var (fieldID, field) in Children(entry))
            {
                switch (fieldID)
                {
                    case TrackNumberID:
                        track.Number = UInt(field);
                        break;
                    case TrackUidID:
                        track.Uid = UInt(field);
                        break;
                    case CodecIdID:
                        track.CodecID = Encoding.ASCII.GetString(field).TrimEnd('\0');
                        break;
                    case ContentEncodingsID:
                        foreach (var (encodingID, encoding) in Children(field))
                        {
                            if (encodingID != ContentEncodingID)
                                continue;
                            ulong scope = 1;
                            foreach (var (partID, part) in Children(encoding))
                            {
                                if (partID == ContentEncodingScopeID)
                                {
                                    scope = UInt(part);
                                }
                                else if (partID == ContentEncryptionID)
                                {
                                    track.Encrypted = true;
                                }
                                else if (partID == ContentCompressionID)
                                {
                                    track.CompAlgo = 0;
                                    foreach (var (compID, comp) in Children(part))
                                    {
                                        if (compID == ContentCompAlgoID)
                                            track.CompAlgo = (int)Math.Min(UInt(comp), int.MaxValue);
                                        else if (compID == ContentCompSettingsID)
                                            track.CompSettings = comp;
                                    }
                                }
                            }

                            // Only the frames' encoding matters here.
                            if ((scope & 1) is 0)
                            {
                                track.CompAlgo = -1;
                                track.Encrypted = false;
                            }
                        }

                        break;
                }
            }

            tracks.Add(track);
        }

        return tracks;
    }

    // The wanted tracks found in the file, by track number: by UID when the
    // media info gives one the file has, else by number. Only text tracks
    // that are not encrypted and use a known compression are read.
    private static Dictionary<ulong, (EmbeddedTrack, Track)> Match(IReadOnlyList<EmbeddedTrack> wanted, List<Track> tracks)
    {
        var matched = new Dictionary<ulong, (EmbeddedTrack, Track)>();
        foreach (var w in wanted)
        {
            var track = ulong.TryParse(w.Uid, out var uid) && tracks.FirstOrDefault(t => t.Uid == uid) is { } byUid
                ? byUid
                : tracks.FirstOrDefault(t => t.Number == (ulong)Math.Max(0, w.Number));
            if (track is null || track.Encrypted || track.CompAlgo is not (-1 or 0 or 3) || !IsTextCodec(track.CodecID))
                continue;
            matched.TryAdd(track.Number, (w, track));
        }

        return matched;
    }

    private static bool IsTextCodec(string codecID)
        => codecID is "S_TEXT/UTF8" or "S_TEXT/ASCII" or "S_TEXT/ASS" or "S_TEXT/SSA" or "S_ASS" or "S_SSA" or "S_TEXT/WEBVTT";

    private static byte[]? Decode(Track track, ReadOnlySpan<byte> frame)
    {
        switch (track.CompAlgo)
        {
            case -1:
                return frame.ToArray();
            case 3:
                return [.. track.CompSettings, .. frame];
            default:
                try
                {
                    using var zlib = new ZLibStream(new MemoryStream(frame.ToArray(), writable: false), CompressionMode.Decompress);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[4096];
                    int read;
                    while ((read = zlib.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + read > MaxBlockBytes)
                            return null;
                        buffer.Write(chunk, 0, read);
                    }

                    return buffer.ToArray();
                }
                catch (InvalidDataException)
                {
                    return null;
                }
        }
    }

    /// <summary>
    /// The visible text of one subtitle frame: for ASS and SSA the Text
    /// field without override tags (drawings, karaoke and effect lines are
    /// left out, being no dialogue); for SRT and WebVTT the text without
    /// markup. Empty when there is none.
    /// </summary>
    internal static string TextOf(string codecID, byte[] payload)
    {
        var text = Encoding.UTF8.GetString(payload);
        if (codecID is "S_TEXT/ASS" or "S_TEXT/SSA" or "S_ASS" or "S_SSA")
        {
            // ReadOrder, Layer, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            var fields = text.Split(',', 9);
            if (fields.Length < 9 || !string.IsNullOrWhiteSpace(fields[7]) || AssDrawingOrKaraoke.IsMatch(fields[8]))
                return string.Empty;
            text = AssTags.Replace(fields[8], string.Empty).Replace("\\N", " ").Replace("\\n", " ").Replace("\\h", " ");
        }
        else
        {
            text = HtmlTags.Replace(text, string.Empty);
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static IEnumerable<(uint ID, byte[] Body)> Children(EbmlReader r, long size)
        => Children(r.ReadBytes((int)Math.Min(size, MaxHeaderBytes)));

    private static IEnumerable<(uint ID, byte[] Body)> Children(byte[] body)
    {
        var r = new EbmlReader(new MemoryStream(body, writable: false));
        var list = new List<(uint, byte[])>();
        while (r.Position < body.Length)
        {
            var (id, size) = r.ReadHeader();
            if (size is null || (long)size.Value > body.Length - r.Position)
                break;
            list.Add((id, r.ReadBytes((int)size.Value)));
        }

        return list;
    }

    private static ulong UInt(byte[] bytes)
    {
        ulong value = 0;
        foreach (var b in bytes.AsSpan(0, Math.Min(bytes.Length, 8)))
            value = (value << 8) | b;
        return value;
    }

    /// <summary>EBML IDs, sizes and bytes off a seekable stream.</summary>
    private sealed class EbmlReader(Stream stream)
    {
        public long Position => stream.Position;

        public void Seek(long position) => stream.Position = position;

        public void Skip(long count) => stream.Position += count;

        public (uint ID, ulong? Size) ReadHeader() => (ReadID(), ReadSize());

        public uint ReadID()
        {
            var first = ReadByte();
            var length = LengthOf(first);
            if (length is 0 or > 4)
                throw new InvalidDataException("Not an EBML element ID.");
            uint id = first;
            for (var i = 1; i < length; i++)
                id = (id << 8) | ReadByte();
            return id;
        }

        /// <summary>A size (or a track number); null when it is "unknown".</summary>
        public ulong? ReadSize()
        {
            var first = ReadByte();
            var length = LengthOf(first);
            if (length is 0)
                throw new InvalidDataException("Not an EBML size.");
            ulong value = (ulong)(first & (0xFF >> length));
            var allOnes = value == (ulong)(0xFF >> length);
            for (var i = 1; i < length; i++)
            {
                var b = ReadByte();
                allOnes &= b == 0xFF;
                value = (value << 8) | b;
            }

            return allOnes ? null : value;
        }

        public byte[] ReadBytes(int count)
        {
            var bytes = new byte[count];
            stream.ReadExactly(bytes);
            return bytes;
        }

        private byte ReadByte()
            => stream.ReadByte() is var b and >= 0 ? (byte)b : throw new EndOfStreamException();

        private static int LengthOf(byte first)
            => first is 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
    }
}
