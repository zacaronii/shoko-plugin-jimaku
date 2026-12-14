// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using Shoko.Abstractions.Config;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The page's report and per-series actions: builds the report from the
/// last scan and the list of written subtitles, undoes one series, and keeps
/// the never-fetch and always-fetch lists.
/// </summary>
public sealed class ReportService
{
    private readonly ReportStore _store;

    private readonly SidecarRecords _records;

    private readonly ILibraryLookup? _lookup;

    private readonly Func<JimakuConfiguration> _config;

    private readonly Func<JimakuConfiguration, bool> _save;

    /// <summary>Constructed by Shoko through dependency injection.</summary>
    public ReportService(ReportStore store, SidecarRecords records, ILibraryLookup lookup, ConfigurationProvider<JimakuConfiguration> configuration)
        : this(store, records, lookup, () => configuration.Load(copy: true), c => configuration.Save(c))
    {
    }

    internal ReportService(ReportStore store, SidecarRecords records, ILibraryLookup? lookup, Func<JimakuConfiguration> config, Func<JimakuConfiguration, bool> save)
    {
        _store = store;
        _records = records;
        _lookup = lookup;
        _config = config;
        _save = save;
    }

    /// <summary>The last scan (a copy) and the per-series rows.</summary>
    public (ScanRecord? Scan, List<SeriesRow> Series) Build()
    {
        var scan = _store.Snapshot();
        var config = _config();
        return (scan, SeriesReport.Build(scan, _records.All, config.ExcludedSeries ?? [], _lookup, config.AlwaysFetchSeries ?? []));
    }

    /// <summary>
    /// Deletes the subtitle files the plugin wrote for one series that are
    /// still exactly as written; changed files are kept, other series are
    /// left alone.
    /// </summary>
    public UndoResult UndoSeries(int anidbAnimeID)
    {
        var cache = new Dictionary<int, VideoSeries?>();
        int SeriesOf(SidecarRecord r)
        {
            if (r.AnidbAnimeID > 0)
                return r.AnidbAnimeID;
            if (!cache.TryGetValue(r.VideoID, out var series))
                cache[r.VideoID] = series = _lookup?.SeriesOfVideo(r.VideoID);
            return series?.IsFor(r) is true ? series.AnidbAnimeID : 0;
        }

        var removed = new HashSet<int>();
        var result = _records.UndoWhere(r => SeriesOf(r) == anidbAnimeID, removed);
        _store.MarkUndone(i => removed.Contains(i.VideoID));
        return result;
    }

    /// <summary>
    /// Deletes every subtitle file the plugin wrote that is still exactly as
    /// written, and updates the report.
    /// </summary>
    public UndoResult UndoAll()
    {
        var removed = new HashSet<int>();
        var result = _records.UndoAll(removed);
        _store.MarkUndone(i => removed.Contains(i.VideoID));
        return result;
    }

    /// <summary>Puts a series on, or takes it off, the never-fetch list. Answers whether it was saved.</summary>
    public bool SetExcluded(int anidbAnimeID, bool excluded)
        => SetListed(c => c.ExcludedSeries, (c, list) => c.ExcludedSeries = list, anidbAnimeID, excluded);

    /// <summary>
    /// Puts a series on, or takes it off, the always-fetch list (fetched for
    /// even with an embedded Japanese track). Answers whether it was saved.
    /// </summary>
    public bool SetAlwaysFetch(int anidbAnimeID, bool alwaysFetch)
        => SetListed(c => c.AlwaysFetchSeries, (c, list) => c.AlwaysFetchSeries = list, anidbAnimeID, alwaysFetch);

    private bool SetListed(Func<JimakuConfiguration, List<int>?> get, Action<JimakuConfiguration, List<int>> set, int anidbAnimeID, bool listed)
    {
        var c = _config();
        var list = new SortedSet<int>((get(c) ?? []).Where(id => id > 0));
        if (listed ? !list.Add(anidbAnimeID) : !list.Remove(anidbAnimeID))
            return true;
        set(c, [.. list]);
        return _save(c);
    }
}
