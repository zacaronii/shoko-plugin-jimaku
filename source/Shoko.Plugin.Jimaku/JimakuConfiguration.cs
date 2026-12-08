// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.UI.Attributes;
using Shoko.Abstractions.UI.Enums;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The plugin's settings, shown under the plugin in Shoko's settings.
/// </summary>
[Display(Name = "Jimaku Subtitles", Description = "Fetches Japanese subtitles from jimaku.cc for episode files that have none, and writes them next to the video. Needs a Jimaku API key (free account, Account page on jimaku.cc). Dry run is on until you turn it off: the log then says what would be written, and where.")]
public class JimakuConfiguration : IPluginConfiguration
{
    /// <summary>
    /// Whether new and moved files are handled at all.
    /// </summary>
    [Display(Name = "Enabled", Description = "Look for subtitles when Shoko recognises a file or moves it. Off: nothing happens except what the buttons below start.")]
    [DefaultValue(false)]
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// The Jimaku API key. Masked by Shoko.
    /// </summary>
    [Display(Name = "Jimaku API key", Description = "From your account page on jimaku.cc (a free account). Without one nothing is fetched.")]
    [PasswordPropertyText]
    public string? ApiKey { get; set; }

    /// <summary>
    /// When set, Jimaku is searched and what would be written is logged, but
    /// nothing is downloaded or written.
    /// </summary>
    [Display(Name = "Dry run", Description = "Search Jimaku and log which file would be written where, without downloading or writing anything.")]
    [DefaultValue(true)]
    public bool DryRun { get; set; } = true;

    /// <summary>
    /// The subtitle formats to fetch, best first.
    /// </summary>
    [Display(Name = "Preferred formats", Description = "Subtitle formats to fetch, best first, separated by commas. Only ass, ssa and srt are understood.")]
    [DefaultValue(DefaultFormats)]
    public string PreferredFormats { get; set; } = DefaultFormats;

    /// <summary>
    /// Whether a file with an embedded Japanese text track is skipped.
    /// </summary>
    [Display(Name = "Skip files with an embedded Japanese track", Description = "When Shoko's media info shows a Japanese text subtitle track inside the file, fetch nothing for it. Picture-based tracks (PGS, VobSub) do not count. In MKV files a sample of the track's lines is read first: a track labelled Japanese whose text is not (or whose title says English) does not count either.")]
    [DefaultValue(true)]
    public bool SkipIfEmbeddedJapanese { get; set; } = true;

    /// <summary>
    /// Whether ZIP archives on Jimaku are opened to find the episode.
    /// </summary>
    [Display(Name = "Use ZIP archives", Description = "When there is no single file for the episode, download a ZIP archive from the entry and take the episode's file out of it. 7z and RAR archives are never used.")]
    [DefaultValue(true)]
    public bool UseArchives { get; set; } = true;

    /// <summary>
    /// Whether orphaned subtitles the plugin wrote are deleted once they have been orphaned for a day.
    /// </summary>
    [Display(Name = "Clean up orphaned subtitles", Description = "A subtitle the plugin wrote whose video Shoko no longer has (a deleted duplicate, say), or whose video's other files all have their own, is deleted once it has been orphaned for a day: only if it is still exactly as written and its folder can be reached. Follows Dry run. The video's other copies of the episode are checked for a subtitle as soon as Shoko reports the file removed.")]
    [DefaultValue(true)]
    public bool CleanUpOrphans { get; set; } = true;

    /// <summary>
    /// AniDB anime IDs never to fetch for.
    /// </summary>
    [Display(Name = "Never fetch for these series", Description = "AniDB anime IDs. Their videos are skipped with the reason \"excluded\". Easiest to change from the plugin's page.")]
    public List<int> ExcludedSeries { get; set; } = [];

    /// <summary>
    /// AniDB anime IDs fetched for even when the file has an embedded
    /// Japanese track.
    /// </summary>
    [Display(Name = "Always fetch, even with an embedded Japanese track", Description = "AniDB anime IDs. Their videos are looked up on Jimaku even when Shoko's media info shows a Japanese text track inside the file, for releases whose English track is labelled Japanese. Easiest to set with the report's Fetch anyway button.")]
    public List<int> AlwaysFetchSeries { get; set; } = [];

    /// <summary>
    /// The language tag put in the sidecar name.
    /// </summary>
    [Display(Name = "Language tag", Description = "Goes between the video's name and the extension: video.ja.ass. Jellyfin and Shokofin read ja, jpn or jp as Japanese.")]
    [DefaultValue(DefaultLanguageTag)]
    [RegularExpression("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")]
    public string LanguageTag { get; set; } = DefaultLanguageTag;

    /// <summary>
    /// How long to wait after the last event for a video before handling it,
    /// so the renamer's move has finished first.
    /// </summary>
    [Display(Name = "Wait after import (seconds)", Description = "A recognised file is handled this long after the last event for it, so Shoko's renamer has moved it first. A file still sitting in a drop source folder waits longer.")]
    [Range(10, 3600)]
    [DefaultValue(DefaultSettleSeconds)]
    public int SettleSeconds { get; set; } = DefaultSettleSeconds;

    /// <summary>
    /// The most Jimaku requests per minute.
    /// </summary>
    [Display(Name = "Jimaku requests per minute", Description = "Jimaku allows 25 API requests a minute per address. Downloads are paced by the same limit.")]
    [Range(1, 25)]
    [DefaultValue(DefaultRequestsPerMinute)]
    public int RequestsPerMinute { get; set; } = DefaultRequestsPerMinute;

    /// <summary>
    /// Where the AniDB to AniList mapping file is downloaded from.
    /// </summary>
    [SectionName("AniList")]
    [Display(Name = "Mappings URL", Description = "The anibridge-mappings file used to find the AniList entry of an AniDB anime when Shoko has no AniList link for it. Plain JSON (mappings.json or mappings.min.json).")]
    [DefaultValue(DefaultMappingsUrl)]
    public string MappingsUrl { get; set; } = DefaultMappingsUrl;

    /// <summary>
    /// How old the cached mapping file may get before it is downloaded again.
    /// </summary>
    [SectionName("AniList")]
    [Display(Name = "Refresh mappings after (hours)", Description = "The cached mapping file is downloaded again once it is this old. When a download fails the cached file is kept.")]
    [Range(1, 24 * 30)]
    [DefaultValue(DefaultMappingsRefreshHours)]
    public int MappingsRefreshHours { get; set; } = DefaultMappingsRefreshHours;

    /// <summary>
    /// Whether Shoko's own AniList links are used before the mapping file.
    /// </summary>
    [SectionName("AniList")]
    [Display(Name = "Use Shoko's AniList links", Description = "When the AniList metadata plugin has linked a series to AniList, use that link first.")]
    [DefaultValue(true)]
    public bool UseShokoLinks { get; set; } = true;

    /// <summary>
    /// Queues every recognised video in the library, at the configured pace.
    /// </summary>
    [Display(Name = "Scan whole library")]
    [CustomAction(Theme = DisplayColorTheme.Primary, SectionName = "Library")]
    public ConfigurationActionResult ScanLibrary(ConfigurationActionContext<JimakuConfiguration> context)
        => Run(context, "start the library scan", () =>
        {
            var queue = context.PluginManager.GetRequiredService<SubtitleQueue>();
            var (queued, dryRun) = queue.StartBackfill();
            return queued < 0
                ? new("A library scan is already running. Stop it first to start again.", DisplayColorTheme.Warning)
                : new(dryRun
                    ? $"Queued {queued} videos. Dry run is on (as saved): the log lists what would be written, and nothing is downloaded."
                    : $"Queued {queued} videos. Dry run is off (as saved): subtitles are written.", DisplayColorTheme.Primary);
        });

    /// <summary>
    /// Stops a running library scan.
    /// </summary>
    [Display(Name = "Stop library scan")]
    [CustomAction(Theme = DisplayColorTheme.Default, SectionName = "Library")]
    public ConfigurationActionResult StopScan(ConfigurationActionContext<JimakuConfiguration> context)
        => Run(context, "stop the library scan", () =>
        {
            var dropped = context.PluginManager.GetRequiredService<SubtitleQueue>().StopBackfill();
            return new($"Stopped. {dropped} queued videos were dropped.", DisplayColorTheme.Primary);
        });

    /// <summary>
    /// Deletes every subtitle file the plugin wrote that is still unchanged.
    /// </summary>
    [Display(Name = "Undo all written subtitles")]
    [CustomAction(Theme = DisplayColorTheme.Danger, SectionName = "Library")]
    public ConfigurationActionResult UndoAll(ConfigurationActionContext<JimakuConfiguration> context)
        => Run(context, "undo the written subtitles", () =>
        {
            var result = context.PluginManager.GetRequiredService<SidecarRecords>().UndoAll();
            var text = $"Deleted {result.Deleted} subtitle files the plugin wrote.";
            if (result.Changed > 0)
                text += $" Kept {result.Changed} that were changed since (listed in the log).";
            if (result.Missing > 0)
                text += $" {result.Missing} were already gone.";
            return new(text, result.Changed > 0 ? DisplayColorTheme.Warning : DisplayColorTheme.Primary);
        });

    private static ConfigurationActionResult Run(ConfigurationActionContext<JimakuConfiguration> context, string what, Func<ConfigurationActionResult> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            context.Logger.LogError(ex, "Unable to {What}.", what);
            return new($"Unable to {what}; see the log.", DisplayColorTheme.Danger);
        }
    }

    internal const string DefaultFormats = "ass,srt";

    internal const string DefaultLanguageTag = "ja";

    internal const int DefaultSettleSeconds = 120;

    internal const int DefaultRequestsPerMinute = 20;

    internal const string DefaultMappingsUrl = "https://github.com/anibridge/anibridge-mappings/releases/download/v3/mappings.min.json";

    internal const int DefaultMappingsRefreshHours = 24;

    /// <summary>
    /// The preferred formats as lower-case extensions without the dot, best
    /// first; the default when none is understood.
    /// </summary>
    internal IReadOnlyList<string> Formats
    {
        get
        {
            var formats = (PreferredFormats ?? string.Empty)
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => f.TrimStart('.').ToLowerInvariant())
                .Where(f => f is "ass" or "ssa" or "srt")
                .Distinct()
                .ToList();
            return formats.Count > 0 ? formats : ["ass", "srt"];
        }
    }

    /// <summary>
    /// The language tag to use, the default when the setting is not a tag.
    /// </summary>
    internal string Tag
        => !string.IsNullOrWhiteSpace(LanguageTag) && System.Text.RegularExpressions.Regex.IsMatch(LanguageTag.Trim(), "^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")
            ? LanguageTag.Trim()
            : DefaultLanguageTag;
}
