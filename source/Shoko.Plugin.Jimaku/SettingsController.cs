// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The API behind the plugin's page, for Shoko admins: settings, the library
/// buttons, the report and the per-series actions. Never returns the API key.
/// </summary>
[ApiController]
[Authorize]
[Route("api/plugin/jimaku/settings")]
public class SettingsController(
    ConfigurationProvider<JimakuConfiguration> configuration,
    IUserService users,
    SubtitleQueue queue,
    ReportService report,
    SubtitleRepair repair,
    ILogger<SettingsController> logger) : ControllerBase
{
    /// <summary>The current settings, without the key.</summary>
    [HttpGet]
    public ActionResult<JimakuSettings> Get()
    {
        if (Admin() is { } refused)
            return refused;
        var c = configuration.Load();
        return new JimakuSettings
        {
            Enabled = c.Enabled,
            DryRun = c.DryRun,
            ApiKeySet = !string.IsNullOrEmpty(c.ApiKey),
            SkipIfEmbeddedJapanese = c.SkipIfEmbeddedJapanese,
            UseArchives = c.UseArchives,
            CleanUpOrphans = c.CleanUpOrphans,
            PreferredFormats = c.PreferredFormats,
            ExcludedSeries = [.. (c.ExcludedSeries ?? []).Order()],
            AlwaysFetchSeries = [.. (c.AlwaysFetchSeries ?? []).Order()],
            LanguageTag = c.LanguageTag,
            SettleSeconds = c.SettleSeconds,
            RequestsPerMinute = c.RequestsPerMinute,
            MappingsUrl = c.MappingsUrl,
            MappingsRefreshHours = c.MappingsRefreshHours,
            UseShokoLinks = c.UseShokoLinks,
        };
    }

    /// <summary>Saves the settings; an empty key keeps the saved one, and a missing value keeps its setting.</summary>
    /// <param name="body">The new values.</param>
    [HttpPut]
    public ActionResult Save([FromBody] JimakuSettingsUpdate body)
    {
        if (Admin() is { } refused)
            return refused;
        var c = configuration.Load(copy: true);
        if (body.Enabled is { } enabled)
            c.Enabled = enabled;
        if (body.DryRun is { } dryRun)
            c.DryRun = dryRun;
        if (body.SkipIfEmbeddedJapanese is { } skipEmbedded)
            c.SkipIfEmbeddedJapanese = skipEmbedded;
        if (body.UseArchives is { } archives)
            c.UseArchives = archives;
        if (body.CleanUpOrphans is { } cleanUp)
            c.CleanUpOrphans = cleanUp;
        if (!string.IsNullOrWhiteSpace(body.PreferredFormats))
            c.PreferredFormats = body.PreferredFormats.Trim();
        if (!string.IsNullOrWhiteSpace(body.ApiKey))
            c.ApiKey = body.ApiKey.Trim();
        if (body.ExcludedSeries is { } excluded)
            c.ExcludedSeries = [.. excluded.Where(id => id > 0).Distinct().Order()];
        if (body.AlwaysFetchSeries is { } alwaysFetch)
            c.AlwaysFetchSeries = [.. alwaysFetch.Where(id => id > 0).Distinct().Order()];
        if (!string.IsNullOrWhiteSpace(body.LanguageTag))
            c.LanguageTag = body.LanguageTag.Trim();
        if (body.SettleSeconds is { } settle)
            c.SettleSeconds = settle;
        if (body.RequestsPerMinute is { } perMinute)
            c.RequestsPerMinute = perMinute;
        if (!string.IsNullOrWhiteSpace(body.MappingsUrl))
            c.MappingsUrl = body.MappingsUrl.Trim();
        if (body.MappingsRefreshHours is { } hours)
            c.MappingsRefreshHours = hours;
        if (body.UseShokoLinks is { } links)
            c.UseShokoLinks = links;
        var problems = configuration.Validate(c);
        if (problems.Count > 0)
            return BadRequest(new SettingsMessage(string.Join(" ", problems.Values.SelectMany(v => v))));
        if (!configuration.Save(c))
            return BadRequest(new SettingsMessage("Shoko refused to save the settings."));
        return NoContent();
    }

    /// <summary>Queues every recognised video, following the saved dry-run setting.</summary>
    [HttpPost("scan")]
    public ActionResult<SettingsMessage> Scan()
    {
        if (Admin() is { } refused)
            return refused;
        return Run("start the library scan", () =>
        {
            var (queued, dryRun) = queue.StartBackfill();
            return queued < 0
                ? "A library scan is already running. Stop it first to start again."
                : dryRun
                    ? $"Queued {queued} videos. Dry run is on: the report lists what would be written, and nothing is downloaded."
                    : $"Queued {queued} videos. Dry run is off: subtitles are written.";
        });
    }

    /// <summary>Stops a running library scan.</summary>
    [HttpPost("stop")]
    public ActionResult<SettingsMessage> Stop()
    {
        if (Admin() is { } refused)
            return refused;
        return Run("stop the library scan", () => $"Stopped. {queue.StopBackfill()} queued videos were dropped.");
    }

    /// <summary>Deletes every subtitle file the plugin wrote that is still unchanged.</summary>
    [HttpPost("undo")]
    public ActionResult<SettingsMessage> Undo()
    {
        if (Admin() is { } refused)
            return refused;
        return Run("undo the written subtitles", () =>
        {
            return UndoText(report.UndoAll());
        });
    }

    /// <summary>
    /// Renames the subtitles the plugin wrote whose video was renamed outside
    /// Shoko, to match the video; with <paramref name="dryRun"/> (the
    /// default), only lists what it would do.
    /// </summary>
    /// <param name="dryRun">Only list; rename nothing.</param>
    [HttpPost("repair")]
    public ActionResult<RepairResult> Repair([FromQuery] bool dryRun = true)
    {
        if (Admin() is { } refused)
            return refused;
        try
        {
            return repair.RepairAll(dryRun);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to repair the subtitle names.");
            return BadRequest(new SettingsMessage("Unable to repair the subtitle names; see the log."));
        }
    }

    /// <summary>The last repair or check started from the page; no content when there was none.</summary>
    [HttpGet("repair")]
    public ActionResult<RepairResult> LastRepair()
    {
        if (Admin() is { } refused)
            return refused;
        return repair.Last is { } last ? last : NoContent();
    }

    /// <summary>The last scan and the per-series report.</summary>
    /// <param name="rows">Include the per-series rows (false: only the scan's state and counts).</param>
    [HttpGet("report")]
    public ActionResult<ReportView> Report([FromQuery] bool rows = true)
    {
        if (Admin() is { } refused)
            return refused;
        try
        {
            var (running, left) = queue.ScanProgress;
            (ScanRecord? scan, List<SeriesRow> series) = rows ? report.Build() : (queue.Report.Snapshot(), new List<SeriesRow>());
            var items = scan?.Items ?? [];
            var state = scan?.StartedAt is null ? "none"
                : scan.FinishedAt is not null ? (scan.Stopped ? "stopped" : "finished")
                : running ? "running" : "interrupted";
            return new ReportView
            {
                Scan = new ScanView
                {
                    State = state,
                    StartedAt = scan?.StartedAt,
                    FinishedAt = scan?.FinishedAt,
                    DryRun = scan?.DryRun ?? false,
                    Total = scan?.Total ?? 0,
                    Done = running ? Math.Max(0, (scan?.Total ?? 0) - left) : scan?.Total ?? 0,
                },
                Pending = queue.ReportPending,
                Counts = items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count()),
                SkipCounts = items.Where(i => i.Status == ReportStatus.Skipped).GroupBy(i => i.Skip ?? SkipReason.Other).ToDictionary(g => g.Key, g => g.Count()),
                Series = rows ? series : null,
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to build the report.");
            return BadRequest(new SettingsMessage("Unable to build the report; see the log."));
        }
    }

    /// <summary>Queues one series' videos now, following the saved dry-run setting.</summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/recheck")]
    public ActionResult<SettingsMessage> Recheck(int anidbAnimeID)
    {
        if (Admin() is { } refused)
            return refused;
        return Run("re-check the series", () =>
        {
            var (queued, dryRun) = queue.QueueSeries(anidbAnimeID);
            return queued is 0
                ? "Shoko has no recognised videos for this series."
                : $"Queued {queued} videos{(dryRun ? " (dry run: nothing is written)" : string.Empty)}. Their rows update as they are handled.";
        });
    }

    /// <summary>Deletes the unchanged subtitle files the plugin wrote for one series.</summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/undo")]
    public ActionResult<SettingsMessage> UndoSeries(int anidbAnimeID)
    {
        if (Admin() is { } refused)
            return refused;
        return Run("undo the series' subtitles", () => UndoText(report.UndoSeries(anidbAnimeID)));
    }

    /// <summary>Puts a series on the never-fetch list.</summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/exclude")]
    public ActionResult<SettingsMessage> Exclude(int anidbAnimeID) => SetExcluded(anidbAnimeID, true);

    /// <summary>Takes a series off the never-fetch list.</summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/include")]
    public ActionResult<SettingsMessage> Include(int anidbAnimeID) => SetExcluded(anidbAnimeID, false);

    /// <summary>
    /// Puts a series on the always-fetch list (its embedded Japanese tracks
    /// are ignored) and queues its videos now, following the saved dry-run
    /// setting.
    /// </summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/fetch-anyway")]
    public ActionResult<SettingsMessage> FetchAnyway(int anidbAnimeID)
    {
        if (Admin() is { } refused)
            return refused;
        if (anidbAnimeID <= 0)
            return BadRequest(new SettingsMessage("Not an AniDB anime ID."));
        return Run("change the always-fetch list", () =>
        {
            if (!report.SetAlwaysFetch(anidbAnimeID, true))
                throw new InvalidOperationException("Shoko refused to save the settings.");
            var (queued, dryRun) = queue.QueueSeries(anidbAnimeID);
            return $"Fetch anyway: this series' embedded Japanese tracks are ignored from now on. Queued {queued} videos{(dryRun ? " (dry run: nothing is written)" : string.Empty)}.";
        });
    }

    /// <summary>Takes a series off the always-fetch list.</summary>
    /// <param name="anidbAnimeID">The AniDB anime.</param>
    [HttpPost("series/{anidbAnimeID:int}/respect-embedded")]
    public ActionResult<SettingsMessage> RespectEmbedded(int anidbAnimeID)
    {
        if (Admin() is { } refused)
            return refused;
        if (anidbAnimeID <= 0)
            return BadRequest(new SettingsMessage("Not an AniDB anime ID."));
        return Run("change the always-fetch list", () => report.SetAlwaysFetch(anidbAnimeID, false)
            ? "Its embedded Japanese tracks count again. Subtitles written already are kept."
            : throw new InvalidOperationException("Shoko refused to save the settings."));
    }

    private ActionResult<SettingsMessage> SetExcluded(int anidbAnimeID, bool excluded)
    {
        if (Admin() is { } refused)
            return refused;
        if (anidbAnimeID <= 0)
            return BadRequest(new SettingsMessage("Not an AniDB anime ID."));
        return Run("change the never-fetch list", () => report.SetExcluded(anidbAnimeID, excluded)
            ? excluded ? "Excluded: nothing is fetched for this series from now on." : "Included again: the next scan or import looks for its subtitles."
            : throw new InvalidOperationException("Shoko refused to save the settings."));
    }

    private static string UndoText(UndoResult result)
    {
        var text = $"Deleted {result.Deleted} subtitle files the plugin wrote.";
        if (result.Changed > 0)
            text += $" Kept {result.Changed} that were changed since (listed in the log).";
        if (result.Missing > 0)
            text += $" {result.Missing} were already gone.";
        return text;
    }

    private ActionResult<SettingsMessage> Run(string what, Func<string> action)
    {
        try
        {
            return new SettingsMessage(action());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unable to {What}.", what);
            return BadRequest(new SettingsMessage($"Unable to {what}; see the log."));
        }
    }

    private ActionResult? Admin()
    {
        var user = int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id > 0 ? users.GetUserByID(id) : null;
        if (user is null)
            return Unauthorized();
        return user.IsAdmin ? null : Forbid();
    }
}

/// <summary>The settings, without the API key.</summary>
public sealed class JimakuSettings
{
    /// <summary>Look for subtitles on import and moves.</summary>
    public bool Enabled { get; set; }

    /// <summary>Only log what would be written.</summary>
    public bool DryRun { get; set; }

    /// <summary>Whether an API key is saved.</summary>
    public bool ApiKeySet { get; set; }

    /// <summary>Skip files with an embedded Japanese text track.</summary>
    public bool SkipIfEmbeddedJapanese { get; set; }

    /// <summary>Use ZIP archives when there is no single file.</summary>
    public bool UseArchives { get; set; }

    /// <summary>Whether orphaned subtitles are cleaned up after a day.</summary>
    public bool CleanUpOrphans { get; set; }

    /// <summary>Formats, best first.</summary>
    public string PreferredFormats { get; set; } = string.Empty;

    /// <summary>AniDB anime IDs never to fetch for.</summary>
    public List<int> ExcludedSeries { get; set; } = [];

    /// <summary>AniDB anime IDs fetched for even with an embedded Japanese track.</summary>
    public List<int> AlwaysFetchSeries { get; set; } = [];

    /// <summary>The language tag in the sidecar name.</summary>
    public string LanguageTag { get; set; } = string.Empty;

    /// <summary>Seconds to wait after the last event for a video.</summary>
    public int SettleSeconds { get; set; }

    /// <summary>The most Jimaku requests per minute.</summary>
    public int RequestsPerMinute { get; set; }

    /// <summary>Where the mapping file comes from.</summary>
    public string MappingsUrl { get; set; } = string.Empty;

    /// <summary>Hours before the mapping file is downloaded again.</summary>
    public int MappingsRefreshHours { get; set; }

    /// <summary>Use Shoko's AniList links first.</summary>
    public bool UseShokoLinks { get; set; }
}

/// <summary>New settings; an empty key keeps the saved one, a missing value keeps its setting.</summary>
public sealed class JimakuSettingsUpdate
{
    /// <summary>Look for subtitles on import and moves; null keeps it.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Only log what would be written; null keeps it.</summary>
    public bool? DryRun { get; set; }

    /// <summary>The API key, or empty to keep.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Skip files with an embedded Japanese text track; null keeps it.</summary>
    public bool? SkipIfEmbeddedJapanese { get; set; }

    /// <summary>Use ZIP archives when there is no single file; null keeps it.</summary>
    public bool? UseArchives { get; set; }

    /// <summary>Whether orphaned subtitles are cleaned up after a day.</summary>
    public bool? CleanUpOrphans { get; set; }

    /// <summary>Formats, best first; empty keeps them.</summary>
    public string? PreferredFormats { get; set; }

    /// <summary>AniDB anime IDs never to fetch for; null keeps the list.</summary>
    public List<int>? ExcludedSeries { get; set; }

    /// <summary>AniDB anime IDs fetched for even with an embedded Japanese track; null keeps the list.</summary>
    public List<int>? AlwaysFetchSeries { get; set; }

    /// <summary>The language tag; empty keeps it.</summary>
    public string? LanguageTag { get; set; }

    /// <summary>Seconds to wait after import; null keeps it.</summary>
    public int? SettleSeconds { get; set; }

    /// <summary>Jimaku requests per minute; null keeps it.</summary>
    public int? RequestsPerMinute { get; set; }

    /// <summary>The mapping file's address; empty keeps it.</summary>
    public string? MappingsUrl { get; set; }

    /// <summary>Hours before the mapping file is refreshed; null keeps it.</summary>
    public int? MappingsRefreshHours { get; set; }

    /// <summary>Use Shoko's AniList links first; null keeps it.</summary>
    public bool? UseShokoLinks { get; set; }
}

/// <summary>A message for the page.</summary>
/// <param name="Message">The text.</param>
public sealed record SettingsMessage(string Message);

/// <summary>The last scan's state.</summary>
public sealed class ScanView
{
    /// <summary>none, running, finished, stopped or interrupted (Shoko stopped during it).</summary>
    public string State { get; set; } = "none";

    /// <summary>When it started.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>Whether it was a dry run.</summary>
    public bool DryRun { get; set; }

    /// <summary>Videos queued.</summary>
    public int Total { get; set; }

    /// <summary>Videos handled so far.</summary>
    public int Done { get; set; }
}

/// <summary>The report for the page.</summary>
public sealed class ReportView
{
    /// <summary>The last scan.</summary>
    public ScanView Scan { get; set; } = new();

    /// <summary>Videos of a scan or re-check still waiting.</summary>
    public int Pending { get; set; }

    /// <summary>Videos by <see cref="ReportStatus"/>, from the last scan and later re-checks.</summary>
    public Dictionary<string, int> Counts { get; set; } = [];

    /// <summary>Skipped videos by <see cref="SkipReason"/>.</summary>
    public Dictionary<string, int> SkipCounts { get; set; } = [];

    /// <summary>The per-series rows, when asked for.</summary>
    public List<SeriesRow>? Series { get; set; }
}
