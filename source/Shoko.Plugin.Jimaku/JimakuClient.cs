// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// A Jimaku entry: one folder of subtitles, backed by an AniList entry.
/// </summary>
public sealed class JimakuEntry
{
    /// <summary>The entry's ID.</summary>
    [JsonPropertyName("id")]
    public long ID { get; set; }

    /// <summary>The romaji name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>The AniList ID, when there is one.</summary>
    [JsonPropertyName("anilist_id")]
    public int? AnilistID { get; set; }

    /// <summary>The entry's flags.</summary>
    [JsonPropertyName("flags")]
    public JimakuEntryFlags Flags { get; set; } = new();
}

/// <summary>
/// The flags of a Jimaku entry.
/// </summary>
public sealed class JimakuEntryFlags
{
    /// <summary>Whether the entry is a movie.</summary>
    [JsonPropertyName("movie")]
    public bool Movie { get; set; }

    /// <summary>Whether the entry is for an anime.</summary>
    [JsonPropertyName("anime")]
    public bool Anime { get; set; }

    /// <summary>Whether the entry has not been checked by editors.</summary>
    [JsonPropertyName("unverified")]
    public bool Unverified { get; set; }
}

/// <summary>
/// A file in a Jimaku entry: a subtitle, or an archive of them.
/// </summary>
/// <param name="Name">The file name.</param>
/// <param name="Url">The download address.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="LastModified">When it was last changed.</param>
public sealed record JimakuFile(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("last_modified")] DateTimeOffset LastModified
);

/// <summary>
/// Jimaku refused or failed a request in a way that retrying soon will not fix.
/// </summary>
public sealed class JimakuException : Exception
{
    /// <summary>Creates the exception.</summary>
    public JimakuException(string message, bool isAuthFailure = false) : base(message) => IsAuthFailure = isAuthFailure;

    /// <summary>Whether Jimaku refused the API key.</summary>
    public bool IsAuthFailure { get; }
}

/// <summary>
/// What the plugin asks of Jimaku.
/// </summary>
public interface IJimakuClient
{
    /// <summary>The entry for an AniList ID, or <c>null</c> when Jimaku has none.</summary>
    Task<JimakuEntry?> FindByAnilistAsync(int anilistID, CancellationToken cancellationToken);

    /// <summary>
    /// The files of an entry. With <paramref name="episode"/>, only those
    /// Jimaku itself matches to that episode (its own name parsing, which
    /// also knows about split seasons).
    /// </summary>
    Task<IReadOnlyList<JimakuFile>> GetFilesAsync(long entryID, int? episode, CancellationToken cancellationToken);

    /// <summary>Downloads a file of at most <paramref name="maxBytes"/>.</summary>
    Task<byte[]> DownloadAsync(JimakuFile file, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>
/// Talks to the Jimaku API: one request at a time through a shared pace,
/// following Jimaku's rate-limit headers, retrying 429s, server errors and
/// network errors a few times. Search and file lists are cached for a while,
/// so a library scan asks once per series.
/// </summary>
public sealed class JimakuClient : IJimakuClient
{
    /// <summary>The name of the <see cref="HttpClient"/>.</summary>
    public const string HttpClientName = "jimaku";

    /// <summary>Where Jimaku lives.</summary>
    public static readonly Uri BaseAddress = new("https://jimaku.cc/");

    internal const int MaxAttempts = 4;

    /// <summary>HTTP 403 answers in a row after which nothing is asked for a while.</summary>
    internal const int MaxForbidden = 3;

    /// <summary>How long nothing is asked then: over before the queue's next try (<see cref="SubtitleQueue.FailedRetryDelay"/>).</summary>
    internal static readonly TimeSpan ForbiddenRest = TimeSpan.FromMinutes(25);

    private static readonly TimeSpan EntryCacheTime = TimeSpan.FromHours(6);

    private static readonly TimeSpan FilesCacheTime = TimeSpan.FromHours(1);

    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<HttpClient> _http;

    private readonly Func<string?> _apiKey;

    private readonly RequestGate _gate;

    private readonly TimeProvider _time;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>How long a response may send nothing before it is given up; tests lower it.</summary>
    internal TimeSpan StallLimit { get; init; } = StallGuard.Limit;

    // Counted apart: files can be refused while the API answers, and the other way round.
    private readonly Forbidden _apiForbidden = new();

    private readonly Forbidden _downloadForbidden = new();

    private readonly ConcurrentDictionary<int, (DateTimeOffset At, JimakuEntry? Entry)> _entries = new();

    private readonly ConcurrentDictionary<(long, int?), (DateTimeOffset At, IReadOnlyList<JimakuFile> Files)> _files = new();

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">Makes the HTTP client.</param>
    /// <param name="apiKey">Reads the current API key.</param>
    /// <param name="gate">The shared pace.</param>
    /// <param name="time">The clock.</param>
    /// <param name="delay">Waits between retries; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test swaps it.</param>
    public JimakuClient(Func<HttpClient> http, Func<string?> apiKey, RequestGate gate, TimeProvider time, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _apiKey = apiKey;
        _gate = gate;
        _time = time;
        _delay = delay ?? Task.Delay;
    }

    /// <inheritdoc/>
    public async Task<JimakuEntry?> FindByAnilistAsync(int anilistID, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_entries.TryGetValue(anilistID, out var cached) && now - cached.At < EntryCacheTime)
            return cached.Entry;

        var uri = new Uri(BaseAddress, $"api/entries/search?anime=true&anilist_id={anilistID.ToString(CultureInfo.InvariantCulture)}");
        var body = await SendAsync(uri, authorize: true, maxBytes: 4 << 20, cancellationToken).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<List<JimakuEntry>>(body, Json) ?? [];
        // The search should only return the entry with that ID; check anyway.
        var entry = entries.FirstOrDefault(e => e.AnilistID == anilistID);
        _entries[anilistID] = (_time.GetUtcNow(), entry);
        return entry;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JimakuFile>> GetFilesAsync(long entryID, int? episode, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_files.TryGetValue((entryID, episode), out var cached) && now - cached.At < FilesCacheTime)
            return cached.Files;

        var path = $"api/entries/{entryID.ToString(CultureInfo.InvariantCulture)}/files";
        if (episode is { } number)
            path += $"?episode={number.ToString(CultureInfo.InvariantCulture)}";
        var body = await SendAsync(new Uri(BaseAddress, path), authorize: true, maxBytes: 16 << 20, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<JimakuFile> files = JsonSerializer.Deserialize<List<JimakuFile>>(body, Json) ?? [];
        _files[(entryID, episode)] = (_time.GetUtcNow(), files);
        return files;
    }

    /// <inheritdoc/>
    public async Task<byte[]> DownloadAsync(JimakuFile file, long maxBytes, CancellationToken cancellationToken)
    {
        if (file.Size > maxBytes)
            throw new JimakuException($"{file.Name} is {file.Size} bytes, more than the {maxBytes} allowed.");
        if (!Uri.TryCreate(BaseAddress, file.Url, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, BaseAddress.Host, StringComparison.OrdinalIgnoreCase))
            throw new JimakuException($"{file.Name} has a download address outside Jimaku; not downloaded.");

        // Downloads need no key, so none is sent.
        return await SendAsync(uri, authorize: false, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets the cached searches and file lists.</summary>
    public void ClearCache()
    {
        _entries.Clear();
        _files.Clear();
    }

    private async Task<byte[]> SendAsync(Uri uri, bool authorize, long maxBytes, CancellationToken cancellationToken)
    {
        var key = _apiKey()?.Trim();
        if (authorize && string.IsNullOrEmpty(key))
            throw new JimakuException("No Jimaku API key is set.", isAuthFailure: true);

        var forbidden = authorize ? _apiForbidden : _downloadForbidden;
        if (_time.GetUtcNow() < forbidden.RestUntil)
            throw new JimakuException($"Jimaku refused the last {MaxForbidden} requests (HTTP 403); nothing is asked until {forbidden.RestUntil.ToLocalTime():HH:mm}.");

        for (var attempt = 1; ; attempt++)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            HttpResponseMessage? response = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (authorize)
                    request.Headers.TryAddWithoutValidation("Authorization", key);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _http().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                // Hold back before the window runs out, as the headers say.
                if (Header(response, "x-ratelimit-remaining") is { } remaining && remaining <= 0 && ResetAfter(response) is { } reset)
                    _gate.PauseFor(reset);

                if (response.StatusCode is not HttpStatusCode.Forbidden)
                {
                    forbidden.InARow = 0;
                }
                else if (++forbidden.InARow >= MaxForbidden)
                {
                    // Whatever stands before Jimaku keeps this server out: a library scan must not go on knocking.
                    forbidden.InARow = 0;
                    forbidden.RestUntil = _time.GetUtcNow() + ForbiddenRest;
                }

                if (response.IsSuccessStatusCode)
                    return await ReadLimited(response, maxBytes, StallLimit, cancellationToken).ConfigureAwait(false);

                var status = (int)response.StatusCode;
                // A 403 can come from what stands before Jimaku, or be about one file: only a 401 to the key is about the key.
                if (authorize && response.StatusCode is HttpStatusCode.Unauthorized)
                    throw new JimakuException($"Jimaku refused the API key (HTTP {status}).", isAuthFailure: true);
                if (response.StatusCode is HttpStatusCode.NotFound)
                    throw new JimakuException($"Jimaku has nothing at {uri.AbsolutePath} (HTTP 404).");

                if (response.StatusCode is HttpStatusCode.TooManyRequests)
                {
                    var wait = Min(ResetAfter(response) ?? response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10), MaxWait);
                    _gate.PauseFor(wait);
                    if (attempt >= MaxAttempts)
                        throw new HttpRequestException($"Jimaku is rate limiting (HTTP 429) after {attempt} attempts.", null, response.StatusCode);
                    continue;
                }

                if (status >= 500 && attempt < MaxAttempts)
                {
                    await _delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new HttpRequestException($"Jimaku answered HTTP {status} for {uri.AbsolutePath}.", null, response.StatusCode);
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
                await _delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    /// <summary>The HTTP 403 answers of late.</summary>
    private sealed class Forbidden
    {
        public int InARow { get; set; }

        public DateTimeOffset RestUntil { get; set; }
    }

    private static bool IsTransient(Exception ex)
        => ex is HttpRequestException { StatusCode: null } or TaskCanceledException or IOException;

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(3, attempt));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static double? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static TimeSpan? ResetAfter(HttpResponseMessage response)
        => Header(response, "x-ratelimit-reset-after") is { } seconds && seconds >= 0
            ? TimeSpan.FromSeconds(Math.Min(seconds + 0.25, MaxWait.TotalSeconds))
            : null;

    private static async Task<byte[]> ReadLimited(HttpResponseMessage response, long maxBytes, TimeSpan stallLimit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new JimakuException($"The response is {length} bytes, more than the {maxBytes} allowed.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await StallGuard.ReadAsync(stream, chunk, stallLimit, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new JimakuException($"The response is more than the {maxBytes} bytes allowed.");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

/// <summary>
/// Spaces requests out to a number per minute, shared by everything that
/// calls Jimaku, and holds them all back when Jimaku asks for it.
/// </summary>
public sealed class RequestGate
{
    private readonly Func<int> _requestsPerMinute;

    private readonly TimeProvider _time;

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly SemaphoreSlim _lock = new(1, 1);

    private DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates the gate.
    /// </summary>
    /// <param name="requestsPerMinute">Reads the current limit.</param>
    /// <param name="time">The clock.</param>
    /// <param name="delay">Waits; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test swaps it.</param>
    public RequestGate(Func<int> requestsPerMinute, TimeProvider time, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _requestsPerMinute = requestsPerMinute;
        _time = time;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Waits for the next free slot.
    /// </summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_next > now)
                await _delay(_next - now, cancellationToken).ConfigureAwait(false);
            var rpm = Math.Clamp(_requestsPerMinute(), 1, 25);
            _next = Max(_next, _time.GetUtcNow()) + TimeSpan.FromSeconds(60.0 / rpm);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Holds every request back for a while, after Jimaku asked for it.
    /// </summary>
    public void PauseFor(TimeSpan wait)
    {
        var until = _time.GetUtcNow() + wait;
        if (until > _next)
            _next = until;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
