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
