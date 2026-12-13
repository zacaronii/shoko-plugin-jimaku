// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// Finds the AniList entries of an AniDB anime in the mapping file.
/// </summary>
public interface IMappingSource
{
    /// <summary>
    /// The AniList targets of an AniDB anime's regular episodes; empty when
    /// the anime is not mapped or no mapping file could be had.
    /// </summary>
    Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps the anibridge-mappings file in the plugin's cache folder, downloads
/// it again once it is older than the configured age, and keeps the old copy
/// when a download fails. Never throws for a lookup. (Taken from Tracker
/// Sync's store, AniList half only.)
/// </summary>
public sealed class MappingStore : IMappingSource
{
    /// <summary>
    /// The name of the <see cref="HttpClient"/> used for the download.
    /// </summary>
    public const string HttpClientName = "jimaku-mappings";

    /// <summary>
    /// The largest mappings file accepted: 64 MB (the file is a few MB). A
    /// larger download is stopped and the cached copy kept.
    /// </summary>
    public const long MaxDownloadBytes = 64L * 1024 * 1024;

    private static readonly TimeSpan FailedDownloadBackoff = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactory _httpClients;

    private readonly Func<JimakuConfiguration> _config;

    private readonly string _cacheFile;

    private readonly TimeProvider _time;

    private readonly ILogger _logger;

    /// <summary>How long the download may send nothing before it is given up; tests lower it.</summary>
    internal TimeSpan StallLimit { get; init; } = StallGuard.Limit;

    private readonly SemaphoreSlim _lock = new(1, 1);

    private AnimeMappings? _mappings;

    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="httpClients">Makes the download client.</param>
    /// <param name="config">Reads the current plugin settings.</param>
    /// <param name="cacheFile">Where the downloaded file is kept.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public MappingStore(IHttpClientFactory httpClients, Func<JimakuConfiguration> config, string cacheFile, TimeProvider time, ILogger logger)
    {
        _httpClients = httpClients;
        _config = config;
        _cacheFile = cacheFile;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
    {
        try
        {
            var mappings = await EnsureLoaded(cancellationToken).ConfigureAwait(false);
            return mappings.Get(anidbAnimeID);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Unable to read the AniList mappings.");
            return [];
        }
    }

    private async Task<AnimeMappings> EnsureLoaded(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_mappings is { } current && now < _nextCheck)
            return current;

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (_mappings is { } loaded && now < _nextCheck)
                return loaded;

            var config = _config();
            var maxAge = TimeSpan.FromHours(Math.Max(1, config.MappingsRefreshHours));
            var file = new FileInfo(_cacheFile);
            if (file.Exists && now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) < maxAge && (Known() ?? TryReadFile()) is { } cached)
            {
                _mappings = cached;
                _nextCheck = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) + maxAge;
                return _mappings;
            }

            if (await Download(config.MappingsUrl, cancellationToken).ConfigureAwait(false))
            {
                _mappings = ReadFile();
                _nextCheck = now + maxAge;
                _logger.LogInformation("Downloaded the mappings: {Count} AniDB anime mapped to AniList.", _mappings.Count);
                return _mappings;
            }

            // Keep what there is and try again later.
            _mappings = Known() ?? (file.Exists ? TryReadFile() : null) ?? AnimeMappings.Empty;
            _nextCheck = now + FailedDownloadBackoff;
            return _mappings;
        }
        finally
        {
            _lock.Release();
        }
    }

    private AnimeMappings? Known() => _mappings is { Count: > 0 } ? _mappings : null;

    // The cached copy, or null when it is damaged: it is downloaded again then, however recent it is.
    private AnimeMappings? TryReadFile()
    {
        try
        {
            return ReadFile() is { Count: > 0 } mappings ? mappings : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The cached AniList mappings are unreadable: {Message}", ex.Message);
            return null;
        }
    }

    private AnimeMappings ReadFile()
    {
        using var stream = File.OpenRead(_cacheFile);
        return AnimeMappings.Parse(stream);
    }

    private async Task<bool> Download(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            _logger.LogWarning("The mappings URL {Url} is not an http(s) address.", url);
            return false;
        }

        var temp = _cacheFile + ".download";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            using var client = _httpClients.CreateClient(HttpClientName);
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Downloading the AniList mappings failed: HTTP {Status}.", (int)response.StatusCode);
                return false;
            }

            if (response.Content.Headers.ContentLength is { } length && length > MaxDownloadBytes)
            {
                _logger.LogWarning("The AniList mappings are {Length} bytes, more than the {Max} allowed; the cached copy is kept.", length, MaxDownloadBytes);
                return false;
            }

            await using (var target = File.Create(temp))
            {
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var chunk = new byte[81920];
                int read;
                while ((read = await StallGuard.ReadAsync(source, chunk, StallLimit, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (target.Length + read > MaxDownloadBytes)
                    {
                        _logger.LogWarning("The AniList mappings are more than the {Max} bytes allowed; the cached copy is kept.", MaxDownloadBytes);
                        return false;
                    }

                    await target.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            // Check it parses before it replaces the cached copy.
            await using (var check = File.OpenRead(temp))
            {
                if (AnimeMappings.Parse(check).Count is 0)
                    throw new JsonException("It holds no mappings.");
            }

            File.Move(temp, _cacheFile, overwrite: true);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Downloading the AniList mappings failed.");
            return false;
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
        }
    }
}
