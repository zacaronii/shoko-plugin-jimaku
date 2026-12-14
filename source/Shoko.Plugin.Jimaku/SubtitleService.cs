// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// How handling a video ended.
/// </summary>
public enum Outcome
{
    /// <summary>A subtitle was written.</summary>
    Written,

    /// <summary>Dry run: a subtitle would have been written.</summary>
    DryRun,

    /// <summary>Nothing to do: every file has a Japanese subtitle, or the plugin is off.</summary>
    Skipped,

    /// <summary>Jimaku has nothing for the episode.</summary>
    NotFound,

    /// <summary>Not now: try again later.</summary>
    Retry,

    /// <summary>Something failed; it was logged.</summary>
    Failed,
}

/// <summary>
/// How handling a video ended, with a sentence for the log.
/// </summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Message">What happened.</param>
/// <param name="File">The Jimaku file used or that would be used (with the archive's entry, when one was opened).</param>
/// <param name="Skip">Why it was skipped, a <see cref="SkipReason"/> value, for the report.</param>
/// <param name="Note">Something the report should say beside the result: why an embedded Japanese track did not count.</param>
/// <param name="KeyRefused">Jimaku refused the API key, now or a short while ago.</param>
public sealed record ProcessResult(Outcome Outcome, string Message, string? File = null, string? Skip = null, string? Note = null, bool KeyRefused = false);

/// <summary>
/// Why a video was skipped, as the report counts it.
/// </summary>
public static class SkipReason
{
    /// <summary>The video already has a Japanese subtitle beside it.</summary>
    public const string HasJapanese = "has-japanese";

    /// <summary>A special, credits, trailer or other non-regular episode.</summary>
    public const string Special = "special";

    /// <summary>The video holds more than one episode.</summary>
    public const string MultiEpisode = "multi-episode";

    /// <summary>The file has an embedded Japanese text track.</summary>
    public const string Embedded = "embedded";

    /// <summary>The file still sits in a drop source folder.</summary>
    public const string Waiting = "waiting";

    /// <summary>The series is on the never-fetch list.</summary>
    public const string Excluded = "excluded";

    /// <summary>The video is not linked to an episode.</summary>
    public const string NotLinked = "not-linked";

    /// <summary>Anything else (no API key, ignored, no reachable file, deleted by you).</summary>
    public const string Other = "other";
}

/// <summary>
/// Finds and writes the Japanese subtitle of one video: checks it needs one,
/// finds the AniList entry and episode, the Jimaku entry, picks the file,
/// and writes it next to each of the video's files, never over a file.
/// Never throws, except when cancelled.
/// </summary>
public sealed class SubtitleService
{
    internal const long MaxSubtitleBytes = 16L << 20;

    internal const long MaxArchiveBytes = 64L << 20;

    private readonly IJimakuClient _jimaku;

    private readonly IMappingSource _mappings;

    private readonly SidecarRecords _records;

    private readonly Func<JimakuConfiguration> _config;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly ArchiveCache? _archives;

    private readonly EmbeddedTrackCheck _embedded;

    // One archive download at a time, so two episodes of one archive never
    // both download it: the second finds the first's copy.
    private readonly SemaphoreSlim _archiveLock = new(1, 1);

    /// <summary>How long a refused key is not used again, so one odd answer does not stop the plugin for good.</summary>
    internal static readonly TimeSpan RefusedKeyRest = TimeSpan.FromHours(1);

    private string? _refusedKey;

    private DateTimeOffset _refusedAt;

    private bool _warnedNoKey;

    /// <summary>
    /// Creates the service. Downloaded archives are kept in
    /// <paramref name="archives"/> for later episodes; without one, an
    /// archive is downloaded for each episode.
    /// </summary>
    public SubtitleService(IJimakuClient jimaku, IMappingSource mappings, SidecarRecords records, Func<JimakuConfiguration> config, TimeProvider time, ILogger logger, ArchiveCache? archives = null, EmbeddedTrackCheck? embedded = null)
    {
        _archives = archives;
        _embedded = embedded ?? new EmbeddedTrackCheck(logger);
        _jimaku = jimaku;
        _mappings = mappings;
        _records = records;
        _config = config;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Handles one video.
    /// </summary>
    /// <param name="job">The video.</param>
    /// <param name="ignoreRelocation">Write even when a file still sits in a drop source folder.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public async Task<ProcessResult> ProcessAsync(VideoJob job, bool ignoreRelocation, CancellationToken cancellationToken)
    {
        try
        {
            return await ProcessCore(job, ignoreRelocation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (JimakuException ex) when (ex.IsAuthFailure)
        {
            var key = _config().ApiKey?.Trim();
            _logger.LogWarning("{Message} Nothing more is asked of Jimaku for an hour, or until the key is changed.", ex.Message);
            _refusedKey = key;
            _refusedAt = _time.GetUtcNow();
            return new(Outcome.Failed, ex.Message, KeyRefused: true);
        }
        catch (Exception ex) when (ex is JimakuException or HttpRequestException or JsonException or IOException or InvalidDataException or UnauthorizedAccessException or TaskCanceledException)
        {
            _logger.LogWarning("Unable to fetch a subtitle for {Title} episode {Episode} (video {VideoID}): {Message}", job.Title, job.EpisodeNumber, job.VideoID, ex.Message);
            return new(Outcome.Failed, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while fetching a subtitle for {Title} episode {Episode} (video {VideoID}).", job.Title, job.EpisodeNumber, job.VideoID);
            return new(Outcome.Failed, ex.Message);
        }
    }

    private async Task<ProcessResult> ProcessCore(VideoJob job, bool ignoreRelocation, CancellationToken cancellationToken)
    {
        var config = _config();
        if (config.ExcludedSeries?.Contains(job.AnidbAnimeID) is true)
            return new(Outcome.Skipped, "the series is on the never-fetch list", Skip: SkipReason.Excluded);

        var key = config.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            if (!_warnedNoKey)
                _logger.LogInformation("No Jimaku API key is set; no subtitles are fetched. Set one in the plugin's settings.");
            _warnedNoKey = true;
            return new(Outcome.Skipped, "no API key", Skip: SkipReason.Other);
        }

        if (key == _refusedKey && _time.GetUtcNow() - _refusedAt < RefusedKeyRest)
            return new(Outcome.Skipped, "Jimaku refused this API key earlier", Skip: SkipReason.Other, KeyRefused: true);

        string? note = null;
        if (config.SkipIfEmbeddedJapanese && job.HasEmbeddedJapanese)
        {
            if (config.AlwaysFetchSeries?.Contains(job.AnidbAnimeID) is true)
                note = AlwaysFetchNote;
            else if (_embedded.Judge(job.EmbeddedJapanese ?? [], job.Locations.Select(l => l.Path), cancellationToken) is { Japanese: false } verdict)
                note = verdict.Note;
            else
                return new(Outcome.Skipped, "the file has an embedded Japanese track", Skip: SkipReason.Embedded);
            _logger.LogDebug("{Title} episode {Episode} (video {VideoID}): {Note}; looking on Jimaku anyway.", job.Title, job.EpisodeNumber, job.VideoID, note);
        }

        var result = await FetchAsync(job, config, ignoreRelocation, cancellationToken).ConfigureAwait(false);
        return note is null ? result : result with { Note = note };
    }

    /// <summary>The report's note for a video fetched for despite its embedded Japanese track.</summary>
    internal const string AlwaysFetchNote = "fetched anyway: the series ignores its embedded Japanese track";

    private async Task<ProcessResult> FetchAsync(VideoJob job, JimakuConfiguration config, bool ignoreRelocation, CancellationToken cancellationToken)
    {
        var needing = new List<VideoLocation>();
        var hasJapanese = false;
        foreach (var location in job.Locations)
        {
            if (Sidecars.FindJapaneseSidecar(location.Path) is { } existing)
            {
                _logger.LogDebug("{Video} already has the Japanese subtitle {Existing}.", location.Path, existing);
                hasJapanese = true;
                continue;
            }

            if (_records.ForVideo(location.Path).Any(r => !File.Exists(r.Path)))
            {
                _logger.LogDebug("The subtitle written earlier for {Video} was deleted; not fetching it again.", location.Path);
                continue;
            }

            needing.Add(location);
        }

        if (needing.Count is 0)
            return hasJapanese
                ? new(Outcome.Skipped, "every file already has a Japanese subtitle", Skip: SkipReason.HasJapanese)
                : new(Outcome.Skipped, "the subtitle written earlier was deleted, so it is not fetched again", Skip: SkipReason.Other);

        if (!ignoreRelocation && needing.Any(l => l.AwaitingRelocation))
            return new(Outcome.Retry, "the file is still in a drop source folder, waiting for Shoko to move it", Skip: SkipReason.Waiting);

        // The AniList entry and episode.
        var mapped = await _mappings.GetAsync(job.AnidbAnimeID, cancellationToken).ConfigureAwait(false);
        var targets = ResolveTargets(job.LinkedAnilistIDs, mapped, config.UseShokoLinks, job.EpisodeNumber);
        var target = targets.FirstOrDefault(t => t.Contains(job.EpisodeNumber));
        if (target is null)
            return new(Outcome.NotFound, $"no AniList entry is known for AniDB {job.AnidbAnimeID} episode {job.EpisodeNumber}");

        var anilistEpisode = job.EpisodeNumber - target.SourceStart + target.TargetStart;
        var entry = await _jimaku.FindByAnilistAsync(target.MediaID, cancellationToken).ConfigureAwait(false);
        if (entry is null)
            return new(Outcome.NotFound, $"Jimaku has no entry for AniList {target.MediaID}");

        var episodes = anilistEpisode == job.EpisodeNumber ? new[] { anilistEpisode } : [anilistEpisode, job.EpisodeNumber];
        var request = new PickRequest(episodes, config.Formats, job.ReleaseGroup, entry.Flags.Movie, config.UseArchives, Source: job.Source);
        var files = await _jimaku.GetFilesAsync(entry.ID, null, cancellationToken).ConfigureAwait(false);
        (JimakuFile File, bool IsArchive)? choice = null;
        IReadOnlyList<JimakuFile> filtered = [];
        if (SubtitlePicker.PickFiles(files, request) is [var direct, ..])
        {
            choice = (direct, false);
        }
        else
        {
            // Jimaku's own matching knows split seasons and odd names.
            if (!entry.Flags.Movie)
                filtered = await _jimaku.GetFilesAsync(entry.ID, anilistEpisode, cancellationToken).ConfigureAwait(false);
            if (SubtitlePicker.PickFiles(filtered, request with { AlreadyFiltered = true }) is [var matched, ..])
                choice = (matched, false);
            else if (SubtitlePicker.PickArchives(files, request) is [var archive, ..])
                choice = (archive, true);
            else if (SubtitlePicker.PickArchives(filtered, request with { AlreadyFiltered = true }) is [var matchedArchive, ..])
                choice = (matchedArchive, true);
        }

        if (choice is null)
            return new(Outcome.NotFound, $"Jimaku entry {entry.ID} ({entry.Name}) has no {string.Join('/', config.Formats)} file for episode {anilistEpisode}");

        var (file, isArchive) = choice.Value;
        var description = $"{job.Title} episode {job.EpisodeNumber} (AniList {target.MediaID} episode {anilistEpisode})";
        if (config.DryRun)
        {
            var cached = isArchive && _archives?.Contains(entry.ID, file) is true;
            foreach (var location in needing)
            {
                var targetPath = isArchive
                    ? Sidecars.TargetPath(location.Path, config.Tag, "<ext>")
                    : Sidecars.TargetPath(location.Path, config.Tag, SubtitlePicker.Extension(file.Name));
                _logger.LogInformation(
                    !isArchive
                        ? "Dry run: would download {File} from Jimaku entry {EntryID} ({Entry}) for {Description} and write {Target}."
                        : cached
                            ? "Dry run: would use the cached copy of the archive {File} from Jimaku entry {EntryID} ({Entry}), take {Description} out of it and write {Target}."
                            : "Dry run: would download the archive {File} from Jimaku entry {EntryID} ({Entry}), take {Description} out of it and write {Target}.",
                    file.Name, entry.ID, entry.Name, description, targetPath);
            }

            return new(Outcome.DryRun, $"would write {file.Name}", file.Name);
        }

        byte[] content;
        string extension;
        string? archiveEntry = null;
        if (isArchive)
        {
            var extracted = await ExtractFromArchiveAsync(entry.ID, file, request, cancellationToken).ConfigureAwait(false);
            if (extracted is null)
                return new(Outcome.NotFound, $"the archive {file.Name} holds no {string.Join('/', config.Formats)} file for episode {anilistEpisode}");
            (archiveEntry, content) = extracted.Value;
            extension = SubtitlePicker.Extension(archiveEntry);
        }
        else
        {
            content = await _jimaku.DownloadAsync(file, MaxSubtitleBytes, cancellationToken).ConfigureAwait(false);
            extension = SubtitlePicker.Extension(file.Name);
        }

        if (!LooksLikeSubtitle(content, extension))
            return new(Outcome.Failed, $"{archiveEntry ?? file.Name} does not look like a {extension} subtitle; not written");

        var hash = Sidecars.Hash(content);
        var written = 0;
        foreach (var location in needing)
        {
            var targetPath = Sidecars.TargetPath(location.Path, config.Tag, extension);
            if (!Sidecars.TryWriteNew(targetPath, content))
            {
                _logger.LogInformation("Not writing {Target}: a file is already there.", targetPath);
                continue;
            }

            _records.Add(new SidecarRecord
            {
                VideoID = job.VideoID,
                VideoPath = location.Path,
                Path = targetPath,
                Sha256 = hash,
                JimakuEntryID = entry.ID,
                JimakuFileName = file.Name,
                ArchiveEntry = archiveEntry,
                WrittenAt = _time.GetUtcNow(),
                AnidbAnimeID = job.AnidbAnimeID,
                SeriesTitle = job.Title,
                EpisodeNumber = job.EpisodeNumber,
                Ed2k = job.Ed2k,
                FileSize = job.FileSize,
            });
            written++;
            _logger.LogInformation("Wrote {Target} from Jimaku entry {EntryID} ({Entry}), file {File}{Inner}, for {Description}.",
                targetPath, entry.ID, entry.Name, file.Name, archiveEntry is null ? string.Empty : $" ({archiveEntry})", description);
        }

        var used = archiveEntry is null ? file.Name : $"{file.Name} › {archiveEntry}";
        return written > 0
            ? new(Outcome.Written, $"wrote {written} subtitle file(s)", used)
            : new(Outcome.Skipped, "a file was already at every target", Skip: SkipReason.HasJapanese);
    }

    /// <summary>
    /// The AniList targets for a series: Shoko's own AniList links first
    /// (refined by the mapping file's episode ranges when it has them), else
    /// the mapping file's targets. When the episode is given and none of the
    /// linked targets covers it (Shoko links only the first cour, say), the
    /// mapping file's targets that cover it are added. (Tracker Sync's rule.)
    /// </summary>
    public static IReadOnlyList<MappingTarget> ResolveTargets(IReadOnlyList<int> linkedMediaIDs, IReadOnlyList<MappingTarget> mapped, bool useShokoLinks, int? episodeNumber = null)
    {
        if (useShokoLinks && linkedMediaIDs.Count > 0)
        {
            var result = new List<MappingTarget>();
            foreach (var id in linkedMediaIDs.Distinct())
            {
                var ranges = mapped.Where(t => t.MediaID == id).ToList();
                if (ranges.Count > 0)
                    result.AddRange(ranges);
                else if (linkedMediaIDs.Distinct().Count() is 1)
                    result.Add(MappingTarget.Identity(id));
            }

            if (result.Count > 0)
            {
                if (episodeNumber is { } episode && !result.Any(t => t.Contains(episode)))
                    result.AddRange(mapped.Where(t => t.Contains(episode)));
                return result;
            }
        }

        return mapped;
    }

    // The episode's entry of the archive: from the cached copy when one is
    // kept, else downloaded (and kept for the next episodes).
    private async Task<(string Entry, byte[] Content)?> ExtractFromArchiveAsync(long entryID, JimakuFile file, PickRequest request, CancellationToken cancellationToken)
    {
        if (_archives is null)
        {
            var bytes = await _jimaku.DownloadAsync(file, MaxArchiveBytes, cancellationToken).ConfigureAwait(false);
            return ExtractFromZip(new MemoryStream(bytes, writable: false), request);
        }

        string path;
        await _archiveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_archives.TryGet(entryID, file) is { } cached)
            {
                _logger.LogDebug("Using the cached copy of the archive {File} from Jimaku entry {EntryID}.", file.Name, entryID);
                path = cached;
            }
            else
            {
                var bytes = await _jimaku.DownloadAsync(file, MaxArchiveBytes, cancellationToken).ConfigureAwait(false);
                try
                {
                    path = _archives.Store(entryID, file, bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Unable to keep the archive {File} in the cache, so later episodes download it again: {Message}", file.Name, ex.Message);
                    return ExtractFromZip(new MemoryStream(bytes, writable: false), request);
                }
            }
        }
        finally
        {
            _archiveLock.Release();
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ExtractFromZip(stream, request);
    }

    /// <summary>
    /// The best entry of a ZIP archive for the episode, and its content; or
    /// <c>null</c> when it holds none. Entries larger than a subtitle may be
    /// are passed over.
    /// </summary>
    internal static (string Entry, byte[] Content)? ExtractFromZip(Stream archive, PickRequest request)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        // A ZIP may hold the same name twice; the first entry of a name is used.
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var e in zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name) && e.Length > 0 && e.Length <= MaxSubtitleBytes))
            entries.TryAdd(e.FullName, e);
        var picks = SubtitlePicker.PickArchiveEntries([.. entries.Keys], request);
        if (picks is not [var best, ..])
            return null;

        using var stream = entries[best].Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxSubtitleBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return (best, buffer.ToArray());
    }

    /// <summary>
    /// A light check that the bytes are a text subtitle of that format, so an
    /// error page or a binary file is never written as one.
    /// </summary>
    internal static bool LooksLikeSubtitle(byte[] content, string extension)
    {
        if (content.Length is 0 || content.Length > MaxSubtitleBytes)
            return false;

        string text;
        if (content.Length >= 2 && (content[0] == 0xFF && content[1] == 0xFE || content[0] == 0xFE && content[1] == 0xFF))
        {
            text = (content[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(content, 2, Math.Min(content.Length - 2, 1 << 20));
        }
        else
        {
            var head = content.AsSpan(0, Math.Min(content.Length, 8192));
            if (head.Contains((byte)0))
                return false;
            // Shift-JIS and UTF-8 keep ASCII as it is, which is all the check reads.
            text = Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 1 << 20));
        }

        return extension switch
        {
            "ass" or "ssa" => text.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) || text.Contains("Dialogue:", StringComparison.Ordinal),
            "srt" => text.Contains("-->", StringComparison.Ordinal),
            _ => false,
        };
    }
}
