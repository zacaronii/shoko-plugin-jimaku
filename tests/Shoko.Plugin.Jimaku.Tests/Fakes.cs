// SPDX-License-Identifier: GPL-3.0-only
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Shoko.Plugin.Jimaku.Tests;

/// <summary>
/// A stand-in for jimaku.cc: entries by AniList ID, their files, and the
/// files' content. Checks the API key on API calls, records every request,
/// and can answer with given responses first (a 429, a 500). Never touches
/// the network.
/// </summary>
internal sealed class FakeJimaku : HttpMessageHandler
{
    public const string Key = "test-api-key";

    public sealed record Entry(long ID, int AnilistID, string Name, bool Movie = false);

    public List<Entry> Entries { get; } = [];

    /// <summary>File name → content, per entry.</summary>
    public Dictionary<long, Dictionary<string, byte[]>> Files { get; } = [];

    /// <summary>What Jimaku's own episode filter answers, per entry and episode; all files when not set.</summary>
    public Dictionary<(long, int), List<string>> EpisodeFilter { get; } = [];

    /// <summary>A file's last_modified, when set; else one day per position from 2026-01-01.</summary>
    public Dictionary<string, DateTimeOffset> Modified { get; } = [];

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> Downloads => [.. Requests.Where(r => r.RequestUri!.AbsolutePath.Contains("/download/")).Select(r => Uri.UnescapeDataString(r.RequestUri!.AbsolutePath.Split('/')[^1]))];

    public List<string> ApiCalls => [.. Requests.Where(r => r.RequestUri!.AbsolutePath.StartsWith("/api/")).Select(r => r.RequestUri!.PathAndQuery)];

    public Queue<Func<HttpResponseMessage>> Interjections { get; } = new();

    public void Add(Entry entry, params (string Name, byte[] Content)[] files)
    {
        Entries.Add(entry);
        Files[entry.ID] = files.ToDictionary(f => f.Name, f => f.Content);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (Interjections.TryDequeue(out var interjection))
            return Task.FromResult(interjection());

        var uri = request.RequestUri!;
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments is ["entry", var id, "download", var name])
        {
            return Task.FromResult(Files.TryGetValue(long.Parse(id), out var files) && files.TryGetValue(Uri.UnescapeDataString(name), out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        if (!request.Headers.TryGetValues("Authorization", out var auth) || auth.Single() != Key)
            return Task.FromResult(Json("""{"error":"unauthorized","code":7}""", HttpStatusCode.Unauthorized));

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (segments is ["api", "entries", "search"])
        {
            var anilist = int.Parse(query["anilist_id"]!);
            var found = Entries.Where(e => e.AnilistID == anilist).Select(e => new
            {
                id = e.ID,
                name = e.Name,
                anilist_id = e.AnilistID,
                flags = new { anime = true, movie = e.Movie },
                last_modified = "2026-01-01T00:00:00Z",
            });
            return Task.FromResult(Json(JsonSerializer.Serialize(found)));
        }

        if (segments is ["api", "entries", var entryID, "files"])
        {
            var idNumber = long.Parse(entryID);
            if (!Files.TryGetValue(idNumber, out var files))
                return Task.FromResult(Json("""{"error":"not found","code":3}""", HttpStatusCode.NotFound));
            IEnumerable<string> names = files.Keys;
            if (query["episode"] is { } episode)
                names = EpisodeFilter.TryGetValue((idNumber, int.Parse(episode)), out var filtered) ? filtered : [];
            var list = names.Select((n, i) => new
            {
                url = $"https://jimaku.cc/entry/{idNumber}/download/{Uri.EscapeDataString(n)}",
                name = n,
                size = files[n].Length,
                last_modified = (Modified.TryGetValue(n, out var at) ? at : new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i)).ToString("O"),
            });
            return Task.FromResult(Json(JsonSerializer.Serialize(list)));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal static class Subs
{
    public static byte[] Ass(string line = "テスト") => Encoding.UTF8.GetBytes($"[Script Info]\nTitle: test\nScriptType: v4.00+\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,{line}\n");

    public static byte[] Srt(string line = "テスト") => Encoding.UTF8.GetBytes($"1\n00:00:01,000 --> 00:00:02,000\n{line}\n");

    public static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        return buffer.ToArray();
    }
}

/// <summary>A clock that only moves when told to.</summary>
internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>Keeps log lines for assertions.</summary>
internal sealed class ListLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines)
            Lines.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// Mappings held in memory.
/// </summary>
internal sealed class FakeMappings(Dictionary<int, IReadOnlyList<MappingTarget>> map) : IMappingSource
{
    public Task<IReadOnlyList<MappingTarget>> GetAsync(int anidbAnimeID, CancellationToken cancellationToken)
        => Task.FromResult(map.TryGetValue(anidbAnimeID, out var targets) ? targets : (IReadOnlyList<MappingTarget>)[]);
}

/// <summary>
/// A temporary library folder, deleted afterwards.
/// </summary>
internal sealed class TempLibrary : IDisposable
{
    public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("jimaku-test");

    public string Video(string relativePath)
    {
        var path = Path.Combine(Root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0x1A, 0x45, 0xDF, 0xA3]);
        return path;
    }

    public string[] Files() => [.. Directory.EnumerateFiles(Root.FullName, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Root.FullName, f)).Where(f => !f.StartsWith(".plugin", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    public void Dispose() => Root.Delete(recursive: true);
}

/// <summary>
/// Builds a <see cref="SubtitleService"/> on the fake Jimaku, with no waits.
/// </summary>
internal sealed class Harness : IDisposable
{
    public FakeJimaku Jimaku { get; } = new();

    public JimakuConfiguration Config { get; } = new() { ApiKey = FakeJimaku.Key, Enabled = true, DryRun = false };

    public Dictionary<int, IReadOnlyList<MappingTarget>> Map { get; } = [];

    public TempLibrary Library { get; } = new();

    public ManualTime Time { get; } = new();

    public ListLogger Log { get; } = new();

    public SidecarRecords Records { get; }

    public JimakuClient Client { get; }

    public SubtitleService Service { get; }

    public ArchiveCache Archives { get; }

    public Harness()
    {
        var gate = new RequestGate(() => 25, Time, (_, _) => Task.CompletedTask);
        Client = new JimakuClient(() => new HttpClient(Jimaku, disposeHandler: false), () => Config.ApiKey, gate, Time, (_, _) => Task.CompletedTask);
        Records = new SidecarRecords(Path.Combine(Library.Root.FullName, ".plugin", "written.json"), Log);
        Archives = new ArchiveCache(Path.Combine(Library.Root.FullName, ".plugin", "archives"), Time);
        Service = new SubtitleService(Client, new FakeMappings(Map), Records, () => Config, Time, Log, Archives);
    }

    public static VideoJob Job(string videoPath, int anidb = 10, int episode = 1, IReadOnlyList<int>? linked = null, bool embedded = false, bool awaiting = false, string? group = null)
        => new(1, "Test Show", anidb, episode, linked ?? [], [new VideoLocation(videoPath, awaiting)], embedded, group is null ? [] : [group]);

    public Task<ProcessResult> Run(VideoJob job, bool ignoreRelocation = false)
        => Service.ProcessAsync(job, ignoreRelocation, TestContext.Current.CancellationToken);

    public void Dispose() => Library.Dispose();
}
