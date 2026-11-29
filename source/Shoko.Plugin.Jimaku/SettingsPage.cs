// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Shoko.Abstractions.Config;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.Jimaku;

/// <summary>
/// The settings API behind the settings page, for Shoko admins. Never returns the API key.
/// </summary>
[ApiController]
[Authorize]
[Route("api/plugin/jimaku/settings")]
public class SettingsController(
    ConfigurationProvider<JimakuConfiguration> configuration,
    IUserService users,
    SubtitleQueue queue,
    SidecarRecords records,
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
            PreferredFormats = c.PreferredFormats,
        };
    }

    /// <summary>Saves the settings; an empty key keeps the saved one.</summary>
    /// <param name="body">The new values.</param>
    [HttpPut]
    public ActionResult Save([FromBody] JimakuSettingsUpdate body)
    {
        if (Admin() is { } refused)
            return refused;
        var c = configuration.Load(copy: true);
        c.Enabled = body.Enabled;
        c.DryRun = body.DryRun;
        c.SkipIfEmbeddedJapanese = body.SkipIfEmbeddedJapanese;
        c.UseArchives = body.UseArchives;
        if (!string.IsNullOrWhiteSpace(body.PreferredFormats))
            c.PreferredFormats = body.PreferredFormats.Trim();
        if (!string.IsNullOrWhiteSpace(body.ApiKey))
            c.ApiKey = body.ApiKey.Trim();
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
                    ? $"Queued {queued} videos. Dry run is on: the log lists what would be written, and nothing is downloaded."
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
            var result = records.UndoAll();
            var text = $"Deleted {result.Deleted} subtitle files the plugin wrote.";
            if (result.Changed > 0)
                text += $" Kept {result.Changed} that were changed since (listed in the log).";
            if (result.Missing > 0)
                text += $" {result.Missing} were already gone.";
            return text;
        });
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

    /// <summary>Formats, best first.</summary>
    public string PreferredFormats { get; set; } = string.Empty;
}

/// <summary>New settings; an empty key keeps the saved one.</summary>
public sealed class JimakuSettingsUpdate
{
    /// <summary>Look for subtitles on import and moves.</summary>
    public bool Enabled { get; set; }

    /// <summary>Only log what would be written.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>The API key, or empty to keep.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Skip files with an embedded Japanese text track.</summary>
    public bool SkipIfEmbeddedJapanese { get; set; } = true;

    /// <summary>Use ZIP archives when there is no single file.</summary>
    public bool UseArchives { get; set; } = true;

    /// <summary>Formats, best first.</summary>
    public string? PreferredFormats { get; set; }
}

/// <summary>A message for the page.</summary>
/// <param name="Message">The text.</param>
public sealed record SettingsMessage(string Message);

/// <summary>The settings page; it signs in with the Web UI's stored API key.</summary>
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

    private const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Jimaku settings</title>
        <style>
          :root { color-scheme: light dark; --bg: #f6f7f9; --fg: #1d2129; --muted: #5d6573; --card: #fff; --line: #d9dde3; --accent: #2b6cb0; --ok: #23824a; --bad: #b42318; }
          @media (prefers-color-scheme: dark) { :root { --bg: #16181d; --fg: #e6e8eb; --muted: #9aa3ae; --card: #1f2229; --line: #343944; --accent: #63a4ff; --ok: #4cc27a; --bad: #ff7b72; } }
          body { margin: 0; background: var(--bg); color: var(--fg); font: 15px/1.5 system-ui, sans-serif; }
          main { max-width: 640px; margin: 0 auto; padding: 24px 16px; }
          h1 { font-size: 1.4em; margin: 0 0 12px; }
          h2 { font-size: 1.1em; margin: 0 0 8px; }
          .card { background: var(--card); border: 1px solid var(--line); border-radius: 8px; padding: 16px; margin: 12px 0; }
          .muted { color: var(--muted); }
          .ok { color: var(--ok); } .bad { color: var(--bad); }
          button { font: inherit; padding: 6px 14px; border-radius: 6px; border: 1px solid var(--line); background: var(--card); color: var(--fg); cursor: pointer; margin: 4px 8px 4px 0; }
          button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
          button.danger { border-color: var(--bad); color: var(--bad); }
          .field { display: block; margin: 10px 0; }
          .field span { display: block; margin-bottom: 4px; }
          .field input[type=password], .field input[type=text] { width: 100%; box-sizing: border-box; font: inherit; padding: 6px 8px; border-radius: 6px; border: 1px solid var(--line); background: var(--bg); color: var(--fg); }
          label.check { display: block; margin: 8px 0; }
        </style>
        </head>
        <body>
        <main>
          <h1>Jimaku subtitles</h1>
          <p class="muted" id="status">Loading…</p>
          <form class="card" id="settings" hidden>
            <h2>Settings</h2>
            <label class="field"><span>Jimaku API key (<a href="https://jimaku.cc/account" target="_blank" rel="noopener noreferrer">get one on your jimaku.cc account page</a>)</span><input id="apiKey" type="password" autocomplete="new-password"></label>
            <label class="check"><input type="checkbox" id="enabled"> Look for subtitles when Shoko imports or moves a file</label>
            <label class="check"><input type="checkbox" id="dryRun"> Dry run: only log what would be written</label>
            <label class="check"><input type="checkbox" id="skipEmbedded"> Skip files that already have a Japanese text track inside</label>
            <label class="check"><input type="checkbox" id="useArchives"> Use ZIP archives when there is no single file</label>
            <label class="field"><span>Formats, best first</span><input id="formats" type="text" autocomplete="off"></label>
            <button type="submit" class="primary">Save</button> <span id="saved" class="ok" hidden>Saved.</span>
          </form>
          <div class="card" id="library" hidden>
            <h2>Library</h2>
            <p class="muted">A scan follows the saved dry-run setting. With dry run on it only logs what it would fetch.</p>
            <button type="button" id="scan" class="primary">Scan whole library</button>
            <button type="button" id="stop">Stop scan</button>
            <button type="button" id="undo" class="danger">Undo all written subtitles</button>
            <p id="result"></p>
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
          var $ = function (id) { return document.getElementById(id); };
          function fail(m) { $("error").textContent = m; $("error").hidden = false; }
          function req(method, path, body) {
            var o = { method: method, headers: { "apikey": key, "Accept": "application/json" }, credentials: "same-origin" };
            if (body) { o.headers["Content-Type"] = "application/json"; o.body = JSON.stringify(body); }
            return fetch(base + path, o).then(function (r) {
              if (r.status === 401) throw new Error("Shoko did not accept the sign-in. Open this page from Shoko's Web UI while signed in.");
              if (r.status === 403) throw new Error("Only Shoko admins can change these settings.");
              if (r.status === 204) return null;
              return r.json().then(function (b) { if (!r.ok) throw new Error((b && (b.Message || b.message)) || ("HTTP " + r.status)); return b; });
            });
          }
          function g(o, k) { return o[k] !== undefined ? o[k] : o[k.charAt(0).toLowerCase() + k.slice(1)]; }
          function load() {
            req("GET", "").then(function (s) {
              $("enabled").checked = g(s, "Enabled"); $("dryRun").checked = g(s, "DryRun");
              $("skipEmbedded").checked = g(s, "SkipIfEmbeddedJapanese"); $("useArchives").checked = g(s, "UseArchives");
              $("formats").value = g(s, "PreferredFormats") || "";
              $("apiKey").value = ""; $("apiKey").placeholder = g(s, "ApiKeySet") ? "saved (leave empty to keep)" : "";
              var ready = g(s, "ApiKeySet");
              $("status").innerHTML = "";
              var st = document.createElement("span");
              st.className = ready ? "ok" : "muted";
              st.textContent = ready ? ("● API key saved. " + (g(s, "Enabled") ? (g(s, "DryRun") ? "On, in dry run." : "On: subtitles are written.") : "Off.")) : "○ No API key yet.";
              $("status").appendChild(st);
              $("settings").hidden = false; $("library").hidden = !ready;
            }).catch(function (e) { $("status").textContent = ""; fail(e.message); });
          }
          $("settings").addEventListener("submit", function (ev) {
            ev.preventDefault(); $("error").hidden = true;
            req("PUT", "", { Enabled: $("enabled").checked, DryRun: $("dryRun").checked, ApiKey: $("apiKey").value,
              SkipIfEmbeddedJapanese: $("skipEmbedded").checked, UseArchives: $("useArchives").checked, PreferredFormats: $("formats").value })
              .then(function () { $("saved").hidden = false; setTimeout(function () { $("saved").hidden = true; }, 2000); load(); })
              .catch(function (e) { fail(e.message); });
          });
          function action(id, path) {
            $(id).addEventListener("click", function () {
              $("error").hidden = true; $("result").textContent = "…";
              req("POST", path).then(function (b) { $("result").textContent = b ? g(b, "Message") : ""; }).catch(function (e) { $("result").textContent = ""; fail(e.message); });
            });
          }
          action("scan", "/scan"); action("stop", "/stop");
          var undoArmed = false;
          $("undo").addEventListener("click", function () {
            if (!undoArmed) { undoArmed = true; $("undo").textContent = "Click again to delete them"; setTimeout(function () { undoArmed = false; $("undo").textContent = "Undo all written subtitles"; }, 4000); return; }
            undoArmed = false; $("undo").textContent = "Undo all written subtitles";
            $("error").hidden = true; $("result").textContent = "…";
            req("POST", "/undo").then(function (b) { $("result").textContent = b ? g(b, "Message") : ""; }).catch(function (e) { $("result").textContent = ""; fail(e.message); });
          });
          if (!key) { $("status").textContent = ""; fail("Open this page from Shoko's Web UI while signed in (or add ?apikey=YOUR_KEY to the address)."); return; }
          load();
        })();
        </script>
        </body>
        </html>
        """;
}
