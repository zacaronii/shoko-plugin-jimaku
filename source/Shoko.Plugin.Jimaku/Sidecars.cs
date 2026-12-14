// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// Sidecar subtitle files: how they are named, finding a Japanese one that is
/// already there, and writing a new one without ever replacing a file.
/// </summary>
/// <remarks>
/// Jellyfin (and Shokofin's virtual file system, which links sidecars next to
/// its own links) takes a file as a video's subtitle when its name is the
/// video's name without the extension, then one of <c>. _ -</c> or a space,
/// then flags such as a language, then the subtitle extension. Shoko's own
/// relocation moves every subtitle file whose name starts with the video's
/// name along with the video, keeping what follows the name.
/// </remarks>
public static class Sidecars
{
    /// <summary>Subtitle extensions, any of which counts as a sidecar.</summary>
    public static readonly string[] SubtitleExtensions = [".ass", ".ssa", ".srt", ".vtt", ".sub", ".idx", ".sup", ".smi"];

    private static readonly string[] JapaneseTokens = ["ja", "jp", "jpn", "jap", "japanese", "日本語", "jpsub", "jpn-sdh", "ja-jp"];

    private static readonly char[] FlagDelimiters = ['.', '_', '-', ' ', '['];

    private static readonly char[] TokenSeparators = ['.', '_', '-', ' ', '[', ']', '(', ')', ',', '{', '}'];

    /// <summary>
    /// The sidecar path for a video: <c>dir/video-name.tag.ext</c>.
    /// </summary>
    public static string TargetPath(string videoPath, string languageTag, string extension)
    {
        var directory = Path.GetDirectoryName(videoPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(videoPath);
        return Path.Combine(directory, $"{name}.{languageTag}.{extension.TrimStart('.')}");
    }

    /// <summary>
    /// The first subtitle file next to the video that is named as Japanese
    /// (<c>video.ja.ass</c>, <c>video.jpn.srt</c>, <c>video_japanese.ass</c>,
    /// …), or <c>null</c>.
    /// </summary>
    public static string? FindJapaneseSidecar(string videoPath)
    {
        var directory = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return null;

        var name = Path.GetFileNameWithoutExtension(videoPath);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (IsJapaneseSidecarName(name, Path.GetFileName(file)))
                return file;
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="fileName"/> is a Japanese subtitle sidecar for
    /// a video named <paramref name="videoName"/> (without its extension).
    /// </summary>
    public static bool IsJapaneseSidecarName(string videoName, string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (!SubtitleExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return false;

        var stem = fileName[..^extension.Length];
        if (stem.Length <= videoName.Length || !stem.StartsWith(videoName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!FlagDelimiters.Contains(stem[videoName.Length]))
            return false;

        var flags = stem[videoName.Length..].Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
        return flags.Any(flag => JapaneseTokens.Contains(flag, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Writes a new file, never replacing one: the content goes to a
    /// temporary file in the same folder first, which is then moved into
    /// place only if nothing is there. Answers <c>false</c> (and leaves no
    /// temporary file) when something is already there.
    /// </summary>
    public static bool TryWriteNew(string path, byte[] content)
    {
        if (File.Exists(path) || Directory.Exists(path))
            return false;

        // Not the target's name with more added: that could pass the 255 bytes a name may have where the target's does not.
        var temp = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, $".{Guid.NewGuid():N}.jimaku-partial");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(content);

            try
            {
                File.Move(temp, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return false;
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The SHA-256 of a file's content, in lower-case hex.
    /// </summary>
    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>
    /// The SHA-256 of a file, or <c>null</c> when it cannot be read.
    /// </summary>
    public static string? HashFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
