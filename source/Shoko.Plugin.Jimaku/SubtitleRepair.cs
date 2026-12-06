// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// What a repair found for one written subtitle.
/// </summary>
public static class RepairStatus
{
    /// <summary>Renamed (or would be, in a dry run) to match its video's new name.</summary>
    public const string Repaired = "repaired";

    /// <summary>The video and its subtitle are where the list says.</summary>
    public const string Fine = "fine";

    /// <summary>Shoko no longer has the video, or cannot tell which file is its; the subtitle is left where it is.</summary>
    public const string Orphaned = "orphaned";

    /// <summary>Another file is already at the new name; nothing is overwritten.</summary>
    public const string Conflict = "conflict";

    /// <summary>The subtitle itself is gone (deleted, or moved by something else); nothing to rename.</summary>
    public const string Missing = "missing";
}

/// <summary>
/// One written subtitle in a repair.
/// </summary>
/// <param name="Status">A <see cref="RepairStatus"/> value.</param>
/// <param name="VideoID">Shoko's video ID.</param>
/// <param name="Title">The series title, when the list knows it.</param>
/// <param name="Episode">The episode number; 0 when the list does not know it.</param>
/// <param name="Path">The subtitle file, where it is (or was, once repaired).</param>
/// <param name="Target">Where it goes (or went), for a repair or a conflict.</param>
/// <param name="Reason">What was found, in words.</param>
public sealed record RepairItem(string Status, int VideoID, string? Title, int Episode, string Path, string? Target, string Reason);

/// <summary>
/// What a repair did.
/// </summary>
/// <param name="DryRun">Whether it only listed what it would rename.</param>
/// <param name="At">When it ran.</param>
/// <param name="Items">One item per written subtitle looked at.</param>
public sealed record RepairResult(bool DryRun, DateTimeOffset At, IReadOnlyList<RepairItem> Items)
{
    /// <summary>Items by <see cref="RepairStatus"/>.</summary>
    public Dictionary<string, int> Counts => Items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
}

/// <summary>
/// Renames the subtitles the plugin wrote when their video was renamed or
/// moved outside Shoko (by another tool) and Shoko found it again on a scan.
/// For each written subtitle whose video is no longer at the recorded path,
/// the video's current file is asked of Shoko by the video's ID, and the
/// subtitle is renamed to the video's new name, keeping its <c>.ja.ass</c>
/// ending. Only files in the list of written subtitles are touched, nothing
/// is ever deleted or overwritten, and a dry run only lists what it would do.
/// Runs from the page, and for one video when Shoko reports one of its files
/// found (hashed) or removed.
/// </summary>
public sealed class SubtitleRepair : IHostedService
{
    private readonly SidecarRecords _records;

    private readonly Func<int, IReadOnlyList<string>?> _videoPaths;

    private readonly Func<JimakuConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly IVideoService? _videos;

    private RepairResult? _last;

    /// <summary>Constructed by Shoko through dependency injection.</summary>
    public SubtitleRepair(SidecarRecords records, IVideoService videos, ConfigurationProvider<JimakuConfiguration> configuration, ILogger<SubtitleRepair> logger)
        : this(records, id => CurrentPaths(videos, id), () => configuration.Load(), TimeProvider.System, logger)
    {
        _videos = videos;
    }

    /// <summary>Creates the repair on a lookup of a video's current files: null when Shoko does not have the video.</summary>
    internal SubtitleRepair(SidecarRecords records, Func<int, IReadOnlyList<string>?> videoPaths, Func<JimakuConfiguration> config, TimeProvider time, ILogger logger)
    {
        _records = records;
        _videoPaths = videoPaths;
        _config = config;
        _time = time;
        _logger = logger;
    }

    /// <summary>The last repair started from the page, or null.</summary>
    public RepairResult? Last => _last;

    /// <summary>
    /// Looks at every written subtitle and renames those whose video was
    /// renamed; with <paramref name="dryRun"/>, only lists them.
    /// </summary>
    public RepairResult RepairAll(bool dryRun)
    {
        var items = _records.Repair(_videoPaths, dryRun, _ => true, _logger);
        var result = new RepairResult(dryRun, _time.GetUtcNow(), items);
        _last = result;
        var counts = result.Counts;
        _logger.LogInformation(
            "Subtitle repair{DryRun}: {Repaired} {Verb}, {Fine} fine, {Orphaned} orphaned, {Conflict} conflicts, {Missing} missing.",
            dryRun ? " (dry run)" : string.Empty, counts.GetValueOrDefault(RepairStatus.Repaired), dryRun ? "would be renamed" : "renamed",
            counts.GetValueOrDefault(RepairStatus.Fine), counts.GetValueOrDefault(RepairStatus.Orphaned), counts.GetValueOrDefault(RepairStatus.Conflict), counts.GetValueOrDefault(RepairStatus.Missing));
        return result;
    }

    /// <summary>
    /// Repairs one video's subtitles, following the dry-run setting; does
    /// nothing while the plugin is off. Used when Shoko reports a file event.
    /// </summary>
    internal IReadOnlyList<RepairItem> RepairVideo(int videoID)
    {
        var config = _config();
        if (!config.Enabled || videoID <= 0)
            return [];
        return _records.Repair(_videoPaths, config.DryRun, r => r.VideoID == videoID, _logger);
    }

    /// <summary>A video's files that exist now; null when Shoko does not have the video.</summary>
    internal static IReadOnlyList<string>? CurrentPaths(IVideoService videos, int videoID)
        => videos.GetVideoByID(videoID) is { } video
            ? [.. video.Files.Where(f => f.IsAvailable && !string.IsNullOrEmpty(f.Path) && File.Exists(f.Path)).Select(f => f.Path)]
            : null;

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_videos is not null)
        {
            _videos.VideoFileHashed += OnFileEvent;
            _videos.VideoFileDeleted += OnFileEvent;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_videos is not null)
        {
            _videos.VideoFileHashed -= OnFileEvent;
            _videos.VideoFileDeleted -= OnFileEvent;
        }

        return Task.CompletedTask;
    }

    // A file found again after a rename is hashed and joins its video; the
    // old path is removed later. Either event may be the one that tells.
    private void OnFileEvent(object? sender, VideoFileEventArgs e)
    {
        try
        {
            if (_records.All.Any(r => r.VideoID == e.Video.LocalID))
                RepairVideo(e.Video.LocalID);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to repair the subtitles of video {VideoID}.", e.Video?.LocalID);
        }
    }
}
