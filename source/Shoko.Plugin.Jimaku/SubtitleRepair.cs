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

    /// <summary>Shoko no longer has the video, or cannot tell which file is its; the subtitle is left where it is (for now).</summary>
    public const string Orphaned = "orphaned";

    /// <summary>An orphan deleted (or would be, in a dry run) after a day, still exactly as written; its entry is forgotten.</summary>
    public const string Cleaned = "cleaned";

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
/// A video as Shoko knows it, for the repair.
/// </summary>
/// <param name="VideoID">Shoko's video ID.</param>
/// <param name="Ed2k">Its ED2K hash.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Paths">Its files that exist now.</param>
public sealed record FoundVideo(int VideoID, string Ed2k, long Size, IReadOnlyList<string> Paths);

/// <summary>
/// Finds videos in Shoko for the repair.
/// </summary>
public interface IVideoFinder
{
    /// <summary>The video with this ID, or null when Shoko has none.</summary>
    FoundVideo? ByID(int videoID);

    /// <summary>The video with this ED2K hash and size, or null.</summary>
    FoundVideo? ByHash(string ed2k, long size);

    /// <summary>The video whose file is at this path, or null.</summary>
    FoundVideo? ByPath(string path);
}

/// <summary>
/// Finds videos through Shoko's video service.
/// </summary>
public sealed class ShokoVideoFinder(IVideoService videos) : IVideoFinder
{
    /// <inheritdoc/>
    public FoundVideo? ByID(int videoID) => Of(videos.GetVideoByID(videoID));

    /// <inheritdoc/>
    public FoundVideo? ByHash(string ed2k, long size) => Of(videos.GetVideoByHashAndSize(ed2k, size));

    /// <inheritdoc/>
    public FoundVideo? ByPath(string path) => Of(videos.GetVideoFileByAbsolutePath(path)?.Video);

    internal static FoundVideo? Of(Shoko.Abstractions.Video.IVideo? video)
        => video is null
            ? null
            : new(video.LocalID, video.ED2K, video.Size, [.. video.Files.Where(f => f.IsAvailable && !string.IsNullOrEmpty(f.Path) && File.Exists(f.Path)).Select(f => f.Path)]);
}

/// <summary>
/// Renames the subtitles the plugin wrote when their video was renamed or
/// moved outside Shoko (by another tool) and Shoko found it again on a scan.
/// For each written subtitle whose video is no longer at the recorded path,
/// the video's current file is asked of Shoko by the video's ID (when that is
/// still the video with the recorded hash) or its hash, and the subtitle is renamed to the video's new name, keeping its <c>.ja.ass</c>
/// ending. Only files in the list of written subtitles are touched, nothing
/// is overwritten, and a dry run only lists what it would do. An orphan
/// (Shoko no longer has its video, or the video's files all have their own
/// subtitles) is deleted once orphaned for a day, when unchanged and its
/// folders are reachable, unless cleanup is turned off.
/// Runs from the page; for one video when Shoko reports one of its files
/// hashed or removed; and on its own, for the records whose files are not
/// where the list says, a minute after Shoko detects a new file (a rename
/// Shoko recognises by name and size is neither hashed nor reported as
/// moved) and every hour.
/// </summary>
public sealed class SubtitleRepair : BackgroundService
{
    /// <summary>How long after Shoko detects a file the timed repair runs, so Shoko has saved it by then.</summary>
    internal static readonly TimeSpan AfterDetection = TimeSpan.FromMinutes(1);

    /// <summary>How often the timed repair runs otherwise.</summary>
    internal static readonly TimeSpan Every = TimeSpan.FromHours(1);

    /// <summary>How long a subtitle must have been orphaned before it is cleaned up.</summary>
    internal static readonly TimeSpan OrphanGrace = TimeSpan.FromDays(1);

    private readonly SidecarRecords _records;

    private readonly IVideoFinder _finder;

    private readonly object _dueLock = new();

    private DateTimeOffset _dueAt;

    private readonly Func<JimakuConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly IVideoService? _videos;

    private RepairResult? _last;

    /// <summary>Constructed by Shoko through dependency injection.</summary>
    public SubtitleRepair(SidecarRecords records, IVideoService videos, ConfigurationProvider<JimakuConfiguration> configuration, ILogger<SubtitleRepair> logger)
        : this(records, new ShokoVideoFinder(videos), () => configuration.Load(), TimeProvider.System, logger)
    {
        _videos = videos;
    }

    /// <summary>Creates the repair on a way to find Shoko's videos.</summary>
    internal SubtitleRepair(SidecarRecords records, IVideoFinder finder, Func<JimakuConfiguration> config, TimeProvider time, ILogger logger)
    {
        _records = records;
        _finder = finder;
        _dueAt = time.GetUtcNow() + AfterDetection;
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
        var items = _records.Repair(_finder, dryRun, _ => true, _logger, Cleanup(_config()));
        var result = new RepairResult(dryRun, _time.GetUtcNow(), items);
        _last = result;
        var counts = result.Counts;
        _logger.LogInformation(
            "Subtitle repair{DryRun}: {Repaired} {Verb}, {Cleaned} {CleanVerb}, {Fine} fine, {Orphaned} orphaned, {Conflict} conflicts, {Missing} missing.",
            dryRun ? " (dry run)" : string.Empty, counts.GetValueOrDefault(RepairStatus.Repaired), dryRun ? "would be renamed" : "renamed",
            counts.GetValueOrDefault(RepairStatus.Cleaned), dryRun ? "would be cleaned up" : "cleaned up",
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
        return _records.Repair(_finder, config.DryRun, r => r.VideoID == videoID, _logger, Cleanup(config));
    }

    /// <summary>
    /// The timed repair: only the records whose video or subtitle is not
    /// where the list says (found by checking the files exist), following
    /// the dry-run setting; nothing while the plugin is off. First fills in
    /// the hashes that records of older versions lack.
    /// </summary>
    internal IReadOnlyList<RepairItem> RepairStale()
    {
        var config = _config();
        if (!config.Enabled)
            return [];
        _records.FillHashes(_finder);
        var stale = _records.Stale().ToHashSet();
        if (stale.Count is 0)
            return [];
        var items = _records.Repair(_finder, config.DryRun, stale.Contains, _logger, Cleanup(config));
        var cleaned = items.Count(i => i.Status == RepairStatus.Cleaned);
        if (cleaned > 0)
            _logger.LogInformation("Timed subtitle repair{DryRun}: {Count} orphaned subtitles {Verb}.", config.DryRun ? " (dry run)" : string.Empty, cleaned, config.DryRun ? "would be cleaned up" : "cleaned up");
        _logger.LogDebug("Timed subtitle repair{DryRun}: {Count} subtitles not where the list says; {Repaired} {Verb}.",
            config.DryRun ? " (dry run)" : string.Empty, items.Count, items.Count(i => i.Status == RepairStatus.Repaired), config.DryRun ? "would be repaired" : "repaired");
        return items;
    }

    private OrphanCleanup Cleanup(JimakuConfiguration config) => new(_time.GetUtcNow(), OrphanGrace, config.CleanUpOrphans);

    /// <summary>Brings the timed repair forward to a minute from now (Shoko detected a new file).</summary>
    internal void Nudge()
    {
        var at = _time.GetUtcNow() + AfterDetection;
        lock (_dueLock)
        {
            if (at < _dueAt)
                _dueAt = at;
        }
    }

    /// <summary>Runs the timed repair when it is due; answers whether it ran.</summary>
    internal bool RunIfDue()
    {
        var now = _time.GetUtcNow();
        lock (_dueLock)
        {
            if (now < _dueAt)
                return false;
            _dueAt = now + Every;
        }

        RepairStale();
        return true;
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_videos is not null)
        {
            _videos.VideoFileHashed += OnFileEvent;
            _videos.VideoFileDeleted += OnFileEvent;
            _videos.VideoFileDetected += OnFileDetected;
        }

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        if (_videos is not null)
        {
            _videos.VideoFileHashed -= OnFileEvent;
            _videos.VideoFileDeleted -= OnFileEvent;
            _videos.VideoFileDetected -= OnFileDetected;
        }

        return base.StopAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RunIfDue();
                await Task.Delay(TimeSpan.FromSeconds(15), _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The timed subtitle repair hit an unexpected error; it carries on.");
            }
        }
    }

    private void OnFileDetected(object? sender, VideoFileDetectedEventArgs e)
    {
        try
        {
            if (_records.All.Count > 0)
                Nudge();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to plan a subtitle repair after a new file.");
        }
    }

    // A file found again after a rename is hashed and joins its video; the
    // old path is removed later. Either event may be the one that tells.
    private void OnFileEvent(object? sender, VideoFileEventArgs e)
    {
        try
        {
            var own = _records.All.Where(r => r.VideoID == e.Video.LocalID).ToList();
            if (own.Count > 0)
                RepairVideo(e.Video.LocalID);
            if (ShokoVideoFinder.Of(e.Video) is not { } video || !own.Any(r => r.IsFor(video)))
                Nudge(); // Perhaps a video Shoko imported again under a new ID.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to repair the subtitles of video {VideoID}.", e.Video?.LocalID);
        }
    }
}
