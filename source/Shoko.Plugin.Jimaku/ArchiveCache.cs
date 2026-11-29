// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// Downloaded Jimaku archives kept on disk, so a ZIP that holds a whole
/// series is downloaded once and read again for each of its episodes.
/// A copy is known by the entry, the file name, its size and when it was
/// last changed on Jimaku, so a re-uploaded archive is downloaded anew.
/// Copies expire after <see cref="MaxAge"/>; past <see cref="MaxBytes"/> in
/// all, the least recently used are deleted.
/// </summary>
/// <remarks>
/// Each copy's last-write time is when it was downloaded, and its
/// last-access time when it was last used; both are set by the cache itself,
/// so a file system that does not track access times does not matter.
/// </remarks>
public sealed class ArchiveCache
{
    /// <summary>The default cap on all copies together: 1 GiB.</summary>
    public const long DefaultMaxBytes = 1L << 30;

    /// <summary>The default lifetime of a copy: 7 days.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);

    private const string Extension = ".zip";

    private readonly string _directory;

    private readonly TimeProvider _time;

    private readonly object _lock = new();

    /// <summary>
    /// Creates the cache in a folder of its own (created when needed).
    /// </summary>
    public ArchiveCache(string directory, TimeProvider time, long maxBytes = DefaultMaxBytes, TimeSpan? maxAge = null)
    {
        _directory = directory;
        _time = time;
        MaxBytes = maxBytes;
        MaxAge = maxAge ?? DefaultMaxAge;
    }

    /// <summary>The cap on all copies together, in bytes.</summary>
    public long MaxBytes { get; }

    /// <summary>How long a copy is used after it was downloaded.</summary>
    public TimeSpan MaxAge { get; }

    /// <summary>
    /// Whether a valid copy of the file is kept. Does not count as a use.
    /// </summary>
    public bool Contains(long entryID, JimakuFile file)
    {
        lock (_lock)
            return IsValid(PathOf(entryID, file), file);
    }

    /// <summary>
    /// The path of a valid copy of the file, marked as just used; or
    /// <c>null</c> when none is kept (an expired one is deleted).
    /// </summary>
    public string? TryGet(long entryID, JimakuFile file)
    {
        lock (_lock)
        {
            var path = PathOf(entryID, file);
            if (!IsValid(path, file))
            {
                TryDelete(path);
                return null;
            }

            try
            {
                File.SetLastAccessTimeUtc(path, _time.GetUtcNow().UtcDateTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only the eviction order suffers.
            }

            return path;
        }
    }

    /// <summary>
    /// Keeps a downloaded copy of the file, then deletes expired copies and
    /// the least recently used ones past the cap (never this one). Answers
    /// its path.
    /// </summary>
    public string Store(long entryID, JimakuFile file, byte[] content)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_directory);
            var path = PathOf(entryID, file);
            var temporary = Path.Combine(_directory, $".{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temporary, content);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                TryDelete(temporary);
            }

            var now = _time.GetUtcNow().UtcDateTime;
            File.SetLastWriteTimeUtc(path, now);
            File.SetLastAccessTimeUtc(path, now);
            Evict(keep: path);
            return path;
        }
    }

    /// <summary>
    /// Deletes expired copies, then the least recently used ones until all
    /// together fit under the cap.
    /// </summary>
    internal void Evict(string? keep = null)
    {
        if (!Directory.Exists(_directory))
            return;

        var now = _time.GetUtcNow().UtcDateTime;
        var copies = new DirectoryInfo(_directory).EnumerateFiles("*" + Extension).ToList();
        foreach (var expired in copies.Where(c => now - c.LastWriteTimeUtc >= MaxAge && c.FullName != keep).ToList())
        {
            TryDelete(expired.FullName);
            copies.Remove(expired);
        }

        var total = copies.Sum(c => c.Length);
        foreach (var copy in copies.OrderBy(c => c.LastAccessTimeUtc).ThenBy(c => c.Name, StringComparer.Ordinal))
        {
            if (total <= MaxBytes)
                break;
            if (copy.FullName == keep)
                continue;
            TryDelete(copy.FullName);
            total -= copy.Length;
        }

        // Temporary files left by a crash.
        foreach (var stale in new DirectoryInfo(_directory).EnumerateFiles(".*.tmp").Where(t => now - t.LastWriteTimeUtc > TimeSpan.FromHours(1)))
            TryDelete(stale.FullName);
    }

    private bool IsValid(string path, JimakuFile file)
    {
        var info = new FileInfo(path);
        return info.Exists
            && (file.Size <= 0 || info.Length == file.Size)
            && _time.GetUtcNow().UtcDateTime - info.LastWriteTimeUtc < MaxAge;
    }

    private string PathOf(long entryID, JimakuFile file)
    {
        var key = string.Join('\n', entryID.ToString(CultureInfo.InvariantCulture), file.Name, file.Size.ToString(CultureInfo.InvariantCulture), file.LastModified.UtcTicks.ToString(CultureInfo.InvariantCulture));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        return Path.Combine(_directory, hash + Extension);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next eviction.
        }
    }
}
