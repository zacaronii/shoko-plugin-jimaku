// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// Listens for Shoko recognising and moving files, waits until a video has
/// settled (the renamer has moved it), then handles it, one video at a time.
/// Also runs the library scan. What still waits is kept on disk, and goes on
/// after a restart. Nothing is ever thrown back into Shoko.
/// </summary>
public sealed class SubtitleQueue : BackgroundService
{
    internal const int MaxLinkAttempts = 6;

    internal const int RelocationWaitAttempts = 3;

    internal const int MaxFailedAttempts = 3;

    internal static readonly TimeSpan LinkRetryDelay = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan FailedRetryDelay = TimeSpan.FromMinutes(30);

    /// <summary>How often the waiting videos are saved at most while the queue works.</summary>
    internal static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(20);

    private readonly IVideoService? _videos;

    private readonly IVideoReleaseService? _releases;

    private readonly Func<int, DescribeResult?> _describe;

    private readonly Func<IEnumerable<int>> _allVideoIDs;

    private readonly SubtitleService _service;

    private readonly SidecarRecords _records;

    private readonly Func<JimakuConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly ReportStore _report;

    private readonly Func<int, IEnumerable<int>> _seriesVideoIDs;

    private readonly ConcurrentDictionary<int, Pending> _pending = new();

    private readonly object _scanLock = new();

    private ScanTally? _scan;

    private readonly WaitingStore? _waiting;

    private volatile bool _waitingChanged;

    private DateTimeOffset _waitingSavedAt;

    private sealed class Pending
    {
        public DateTimeOffset DueAt { get; set; }

        public int Attempts { get; set; }

        public bool IsScan { get; set; }

        /// <summary>Put the outcome in the report (a scan, or a re-checked series).</summary>
        public bool Report { get; set; }
    }

    private sealed class ScanTally
    {
        public int Total;

        public int Written;

        public int DryRun;

        public int NotFound;

        public int Skipped;

        public int Failed;
    }

    /// <summary>
    /// Constructed by Shoko through dependency injection.
    /// </summary>
    public SubtitleQueue(
        IVideoService videos,
        IVideoReleaseService releases,
        SubtitleService service,
        SidecarRecords records,
        ReportStore report,
        ILibraryLookup library,
        WaitingStore waiting,
        ConfigurationProvider<JimakuConfiguration> configurationProvider,
        ILogger<SubtitleQueue> logger
    ) : this(
        id => videos.GetVideoByID(id) is { } video ? ShokoAdapter.Describe(video) : null,
        () => videos.GetAllVideos().Where(v => v.IsRecognized && !v.IsIgnored).Select(v => v.LocalID).ToList(),
        service,
        records,
        () => configurationProvider.Load(),
        TimeProvider.System,
        logger,
        report,
        library.SeriesVideoIDs,
        waiting)
    {
        _videos = videos;
        _releases = releases;
    }

    internal SubtitleQueue(
        Func<int, DescribeResult?> describe,
        Func<IEnumerable<int>> allVideoIDs,
        SubtitleService service,
        SidecarRecords records,
        Func<JimakuConfiguration> config,
        TimeProvider time,
        ILogger logger,
        ReportStore? report = null,
        Func<int, IEnumerable<int>>? seriesVideoIDs = null,
        WaitingStore? waiting = null)
    {
        _waiting = waiting;
        _report = report ?? new ReportStore(null, time, logger);
        _seriesVideoIDs = seriesVideoIDs ?? (_ => []);
        _describe = describe;
        _allVideoIDs = allVideoIDs;
        _service = service;
        _records = records;
        _config = config;
        _time = time;
        _logger = logger;
    }

    /// <summary>How many videos wait.</summary>
    internal int PendingCount => _pending.Count;

    /// <summary>How many videos of a scan or re-check still wait.</summary>
    internal int ReportPending => _pending.Values.Count(p => p.Report);

    /// <summary>The report the scans and re-checks fill.</summary>
    internal ReportStore Report => _report;

    /// <summary>Whether a library scan is running, and how many of its videos still wait.</summary>
    internal (bool Running, int Left) ScanProgress
    {
        get
        {
            lock (_scanLock)
                return (_scan is not null, _pending.Values.Count(p => p.IsScan));
        }
    }

    /// <inheritdoc/>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Restore();
        if (_releases is not null)
        {
            _releases.ReleaseSaved += OnReleaseSaved;
            _releases.SearchCompleted += OnSearchCompleted;
        }

        if (_videos is not null)
        {
            _videos.VideoFileRelocated += OnFileRelocated;
            _videos.VideoFileDeleted += OnFileDeleted;
        }

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_releases is not null)
        {
            _releases.ReleaseSaved -= OnReleaseSaved;
            _releases.SearchCompleted -= OnSearchCompleted;
        }

        if (_videos is not null)
        {
            _videos.VideoFileRelocated -= OnFileRelocated;
            _videos.VideoFileDeleted -= OnFileDeleted;
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        SaveWaiting();
        _report.Flush();
    }

    /// <summary>
    /// Queues again what waited when Shoko stopped: the rest of a library
    /// scan, and (while the plugin is on) the videos of events. Their turn
    /// comes after the settle time at the earliest, so Shoko has started by
    /// then.
    /// </summary>
    internal void Restore()
    {
        if (_waiting?.Load() is not { Count: > 0 } saved)
            return;

        var config = _config();
        var earliest = _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(config.SettleSeconds, 10, 3600));
        lock (_scanLock)
        {
            int restored = 0, scan = 0;
            foreach (var v in saved.Where(v => v.VideoID > 0 && (v.Report || config.Enabled)))
            {
                var due = v.DueAt > earliest ? v.DueAt : earliest;
                if (!_pending.TryAdd(v.VideoID, new Pending { DueAt = due, Attempts = v.Attempts, IsScan = v.IsScan, Report = v.Report }))
                    continue;
                restored++;
                if (v.IsScan)
                    scan++;
            }

            if (scan > 0)
                _scan = new ScanTally { Total = scan };
            _waitingChanged = true;
            _logger.LogInformation("{Count} videos still waited when Shoko stopped ({Scan} of a library scan); they are handled now.", restored, scan);
        }
    }

    private void SaveWaiting()
    {
        if (_waiting is null || !_waitingChanged)
            return;
        _waitingChanged = false;
        _waitingSavedAt = _time.GetUtcNow();
        _waiting.Save([.. _pending.Select(p => new WaitingVideo(p.Key, p.Value.DueAt, p.Value.Attempts, p.Value.IsScan, p.Value.Report))]);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2), _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The Jimaku queue hit an unexpected error; it carries on.");
            }
        }
    }

    /// <summary>
    /// Queues a video to be handled after the settle time, or pushes its turn
    /// back when it is already waiting (each new event restarts the wait).
    /// </summary>
    internal void Enqueue(int videoID)
    {
        var config = _config();
        if (!config.Enabled)
            return;

        var due = _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(config.SettleSeconds, 10, 3600));
        _pending.AddOrUpdate(
            videoID,
            _ => new Pending { DueAt = due },
            (_, existing) =>
            {
                existing.DueAt = due;
                existing.IsScan = false;
                existing.Report = false;
                return existing;
            });
        _waitingChanged = true;
    }

    /// <summary>
    /// Follows a moved video file with the subtitles the plugin wrote for it,
    /// then queues the video, since a file that has just left a drop folder
    /// may now be ready.
    /// </summary>
    internal void HandleRelocated(int videoID, string previousPath, string path)
    {
        try
        {
            var moved = _records.FollowMove(previousPath, path);
            if (moved > 0)
                _logger.LogDebug("Followed {Count} subtitle file(s) from {Previous} to {Path}.", moved, previousPath, path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to follow the subtitles of {Previous} to {Path}.", previousPath, path);
        }

        Enqueue(videoID);
    }

    /// <summary>
    /// A file Shoko removed (a deleted duplicate, say) that had a subtitle the
    /// plugin wrote: the episode's other videos are queued, so a copy that is
    /// kept gets a subtitle for its own release when it has none. Nothing is
    /// queued for a removed file the plugin never wrote for. Answers how many
    /// videos were queued.
    /// </summary>
    /// <param name="videoID">The removed file's video.</param>
    /// <param name="path">The removed file.</param>
    /// <param name="episodeVideoIDs">The videos of the removed file's episodes that still have a file.</param>
    internal int HandleDeleted(int videoID, string path, IEnumerable<int> episodeVideoIDs)
    {
        if (!_records.All.Any(r => r.VideoID == videoID || string.Equals(r.VideoPath, path, StringComparison.Ordinal)))
            return 0;
        var ids = episodeVideoIDs.Where(id => id > 0).Distinct().ToList();
        foreach (var id in ids)
            Enqueue(id);
        if (ids.Count > 0)
            _logger.LogInformation("{Path} was removed; checking {Count} other video(s) of its episode for a subtitle.", path, ids.Count);
        return ids.Count;
    }

    /// <summary>
    /// Queues every recognised video for a scan. Answers how many were
    /// queued (-1 when a scan is already running) and whether dry run is on.
    /// </summary>
    internal (int Queued, bool DryRun) StartBackfill()
    {
        lock (_scanLock)
        {
            if (_scan is not null && _pending.Values.Any(p => p.IsScan))
                return (-1, _config().DryRun);

            var now = _time.GetUtcNow();
            var queued = 0;
            foreach (var id in _allVideoIDs())
            {
                if (_pending.TryAdd(id, new Pending { DueAt = now, IsScan = true, Report = true }))
                    queued++;
            }

            _waitingChanged = true;
            _scan = new ScanTally { Total = queued };
            var dryRun = _config().DryRun;
            _report.Start(queued, dryRun);
            _logger.LogInformation("Library scan started: {Count} videos queued{DryRun}.", queued, dryRun ? " (dry run)" : string.Empty);
            return (queued, dryRun);
        }
    }

    /// <summary>
    /// Drops the videos a scan queued. Answers how many.
    /// </summary>
    internal int StopBackfill()
    {
        lock (_scanLock)
        {
            var dropped = 0;
            foreach (var (id, pending) in _pending.ToArray())
            {
                if (pending.IsScan && _pending.TryRemove(new KeyValuePair<int, Pending>(id, pending)))
                    dropped++;
            }

            _waitingChanged = true;
            if (_scan is not null)
            {
                LogScanSummary("stopped");
                _report.Finish(stopped: true);
            }

            _scan = null;
            return dropped;
        }
    }

    /// <summary>
    /// Handles every video whose turn has come, one after another.
    /// </summary>
    internal async Task RunDueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var now = _time.GetUtcNow();
            var next = _pending
                .Where(p => p.Value.DueAt <= now)
                .OrderBy(p => p.Value.IsScan)
                .ThenBy(p => p.Value.DueAt)
                .ThenBy(p => p.Key)
                .Select(p => (KeyValuePair<int, Pending>?)p)
                .FirstOrDefault();
            if (next is not { } item || !_pending.TryRemove(item))
            {
                FinishScanIfDone();
                _report.Flush();
                SaveWaiting();
                return;
            }

            try
            {
                await HandleAsync(item.Key, item.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shoko stops: the video is handled after the restart.
                _pending.TryAdd(item.Key, item.Value);
                throw;
            }
            finally
            {
                _waitingChanged = true;
            }

            if (_time.GetUtcNow() - _waitingSavedAt >= SaveEvery)
                SaveWaiting();
        }
    }

    /// <summary>
    /// Queues the videos of one series now, following the saved dry-run
    /// setting (also when automatic handling is off). Its rows in the report
    /// are replaced as its videos are handled. Answers how many were queued
    /// and whether dry run is on.
    /// </summary>
    internal (int Queued, bool DryRun) QueueSeries(int anidbAnimeID)
    {
        var ids = _seriesVideoIDs(anidbAnimeID).Distinct().ToList();
        _report.ForgetSeries(anidbAnimeID);
        var now = _time.GetUtcNow();
        foreach (var id in ids)
        {
            _pending.AddOrUpdate(
                id,
                _ => new Pending { DueAt = now, Report = true },
                (_, existing) =>
                {
                    existing.DueAt = now;
                    existing.Report = true;
                    return existing;
                });
        }

        _waitingChanged = true;

        var dryRun = _config().DryRun;
        _logger.LogInformation("Re-checking AniDB {AnidbID}: {Count} videos queued{DryRun}.", anidbAnimeID, ids.Count, dryRun ? " (dry run)" : string.Empty);
        return (ids.Count, dryRun);
    }

    private async Task HandleAsync(int videoID, Pending pending, CancellationToken cancellationToken)
    {
        DescribeResult? described;
        try
        {
            described = _describe(videoID);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to read video {VideoID} from Shoko.", videoID);
            described = null;
        }

        if (described is null)
        {
            Count(videoID, pending, null, new(Outcome.Skipped, "Shoko no longer has the video", Skip: SkipReason.Other));
            return;
        }

        switch (described.Status)
        {
            case DescribeStatus.NotLinkedYet:
                if (pending.Attempts + 1 < MaxLinkAttempts)
                    Retry(videoID, pending, LinkRetryDelay);
                else
                    Count(videoID, pending, described, new(Outcome.Skipped, described.Reason, Skip: described.Skip ?? SkipReason.NotLinked));
                return;
            case DescribeStatus.Unsupported:
                _logger.LogDebug("Skipping video {VideoID}: {Reason}.", videoID, described.Reason);
                Count(videoID, pending, described, new(Outcome.Skipped, described.Reason, Skip: described.Skip ?? SkipReason.Other));
                return;
        }

        var job = described.Job!;
        var result = await _service.ProcessAsync(job, ignoreRelocation: pending.Attempts >= RelocationWaitAttempts, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case Outcome.Retry when pending.Report:
                // A scan or re-check does not wait for Shoko's move: the move event queues the video again.
                _logger.LogDebug("Video {VideoID} waits: {Reason}.", videoID, result.Message);
                Count(videoID, pending, described, result with { Outcome = Outcome.Skipped, Skip = result.Skip ?? SkipReason.Waiting });
                return;
            case Outcome.Retry:
                var config = _config();
                Retry(videoID, pending, TimeSpan.FromSeconds(Math.Max(300, config.SettleSeconds)));
                _logger.LogDebug("Video {VideoID} waits: {Reason}.", videoID, result.Message);
                return;
            case Outcome.Failed or Outcome.Skipped when result.KeyRefused && !pending.Report && pending.Attempts + 1 < MaxFailedAttempts:
                Retry(videoID, pending, SubtitleService.RefusedKeyRest);
                return;
            case Outcome.Failed when !result.KeyRefused && pending.Attempts + 1 < MaxFailedAttempts:
                Retry(videoID, pending, FailedRetryDelay);
                return;
            case Outcome.NotFound:
                if (pending.IsScan)
                    _logger.LogDebug("No subtitle for {Title} episode {Episode}: {Reason}.", job.Title, job.EpisodeNumber, result.Message);
                else
                    _logger.LogInformation("No subtitle for {Title} episode {Episode}: {Reason}.", job.Title, job.EpisodeNumber, result.Message);
                break;
            case Outcome.Skipped:
                _logger.LogDebug("Nothing to do for {Title} episode {Episode}: {Reason}.", job.Title, job.EpisodeNumber, result.Message);
                break;
        }

        Count(videoID, pending, described, result);
    }

    private void Retry(int videoID, Pending pending, TimeSpan delay)
    {
        pending.Attempts++;
        pending.DueAt = _time.GetUtcNow() + delay;
        // A newer event for the video wins over the retry.
        _pending.TryAdd(videoID, pending);
    }

    private void Count(int videoID, Pending pending, DescribeResult? described, ProcessResult result)
    {
        if (pending.Report)
        {
            try
            {
                _report.Record(new ReportItem
                {
                    VideoID = videoID,
                    AnidbAnimeID = described?.AnidbAnimeID ?? 0,
                    Title = described?.Title ?? string.Empty,
                    Episode = described?.Episode ?? string.Empty,
                    Status = result.Outcome switch
                    {
                        Outcome.Written => ReportStatus.Written,
                        Outcome.DryRun => ReportStatus.WouldWrite,
                        Outcome.NotFound => ReportStatus.NotFound,
                        Outcome.Failed => ReportStatus.Failed,
                        _ when result.Skip is SkipReason.HasJapanese => ReportStatus.HasJapanese,
                        _ => ReportStatus.Skipped,
                    },
                    Skip = result.Outcome is Outcome.Skipped or Outcome.Retry && result.Skip is not SkipReason.HasJapanese ? result.Skip ?? SkipReason.Other : null,
                    Reason = result.Message,
                    File = result.File,
                    Note = result.Note,
                    At = _time.GetUtcNow(),
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to add video {VideoID} to the report.", videoID);
            }
        }

        if (!pending.IsScan)
            return;
        lock (_scanLock)
        {
            if (_scan is not { } scan)
                return;
            switch (result.Outcome)
            {
                case Outcome.Written: scan.Written++; break;
                case Outcome.DryRun: scan.DryRun++; break;
                case Outcome.NotFound: scan.NotFound++; break;
                case Outcome.Failed: scan.Failed++; break;
                default: scan.Skipped++; break;
            }
        }
    }

    private void FinishScanIfDone()
    {
        lock (_scanLock)
        {
            if (_scan is null || _pending.Values.Any(p => p.IsScan))
                return;
            LogScanSummary("finished");
            _report.Finish(stopped: false);
            _scan = null;
        }
    }

    private void LogScanSummary(string how)
    {
        var scan = _scan!;
        _logger.LogInformation(
            "Library scan {How}: {Total} videos; {Written} written, {DryRun} would be written (dry run), {NotFound} not on Jimaku, {Skipped} skipped (already have one, specials, waiting), {Failed} failed.",
            how, scan.Total, scan.Written, scan.DryRun, scan.NotFound, scan.Skipped, scan.Failed);
    }

    private void OnReleaseSaved(object? sender, VideoReleaseSavedEventArgs e)
    {
        try
        {
            Enqueue(e.Video.LocalID);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to queue a video after its release was saved.");
        }
    }

    private void OnSearchCompleted(object? sender, VideoReleaseSearchCompletedEventArgs e)
    {
        try
        {
            if (e.ReleaseInfo is not null)
                Enqueue(e.Video.LocalID);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to queue a video after its release search.");
        }
    }

    private void OnFileDeleted(object? sender, VideoFileEventArgs e)
    {
        try
        {
            var others = e.Episodes
                .SelectMany(ep => ep.Videos)
                .Where(v => v.IsRecognized && !v.IsIgnored && v.Files.Any(f => f.IsAvailable && !string.Equals(f.Path, e.Path, StringComparison.Ordinal)))
                .Select(v => v.LocalID);
            HandleDeleted(e.Video.LocalID, e.Path, others);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to handle a removed file.");
        }
    }

    private void OnFileRelocated(object? sender, VideoFileRelocatedEventArgs e)
    {
        try
        {
            HandleRelocated(e.Video.LocalID, e.PreviousPath, e.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to handle a moved file.");
        }
    }
}
