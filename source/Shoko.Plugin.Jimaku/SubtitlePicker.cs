// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// What to ask for when picking: the episode, in the numbers it may carry on
/// Jimaku, and the user's preferences.
/// </summary>
/// <param name="Episodes">The episode numbers to look for, best first: the AniList episode number, then the AniDB one when it differs. A later number is only used when no file carries an earlier one.</param>
/// <param name="Formats">The subtitle formats, best first (lower-case extensions without the dot).</param>
/// <param name="ReleaseGroup">The video's release group names, to prefer subtitles retimed for it.</param>
/// <param name="IsMovie">The entry is a movie: episode numbers do not matter.</param>
/// <param name="UseArchives">Whether ZIP archives may be picked.</param>
/// <param name="AlreadyFiltered">The files were already matched to the episode by Jimaku, so a file whose number cannot be read still counts.</param>
/// <param name="Source">Where the video was ripped from (<see cref="SubtitlePicker.SourceOf"/>'s values), to prefer subtitles timed for the same source.</param>
public sealed record PickRequest(
    IReadOnlyList<int> Episodes,
    IReadOnlyList<string> Formats,
    IReadOnlyList<string> ReleaseGroup,
    bool IsMovie = false,
    bool UseArchives = true,
    bool AlreadyFiltered = false,
    string? Source = null
);

/// <summary>
/// The rules for choosing the subtitle of one episode from an entry's files:
/// a file for exactly that episode, in the best preferred format, Japanese
/// only (no dual-language or OCR files when there is better), retimed for the
/// video's release group when there is one, timed for the video's source
/// (BD, DVD, web, TV) when the name says, newest first. ZIP archives come
/// after every single file.
/// </summary>
public static partial class SubtitlePicker
{
    /// <summary>A Blu-ray source.</summary>
    public const string BluRay = "bd";

    /// <summary>A DVD source.</summary>
    public const string Dvd = "dvd";

    /// <summary>A streaming (web) source.</summary>
    public const string Web = "web";

    /// <summary>A TV broadcast source.</summary>
    public const string Tv = "tv";

    /// <summary>
    /// The subtitle files for the episode, best first; archives are not
    /// included.
    /// </summary>
    public static IReadOnlyList<JimakuFile> PickFiles(IReadOnlyList<JimakuFile> files, PickRequest request)
        => Pick(files, f => f.Name, f => f.LastModified, request);

    /// <summary>
    /// The ZIP archives that may hold the episode, best first: those whose
    /// name gives a run holding it, then those with no number at all. Empty
    /// when archives are off.
    /// </summary>
    public static IReadOnlyList<JimakuFile> PickArchives(IReadOnlyList<JimakuFile> files, PickRequest request)
    {
        if (!request.UseArchives)
            return [];

        var zips = files.Where(f => Extension(f.Name) is "zip").ToList();
        if (request.IsMovie || request.AlreadyFiltered)
            return [.. zips.OrderByDescending(f => f.LastModified).ThenBy(f => f.Name, StringComparer.Ordinal)];

        var ranged = new List<JimakuFile>();
        var unnumbered = new List<JimakuFile>();
        var parsed = Numbering(zips, z => z.Name, request);
        foreach (var episode in request.Episodes)
        {
            foreach (var zip in zips)
            {
                if (parsed[zip] is { } r && r.Contains(episode) && !ranged.Contains(zip))
                    ranged.Add(zip);
            }
        }

        unnumbered.AddRange(zips.Where(z => EpisodeParser.Parse(z.Name) is null));
        return [.. ranged.OrderBy(f => SourceRank(f.Name, request.Source)), .. unnumbered.OrderBy(f => SourceRank(f.Name, request.Source)).ThenByDescending(f => f.LastModified).ThenBy(f => f.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The entries of an archive (their paths inside it) for the episode,
    /// best first.
    /// </summary>
    public static IReadOnlyList<string> PickArchiveEntries(IReadOnlyList<string> entries, PickRequest request)
        => Pick(entries, e => e, _ => DateTimeOffset.MinValue, request with { AlreadyFiltered = false });

    /// <summary>
    /// The lower-case extension of a name, without the dot.
    /// </summary>
    public static string Extension(string name) => Path.GetExtension(name).TrimStart('.').ToLowerInvariant();

    private static IReadOnlyList<T> Pick<T>(IReadOnlyList<T> items, Func<T, string> nameOf, Func<T, DateTimeOffset> modifiedOf, PickRequest request)
        where T : notnull
    {
        var subtitles = items.Where(i => request.Formats.Contains(Extension(nameOf(i)))).ToList();
        if (subtitles.Count is 0)
            return [];

        List<T> matching;
        if (request.IsMovie)
        {
            matching = subtitles;
        }
        else
        {
            matching = [];
            var parsed = Numbering(subtitles, nameOf, request);
            foreach (var episode in request.Episodes)
            {
                matching = [.. subtitles.Where(s => parsed[s] is { IsSingle: true } r && r.Start == episode)];
                if (matching.Count > 0)
                    break;
            }

            if (matching.Count is 0 && request.AlreadyFiltered)
                matching = [.. subtitles.Where(s => !IsAmbiguousSeason(nameOf(s), parsed[s]) && parsed[s] is null or { IsSingle: true })];
        }

        return [.. matching
            .OrderBy(s => request.Formats.ToList().IndexOf(Extension(nameOf(s))))
            .ThenBy(s => Penalty(nameOf(s)))
            .ThenByDescending(s => MatchesGroup(nameOf(s), request.ReleaseGroup))
            .ThenBy(s => SourceRank(nameOf(s), request.Source))
            .ThenByDescending(modifiedOf)
            .ThenBy(nameOf, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The episode numbers of the items that may be matched against the
    /// requested episodes; <c>null</c> for an item with no number, or one
    /// whose number cannot be trusted.
    /// <para>
    /// A number from <c>SxxEyy</c> counts within its season. Season 1 is
    /// matched as it is (right for single-season shows). A later season is
    /// matched only when every season-numbered item in the list is of that
    /// one season, as in a "Season 2" entry whose files are all <c>S02Eyy</c>.
    /// A Jimaku entry is per AniList entry, so in a long-running entry whose
    /// files carry several seasons (<c>S12E33</c> of a show numbered
    /// 1–500), the season-relative number says nothing about the absolute
    /// episode, and the item is passed over. So is <c>S00Eyy</c> (specials).
    /// Jimaku's own episode filter knows nothing of this, so in a list it
    /// filtered, a later season is never trusted.
    /// </para>
    /// </summary>
    private static Dictionary<T, EpisodeRange?> Numbering<T>(IReadOnlyList<T> items, Func<T, string> nameOf, PickRequest request)
        where T : notnull
    {
        var parsed = items.Distinct().ToDictionary(i => i, i => EpisodeParser.ParseWithSeason(nameOf(i)));
        var seasons = parsed.Values.Where(p => p.Season is not null).Select(p => p.Season!.Value).Distinct().ToList();
        var oneLaterSeason = !request.AlreadyFiltered && seasons is [> 1];
        return parsed.ToDictionary(p => p.Key, p => p.Value.Season switch
        {
            null or 1 => p.Value.Range,
            > 1 when oneLaterSeason => p.Value.Range,
            _ => null,
        });
    }

    // A file the AlreadyFiltered fallback must not take although its number
    // reads as nothing: it has one, but from a season that cannot be trusted.
    private static bool IsAmbiguousSeason(string name, EpisodeRange? trusted)
        => trusted is null && EpisodeParser.ParseWithSeason(name).Range is not null;

    /// <summary>
    /// Where a release was ripped from, as its name says: <see cref="BluRay"/>,
    /// <see cref="Dvd"/>, <see cref="Web"/>, <see cref="Tv"/>, or <c>null</c>
    /// when it does not say (or says more than one).
    /// </summary>
    public static string? SourceOf(string name)
    {
        var file = name.Replace('\\', '/').Split('/')[^1];
        string?[] found =
        [
            BluRaySource().IsMatch(file) ? BluRay : null,
            DvdSource().IsMatch(file) ? Dvd : null,
            WebSource().IsMatch(file) ? Web : null,
            TvSource().IsMatch(file) ? Tv : null,
        ];
        return found.Where(f => f is not null).ToList() is [var only] ? only : null;
    }

    // 0 when the name gives the video's source, 1 when it gives none (or
    // the video's is not known), 2 when it gives another.
    internal static int SourceRank(string name, string? videoSource)
    {
        if (videoSource is null)
            return 1;
        var source = SourceOf(name);
        return source is null ? 1 : source == videoSource ? 0 : 2;
    }

    /// <summary>
    /// 0 for a plain Japanese file; higher for files that are likely worse:
    /// OCR output, dual-language or other-language files.
    /// </summary>
    internal static int Penalty(string name)
    {
        var penalty = 0;
        if (OtherLanguage().IsMatch(name))
            penalty += 2;
        if (Ocr().IsMatch(name))
            penalty += 1;
        return penalty;
    }

    /// <summary>
    /// Whether the name starts with one of the release group names in
    /// brackets: <c>[Group] Title - 01.ass</c>.
    /// </summary>
    internal static bool MatchesGroup(string name, IReadOnlyList<string> groups)
    {
        var file = Path.GetFileName(name.Replace('\\', '/').Split('/')[^1]);
        var match = LeadingGroup().Match(file);
        return match.Success && groups.Any(g => !string.IsNullOrWhiteSpace(g) && string.Equals(g.Trim(), match.Groups[1].Value.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"(?<![A-Za-z])(?:eng?|english|chs|cht|chi|zh|cn|kor|korean|ja-en|jp-en|jpn-eng|jpn\s*,\s*eng|en-ja)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex OtherLanguage();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:BD(?:Rip|MV|-?BOX|Remux)?|Blu-?Ray|BRRip)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex BluRaySource();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:DVD(?:Rip|5|9|-?BOX|Remux)?|R2J?)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex DvdSource();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:WEB(?:-?DL|-?Rip)?|Netflix|NF|Amazon|AMZN|Hulu|Crunchyroll|CR|ABEMA|U-NEXT|DSNP|Disney\+?|B-Global|Bilibili|iTunes)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex WebSource();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:TV(?:Rip)?|HDTV(?:Rip)?|地上波|BS11|AT-X)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex TvSource();

    [GeneratedRegex(@"\bOCR\b", RegexOptions.IgnoreCase)]
    private static partial Regex Ocr();

    [GeneratedRegex(@"^\s*\[([^\]]+)\]")]
    private static partial Regex LeadingGroup();
}
