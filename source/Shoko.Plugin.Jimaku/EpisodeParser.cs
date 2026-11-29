// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The episodes a subtitle file covers: one (<see cref="Start"/> equals
/// <see cref="End"/>) or a run.
/// </summary>
/// <param name="Start">The first episode.</param>
/// <param name="End">The last episode.</param>
public readonly record struct EpisodeRange(int Start, int End)
{
    /// <summary>Whether the file is for one episode.</summary>
    public bool IsSingle => Start == End;

    /// <summary>Whether the run holds the episode.</summary>
    public bool Contains(int episode) => episode >= Start && episode <= End;

    /// <inheritdoc/>
    public override string ToString() => IsSingle ? Start.ToString(CultureInfo.InvariantCulture) : $"{Start}-{End}";
}

/// <summary>
/// Reads the episode number out of a subtitle file name, as uploaded to
/// Jimaku: fansub style (<c>[Group] Title - 05 [1080p].ass</c>), scene and
/// streaming style (<c>Title.S01E05.WEBRip.ja.srt</c>), Japanese style
/// (<c>第05話</c>), bracketed (<c>[Title][05]</c>), and a few looser forms.
/// Answers <c>null</c> rather than guess when a name has no clear number, is
/// for a half episode (<c>12.5</c>), or is an opening, ending, preview or
/// other extra.
/// </summary>
public static partial class EpisodeParser
{
    private const int MaxEpisode = 3000;

    private const int MaxRunLength = 500;

    private static readonly string[] KnownExtensions = [".ass", ".ssa", ".srt", ".vtt", ".sub", ".idx", ".sup", ".zip", ".7z", ".rar", ".txt", ".smi"];

    /// <summary>
    /// The episodes the file name stands for, or <c>null</c> when it has no
    /// clear episode number.
    /// </summary>
    public static EpisodeRange? Parse(string fileName) => ParseWithSeason(fileName).Range;

    /// <summary>
    /// The episodes the file name stands for, and the season they are
    /// numbered within when the number came from <c>SxxEyy</c>
    /// (<c>S12E33</c>: season 12). The season is <c>null</c> when the number
    /// is not season-relative: a Japanese <c>第N話</c> (which wins over an
    /// <c>SxxEyy</c> in the same name, being the absolute number), or any
    /// other shape.
    /// </summary>
    public static (EpisodeRange? Range, int? Season) ParseWithSeason(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return (null, null);

        var name = Normalize(fileName);
        if (IsExtra().IsMatch(name) || HalfEpisode().IsMatch(name))
            return (null, null);

        name = Clean(name);

        // Explicit markers first: they say which number is the episode.
        // "第275話" is the absolute number, so it beats "S12E33" beside it.
        if (Try(JapaneseEpisode().Match(name), out var range))
            return (range, null);

        var seasonEpisode = SeasonEpisode().Match(name);
        if (Try(seasonEpisode, out range))
            return (range, int.Parse(seasonEpisode.Groups["s"].Value, NumberStyles.None, CultureInfo.InvariantCulture));

        return (ParseLoose(name), null);
    }

    private static EpisodeRange? ParseLoose(string name)
    {
        if (Try(EpisodeWord().Match(name), out var range)
            || Try(Hash().Match(name), out range))
            return range;

        // " - 05": the usual fansub separator. The last one wins, since a
        // title can hold a dash of its own.
        if (Try(LastMatch(DashNumber().Matches(name)), out range))
            return range;

        // "[05]" or "(01-12)".
        if (Try(LastMatch(BracketNumber().Matches(name)), out range))
            return range;

        // A number at the end, before any bracketed tags: "Title 05 [BD]".
        if (Try(TrailingNumber().Match(name), out range))
            return range;

        // A lone number anywhere, only when there is exactly one.
        var lone = LoneNumber().Matches(name);
        if (lone.Count is 1 && Try(lone[0], out range))
            return range;

        return null;
    }

    /// <summary>
    /// The file name without folders, extension and trailing language tags,
    /// with full-width characters folded to their ASCII forms.
    /// </summary>
    internal static string Normalize(string fileName)
    {
        var name = fileName.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
            name = name[(slash + 1)..];

        name = name.Normalize(NormalizationForm.FormKC);
        var extension = Path.GetExtension(name);
        if (KnownExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            name = name[..^extension.Length];

        // ".ja", ".jpn[cc]", ".ja-en" and the like, repeated.
        string previous;
        do
        {
            previous = name;
            name = TrailingTag().Replace(name, string.Empty);
        }
        while (name != previous && name.Length > 0);

        return name.Replace('_', ' ').Trim();
    }

    // Removes what looks like a number but is not an episode.
    private static string Clean(string name)
    {
        name = Crc().Replace(name, " ");
        name = Resolution().Replace(name, " ");
        name = Codec().Replace(name, " ");
        name = Audio().Replace(name, " ");
        name = Year().Replace(name, " ");
        name = SeasonWord().Replace(name, " ");
        name = PartWord().Replace(name, " ");
        name = LoneSeason().Replace(name, " ");
        name = VersionTag().Replace(name, " ");
        return MultipleSpaces().Replace(name, " ").Trim();
    }

    private static Match? LastMatch(MatchCollection matches) => matches.Count > 0 ? matches[^1] : null;

    private static bool Try(Match? match, out EpisodeRange range)
    {
        range = default;
        if (match is not { Success: true })
            return false;
        if (!int.TryParse(match.Groups["a"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start) || start > MaxEpisode)
            return false;

        var end = start;
        if (match.Groups["b"] is { Success: true } b
            && int.TryParse(b.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var last)
            && last > start
            && last - start <= MaxRunLength
            && last <= MaxEpisode)
            end = last;

        range = new(start, end);
        return true;
    }

    [GeneratedRegex(@"(?:[.\s_-](?:ja|jp|jpn|jap|japanese|en|eng|english|zh|chs|cht|chi|cn|ja-en|jp-en|jpn-eng|cc|sdh|forced|default|full|signs)(?:\[[^\]]*\])?)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingTag();

    [GeneratedRegex(@"(?<![A-Za-z])(?:NCOP|NCED|Creditless|Opening|Ending|Preview|Trailer|Teaser|PV|CM|Menu|Recap|Specials?|SP\s?\d+|OP\s?\d+|ED\s?\d+)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex IsExtra();

    [GeneratedRegex(@"[\[\(][0-9A-Fa-f]{8}[\]\)]")]
    private static partial Regex Crc();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:\d{3,4}[pPiI]|\d{3,4}x\d{3,4}|[24]K)(?![A-Za-z0-9])")]
    private static partial Regex Resolution();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[xXhH]\.?26[45]|HEVC|AVC|AV1|VP9|Hi10P?|1[02][- ]?bits?|8[- ]?bits?)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Codec();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:(?:AAC|DDP?|E-?AC-?3|AC-?3|FLAC|Opus|DTS(?:-HD)?(?:\s?MA)?|TrueHD|LPCM|PCM|MP3)\s?(?:\d\.\d)?|(?<![\d.])(?:2\.0|5\.1|7\.1)(?![\d.]))(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Audio();

    [GeneratedRegex(@"[\[\(]\s*(?:19|20)\d{2}\s*[\]\)]|(?<=[\s.])(?:19|20)\d{2}(?=[\s.]|$)(?!\s*-\s*\d)")]
    private static partial Regex Year();

    [GeneratedRegex(@"(?<![A-Za-z])(?:Season\s?\d{1,2}|\d{1,2}(?:st|nd|rd|th)\s?Season|第\s?\d{1,2}\s?期)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonWord();

    [GeneratedRegex(@"(?<![A-Za-z])(?:Part|Cour|Vol(?:ume)?\.?)\s?\d{1,2}(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex PartWord();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S\d{1,2}(?![0-9E])(?!\s?E\d)", RegexOptions.IgnoreCase)]
    private static partial Regex LoneSeason();

    [GeneratedRegex(@"[\[\(]\s*v\d\s*[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTag();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultipleSpaces();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S(?<s>\d{1,2})\s?E(?<a>\d{1,4})(?:v\d)?(?:\s?-\s?(?:S\d{1,2})?E?(?<b>\d{1,4}))?(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"第\s?(?<a>\d{1,4})\s?[話话回](?:\s?[-~～〜]\s?第?\s?(?<b>\d{1,4})\s?[話话回]?)?")]
    private static partial Regex JapaneseEpisode();

    [GeneratedRegex(@"(?<![A-Za-z])(?:Episode|Ep\.?|E)\s?(?<a>\d{1,4})(?:v\d)?(?!\.\d)(?:\s?-\s?(?:Episode|Ep\.?|E)?\s?(?<b>\d{1,4}))?(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeWord();

    [GeneratedRegex(@"[#＃]\s?(?<a>\d{1,4})(?!\d)")]
    private static partial Regex Hash();

    [GeneratedRegex(@"(?:\s[-–]\s|(?<![A-Za-z])E|[#\[])\d{1,4}\.\d(?!\d)|\s\d{1,4}\.5$|第\s?\d{1,4}\.\d", RegexOptions.IgnoreCase)]
    private static partial Regex HalfEpisode();

    [GeneratedRegex(@"\s[-–]\s(?<a>\d{1,4})(?:v\d)?(?:\s?[-~]\s?(?<b>\d{1,4})(?:v\d)?)?(?=$|[\s\[\(.])")]
    private static partial Regex DashNumber();

    [GeneratedRegex(@"[\[\(]\s?(?:EP?\s?)?(?<a>\d{1,4})(?:v\d)?(?:\s?[-~]\s?(?<b>\d{1,4}))?\s?[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex BracketNumber();

    [GeneratedRegex(@"(?:^|[\s.])(?<a>\d{1,4})(?:v\d)?(?:\s?[-~]\s?(?<b>\d{1,4}))?(?:\s*(?:\[[^\]]*\]|\([^)]*\)|\{[^}]*\}))*\s*$")]
    private static partial Regex TrailingNumber();

    [GeneratedRegex(@"(?<![\w.])(?<a>\d{1,4})(?:v\d)?(?![\w.])")]
    private static partial Regex LoneNumber();
}
