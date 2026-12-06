// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// One subtitle file the plugin wrote.
/// </summary>
public sealed class SidecarRecord
{
    /// <summary>Shoko's ID of the video.</summary>
    public int VideoID { get; set; }

    /// <summary>The video file the subtitle belongs to, where it is now.</summary>
    public string VideoPath { get; set; } = string.Empty;

    /// <summary>The subtitle file, where it is now.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The SHA-256 of what was written, to tell it from a file changed since.</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>The Jimaku entry it came from.</summary>
    public long JimakuEntryID { get; set; }

    /// <summary>The Jimaku file it came from.</summary>
    public string JimakuFileName { get; set; } = string.Empty;

    /// <summary>The file inside the archive, when it came from one.</summary>
    public string? ArchiveEntry { get; set; }

    /// <summary>When it was written.</summary>
    public DateTimeOffset WrittenAt { get; set; }

    /// <summary>The AniDB anime of the video; 0 in records written before 0.2.0.</summary>
    public int AnidbAnimeID { get; set; }

    /// <summary>The series title, for the report; null in records written before 0.2.0.</summary>
    public string? SeriesTitle { get; set; }

    /// <summary>The AniDB episode number; 0 in records written before 0.2.0.</summary>
    public int EpisodeNumber { get; set; }

    /// <summary>The video's ED2K hash, to find it again if Shoko gives it a new ID; null in records written before 0.4.1 until a repair fills it in.</summary>
    public string? Ed2k { get; set; }

    /// <summary>The video's size in bytes, with <see cref="Ed2k"/>; 0 when not known.</summary>
    public long FileSize { get; set; }
}

/// <summary>
/// What undoing did.
/// </summary>
/// <param name="Deleted">Files deleted.</param>
/// <param name="Changed">Files kept because they were changed since they were written.</param>
/// <param name="Missing">Files that were already gone.</param>
public sealed record UndoResult(int Deleted, int Changed, int Missing);

/// <summary>
/// The list of subtitle files the plugin wrote, kept as a JSON file in the
/// plugin's database folder. It lets the plugin follow its files when Shoko
/// moves a video, leave alone a video whose subtitle the user deleted, and
/// undo everything it wrote.
/// </summary>
public sealed class SidecarRecords
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _file;

    private readonly ILogger _logger;

    private readonly object _lock = new();

    private List<SidecarRecord>? _records;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="file">The JSON file.</param>
    /// <param name="logger">The logger.</param>
    public SidecarRecords(string file, ILogger logger)
    {
        _file = file;
        _logger = logger;
    }

    /// <summary>A copy of every record.</summary>
    public IReadOnlyList<SidecarRecord> All
    {
        get
        {
            lock (_lock)
                return [.. Load()];
        }
    }

    /// <summary>Adds a record and saves.</summary>
    public void Add(SidecarRecord record)
    {
        lock (_lock)
        {
            Load().Add(record);
            Save();
        }
    }

    /// <summary>
    /// The records for a video file at that path.
    /// </summary>
    public IReadOnlyList<SidecarRecord> ForVideo(string videoPath)
    {
        lock (_lock)
            return [.. Load().Where(r => string.Equals(r.VideoPath, videoPath, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Follows a video that Shoko moved or renamed. Shoko moves subtitle
    /// files named after the video along with it; when it has, the record is
    /// updated. When it has not, the plugin moves its own file, unless
    /// something is already at the new name. Answers how many records moved.
    /// </summary>
    public int FollowMove(string previousVideoPath, string videoPath)
    {
        if (string.Equals(previousVideoPath, videoPath, StringComparison.Ordinal))
            return 0;

        lock (_lock)
        {
            var records = Load().Where(r => string.Equals(r.VideoPath, previousVideoPath, StringComparison.Ordinal)).ToList();
            if (records.Count is 0)
                return 0;

            var oldName = System.IO.Path.GetFileNameWithoutExtension(previousVideoPath);
            var newName = System.IO.Path.GetFileNameWithoutExtension(videoPath);
            var newDirectory = System.IO.Path.GetDirectoryName(videoPath) ?? string.Empty;
            var moved = 0;
            foreach (var record in records)
            {
                record.VideoPath = videoPath;
                var fileName = System.IO.Path.GetFileName(record.Path);
                var suffix = fileName.StartsWith(oldName, StringComparison.Ordinal) ? fileName[oldName.Length..] : fileName;
                var expected = System.IO.Path.Combine(newDirectory, newName + suffix);
                if (string.Equals(expected, record.Path, StringComparison.Ordinal))
                    continue;

                if (File.Exists(expected) && Sidecars.HashFile(expected) == record.Sha256)
                {
                    // Shoko moved it.
                    record.Path = expected;
                    moved++;
                    continue;
                }

                if (!File.Exists(record.Path))
                {
                    _logger.LogInformation("The subtitle {Path} written for {Video} is gone; nothing to move.", record.Path, videoPath);
                    continue;
                }

                if (File.Exists(expected))
                {
                    _logger.LogWarning("Not moving the subtitle {Path} to {Target}: a different file is already there.", record.Path, expected);
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(newDirectory);
                    File.Move(record.Path, expected, overwrite: false);
                    _logger.LogInformation("Moved the subtitle {Path} to {Target} after its video moved.", record.Path, expected);
                    record.Path = expected;
                    moved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Unable to move the subtitle {Path} to {Target}.", record.Path, expected);
                }
            }

            Save();
            return moved;
        }
    }

    /// <summary>
    /// Repairs the written subtitles chosen by <paramref name="which"/>: a
    /// subtitle whose video is no longer at the recorded path (renamed or
    /// moved outside Shoko) is renamed to the video's current name, keeping
    /// what follows the old name (<c>.ja.ass</c>). A video Shoko lost and
    /// imported again under a new ID is found by its ED2K hash and size, or
    /// as the known video beside the subtitle, and the record is re-linked;
    /// a subtitle that was renamed by hand is found by its SHA-256 in the
    /// folders it is likely in. Never deletes, never overwrites, and only
    /// touches files in this list. With <paramref name="dryRun"/>, renames
    /// and re-links nothing; only a missing hash and size of a video that
    /// still has its ID are filled in.
    /// </summary>
    /// <param name="finder">Shoko's videos.</param>
    /// <param name="dryRun">Only list what would be done.</param>
    /// <param name="which">The records to look at.</param>
    /// <param name="logger">Where renames and problems are logged.</param>
    public IReadOnlyList<RepairItem> Repair(IVideoFinder finder, bool dryRun, Func<SidecarRecord, bool> which, ILogger logger)
    {
        lock (_lock)
        {
            var items = new List<RepairItem>();
            var changed = false;
            var all = Load();
            foreach (var record in all.Where(which).ToList())
            {
                var notes = new List<string>();
                RepairItem Item(string status, string reason, string? target = null)
                    => new(status, record.VideoID, record.SeriesTitle, record.EpisodeNumber, record.Path, target, notes.Count > 0 ? string.Join("; ", notes) + "; " + reason : reason);

                // The video: by its ID, else by its hash and size.
                var video = finder.ByID(record.VideoID);
                if (video is null && !string.IsNullOrEmpty(record.Ed2k) && record.FileSize > 0 && finder.ByHash(record.Ed2k, record.FileSize) is { } byHash)
                {
                    video = byHash;
                    notes.Add($"Shoko knows the video as video {byHash.VideoID} now (found by its ED2K hash)");
                }

                // The subtitle: where the list says, else a file with its content nearby.
                var subtitle = record.Path;
                if (!File.Exists(subtitle) && FindMovedSubtitle(record, all, video) is { } found)
                {
                    subtitle = found;
                    notes.Add($"the subtitle was found at {found}");
                }

                string? videoPath = null;
                if (video is null && File.Exists(subtitle) && VideoBeside(record, subtitle, finder) is { } beside)
                {
                    (video, videoPath) = beside;
                    notes.Add($"Shoko knows the video beside it as video {beside.Video.VideoID}");
                }

                if (video is null)
                {
                    items.Add(Item(RepairStatus.Orphaned, "Shoko no longer has this video; the subtitle is left where it is"));
                    continue;
                }

                var sameVideo = video.VideoID == record.VideoID;
                if (sameVideo && string.IsNullOrEmpty(record.Ed2k) && !string.IsNullOrEmpty(video.Ed2k))
                {
                    // Filled in even in a dry run: it renames nothing, and lets a later repair find the video if Shoko loses its ID.
                    record.Ed2k = video.Ed2k;
                    record.FileSize = video.Size;
                    changed = true;
                }

                if (videoPath is null)
                {
                    if (video.Paths.Contains(record.VideoPath, StringComparer.Ordinal))
                    {
                        videoPath = record.VideoPath;
                    }
                    else if (video.Paths.Count is 0)
                    {
                        items.Add(Item(RepairStatus.Orphaned, "Shoko has no file of this video that can be reached; the subtitle is left where it is"));
                        continue;
                    }
                    else
                    {
                        // The video's file this subtitle follows: one no other record of the video is at.
                        var claimed = all.Where(r => r != record && r.VideoID == video.VideoID).Select(r => r.VideoPath).ToHashSet(StringComparer.Ordinal);
                        var candidates = video.Paths.Where(p => !claimed.Contains(p)).ToList();
                        if (candidates.Count > 1)
                        {
                            var oldDirectory = System.IO.Path.GetDirectoryName(record.VideoPath);
                            var near = candidates.Where(p => string.Equals(System.IO.Path.GetDirectoryName(p), oldDirectory, StringComparison.Ordinal)).ToList();
                            candidates = near.Count is 1 ? near : candidates;
                        }

                        if (candidates.Count is not 1)
                        {
                            items.Add(Item(RepairStatus.Orphaned, candidates.Count is 0
                                ? "the video's files all have their own subtitles; the subtitle is left where it is"
                                : "the video has several files and it is not clear which one this subtitle belongs to; it is left where it is"));
                            continue;
                        }

                        videoPath = candidates[0];
                    }
                }

                var target = SidecarPathFor(record, videoPath);
                void Commit(string path)
                {
                    if (dryRun)
                        return;
                    record.VideoID = video.VideoID;
                    record.VideoPath = videoPath;
                    record.Path = path;
                    if (!string.IsNullOrEmpty(video.Ed2k))
                    {
                        record.Ed2k = video.Ed2k;
                        record.FileSize = video.Size;
                    }

                    changed = true;
                }

                var update = dryRun ? "the list would be updated" : "the list is updated";
                if (!File.Exists(subtitle))
                {
                    if (File.Exists(target) && Sidecars.HashFile(target) == record.Sha256)
                    {
                        // Renamed along with the video by the other tool: only the list is behind.
                        items.Add(Item(RepairStatus.Repaired, $"already renamed along with the video; {update}", target));
                        Commit(target);
                    }
                    else
                    {
                        items.Add(Item(RepairStatus.Missing, "the subtitle is gone; nothing to rename", target));
                    }

                    continue;
                }

                if (string.Equals(target, subtitle, StringComparison.Ordinal))
                {
                    if (sameVideo && string.Equals(videoPath, record.VideoPath, StringComparison.Ordinal) && string.Equals(subtitle, record.Path, StringComparison.Ordinal))
                    {
                        items.Add(Item(RepairStatus.Fine, "the video and its subtitle are where they were"));
                    }
                    else
                    {
                        items.Add(Item(RepairStatus.Repaired, $"already named for the video; {update}", target));
                        Commit(target);
                    }

                    continue;
                }

                if (File.Exists(target) || Directory.Exists(target))
                {
                    items.Add(Item(RepairStatus.Conflict, "another file is already at the new name; nothing was overwritten", target));
                    continue;
                }

                if (dryRun)
                {
                    items.Add(Item(RepairStatus.Repaired, "would be renamed to match the video", target));
                    continue;
                }

                try
                {
                    File.Move(subtitle, target, overwrite: false);
                    logger.LogInformation("Renamed the subtitle {Path} to {Target} to match its video, renamed outside Shoko.", subtitle, target);
                    items.Add(Item(RepairStatus.Repaired, "renamed to match the video", target));
                    Commit(target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Unable to rename the subtitle {Path} to {Target}: {Message}", subtitle, target, ex.Message);
                    items.Add(Item(File.Exists(target) ? RepairStatus.Conflict : RepairStatus.Orphaned, $"unable to rename it: {ex.Message}", target));
                }
            }

            if (changed)
                Save();
            return items;
        }
    }

    /// <summary>
    /// The records whose video or subtitle is not where the list says: the
    /// only ones a timed repair looks at, found by checking that the files
    /// exist, without asking Shoko.
    /// </summary>
    public IReadOnlyList<SidecarRecord> Stale()
    {
        lock (_lock)
            return [.. Load().Where(r => !File.Exists(r.VideoPath) || !File.Exists(r.Path))];
    }

    // A file with the subtitle's content, in the folder it was in, its
    // video's old folder or the video's folders now, that no other record
    // is at. Only subtitle files are read.
    private static string? FindMovedSubtitle(SidecarRecord record, List<SidecarRecord> all, FoundVideo? video)
    {
        if (string.IsNullOrEmpty(record.Sha256))
            return null;
        var others = all.Where(r => r != record).Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
        var folders = new[] { record.Path, record.VideoPath }.Concat(video?.Paths ?? [])
            .Select(System.IO.Path.GetDirectoryName)
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder))
                continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder!).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (others.Contains(file) || !Sidecars.SubtitleExtensions.Contains(System.IO.Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                if (Sidecars.HashFile(file) == record.Sha256)
                    return file;
            }
        }

        return null;
    }

    // The video Shoko knows whose name is the subtitle's name without its
    // ending (.ja.ass), in the subtitle's folder.
    private static (FoundVideo Video, string Path)? VideoBeside(SidecarRecord record, string subtitle, IVideoFinder finder)
    {
        var suffix = SuffixOf(record);
        var fileName = System.IO.Path.GetFileName(subtitle);
        var folder = System.IO.Path.GetDirectoryName(subtitle);
        if (fileName.Length <= suffix.Length || !fileName.EndsWith(suffix, StringComparison.Ordinal) || string.IsNullOrEmpty(folder))
            return null;
        var stem = fileName[..^suffix.Length];
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (!string.Equals(System.IO.Path.GetFileNameWithoutExtension(file), stem, StringComparison.Ordinal)
                    || Sidecars.SubtitleExtensions.Contains(System.IO.Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                if (finder.ByPath(file) is { } video)
                    return (video, file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>
    /// Where a written subtitle goes for a video at <paramref name="videoPath"/>:
    /// the video's name, then what followed the old video's name in the
    /// subtitle's name (<c>.ja.ass</c>), or else its last two parts.
    /// </summary>
    internal static string SidecarPathFor(SidecarRecord record, string videoPath)
        => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(videoPath) ?? string.Empty, System.IO.Path.GetFileNameWithoutExtension(videoPath) + SuffixOf(record));

    /// <summary>What follows the video's name in the subtitle's name (<c>.ja.ass</c>), or else its last two parts.</summary>
    internal static string SuffixOf(SidecarRecord record)
    {
        var oldName = System.IO.Path.GetFileNameWithoutExtension(record.VideoPath);
        var fileName = System.IO.Path.GetFileName(record.Path);
        if (oldName.Length > 0 && fileName.Length > oldName.Length && fileName.StartsWith(oldName, StringComparison.Ordinal))
            return fileName[oldName.Length..];
        var parts = fileName.Split('.');
        return parts.Length >= 3 ? "." + string.Join('.', parts[^2..]) : System.IO.Path.GetExtension(fileName);
    }

    /// <summary>
    /// Deletes every written file that is still exactly as written, and
    /// forgets every record. A file changed since is kept and logged.
    /// </summary>
    /// <param name="removedVideoIDs">When given, gets the videos whose files were deleted or already gone.</param>
    public UndoResult UndoAll(ICollection<int>? removedVideoIDs = null) => UndoWhere(_ => true, removedVideoIDs);

    /// <summary>
    /// Deletes the written files the records chosen by
    /// <paramref name="which"/> point to, when still exactly as written, and
    /// forgets those records. A file changed since is kept and logged (its
    /// record is forgotten, as with <see cref="UndoAll"/>); other records are
    /// left alone.
    /// </summary>
    /// <param name="which">The records to undo.</param>
    /// <param name="removedVideoIDs">When given, gets the videos whose files were deleted or already gone.</param>
    public UndoResult UndoWhere(Func<SidecarRecord, bool> which, ICollection<int>? removedVideoIDs = null)
    {
        lock (_lock)
        {
            int deleted = 0, changed = 0, missing = 0;
            var kept = new List<SidecarRecord>();
            foreach (var record in Load())
            {
                if (!which(record))
                {
                    kept.Add(record);
                    continue;
                }

                if (!File.Exists(record.Path))
                {
                    missing++;
                    removedVideoIDs?.Add(record.VideoID);
                    continue;
                }

                if (Sidecars.HashFile(record.Path) != record.Sha256)
                {
                    changed++;
                    _logger.LogWarning("Undo: kept {Path}; it was changed after the plugin wrote it.", record.Path);
                    continue;
                }

                try
                {
                    File.Delete(record.Path);
                    deleted++;
                    removedVideoIDs?.Add(record.VideoID);
                    _logger.LogInformation("Undo: deleted {Path}.", record.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Undo: unable to delete {Path}; it stays in the list.", record.Path);
                    kept.Add(record);
                }
            }

            _records = kept;
            Save();
            return new(deleted, changed, missing);
        }
    }

    private List<SidecarRecord> Load()
    {
        if (_records is not null)
            return _records;

        try
        {
            if (File.Exists(_file))
            {
                using var stream = File.OpenRead(_file);
                _records = JsonSerializer.Deserialize<List<SidecarRecord>>(stream, Json) ?? [];
                return _records;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Unable to read the list of written subtitles at {File}; starting a new one beside it.", _file);
            try
            {
                File.Copy(_file, _file + ".broken-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: false);
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
            }
        }

        _records = [];
        return _records;
    }

    private void Save()
    {
        var temp = _file + ".saving";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_file)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_records ?? [], Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Unable to save the list of written subtitles at {File}.", _file);
        }
    }
}
