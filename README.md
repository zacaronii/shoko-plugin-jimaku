# Jimaku Subtitles for Shoko

A Shoko Server 6 plugin that fetches **Japanese subtitles** from
[Jimaku](https://jimaku.cc) for episode files that have none, and writes each
one next to its video as a sidecar file, `Show - 01.ja.ass`, which Jellyfin
(directly, or through Shokofin) shows as a Japanese subtitle track.

It never overwrites a file. It keeps a list of what it wrote, follows those
files when Shoko moves a video, and can delete them all again. **Dry run is
on** until you turn it off: the log then says which file it would write,
and where, without downloading anything.

**Requires Shoko Server 6.0 or later.** Tested on Shoko Server 6.0.1.

> **Early release.** This plugin is new. It starts off and in dry run: with
> **Enabled** off it handles no new files, and with **Dry run** on a scan only
> reports what it would write. Run **Scan whole library** in dry run and check
> the **Report** before you turn dry run off. Issues are welcome on
> [GitHub](https://github.com/zacaronii/shoko-plugin-jimaku/issues).

## Installing

### From Shoko's plugin repositories

1. In Shoko's Web UI, open **Settings → Plugin Management → Repositories**
   and add:

   ```
   https://raw.githubusercontent.com/zacaronii/shoko-plugin-jimaku/metadata/manifest.json
   ```

2. Browse the plugins, find **Jimaku Subtitles** and install it. New releases are
   offered there as updates.
3. Restart Shoko. The log lists `Initialized plugin "Jimaku Subtitles"`.

### By hand

1. Download `Jimaku-v<version>-any.zip` from the
   [releases](https://github.com/zacaronii/shoko-plugin-jimaku/releases), or build the
   plugin (see [Building](#building)).
2. Stop Shoko.
3. Unzip the release, or copy the contents of `out/linux-x64/`, into Shoko's
   data folder under `plugins/Jimaku/`. For the Docker image, this is
   `/home/shoko/.shoko/Shoko.CLI/plugins/Jimaku/`.
4. Start Shoko. The log lists `Initialized plugin "Jimaku Subtitles"`.

### Then

1. Check that Shoko can write to your media folders.
2. Set the Jimaku API key on the plugin's page, and turn **Enabled** on when
   you want new files handled.

Both are described in [Setting it up](#setting-it-up). Dry run stays on until
you turn it off.

## What it does

When Shoko recognises a file (a release is saved for it) or moves it, the
plugin waits until the video has settled (2 minutes by default, so Shoko's
renamer has moved it first), then:

1. **Checks the file needs a subtitle.** It skips the file when:
   - a Japanese subtitle sidecar is already next to it (`video.ja.ass`,
     `video.jpn.srt`, `video_japanese.ass`, `video [jp].srt`, …);
   - Shoko's media info shows a Japanese **text** track inside the file
     (picture-based tracks such as PGS do not count; this check can be
     turned off). Some older releases label their English track Japanese,
     so a track does not count when its title says English, or when it is
     an ASS, SSA, SRT or WebVTT track in an MKV file and a sample of its
     lines (up to 60, from the first 20 minutes, without karaoke, drawings
     and styling) is less than 20% kana and kanji. The plugin reads those
     lines out of the file itself; no other tool is needed. A track it
     cannot read (another container, too few lines) is trusted. The report
     then says "embedded track is labelled Japanese but its text is
     English". For a series it still gets wrong, **Fetch anyway** (below)
     ignores its embedded tracks;
   - the plugin wrote a subtitle for it before and you deleted it.

   Only regular episodes are handled. Specials, credits, trailers and files
   that hold several episodes are skipped.
2. **Finds the AniList entry and episode.** It uses Shoko's own AniList
   link when the AniList metadata plugin has made one and it covers the
   episode, else the
   [anibridge-mappings](https://github.com/anibridge/anibridge-mappings)
   file. That file maps AniDB episode ranges to AniList entries, including
   split seasons (AniDB episode 14 may be AniList episode 2 of a second
   entry). It is downloaded once a day into the plugin's cache folder; when a
   download fails, the old copy is kept.
3. **Finds the Jimaku entry** by AniList ID, and lists its files.
4. **Picks the file** for that episode (see below).
5. **Writes it** next to every file of the video, as
   `<video name>.<tag>.<ext>`, the tag being `ja` by default.

### Picking the file

Jimaku entries are folders of uploaded files, so the plugin reads the
episode number out of each file name. It understands the common shapes:

| Shape | Example |
|---|---|
| Fansub | `[Group] Title - 05 [1080p].ass`, `Title - 05v2`, `Title S2 - 06` |
| Scene and streaming | `Title.S01E05.WEBRip.Netflix.ja[cc].srt`, `Title E07`, `Episode 10`, `#03` |
| Japanese | `第05話`, full-width `第１２話` |
| Bracketed and loose | `[Title][05]`, `Title 05 [BD].ass` |
| Runs (archives) | `Title - 01-12 [BD].zip`, `(01-13)`, `第01話～第12話` |

Resolutions, codecs, audio channels, years, CRCs, versions and season words
are ignored. A name with no clear number, a half episode (`12.5`), or an
extra (`NCOP`, `NCED`, `OP 2`, `SP01`, `Preview`) gives no match rather than
a guess.

**Seasons.** A Japanese `第N話` (or `第N回`) is the absolute number and wins
over an `SxxEyy` in the same name: `Title.S12E33.第275話.srt` is episode 275.
An `SxxEyy` number counts within its season. Season 1 (`S01E07`) is matched
as it is. A later season is matched only when every season-numbered file of
the entry is of that one season (a "Season 2" entry whose files are all
`S02Eyy`); in a long-running entry with files of several seasons,
`S12E33` says nothing about the absolute episode, so it is passed over.
`S00Eyy` (specials) is never matched.

From the files for the episode, the plugin prefers, in this order:

1. **a single subtitle file over an archive**;
2. **the preferred format**: `.ass` before `.srt` by default;
3. **Japanese only**: dual-language files (`[JPN, ENG]`, `.ja-en`) and OCR
   output come last;
4. **retimed for your release**: a file starting with `[Group]` of the
   video's release group;
5. **timed for your source**: when Shoko's release info (or else the video's
   file name) says BD, DVD, web or TV, a file whose name says the same
   (`[BD]`, `BluRay`, `DVD`, `WEB-DL`, `Netflix`, `[TV]`, …) comes first, a
   file that says nothing next, a file for another source last;
6. **the newest** upload.

It looks for the AniList episode number first, and only when no file has it,
for the AniDB number (some uploads number split seasons straight through).
When nothing matches, it asks Jimaku's own episode filter, which also knows
split seasons and odd names. For a movie entry the episode number does not
matter.

**Archives.** When there is no single file, a ZIP whose name gives a run
holding the episode (or no number at all) is downloaded, and the episode's
file is taken out of it by the same rules (archives timed for your source
first). 7z and RAR archives are never used. Archives can be turned off.

A downloaded archive is kept in the plugin's cache folder (`archives/`), so
the other episodes of a series are taken out of the same copy instead of
downloading it again. A copy is known by the entry, file name, size and
Jimaku's last-modified time, so a re-uploaded archive is downloaded anew.
Copies expire after 7 days; past 1 GB in all, the least recently used are
deleted. In dry run, the log says whether the archive would be downloaded
or the cached copy used.

Downloaded files are checked to look like a subtitle of their format
(`[Script Info]` or `Dialogue:` for ASS, `-->` for SRT) before they are
written. Their encoding is kept as uploaded.

### Never overwriting

- A file already at the target name is never replaced. The new file is
  written to a hidden temporary file in the same folder, then moved into
  place only if nothing is there, so a file that appears at the last moment
  is safe too.
- When Shoko moves a video, it moves the subtitles named after it along with
  it. The plugin then updates its list. If a subtitle it wrote stayed behind,
  it moves it to the new name itself, unless something is already there.

### Videos renamed outside Shoko

When another tool renames or moves a video after its subtitle was written,
the subtitle keeps the old name and no longer matches. Shoko finds the
video again on its next scan (by its hash), and the plugin can then follow:

- **Check subtitle names (dry run)** on the plugin's page lists, for every
  subtitle in `written-subtitles.json`, what it would do. **Repair subtitle
  names** does it. Both are also `POST
  /api/plugin/jimaku/settings/repair?dryRun=true|false` (admins; dry run
  unless told otherwise).
- For a subtitle whose video is no longer at the recorded path, the video's
  current file is asked of Shoko, and the subtitle is renamed to the video's
  new name in the video's folder, keeping its ending (`New Name.ja.ass`).
  The video is known by its ED2K hash and size, not by Shoko's ID alone:
  Shoko gives the IDs out anew when its database is recreated. When Shoko
  does not know the video the subtitle was written for, the subtitle and its
  entry are left as they are.
- The result lists each subtitle as **renamed**, **fine**, **orphaned**
  (Shoko no longer has the video, or cannot tell which of its files it
  belongs to: the subtitle stays where it is, listed with its series and
  episode so you can find it), **conflict** (a file is already at the new
  name: nothing is overwritten) or **missing** (the subtitle itself is
  gone).
- It also runs for one video when Shoko reports one of its files hashed
  or removed, following **Enabled** and **Dry run**. A rename Shoko
  recognises by file name and size is not hashed and not reported as a
  move, so the plugin also runs the repair a minute after Shoko detects a
  new file, and every hour, for the subtitles whose video or subtitle is
  not where the list says (it only checks that those files exist).
- Each subtitle's entry keeps its video's ED2K hash and size (filled in
  for entries written before 0.4.1 while the video is still at its path).
  When Shoko imports a video again under a new ID, the entry is re-linked by
  hash; an entry without one, by its path or to the video Shoko knows beside
  the subtitle. A video without a hash in its entry that was renamed before
  the hash could be filled in is not followed. A subtitle
  renamed by hand is found by its content in the folders it is likely in.

It never overwrites a file, and only renames or deletes files the plugin
wrote.

### Removed duplicates and orphaned subtitles

When a file is removed (a duplicate deleted, say), a subtitle the plugin
wrote next to it no longer has a video. Instead of leaving it to be cleaned
up by hand:

- As soon as Shoko reports the file removed, the episode's other copies are
  checked like a new file: a copy that has no Japanese subtitle (its own
  sidecar or an embedded track) gets one picked for its own release. The
  old subtitle is not moved over, since another release is often timed
  differently.
- The orphaned subtitle is deleted once it has been orphaned for a day
  (seen on more than one hourly check), and its entry forgotten. All of this
  must be true:
  - Shoko no longer has its video under any ID or hash (a re-import is
    re-linked instead), or the video's other files all have their own
    subtitle from the plugin.
  - Its video file is no longer on disk.
  - It is still exactly as written. A file changed since is kept and listed.
  - Its folder can be reached. A drive that is offline is left alone, and
    the day starts over once it is back.
- A video Shoko still has but cannot reach a file of is never cleaned up.
- When the video now has a name at which another video's subtitle still
  lies, that is a **conflict**: both subtitles stay, and you choose.
- It follows **Dry run** (the repair lists it as **to clean up**) and the
  **Clean up orphaned subtitles** setting (on by default; off: orphans are
  only listed, as before). Cleaned-up subtitles show as **cleaned up** in
  the repair results and in the log.

### Undo

**Undo all written subtitles** (on the plugin's page) deletes every file
the plugin wrote that is still exactly as written, and forgets the list. A
file you changed since is kept, and named in the log. **Undo this show** in a
report row does the same for one series only. Both ask for a confirmation on
the page. The next scan fetches the files again unless the series is excluded.

The list is `written-subtitles.json` in the plugin's database folder.

## Setting it up

**Shoko needs write access to your media folders.** Subtitles are written
next to the videos, in the same folders, so the user Shoko runs as must be
able to create files there. In Docker, the media folders must not be
mounted read-only (`:ro`) into Shoko's container. Without write access the
plugin logs a failure for each file and writes nothing.

1. **A Jimaku account and API key.** Register at <https://jimaku.cc> (free;
   no e-mail needed), open your account page and generate an API key.
2. In the Web UI, open the plugin's page (**Jimaku settings**, see below),
   paste the key into **Jimaku API key**, and save. The page never shows the
   key back.
3. Leave **Dry run** on. New files are now handled as they come; the log
   shows lines like:

   ```
   Dry run: would download [Group] Some Show - 03 [1080p].ass from Jimaku entry 1234 (Some Show) for Some Show episode 3 (AniList 100 episode 3) and write /anime/Some Show/Some Show - 03.ja.ass.
   ```
4. To go through the library you already have, press **Scan whole
   library**. It queues every recognised video and works through them at the
   configured pace (20 Jimaku requests a minute; one search and one file list
   per series, then one download per episode). With dry run on, nothing is
   downloaded. When it finishes, the log has a summary:

   ```
   Library scan finished: 812 videos; 0 written, 640 would be written (dry run), 97 not on Jimaku, 75 skipped (already have one, specials, waiting), 0 failed.
   ```

   The page's **Report** shows the same counts and, per series, what
   happened to each episode. **Stop scan** drops what the scan still has
   queued. A scan that Shoko's restart interrupts goes on afterwards.
5. When the dry-run lines look right, turn **Dry run** off, save, and press
   **Scan whole library** again.

Jellyfin sees a new sidecar at its next library scan. With Shokofin's
virtual file system, the sidecar is linked next to the video's link when the
VFS is rebuilt (also at a library scan).

**Plex with ShokoRelay:** ShokoRelay builds its own folder of links for
Plex, so a new sidecar shows up in Plex only after ShokoRelay's VFS is
rebuilt, then a Plex library scan.

### The plugin's page

Shoko 6's Web UI has no settings page for plugins, so the plugin has its own
page (in the Web UI's plugin pages, for admins):

- **Library**: scan the whole library, stop a scan, undo everything.
- **Settings**, folded once a key is saved, with a **More** section for the
  rarely changed ones below.
- **Report**: when the last scan ran (live or dry run) and its counts, then a
  per-series list, folded: a name filter, one chip per status to show only
  that kind, problems first (failed, not on Jimaku, skipped), then the rest
  by name. A row opens to its episodes (the Jimaku file used, or why not)
  and three buttons: **Re-check this show** (queues its videos now, following
  the dry-run setting), **Undo this show**, and **Exclude** / **Include
  again**. A show with a video skipped for an embedded Japanese track also
  has **Fetch anyway**: it puts the show on the always-fetch list and
  re-checks it (**Count embedded track again** takes it off). Subtitles written earlier (by imports or older scans) show too,
  from `written-subtitles.json`. The last scan is kept in `last-scan.json`
  beside it.

### Settings

| Setting | Default | |
|---|---|---|
| Enabled | off | Handle files as Shoko recognises or moves them. The buttons work either way. |
| Jimaku API key | | Masked. Without it nothing is fetched. |
| Dry run | **on** | Search and log; download and write nothing. |
| Preferred formats | `ass,srt` | Best first. Only ass, ssa and srt are understood. |
| Skip files with an embedded Japanese track | on | Text tracks only. |
| Use ZIP archives | on | |
| Clean up orphaned subtitles | on | A subtitle the plugin wrote whose video is gone is deleted after a day, if unchanged and its folder is reachable. |
| Never fetch for these series | empty | AniDB anime IDs; skipped with the reason "excluded". Set from the report's rows or as a list. |
| Always fetch, even with an embedded Japanese track | empty | AniDB anime IDs whose embedded Japanese tracks are ignored. Set with the report's **Fetch anyway** or as a list. The never-fetch list wins. |
| Language tag | `ja` | `video.ja.ass`. Jellyfin reads `ja`, `jpn` or `jp` as Japanese. |
| Wait after import (seconds) | 120 | Each new event for a video restarts the wait. |
| Jimaku requests per minute | 20 | Jimaku allows 25 a minute per address. |
| AniList: Mappings URL | anibridge-mappings v3 `mappings.min.json` | |
| AniList: Refresh mappings after (hours) | 24 | |
| AniList: Use Shoko's AniList links | on | |

## Waiting for the renamer

Shoko moves a newly recognised file out of a drop folder after its release
is saved. The plugin waits the settle time after the last event for a
video. A file that still sits in a **drop source** folder then waits longer,
since Shoko's renamer is expected to move it; the move event queues it again.
If no move comes (relocation is off), the subtitle is written where the file
is after three waits of 5 minutes (a scan or re-check does not wait: it lists
the file as "waiting for Shoko's move"); Shoko moves it along with the video if the video is
moved later.

A file not linked to an episode yet (its anime still being fetched from
AniDB) is tried again every 10 minutes, six times.

## Jimaku's rules

- The API needs an API key from a free account, sent as the
  `Authorization` header.
- It is rate limited per IP address: 25 requests a minute. The plugin keeps
  to its own pace (20 by default), reads Jimaku's `x-ratelimit-*` headers,
  waits as a 429 asks, and retries server and network errors a few times.
- Jimaku asks API users to send a descriptive `User-Agent`; the plugin sends
  `shoko-plugin-jimaku/<version>` with this repository's address.
- Downloads need no key, and none is sent with them.

## Rate limits and failures

- Searches and file lists are cached (6 hours and 1 hour), so a scan asks
  once per series.
- When Jimaku refuses the API key, nothing more is asked of it for an hour,
  or until the key is changed. New files met meanwhile are tried again an
  hour later, three times in all; a scan lists them as skipped.
- After three HTTP 403 answers in a row (something before Jimaku keeps the
  server out), nothing is asked for 25 minutes, so a library scan does not
  go on asking for every episode. Searches and downloads are counted apart.
- A download that sends nothing for a minute is given up, and tried again
  like any other network error.
- Other failures are logged and the video is tried again after 30 minutes,
  three times in all.
- The videos still waiting, for a retry or in a scan, are kept in
  `waiting-videos.json` in the plugin's database folder, and go on after a
  restart of Shoko.
- Nothing is ever thrown back into Shoko.

## Building

The plugin needs the .NET 10 SDK. `dotnet.sh` runs it in Docker
(`mcr.microsoft.com/dotnet/sdk:10.0`) as the current user.

```sh
./dotnet.sh build Shoko.Plugin.Jimaku.slnx -c Release
./dotnet.sh test tests/Shoko.Plugin.Jimaku.Tests
./dotnet.sh publish source/Shoko.Plugin.Jimaku -c Release -r linux-x64 --self-contained false -o out/linux-x64
```

If Docker runs on a host that sees this folder at another path, set
`HOST_ROOT` (this folder) and `HOST_NUGET` (a NuGet cache folder) to their
host paths.

The tests never contact Jimaku. A fake HTTP handler stands in for it, and
every file is written to a temporary folder.

## Changes

- **0.5.0**: removed duplicates no longer leave orphaned subtitles: when a
  file is removed, the episode's other copies are checked for a subtitle
  of their own, and an orphan the plugin wrote is deleted after a day,
  only while still exactly as written and with its folder reachable
  (**Clean up orphaned subtitles**, on by default; follows Dry run).
- **0.4.1**: the repair also runs a minute after Shoko detects a file and
  hourly (renames Shoko recognises by name and size raise no hash or move
  event); entries keep the video's ED2K hash and size and are re-linked
  when Shoko imports a video again under a new ID, or to the video beside
  the subtitle; a subtitle renamed by hand is found by its content.
- **0.4.0**: subtitles follow videos renamed outside Shoko: **Check** and
  **Repair subtitle names** on the page (dry run first), and automatically
  when Shoko notices the rename.
- **0.3.0**: an embedded track labelled Japanese whose text is not (read
  out of MKV files), or whose title says English, no longer skips the
  file; a per-series always-fetch list with a **Fetch anyway** button in
  the report; a README note for Plex with ShokoRelay.
- **0.2.1**: a partial settings save no longer turns the plugin off or
  resets the switches it does not name; a ZIP holding the same file name
  twice no longer fails the episode (the first is used); the mappings
  download is capped at 64 MB (the cached copy is kept); the page no longer
  suggests putting the API key in the address. New installs start with
  the plugin off (as the other plugins do); an existing install keeps its
  saved setting.
- **0.2.0**: the report, per-show control, all settings on the page.

## Releasing

Pushing a tag `v<version>` runs `.github/workflows/release.yml`. It checks
that the tag matches `<Version>` in `Directory.Build.props` and is on `main`,
builds and tests, packs the plugin with `shoko-build` (pinned in
`.config/dotnet-tools.json`), creates the GitHub release with the zip, and
writes the release entry (download URL, sha256 checksum, sizes) into
`manifest.json` on the `metadata` branch, the repository URL above. The
`manifest.json` on `main` is only a stub; the workflow never commits to
`main`. The release notes are the annotated tag's message, else the version's entry under "Changes" in this README.

```sh
git tag -a v1.2.3 -m "What changed"   # after bumping <Version> and merging
git push origin v1.2.3
```

The `metadata` branch is seeded once by hand, with the plugin's identity
and no releases; the workflow stops before building if it is missing.

To try the packaging without publishing anything (.NET 10 SDK):

```sh
dotnet tool restore
mkdir -p out/proof && cp manifest.json out/proof/
cd source/Shoko.Plugin.Jimaku
dotnet shoko-build -c Release --channel Stable \
  --tag "v$(dotnet msbuild -getProperty:Version -nologo)" \
  --manifest ../../out/proof/manifest.json \
  --output '../../out/proof/Jimaku-{tag}-{runtime}.zip' \
  --url 'https://example.invalid/{tag}/Jimaku-{tag}-{runtime}.zip'
```

## License

GPL-3.0-only. See [COPYING](COPYING).
