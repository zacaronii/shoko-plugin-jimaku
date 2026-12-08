// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Shoko.Plugin.Jimaku;

/// <summary>The plugin's page; it signs in with the Web UI's stored API key.</summary>
[ApiController]
[AllowAnonymous]
[Route("plugin/jimaku")]
public class SettingsPageController : ControllerBase
{
    /// <summary>The page.</summary>
    [HttpGet("settings")]
    public ContentResult Page()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
        return Content(Html, "text/html; charset=utf-8");
    }

    internal const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Jimaku subtitles</title>
        <style>
          :root { color-scheme: light dark; --bg: #f6f7f9; --fg: #1d2129; --muted: #5d6573; --card: #fff; --line: #d9dde3; --accent: #2b6cb0; --ok: #23824a; --warn: #9a6700; --bad: #b42318; }
          @media (prefers-color-scheme: dark) { :root { --bg: #16181d; --fg: #e6e8eb; --muted: #9aa3ae; --card: #1f2229; --line: #343944; --accent: #63a4ff; --ok: #4cc27a; --warn: #d4a72c; --bad: #ff7b72; } }
          body { margin: 0; background: var(--bg); color: var(--fg); font: 15px/1.5 system-ui, sans-serif; }
          main { max-width: 900px; margin: 0 auto; padding: 24px 16px; }
          h1 { font-size: 1.4em; margin: 0 0 4px; } h2 { font-size: 1.1em; margin: 0 0 8px; }
          .card { background: var(--card); border: 1px solid var(--line); border-radius: 8px; padding: 16px; margin: 12px 0; }
          .muted { color: var(--muted); } .ok { color: var(--ok); } .warn { color: var(--warn); } .bad { color: var(--bad); }
          button { font: inherit; padding: 6px 14px; border-radius: 6px; border: 1px solid var(--line); background: var(--card); color: var(--fg); cursor: pointer; margin: 4px 8px 4px 0; }
          button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
          button.danger { border-color: var(--bad); color: var(--bad); }
          button.small { padding: 2px 10px; font-size: 0.9em; }
          button:disabled { opacity: 0.45; cursor: not-allowed; }
          .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 4px 24px; }
          label.check { display: block; margin: 4px 0; }
          label.field { display: block; margin: 8px 0; } label.field span { display: block; margin-bottom: 2px; }
          label.field small, label.check small { display: block; color: var(--muted); }
          input[type=text], input[type=password], input[type=number], input[type=search], textarea { width: 100%; box-sizing: border-box; font: inherit; padding: 5px 8px; border-radius: 6px; border: 1px solid var(--line); background: var(--bg); color: var(--fg); }
          textarea { min-height: 2.6em; }
          details > summary { cursor: pointer; }
          #settingsBox > summary, #reportBox > summary { margin: 4px 0; }
          details.more { border: 1px solid var(--line); border-radius: 6px; margin: 12px 0; padding: 4px 12px; }
          details.more[open] { padding-bottom: 8px; }
          .series { border-top: 1px solid var(--line); padding: 3px 0; }
          .series:first-child { border-top: 0; }
          .series > summary { padding: 2px 0; } .series > summary strong { font-weight: 600; }
          .series .chip { font-size: 0.78em; padding: 0 6px; margin-left: 4px; }
          .series .body { padding: 2px 0 8px 18px; }
          .chip { display: inline-block; font-size: 0.85em; padding: 0 8px; border-radius: 10px; border: 1px solid var(--line); margin-left: 6px; }
          .chip.written { border-color: var(--ok); color: var(--ok); } .chip.would-write { border-color: var(--accent); color: var(--accent); }
          .chip.failed { border-color: var(--bad); color: var(--bad); } .chip.not-found, .chip.excluded { border-color: var(--warn); color: var(--warn); }
          .tools { display: flex; flex-wrap: wrap; gap: 6px 12px; align-items: center; margin: 8px 0; }
          .tools input[type=search] { width: auto; flex: 1 1 200px; }
          #kinds { display: flex; flex-wrap: wrap; gap: 6px; }
          #kinds button { margin: 0; padding: 2px 10px; border-radius: 12px; font-size: 0.9em; }
          #kinds button[aria-pressed=true] { background: var(--accent); border-color: var(--accent); color: #fff; }
          .confirm { border: 1px solid var(--bad); border-radius: 6px; padding: 4px 12px; margin: 6px 0; }
          .confirm p { margin: 6px 0; }
          table { border-collapse: collapse; width: 100%; font-size: 0.93em; margin-top: 6px; }
          td { padding: 3px 6px; vertical-align: top; border-top: 1px solid var(--line); }
          td.ep { white-space: nowrap; font-weight: 600; width: 3em; } td.st { white-space: nowrap; width: 8em; }
          td.file { word-break: break-all; }
          .bar { height: 6px; background: var(--line); border-radius: 3px; overflow: hidden; margin: 6px 0; }
          .bar > div { height: 100%; background: var(--accent); width: 0; }
        </style>
        </head>
        <body>
        <main>
          <h1>Jimaku subtitles</h1>
          <p class="muted">Fetches Japanese subtitles from <a href="https://jimaku.cc" target="_blank" rel="noopener noreferrer">jimaku.cc</a> for episodes that have none and writes them next to the video. Never overwrites a file.</p>
          <p id="status" class="muted">Loading…</p>

          <div class="card" id="library" hidden>
            <h2>Library</h2>
            <p id="mode"></p>
            <button type="button" id="scan" class="primary">Scan whole library</button>
            <button type="button" id="stop">Stop scan</button>
            <button type="button" id="undo" class="danger">Undo all written subtitles</button>
            <div id="undoConfirm" class="confirm" hidden><p>Delete every subtitle file this plugin wrote that is still unchanged? Files changed since, and your own files, are kept. The next scan fetches them again unless the series are excluded.</p><button type="button" id="undoYes" class="danger">Yes, delete them</button><button type="button" id="undoNo">Cancel</button></div>
            <div class="bar" id="barBox" hidden><div id="bar"></div></div>
            <p id="result" class="muted"></p>
            <h3>Subtitle names</h3>
            <p class="muted">When another tool renamed videos after their subtitles were written, the subtitles no longer match. Check lists, per subtitle the plugin wrote, whether its video moved; Repair renames those subtitles to the video's new name. Nothing is deleted or overwritten, and your own subtitle files are never touched.</p>
            <button type="button" id="repairCheck">Check subtitle names (dry run)</button>
            <button type="button" id="repair">Repair subtitle names</button>
            <div id="repairConfirm" class="confirm" hidden><p>Rename the subtitles this plugin wrote whose video was renamed, to match the video? A file already at a new name is never overwritten.</p><button type="button" id="repairYes" class="primary">Yes, rename them</button><button type="button" id="repairNo">Cancel</button></div>
            <p id="repairSummary" class="muted"></p>
            <table id="repairList"></table>
          </div>

          <form class="card" id="settings" hidden>
            <details id="settingsBox" open>
            <summary><strong>Settings</strong> <span id="settingsSummary" class="muted"></span></summary>
            <label class="field"><span>Jimaku API key (<a href="https://jimaku.cc/account" target="_blank" rel="noopener noreferrer">get one on your jimaku.cc account page</a>)</span><input id="apiKey" type="password" autocomplete="new-password"></label>
            <div class="grid">
              <div>
                <label class="check"><input type="checkbox" id="enabled"> Look for subtitles when Shoko imports or moves a file</label>
                <label class="check"><input type="checkbox" id="dryRun"> Dry run: only list what would be written</label>
              </div>
              <div>
                <label class="check"><input type="checkbox" id="skipEmbedded"> Skip files that already have a Japanese text track inside</label>
                <label class="check"><input type="checkbox" id="useArchives"> Use ZIP archives when there is no single file</label>
                <label class="check"><input type="checkbox" id="cleanupOrphans"> Clean up orphaned subtitles after a day (e.g. ones left by a deleted duplicate)</label>
              </div>
            </div>
            <label class="field"><span>Formats, best first</span><input id="formats" type="text" autocomplete="off"></label>
            <label class="field"><span>Never fetch for these series (AniDB anime IDs; also set from the report's rows)</span><textarea id="excluded" placeholder="e.g. 7729, 10407"></textarea></label>
            <label class="field"><span>Always fetch, even with an embedded Japanese track (AniDB anime IDs; also set with the report's Fetch anyway button)</span><textarea id="alwaysFetch" placeholder="e.g. 7729, 10407"></textarea></label>
            <details class="more">
              <summary>More</summary>
              <div class="grid">
                <label class="field"><span>Language tag</span><input id="languageTag" type="text" autocomplete="off"><small>Goes in the file name: video.ja.ass. Jellyfin and Shokofin read ja, jpn or jp as Japanese.</small></label>
                <label class="field"><span>Wait after import (seconds)</span><input id="settleSeconds" type="number" min="10" max="3600"><small>A new file is handled this long after Shoko's last event for it, so the renamer has moved it first.</small></label>
                <label class="field"><span>Jimaku requests per minute</span><input id="requestsPerMinute" type="number" min="1" max="25"><small>Jimaku allows 25 a minute per address; downloads count too.</small></label>
                <label class="field"><span>Refresh mappings after (hours)</span><input id="mappingsRefreshHours" type="number" min="1" max="720"><small>How old the cached AniDB-to-AniList mapping file may get before it is downloaded again.</small></label>
              </div>
              <label class="field"><span>Mappings URL</span><input id="mappingsUrl" type="text" autocomplete="off"><small>The anibridge-mappings file (plain JSON) used to find a series' AniList entry when Shoko has no AniList link for it.</small></label>
              <label class="check"><input type="checkbox" id="useShokoLinks"> Use Shoko's AniList links first<small>When the AniList metadata plugin has linked a series, that link wins over the mapping file.</small></label>
            </details>
            <button type="submit" class="primary">Save</button> <span id="saved" class="ok" hidden>Saved.</span>
            </details>
          </form>

          <div class="card" id="reportCard" hidden>
            <h2>Report</h2>
            <p id="lastScan"></p>
            <p id="reportSummary" class="muted"></p>
            <details id="reportBox">
              <summary><strong>Per series</strong> <span id="reportCount" class="muted"></span></summary>
              <div class="tools">
                <input type="search" id="filter" placeholder="Filter by name" autocomplete="off" aria-label="Filter series by name">
                <div id="kinds" role="group" aria-label="Show only"></div>
              </div>
              <p id="shown" class="muted"></p>
              <div id="report"></div>
            </details>
          </div>
          <p id="error" class="bad" hidden></p>
        </main>
        <script>
        (function () {
          "use strict";
          var base = "../../api/plugin/jimaku/settings";
          function apiKey() {
            var q = new URLSearchParams(location.search).get("apikey");
            if (q) { try { history.replaceState(null, "", location.pathname); } catch (e) {} return q; }
            try { var s = JSON.parse(sessionStorage.getItem("state") || "{}"); if (s.apiSession && s.apiSession.apikey) return s.apiSession.apikey; } catch (e) {}
            try { var l = JSON.parse(localStorage.getItem("apiSession") || "{}"); if (l.apikey) return l.apikey; } catch (e) {}
            return null;
          }
          var key = apiKey();
          function $(id) { return document.getElementById(id); }
          function g(o, k) { if (!o) return undefined; return o[k] !== undefined ? o[k] : o[k.charAt(0).toLowerCase() + k.slice(1)]; }
          function el(tag, text, cls) { var e = document.createElement(tag); if (text !== undefined && text !== null) e.textContent = text; if (cls) e.className = cls; return e; }
          function fail(m) { var e = $("error"); e.textContent = m || ""; e.hidden = !m; }
          function req(method, path, body) {
            var o = { method: method, headers: { "apikey": key, "Accept": "application/json" }, credentials: "same-origin" };
            if (body !== undefined) { o.headers["Content-Type"] = "application/json"; o.body = JSON.stringify(body); }
            return fetch(base + path, o).then(function (r) {
              if (r.status === 401) throw new Error("Shoko did not accept the sign-in. Open this page from Shoko's Web UI while signed in.");
              if (r.status === 403) throw new Error("Only Shoko admins can use this page.");
              if (r.status === 204) return null;
              return r.json().then(function (b) { if (!r.ok) throw new Error(g(b, "Message") || ("HTTP " + r.status)); return b; });
            });
          }
          function ids(text) { return (text || "").split(/[^0-9]+/).filter(Boolean).map(Number).filter(function (n) { return n > 0; }); }
          function when(iso) { return iso ? new Date(iso).toLocaleString() : ""; }

          // Settings.
          var settings = null, settingsShownOnce = false;
          function fillSettings(s) {
            settings = s;
            $("enabled").checked = !!g(s, "Enabled"); $("dryRun").checked = !!g(s, "DryRun");
            $("skipEmbedded").checked = !!g(s, "SkipIfEmbeddedJapanese"); $("useArchives").checked = !!g(s, "UseArchives"); $("cleanupOrphans").checked = !!g(s, "CleanUpOrphans");
            $("formats").value = g(s, "PreferredFormats") || "";
            $("excluded").value = (g(s, "ExcludedSeries") || []).join(", ");
            $("alwaysFetch").value = (g(s, "AlwaysFetchSeries") || []).join(", ");
            $("languageTag").value = g(s, "LanguageTag") || "";
            $("settleSeconds").value = g(s, "SettleSeconds");
            $("requestsPerMinute").value = g(s, "RequestsPerMinute");
            $("mappingsUrl").value = g(s, "MappingsUrl") || "";
            $("mappingsRefreshHours").value = g(s, "MappingsRefreshHours");
            $("useShokoLinks").checked = !!g(s, "UseShokoLinks");
            var ready = !!g(s, "ApiKeySet");
            $("apiKey").value = ""; $("apiKey").placeholder = ready ? "saved (leave empty to keep)" : "";
            var excludedCount = (g(s, "ExcludedSeries") || []).length;
            $("settingsSummary").textContent = (g(s, "Enabled") ? "On" : "Off") + " · " + (g(s, "DryRun") ? "dry run" : "writing") + " · " +
              (ready ? "key saved" : "no key yet") + (excludedCount ? " · " + excludedCount + " excluded" : "") + " (click to change)";
            if (!settingsShownOnce) { $("settingsBox").open = !ready; settingsShownOnce = true; }
            $("status").textContent = "";
            $("status").appendChild(el("span", ready ? ("● API key saved. " + (g(s, "Enabled") ? (g(s, "DryRun") ? "On, in dry run." : "On: subtitles are written.") : "Off.")) : "○ No API key yet.", ready ? "ok" : "muted"));
            $("mode").textContent = "";
            $("mode").appendChild(el("strong", g(s, "DryRun") ? "Scans are dry runs: they list what would be written and write nothing." : "Scans write subtitles.", g(s, "DryRun") ? "ok" : "warn"));
            $("settings").hidden = false; $("library").hidden = !ready; $("reportCard").hidden = !ready;
          }
          function loadSettings() { return req("GET", "").then(fillSettings); }
          function num(id) { var v = $(id).value.trim(); return v === "" ? null : Number(v); }
          $("settings").addEventListener("submit", function (ev) {
            ev.preventDefault(); fail("");
            req("PUT", "", { Enabled: $("enabled").checked, DryRun: $("dryRun").checked, ApiKey: $("apiKey").value,
              SkipIfEmbeddedJapanese: $("skipEmbedded").checked, UseArchives: $("useArchives").checked, CleanUpOrphans: $("cleanupOrphans").checked, PreferredFormats: $("formats").value,
              ExcludedSeries: ids($("excluded").value), AlwaysFetchSeries: ids($("alwaysFetch").value), LanguageTag: $("languageTag").value, SettleSeconds: num("settleSeconds"),
              RequestsPerMinute: num("requestsPerMinute"), MappingsUrl: $("mappingsUrl").value, MappingsRefreshHours: num("mappingsRefreshHours"),
              UseShokoLinks: $("useShokoLinks").checked })
              .then(function () { $("saved").hidden = false; setTimeout(function () { $("saved").hidden = true; }, 2000); return loadSettings(); })
              .then(function () { return loadReport(true); })
              .catch(function (e) { fail(e.message); });
          });

          // Library buttons.
          function say(text) { $("result").textContent = text || ""; }
          $("scan").addEventListener("click", function () { fail(""); say("…"); req("POST", "/scan").then(function (b) { say(g(b, "Message")); return loadReport(true); }).catch(function (e) { say(""); fail(e.message); }); });
          $("stop").addEventListener("click", function () { fail(""); say("…"); req("POST", "/stop").then(function (b) { say(g(b, "Message")); return loadReport(true); }).catch(function (e) { say(""); fail(e.message); }); });
          // Shoko's frame does not allow dialogs, so confirmations are on the page.
          $("undo").addEventListener("click", function () { $("undoConfirm").hidden = false; $("undo").hidden = true; });
          $("undoNo").addEventListener("click", function () { $("undoConfirm").hidden = true; $("undo").hidden = false; });
          $("undoYes").addEventListener("click", function () {
            $("undoConfirm").hidden = true; $("undo").hidden = false; fail(""); say("…");
            req("POST", "/undo").then(function (b) { say(g(b, "Message")); return loadReport(true); }).catch(function (e) { say(""); fail(e.message); });
          });

          // Subtitle names.
          var repairLabels = { "repaired": "renamed", "cleaned": "cleaned up", "fine": "fine", "orphaned": "orphaned", "conflict": "conflict", "missing": "missing" };
          function renderRepair(r) {
            var list = $("repairList"); list.textContent = "";
            if (!r) { $("repairSummary").textContent = ""; return; }
            var counts = g(r, "Counts") || {}, dry = !!g(r, "DryRun"), parts = [];
            ["repaired", "cleaned", "conflict", "orphaned", "missing", "fine"].forEach(function (k) {
              var n = g(counts, k) || counts[k] || 0;
              if (n) parts.push(n + " " + (k === "repaired" && dry ? "to rename" : repairLabels[k]));
            });
            $("repairSummary").textContent = (dry ? "Check (dry run), " : "Repair, ") + when(g(r, "At")) + ": " + (parts.join(" · ") || "no subtitles written yet") + ".";
            (g(r, "Items") || []).filter(function (i) { return g(i, "Status") !== "fine"; }).forEach(function (i) {
              var tr = el("tr"), st = g(i, "Status");
              tr.appendChild(el("td", st === "repaired" && dry ? "to rename" : st === "cleaned" && dry ? "to clean up" : repairLabels[st] || st, "st " + (st === "conflict" || st === "orphaned" ? "warn" : st === "repaired" ? "ok" : "muted")));
              tr.appendChild(el("td", (g(i, "Title") || "video " + g(i, "VideoID")) + (g(i, "Episode") ? " " + g(i, "Episode") : ""), "ep"));
              tr.appendChild(el("td", g(i, "Path") + (g(i, "Target") ? " → " + g(i, "Target") : "") + " (" + g(i, "Reason") + ")", "file"));
              list.appendChild(tr);
            });
          }
          function runRepair(dry) {
            fail(""); $("repairSummary").textContent = "…";
            req("POST", "/repair?dryRun=" + dry).then(function (r) { renderRepair(r); return dry ? null : loadReport(true); }).catch(function (e) { $("repairSummary").textContent = ""; fail(e.message); });
          }
          $("repairCheck").addEventListener("click", function () { runRepair(true); });
          $("repair").addEventListener("click", function () { $("repairConfirm").hidden = false; $("repair").hidden = true; });
          $("repairNo").addEventListener("click", function () { $("repairConfirm").hidden = true; $("repair").hidden = false; });
          $("repairYes").addEventListener("click", function () { $("repairConfirm").hidden = true; $("repair").hidden = false; runRepair(false); });

          // Report.
          var statuses = [["failed", "failed"], ["not-found", "not on Jimaku"], ["skipped", "skipped"], ["written", "written"], ["would-write", "would write"], ["has-japanese", "already had one"]];
          var labels = {}; statuses.forEach(function (s) { labels[s[0]] = s[1]; });
          var skipLabels = { "excluded": "excluded", "special": "special", "multi-episode": "several episodes in one file", "embedded": "embedded Japanese track", "waiting": "waiting for Shoko's move", "not-linked": "not linked to an episode", "other": "other" };
          var view = null, rows = [], shownKind = "all", openSeries = {}, confirmSeries = null, rowMessages = {}, timer = null, lastRowsAt = 0;
          function countsText(counts, skips) {
            var parts = [];
            statuses.forEach(function (s) {
              var n = g(counts, s[0]) || counts[s[0]] || 0;
              if (!n) return;
              var t = n + " " + labels[s[0]];
              if (s[0] === "skipped") {
                var why = Object.keys(skips || {}).sort(function (a, b) { return skips[b] - skips[a]; }).map(function (k) { return (skipLabels[k] || k) + " " + skips[k]; });
                if (why.length) t += " (" + why.join(", ") + ")";
              }
              parts.push(t);
            });
            return parts.join(" · ");
          }
          function renderScan(v) {
            var scan = g(v, "Scan") || {}, state = g(scan, "State"), dry = g(scan, "DryRun") ? "dry run" : "live";
            var total = g(scan, "Total") || 0, done = g(scan, "Done") || 0, running = state === "running";
            var text = { none: "No library scan yet.",
              running: "Scan running (" + dry + "), started " + when(g(scan, "StartedAt")) + ": " + done + " of " + total + " videos handled.",
              finished: "Last scan: " + when(g(scan, "FinishedAt")) + ", " + dry + ", " + total + " videos.",
              stopped: "Last scan: " + when(g(scan, "FinishedAt")) + ", " + dry + ", stopped after " + (g(v, "Counts") ? sum(g(v, "Counts")) : 0) + " of " + total + " videos.",
              interrupted: "Last scan: started " + when(g(scan, "StartedAt")) + ", " + dry + "; Shoko stopped before it ended." }[state] || "";
            var pending = g(v, "Pending") || 0;
            if (!running && pending) text += " Re-checking: " + pending + " videos to go.";
            $("lastScan").textContent = text;
            $("reportSummary").textContent = countsText(g(v, "Counts") || {}, g(v, "SkipCounts") || {});
            $("barBox").hidden = !running; $("bar").style.width = total ? Math.round(100 * done / total) + "%" : "10%";
            $("scan").disabled = running; $("stop").disabled = !running;
            return running || pending > 0;
          }
          function sum(o) { var n = 0; Object.keys(o).forEach(function (k) { n += o[k]; }); return n; }
          function rowCounts(r) {
            var n = {};
            (g(r, "Episodes") || []).forEach(function (e) { var s = g(e, "Status"); n[s] = (n[s] || 0) + 1; });
            return n;
          }
          function rank(n) { return n.failed ? 0 : n["not-found"] ? 1 : n.skipped ? 2 : 3; }
          function renderReport() {
            var totals = {}, excludedCount = 0;
            var all = rows.map(function (r) {
              var n = rowCounts(r);
              Object.keys(n).forEach(function (k) { totals[k] = (totals[k] || 0) + n[k]; });
              if (g(r, "Excluded")) excludedCount++;
              var embedded = (g(r, "Episodes") || []).some(function (e) { return g(e, "Skip") === "embedded"; });
              return { r: r, n: n, title: String(g(r, "Title") || ""), rank: rank(n), excluded: !!g(r, "Excluded"), alwaysFetch: !!g(r, "AlwaysFetch"), embedded: embedded };
            });
            if (shownKind !== "all" && !(shownKind === "excluded" ? excludedCount : totals[shownKind])) shownKind = "all";
            var bar = $("kinds"); bar.textContent = "";
            function chip(k, text) {
              var b = el("button", text); b.type = "button"; b.setAttribute("aria-pressed", String(shownKind === k));
              b.addEventListener("click", function () { shownKind = k; renderReport(); });
              bar.appendChild(b);
            }
            chip("all", "all " + rows.length + " series");
            statuses.forEach(function (s) { if (totals[s[0]]) chip(s[0], labels[s[0]] + " " + totals[s[0]]); });
            if (excludedCount) chip("excluded", "excluded " + excludedCount + " series");
            var q = $("filter").value.trim().toLowerCase();
            var shown = all.filter(function (x) {
              return (shownKind === "all" || (shownKind === "excluded" ? x.excluded : x.n[shownKind])) && (!q || x.title.toLowerCase().indexOf(q) >= 0);
            });
            shown.sort(function (a, b) { return a.rank - b.rank || a.title.localeCompare(b.title); });
            var box = $("report"); box.textContent = "";
            shown.forEach(function (x) { box.appendChild(seriesRow(x)); });
            $("shown").textContent = rows.length ? "Showing " + shown.length + " of " + rows.length + " series" + (shown.length && shown[0].rank < 3 ? "; problems (failed, not on Jimaku, skipped) first." : ".") : "";
            $("reportCount").textContent = rows.length ? rows.length + " series (click to open)" : "nothing yet: scan the library";
          }
          function seriesRow(x) {
            var r = x.r, id = g(r, "AnidbAnimeID"), key = String(id), eps = g(r, "Episodes") || [];
            var d = el("details", null, "series");
            d.open = !!openSeries[key];
            d.addEventListener("toggle", function () { if (d.open) openSeries[key] = true; else delete openSeries[key]; });
            var s = el("summary");
            s.appendChild(el("strong", x.title));
            statuses.forEach(function (st) { if (x.n[st[0]]) s.appendChild(el("span", x.n[st[0]] + " " + labels[st[0]], "chip " + st[0])); });
            if (x.excluded) s.appendChild(el("span", "excluded", "chip excluded"));
            if (x.alwaysFetch) s.appendChild(el("span", "fetch anyway", "chip"));
            d.appendChild(s);
            var body = el("div", null, "body");
            if (id > 0) {
              var links = el("p", null, "muted");
              var a = el("a", "AniDB " + id); a.href = "https://anidb.net/anime/" + id; a.target = "_blank"; a.rel = "noopener noreferrer";
              links.appendChild(a);
              var files = g(r, "PluginFiles") || 0;
              links.appendChild(document.createTextNode(" · " + (files ? files + " subtitle file" + (files === 1 ? "" : "s") + " written by this plugin" : "no files written by this plugin")));
              body.appendChild(links);
              var actions = el("div");
              var recheck = el("button", "Re-check this show", "small"); recheck.type = "button";
              recheck.addEventListener("click", function () { seriesAction(key, "/recheck"); });
              actions.appendChild(recheck);
              var undo = el("button", "Undo this show", "small danger"); undo.type = "button"; undo.disabled = !files;
              undo.addEventListener("click", function () { confirmSeries = key; renderReport(); });
              actions.appendChild(undo);
              var ex = el("button", x.excluded ? "Include again" : "Exclude (never fetch)", "small"); ex.type = "button";
              ex.addEventListener("click", function () { seriesAction(key, x.excluded ? "/include" : "/exclude", true); });
              actions.appendChild(ex);
              if (x.embedded || x.alwaysFetch) {
                var fa = el("button", x.alwaysFetch ? "Count embedded track again" : "Fetch anyway", "small"); fa.type = "button";
                fa.title = x.alwaysFetch ? "Skip this show's files that have an embedded Japanese track again." : "Ignore this show's embedded Japanese tracks (an English track labelled Japanese) and look on Jimaku now.";
                fa.addEventListener("click", function () { seriesAction(key, x.alwaysFetch ? "/respect-embedded" : "/fetch-anyway", true); });
                actions.appendChild(fa);
              }
              body.appendChild(actions);
              if (confirmSeries === key) {
                var c = el("div", null, "confirm");
                c.appendChild(el("p", "Delete the " + files + " subtitle file" + (files === 1 ? "" : "s") + " this plugin wrote for " + x.title + "? Files changed since are kept; other series are not touched. The next scan fetches them again unless you exclude the show."));
                var yes = el("button", "Yes, delete them", "small danger"); yes.type = "button";
                yes.addEventListener("click", function () { confirmSeries = null; seriesAction(key, "/undo"); });
                var no = el("button", "Cancel", "small"); no.type = "button";
                no.addEventListener("click", function () { confirmSeries = null; renderReport(); });
                c.appendChild(yes); c.appendChild(no);
                body.appendChild(c);
              }
              if (rowMessages[key]) body.appendChild(el("p", rowMessages[key].text, rowMessages[key].bad ? "bad" : "muted"));
            }
            if (eps.length) {
              var t = el("table");
              eps.forEach(function (e) {
                var tr = el("tr"), st = g(e, "Status"), skip = g(e, "Skip");
                tr.appendChild(el("td", g(e, "Episode") || "?", "ep"));
                var label = st === "skipped" ? "skipped: " + (skipLabels[skip] || skip || "other") : (labels[st] || st);
                if (st === "written" && g(e, "Earlier")) label = "written earlier";
                tr.appendChild(el("td", label, "st " + (st === "failed" ? "bad" : st === "written" ? "ok" : st === "not-found" ? "warn" : st === "would-write" ? "" : "muted")));
                var detail = g(e, "File") ? g(e, "File") + (st === "written" && g(e, "Earlier") ? " (" + g(e, "Reason") + ")" : "") : (g(e, "Reason") || "");
                if (g(e, "Note")) detail += (detail ? "; " : "") + g(e, "Note");
                tr.appendChild(el("td", detail, "file"));
                t.appendChild(tr);
              });
              body.appendChild(t);
            } else if (id > 0) {
              body.appendChild(el("p", "No videos of this series in the last scan.", "muted"));
            }
            d.appendChild(body);
            return d;
          }
          function seriesAction(key, path, settingsToo) {
            rowMessages[key] = { text: "…" }; renderReport(); fail("");
            req("POST", "/series/" + key + path).then(function (b) {
              rowMessages[key] = { text: g(b, "Message") };
              return (settingsToo ? loadSettings() : Promise.resolve()).then(function () { return loadReport(true); });
            }).catch(function (e) { rowMessages[key] = { text: e.message, bad: true }; renderReport(); });
          }
          // Polls while a scan or re-check runs: the counts every 3 s, the rows every 15 s and when it ends.
          var wasBusy = false;
          function loadReport(withRows) {
            var wantRows = withRows || $("reportBox").open && Date.now() - lastRowsAt > 15000;
            return req("GET", "/report" + (wantRows ? "" : "?rows=false")).then(function (v) {
              view = v;
              if (wantRows) { rows = g(v, "Series") || []; lastRowsAt = Date.now(); renderReport(); }
              var busy = renderScan(v);
              if (wasBusy && !busy && !wantRows) { wasBusy = false; return loadReport(true); }
              wasBusy = busy;
              if (busy && !timer) timer = setInterval(function () { loadReport(false).catch(function (e) { fail(e.message); }); }, 3000);
              if (!busy && timer) { clearInterval(timer); timer = null; }
            });
          }
          $("filter").addEventListener("input", renderReport);
          $("reportBox").addEventListener("toggle", function () { if ($("reportBox").open && Date.now() - lastRowsAt > 15000) loadReport(true).catch(function (e) { fail(e.message); }); });

          if (!key) { $("status").textContent = ""; fail("Open this page from Shoko's Web UI while signed in."); return; }
          loadSettings().then(function () { return settings && g(settings, "ApiKeySet") ? loadReport(true).then(function () { return req("GET", "/repair").then(function (r) { renderRepair(r && g(r, "Items") ? r : null); }); }) : null; }).catch(function (e) { $("status").textContent = ""; fail(e.message); });
        })();
        </script>
        </body>
        </html>
        """;
}
