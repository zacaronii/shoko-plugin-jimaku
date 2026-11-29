// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Enums;
using Shoko.Abstractions.Metadata.Shoko;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Media;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// One place a video's file is.
/// </summary>
/// <param name="Path">The absolute path.</param>
/// <param name="AwaitingRelocation">The file sits in a drop source folder, so Shoko's renamer is expected to move it.</param>
public sealed record VideoLocation(string Path, bool AwaitingRelocation);

/// <summary>
/// What the plugin needs to know about a video to find its subtitle.
/// </summary>
/// <param name="VideoID">Shoko's video ID.</param>
/// <param name="Title">The series title, for the log.</param>
/// <param name="AnidbAnimeID">The AniDB anime.</param>
/// <param name="EpisodeNumber">The AniDB episode number (a regular episode).</param>
/// <param name="LinkedAnilistIDs">Shoko's AniList links for the series, best first.</param>
/// <param name="Locations">Where the video's files are.</param>
/// <param name="HasEmbeddedJapanese">Shoko's media info shows a Japanese text track inside the file.</param>
/// <param name="ReleaseGroup">The release group's names, when known.</param>
/// <param name="Source">Where the video was ripped from (<see cref="SubtitlePicker.SourceOf"/>'s values), when known.</param>
public sealed record VideoJob(
    int VideoID,
    string Title,
    int AnidbAnimeID,
    int EpisodeNumber,
    IReadOnlyList<int> LinkedAnilistIDs,
    IReadOnlyList<VideoLocation> Locations,
    bool HasEmbeddedJapanese,
    IReadOnlyList<string> ReleaseGroup,
    string? Source = null
);

/// <summary>
/// Whether a video can be handled now.
/// </summary>
public enum DescribeStatus
{
    /// <summary>It can.</summary>
    Ready,

    /// <summary>It has no episode yet; it may get one soon.</summary>
    NotLinkedYet,

    /// <summary>It never will be: a special, several episodes, ignored, no file.</summary>
    Unsupported,
}

/// <summary>
/// A video as the plugin sees it, or why it cannot be handled.
/// </summary>
/// <param name="Status">Whether it can be handled.</param>
/// <param name="Job">What is needed to handle it, when it can be.</param>
/// <param name="Reason">Why not, for the log.</param>
public sealed record DescribeResult(DescribeStatus Status, VideoJob? Job, string Reason);

/// <summary>
/// Reads what the plugin needs out of Shoko.
/// </summary>
public static class ShokoAdapter
{
    /// <summary>The metadata source value the AniList metadata plugin links with.</summary>
    public const string AnilistSourceValue = "anilist";

    private static readonly string[] PictureCodecs = ["pgs", "hdmv", "vobsub", "dvd_subtitle", "dvdsub", "dvb", "xsub"];

    /// <summary>
    /// Describes a video for the plugin.
    /// </summary>
    public static DescribeResult Describe(IVideo video)
    {
        if (video.IsIgnored)
            return new(DescribeStatus.Unsupported, null, "the video is ignored");

        var episodes = video.Episodes;
        if (episodes.Count is 0)
            return new(DescribeStatus.NotLinkedYet, null, "the video is not linked to an episode yet");
        if (episodes.Count > 1)
            return new(DescribeStatus.Unsupported, null, $"the video holds {episodes.Count} episodes");

        var episode = episodes[0];
        if (episode.Type is not EpisodeType.Episode)
            return new(DescribeStatus.Unsupported, null, $"episode {episode.EpisodeNumber} is a {episode.Type}, not a regular episode");

        var series = episode.Series;
        var locations = video.Files
            .Where(f => f.IsAvailable && !string.IsNullOrEmpty(f.Path))
            .Select(f => new VideoLocation(f.Path, f.ManagedFolder.DropFolderType == DropFolderType.Source))
            .ToList();
        if (locations.Count is 0)
            return new(DescribeStatus.Unsupported, null, "the video has no file that can be reached");

        var group = video.ReleaseInfo?.Group is { } releaseGroup
            ? new[] { releaseGroup.Name, releaseGroup.ShortName }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList()
            : [];

        return new(DescribeStatus.Ready, new VideoJob(
            video.LocalID,
            string.IsNullOrWhiteSpace(series.Title) ? $"AniDB {series.AnidbAnimeID}" : series.Title,
            series.AnidbAnimeID,
            episode.EpisodeNumber,
            GetLinkedAnilistIDs(series),
            locations,
            HasEmbeddedJapanese(video.MediaInfo),
            group,
            SourceOf(video.ReleaseInfo?.Source) ?? SubtitlePicker.SourceOf(locations[0].Path)
        ), string.Empty);
    }

    /// <summary>
    /// The source Shoko's release info gives, in the picker's terms.
    /// </summary>
    public static string? SourceOf(ReleaseSource? source) => source switch
    {
        ReleaseSource.BluRay => SubtitlePicker.BluRay,
        ReleaseSource.DVD => SubtitlePicker.Dvd,
        ReleaseSource.Web => SubtitlePicker.Web,
        ReleaseSource.TV => SubtitlePicker.Tv,
        _ => null,
    };

    /// <summary>
    /// Whether the media info shows a Japanese text subtitle track inside the
    /// file. External tracks and picture-based tracks do not count.
    /// </summary>
    public static bool HasEmbeddedJapanese(IMediaInfo? mediaInfo)
        => mediaInfo?.TextStreams.Any(s => !s.IsExternal && IsJapanese(s) && !IsPictureBased(s)) ?? false;

    private static bool IsJapanese(ITextStream stream)
        => stream.Language is TitleLanguage.Japanese
            || stream.LanguageCode is { } code && (code.Equals("ja", StringComparison.OrdinalIgnoreCase) || code.Equals("jpn", StringComparison.OrdinalIgnoreCase) || code.StartsWith("ja-", StringComparison.OrdinalIgnoreCase));

    private static bool IsPictureBased(ITextStream stream)
    {
        var codec = string.Join(' ', stream.Codec.Simplified, stream.Codec.Name, stream.Codec.Raw).ToLowerInvariant();
        return PictureCodecs.Any(codec.Contains);
    }

    /// <summary>
    /// Shoko's AniList links for a series, best first.
    /// </summary>
    public static IReadOnlyList<int> GetLinkedAnilistIDs(IShokoSeries series)
    {
        IEnumerable<IMetadataCrossReference> links = series.MetadataSeriesCrossReferences;
        links = links.Concat(series.MetadataMovieCrossReferences);
        return [.. links
            .Where(link => link.Source.Value == AnilistSourceValue && link.ProviderID is not null)
            .OrderBy(link => link.Ordering)
            .Select(link => link.ProviderID!.TryGetNumericID<int>(out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()];
    }
}
