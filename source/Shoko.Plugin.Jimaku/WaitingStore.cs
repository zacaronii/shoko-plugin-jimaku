// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// A video waiting in the queue, as kept on disk.
/// </summary>
/// <param name="VideoID">Shoko's video ID.</param>
/// <param name="DueAt">When its turn comes.</param>
/// <param name="Attempts">How often it was tried.</param>
/// <param name="IsScan">A library scan queued it.</param>
/// <param name="Report">Its outcome goes in the report.</param>
public sealed record WaitingVideo(int VideoID, DateTimeOffset DueAt, int Attempts, bool IsScan, bool Report);

/// <summary>
/// Keeps the queue's waiting videos as <c>waiting-videos.json</c> in the
/// plugin's data folder, written through a temporary file, so a restart of
/// Shoko forgets neither a retry nor the rest of a library scan.
/// </summary>
public sealed class WaitingStore(string file, ILogger logger)
{
    /// <summary>The saved videos; none when there is no file or it cannot be read.</summary>
    public IReadOnlyList<WaitingVideo> Load()
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<List<WaitingVideo>>(File.ReadAllBytes(file)) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Unable to read the waiting videos at {File}; the queue starts empty: {Message}", file, ex.Message);
            return [];
        }
    }

    /// <summary>Replaces the saved videos.</summary>
    public void Save(IReadOnlyList<WaitingVideo> videos)
    {
        var temp = file + ".saving";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(videos));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Unable to save the waiting videos at {File}: {Message}", file, ex.Message);
        }
    }
}
