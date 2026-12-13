// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// How a video ended up, as the report shows it.
/// </summary>
public static class ReportStatus
{
    /// <summary>A subtitle was written.</summary>
    public const string Written = "written";

    /// <summary>Dry run: a subtitle would have been written.</summary>
    public const string WouldWrite = "would-write";

    /// <summary>The video already had a Japanese subtitle.</summary>
    public const string HasJapanese = "has-japanese";

    /// <summary>Jimaku has nothing for it.</summary>
    public const string NotFound = "not-found";

    /// <summary>Skipped, for the reason in <see cref="ReportItem.Skip"/>.</summary>
    public const string Skipped = "skipped";

    /// <summary>Something failed.</summary>
    public const string Failed = "failed";
}

/// <summary>
/// One video in the report.
/// </summary>
public sealed class ReportItem
{
    /// <summary>Shoko's video ID.</summary>
    public int VideoID { get; set; }

    /// <summary>The AniDB anime; 0 when the video has no series.</summary>
    public int AnidbAnimeID { get; set; }

    /// <summary>The series title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>The episode ("3", "S1", "1-2"), or empty.</summary>
    public string Episode { get; set; } = string.Empty;

    /// <summary>A <see cref="ReportStatus"/> value.</summary>
    public string Status { get; set; } = ReportStatus.Skipped;

    /// <summary>A <see cref="SkipReason"/> value when skipped.</summary>
    public string? Skip { get; set; }

    /// <summary>What happened, in words.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The Jimaku file used, or that would be used.</summary>
    public string? File { get; set; }

    /// <summary>A note beside the result: why an embedded Japanese track did not count.</summary>
    public string? Note { get; set; }

    /// <summary>When it was handled.</summary>
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// The last library scan, kept on disk so the page shows it after a restart.
/// Re-checking one series replaces that series' items.
/// </summary>
public sealed class ScanRecord
{
    /// <summary>When the scan started; null when there was none (only re-checks).</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When it ended; null while it runs, or when Shoko stopped during it.</summary>
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Whether it only listed what would be written.</summary>
    public bool DryRun { get; set; }

    /// <summary>Whether Stop ended it.</summary>
    public bool Stopped { get; set; }

    /// <summary>How many videos it queued.</summary>
    public int Total { get; set; }

    /// <summary>Every handled video, one item each.</summary>
    public List<ReportItem> Items { get; set; } = [];
}

/// <summary>
/// Keeps the last scan as <c>last-scan.json</c> in the plugin's data folder,
/// written through a temporary file. While a scan runs it is saved at most
/// every <see cref="SaveEvery"/>, and when it ends.
/// </summary>
public sealed class ReportStore
{
    internal static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string? _file;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    private readonly object _lock = new();

    private ScanRecord? _record;

    private bool _loaded;

    private bool _dirty;

    private DateTimeOffset _savedAt;

    /// <summary>Creates the store; without a file it only keeps the scan in memory.</summary>
    public ReportStore(string? file, TimeProvider time, ILogger logger)
    {
        _file = file;
        _time = time;
        _logger = logger;
    }

    /// <summary>A copy of the last scan, or null when there is none.</summary>
    public ScanRecord? Snapshot()
    {
        lock (_lock)
        {
            var r = Load();
            return r is null ? null : new ScanRecord
            {
                StartedAt = r.StartedAt,
                FinishedAt = r.FinishedAt,
                DryRun = r.DryRun,
                Stopped = r.Stopped,
                Total = r.Total,
                Items = [.. r.Items],
            };
        }
    }

    /// <summary>Starts a new scan, replacing the last one.</summary>
    public void Start(int total, bool dryRun)
    {
        lock (_lock)
        {
            _loaded = true;
            _record = new ScanRecord { StartedAt = _time.GetUtcNow(), DryRun = dryRun, Total = total };
            Save();
        }
    }

    /// <summary>Ends the running scan.</summary>
    public void Finish(bool stopped)
    {
        lock (_lock)
        {
            if (Load() is not { } r || r.StartedAt is null || r.FinishedAt is not null)
                return;
            r.FinishedAt = _time.GetUtcNow();
            r.Stopped = stopped;
            Save();
        }
    }

    /// <summary>Adds or replaces a video's item.</summary>
    public void Record(ReportItem item)
    {
        lock (_lock)
        {
            var r = Load() ?? (_record = new ScanRecord());
            var at = r.Items.FindIndex(i => i.VideoID == item.VideoID);
            if (at >= 0)
                r.Items[at] = item;
            else
                r.Items.Add(item);
            _dirty = true;
            if (_time.GetUtcNow() - _savedAt >= SaveEvery)
                Save();
        }
    }

    /// <summary>Forgets a series' items (before it is re-checked).</summary>
    public void ForgetSeries(int anidbAnimeID)
    {
        lock (_lock)
        {
            if (Load() is { } r && r.Items.RemoveAll(i => i.AnidbAnimeID == anidbAnimeID) > 0)
                Save();
        }
    }

    /// <summary>
    /// Marks the written items chosen by <paramref name="which"/> as removed
    /// by Undo, so the report does not show files that are gone.
    /// </summary>
    public void MarkUndone(Func<ReportItem, bool> which)
    {
        lock (_lock)
        {
            if (Load() is not { } r)
                return;
            var changed = false;
            foreach (var item in r.Items.Where(i => i.Status == ReportStatus.Written && which(i)))
            {
                item.Status = ReportStatus.Skipped;
                item.Skip = SkipReason.Other;
                item.Reason = "the subtitle was removed by Undo";
                changed = true;
            }

            if (changed)
                Save();
        }
    }

    /// <summary>Saves what changed since the last save.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_dirty)
                Save();
        }
    }

    private ScanRecord? Load()
    {
        if (_loaded)
            return _record;
        _loaded = true;
        if (_file is null || !File.Exists(_file))
            return null;
        try
        {
            _record = JsonSerializer.Deserialize<ScanRecord>(File.ReadAllBytes(_file), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning("Unable to read the last scan's report at {File}; it starts empty: {Message}", _file, ex.Message);
        }

        return _record;
    }

    private void Save()
    {
        _dirty = false;
        _savedAt = _time.GetUtcNow();
        if (_file is null || _record is null)
            return;
        var temp = _file + ".saving";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_record, Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Unable to save the last scan's report at {File}.", _file);
        }
    }
}

/// <summary>
/// The series and episode of a video.
/// </summary>
/// <param name="AnidbAnimeID">The AniDB anime.</param>
/// <param name="Title">The series title.</param>
/// <param name="Episode">The episode as the report shows it.</param>
/// <param name="Video">The video, to check it is the one a subtitle was written for; when null, its ID is trusted.</param>
public sealed record VideoSeries(int AnidbAnimeID, string Title, string Episode, FoundVideo? Video = null)
{
    /// <summary>Whether it is the series of the video a subtitle was written for, not of another that has its ID now.</summary>
    public bool IsFor(SidecarRecord record) => Video is null || record.IsFor(Video);
}

/// <summary>
/// What the report and the per-series buttons need from Shoko's library.
/// </summary>
public interface ILibraryLookup
{
    /// <summary>The series and episode of a video, or null when Shoko no longer has it or it has no series.</summary>
    VideoSeries? SeriesOfVideo(int videoID);

    /// <summary>A series' title, or null when Shoko has no such series.</summary>
    string? SeriesTitle(int anidbAnimeID);

    /// <summary>The recognised, not ignored videos of a series.</summary>
    IReadOnlyList<int> SeriesVideoIDs(int anidbAnimeID);
}

/// <summary>One episode (video) row in the per-series report.</summary>
public sealed class EpisodeRow
{
    /// <summary>Shoko's video ID.</summary>
    public int VideoID { get; set; }

    /// <summary>The episode ("3", "S1"), or empty.</summary>
    public string Episode { get; set; } = string.Empty;

    /// <summary>A <see cref="ReportStatus"/> value.</summary>
    public string Status { get; set; } = ReportStatus.Skipped;

    /// <summary>A <see cref="SkipReason"/> value when skipped.</summary>
    public string? Skip { get; set; }

    /// <summary>What happened, in words.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The Jimaku file used, or that would be used.</summary>
    public string? File { get; set; }

    /// <summary>A note beside the result: why an embedded Japanese track did not count.</summary>
    public string? Note { get; set; }

    /// <summary>When it was handled or written.</summary>
    public DateTimeOffset? At { get; set; }

    /// <summary>Written before the last scan (from the list of written subtitles).</summary>
    public bool Earlier { get; set; }
}

/// <summary>One series in the per-series report.</summary>
public sealed class SeriesRow
{
    /// <summary>The AniDB anime; 0 for videos with no series.</summary>
    public int AnidbAnimeID { get; set; }

    /// <summary>The title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Whether it is on the never-fetch list.</summary>
    public bool Excluded { get; set; }

    /// <summary>Whether it is fetched for even with an embedded Japanese track.</summary>
    public bool AlwaysFetch { get; set; }

    /// <summary>Subtitle files the plugin wrote for it that still exist.</summary>
    public int PluginFiles { get; set; }

    /// <summary>Its episodes, by episode.</summary>
    public List<EpisodeRow> Episodes { get; set; } = [];
}

/// <summary>
/// Builds the per-series report from the last scan and the list of written
/// subtitles, so what was written earlier shows too.
/// </summary>
public static class SeriesReport
{
    /// <summary>The title of the row for videos with no series.</summary>
    public const string NoSeriesTitle = "Videos with no series";

    /// <summary>
    /// The rows: each series of the scan, of the written subtitles and of
    /// the never-fetch and always-fetch lists, in no particular order (the
    /// page sorts).
    /// </summary>
    public static List<SeriesRow> Build(ScanRecord? scan, IReadOnlyList<SidecarRecord> records, IReadOnlyCollection<int> excluded, ILibraryLookup? lookup, IReadOnlyCollection<int>? alwaysFetch = null)
    {
        alwaysFetch ??= [];
        var rows = new Dictionary<int, SeriesRow>();
        SeriesRow Row(int anidb, string? title)
        {
            if (!rows.TryGetValue(anidb, out var row))
            {
                row = new SeriesRow
                {
                    AnidbAnimeID = anidb,
                    Title = anidb is 0 ? NoSeriesTitle : string.IsNullOrWhiteSpace(title) ? $"AniDB {anidb}" : title,
                    Excluded = anidb > 0 && excluded.Contains(anidb),
                    AlwaysFetch = anidb > 0 && alwaysFetch.Contains(anidb),
                };
                rows[anidb] = row;
            }
            else if (anidb > 0 && row.Title.StartsWith("AniDB ", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(title))
            {
                row.Title = title;
            }

            return row;
        }

        // The written subtitles, by video.
        var written = records
            .GroupBy(r => r.VideoID)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.WrittenAt).ToList());

        var seen = new HashSet<int>();
        foreach (var item in scan?.Items ?? [])
        {
            seen.Add(item.VideoID);
            var row = Row(item.AnidbAnimeID, item.Title);
            var episode = new EpisodeRow
            {
                VideoID = item.VideoID,
                Episode = item.Episode,
                Status = item.Status,
                Skip = item.Skip,
                Reason = item.Reason,
                File = item.File,
                Note = item.Note,
                At = item.At,
            };

            // The scan found a Japanese subtitle that the plugin wrote earlier: show it as written.
            if (item.Status is ReportStatus.HasJapanese && written.TryGetValue(item.VideoID, out var own) && own.FirstOrDefault(r => System.IO.File.Exists(r.Path)) is { } kept)
                episode = Earlier(item.VideoID, item.Episode, kept);
            row.Episodes.Add(episode);
        }

        foreach (var (videoID, own) in written)
        {
            var any = own[0];
            var (anidb, title, label) = any.AnidbAnimeID > 0
                ? (any.AnidbAnimeID, any.SeriesTitle, any.EpisodeNumber > 0 ? any.EpisodeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty)
                : lookup?.SeriesOfVideo(videoID) is { } found && found.IsFor(any) ? (found.AnidbAnimeID, found.Title, found.Episode) : (0, null, string.Empty);
            var row = Row(anidb, title ?? lookup?.SeriesTitle(anidb));
            row.PluginFiles += own.Count(r => System.IO.File.Exists(r.Path));
            if (seen.Contains(videoID))
                continue;
            var kept = own.FirstOrDefault(r => System.IO.File.Exists(r.Path));
            row.Episodes.Add(kept is not null
                ? Earlier(videoID, label, kept)
                : new EpisodeRow
                {
                    VideoID = videoID,
                    Episode = label,
                    Status = ReportStatus.Skipped,
                    Skip = SkipReason.Other,
                    Reason = "written earlier, deleted since, so it is not fetched again",
                    File = any.JimakuFileName,
                    At = any.WrittenAt,
                });
        }

        foreach (var anidb in excluded.Concat(alwaysFetch).Where(id => id > 0 && !rows.ContainsKey(id)))
            Row(anidb, lookup?.SeriesTitle(anidb));

        foreach (var row in rows.Values)
            row.Episodes.Sort(CompareEpisodes);
        return [.. rows.Values];
    }

    private static EpisodeRow Earlier(int videoID, string episode, SidecarRecord record) => new()
    {
        VideoID = videoID,
        Episode = episode,
        Status = ReportStatus.Written,
        Reason = "written " + record.WrittenAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        File = record.ArchiveEntry is null ? record.JimakuFileName : $"{record.JimakuFileName} › {record.ArchiveEntry}",
        At = record.WrittenAt,
        Earlier = true,
    };

    // Regular episodes by number, then specials and the rest by letter and number.
    private static int CompareEpisodes(EpisodeRow a, EpisodeRow b)
    {
        static (int Kind, int Number, string Text) Key(string e)
        {
            if (string.IsNullOrEmpty(e))
                return (9, 0, string.Empty);
            var digits = e.TakeWhile(char.IsAsciiDigit).Count();
            if (digits > 0)
                return (0, int.TryParse(e[..digits], out var n) ? n : 0, e);
            var rest = new string(e.Skip(1).TakeWhile(char.IsAsciiDigit).ToArray());
            return (1 + "SCTPO".IndexOf(e[0]) + 1, int.TryParse(rest, out var m) ? m : 0, e);
        }

        var (ka, na, ta) = Key(a.Episode);
        var (kb, nb, tb) = Key(b.Episode);
        return ka != kb ? ka.CompareTo(kb) : na != nb ? na.CompareTo(nb) : string.CompareOrdinal(ta, tb) is var c && c != 0 ? c : a.VideoID.CompareTo(b.VideoID);
    }
}
