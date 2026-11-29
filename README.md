# JellyCloud

JellyCloud adds a video channel and a settings page to Jellyfin Server **12.4.0**. The release contains one .NET plugin assembly.

## Install from the Jellyfin catalog

Add the following URL in **Dashboard → Plugins → Manage Repositories**, then install **JellyCloud** from the catalog and restart Jellyfin.

```text
https://raw.githubusercontent.com/ThuGie/JellyCloud/main/manifest.json
```

After restart, enable **IPTV Player** in the JellyCloud settings. The channel is available in the library list.

## Manual install

1. Extract the ZIP into Jellyfin's plugins directory. The resulting path should be `plugins/JellyCloud/Jellyfin.Plugin.JellyCloud.dll`. For a Jellyfin container on Synology, use the corresponding directory in the host folder mounted as `/config`.
2. Restart Jellyfin.
3. Open **Dashboard → Plugins → JellyCloud**, enable **IPTV Player**, and save.
4. Open **JellyCloud** in your library list. Browse playlist groups under **IPTV Player**. Saved searches appear at the channel's top level.

## Sources

- **IPTV Player** implements Phisher's M3U browsing and station-name search in C#. It uses Phisher's playlist by default and accepts a custom HTTPS extended M3U playlist. Playback depends on the upstream stream and the Jellyfin client.
- **Search sources** finds stations by name. **Save to channel** publishes the query as a shared channel folder. Jellyfin's global search behavior is unchanged.
- **Phisher catalog** lists published extensions. **Inspect .cs3** reads the manifest and verifies its published SHA-256 checksum when available. The plugin does not execute Android DEX bytecode. Each additional playable provider requires a native port.

A public fork retains [IPTV Player's Kotlin source](https://github.com/pelemID/StreamPlayID/blob/701a5890864b664feecc8349ad30c76612e2df39/IPTVPlayer/src/main/kotlin/com/Phisher98/IPTVPlayer.kt).

## Build

Run `dotnet build -c Release` with the .NET 10 SDK. Jellyfin supplies the referenced server assemblies.

## Automated releases

Each successful main-branch build publishes a versioned plugin ZIP and adds its checksum and Jellyfin compatibility version to the catalog. The workflow also supports manual runs.
