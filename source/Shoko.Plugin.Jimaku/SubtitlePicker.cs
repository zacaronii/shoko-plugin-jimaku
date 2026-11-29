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
public sealed record PickRequest(
    IReadOnlyList<int> Episodes,
    IReadOnlyList<string> Formats,
    IReadOnlyList<string> ReleaseGroup,
    bool IsMovie = false,
    bool UseArchives = true,
    bool AlreadyFiltered = false
);

/// <summary>
/// The rules for choosing the subtitle of one episode from an entry's files:
/// a file for exactly that episode, in the best preferred format, Japanese
/// only (no dual-language or OCR files when there is better), retimed for the
/// video's release group when there is one, newest first. ZIP archives come
/// after every single file.
/// </summary>
public static partial class SubtitlePicker
{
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
        foreach (var episode in request.Episodes)
        {
            foreach (var zip in zips)
            {
                var range = EpisodeParser.Parse(zip.Name);
                if (range is { } r && r.Contains(episode) && !ranged.Contains(zip))
                    ranged.Add(zip);
            }
        }

        unnumbered.AddRange(zips.Where(z => EpisodeParser.Parse(z.Name) is null));
        return [.. ranged, .. unnumbered.OrderByDescending(f => f.LastModified).ThenBy(f => f.Name, StringComparer.Ordinal)];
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
            foreach (var episode in request.Episodes)
            {
                matching = [.. subtitles.Where(s => EpisodeParser.Parse(nameOf(s)) is { IsSingle: true } r && r.Start == episode)];
                if (matching.Count > 0)
                    break;
            }

            if (matching.Count is 0 && request.AlreadyFiltered)
                matching = [.. subtitles.Where(s => EpisodeParser.Parse(nameOf(s)) is null or { IsSingle: true })];
        }

        return [.. matching
            .OrderBy(s => request.Formats.ToList().IndexOf(Extension(nameOf(s))))
            .ThenBy(s => Penalty(nameOf(s)))
            .ThenByDescending(s => MatchesGroup(nameOf(s), request.ReleaseGroup))
            .ThenByDescending(modifiedOf)
            .ThenBy(nameOf, StringComparer.Ordinal)];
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

    [GeneratedRegex(@"\bOCR\b", RegexOptions.IgnoreCase)]
    private static partial Regex Ocr();

    [GeneratedRegex(@"^\s*\[([^\]]+)\]")]
    private static partial Regex LeadingGroup();
}
