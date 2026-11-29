# JellyCloud

JellyCloud adds a video channel and a settings page to Jellyfin Server **12.4.0**. The Linux release bundles a Cloudstream engine and Java runtime for x64 and arm64. Native providers work independently of the engine.

## Install from the Jellyfin catalog

Add the following URL in **Dashboard → Plugins → Manage Repositories**, then install **JellyCloud** from the catalog and restart Jellyfin.

```text
https://raw.githubusercontent.com/ThuGie/JellyCloud/main/manifest.json
```

After restart, open **JellyCloud → OneTouchTV · Movies & Series** in your library list, select a title, and play an episode. Use **Dashboard → Plugins → JellyCloud → Find a title** to search.

## Manual install

1. Extract the ZIP into Jellyfin's plugins directory. The resulting path should be `plugins/JellyCloud/Jellyfin.Plugin.JellyCloud.dll`. For a Jellyfin container on Synology, use the corresponding directory in the host folder mounted as `/config`.
2. Restart Jellyfin.
3. Open **JellyCloud** in your library list and select **OneTouchTV · Movies & Series**.
4. Select a title and play an episode.

## Sources

- **OneTouchTV** supplies Asian drama and anime titles, episode lists, and on-demand playback. It works with the default settings and needs no playlist or companion app.
- **ToonTales** supplies searchable cartoon shorts and browsable collections, including Popeye and Tom and Jerry.
- **Stremio Add-on** searches and browses configured public HTTPS add-on manifests and plays direct video streams. Enter manifest URLs in Provider settings. Add-ons that require torrent, external-player, or platform-specific playback need additional support.
- **IPTV Player** optionally implements Phisher's M3U browsing and station-name search in C#. It uses Phisher's playlist by default and accepts a custom HTTPS extended M3U playlist. Playback depends on the upstream stream and the Jellyfin client.
- **Find a title** searches enabled providers. **Open results in Jellyfin** opens the matching shared channel folder. Jellyfin's global search behavior is unchanged.
- **Phisher catalog** lists published extensions. **Enable engine** opts individual packages into server-side search and channel browsing. The engine checks the published package SHA-256 before loading. Headless compatibility varies by extension. Android UI, WebView-driven extractors, torrents, and DRM playback are outside this release.

A public fork retains [the OneTouchTV Kotlin source](https://github.com/pelemID/StreamPlayID/tree/701a5890864b664feecc8349ad30c76612e2df39/OneTouchTV) and [IPTV Player's Kotlin source](https://github.com/pelemID/StreamPlayID/blob/701a5890864b664feecc8349ad30c76612e2df39/IPTVPlayer/src/main/kotlin/com/Phisher98/IPTVPlayer.kt).

## Cloudstream runtime

The release bundles the [SkyStream CS3 engine](https://github.com/akashdh11/skystream/tree/f5523ae07d729b579be30976df8783a0b98c4559/packages/cs3_engine) and Temurin Java. It starts only when a selected extension is used. Search uses up to four extension tasks concurrently, caches results for up to 90 seconds, and returns partial results at the deadline. Extensions execute as the Jellyfin OS user. Only enable packages you trust.

## Build

Run `dotnet build -c Release` with the .NET 10 SDK. Jellyfin supplies the referenced server assemblies.

## Automated releases

Each successful main-branch build publishes a versioned plugin ZIP and adds its checksum and Jellyfin compatibility version to the catalog. The workflow also supports manual runs.

## Provider verification

Run `pwsh -File scripts/Inspect-PhisherCatalog.ps1` to scan the current packages for recurring porting patterns. The output shows signals in the bytecode. It does not execute or convert the packages.

Set the `JELLYCLOUD_TEST_TOKEN` environment variable to an administrator session token and run `pwsh -File scripts/Test-Catalog.ps1 -ServerUrl https://your-jellyfin-server` to check enabled providers through a running Jellyfin instance. The OneTouchTV playback check uses a saved **Light to the Night** search folder.

## Public catalog index

The enabled Cloudstream extensions are crawled daily into a persistent local index. Browse the public page at `/JellyCloud/CatalogIndex/Page`. The page exposes title names, posters, source names, and refresh coverage without a login. Playback links and package settings remain authenticated. Disable publication in JellyCloud settings to remove public access.

The default crawl budget is 30 pages per enabled provider, adjustable to 200. Providers that repeat a page stop early. Coverage reports describe the pages actually discovered, and a failed refresh retains previous entries.
