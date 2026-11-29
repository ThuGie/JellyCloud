#requires -Version 7
param(
    [Parameter(Mandatory)][uri]$ServerUrl
)

$ErrorActionPreference = 'Stop'
if (-not $env:JELLYCLOUD_TEST_TOKEN) { throw 'Set JELLYCLOUD_TEST_TOKEN to an administrator session token.' }
$base = $ServerUrl.AbsoluteUri.TrimEnd('/')
if ($env:JELLYCLOUD_TEST_TOKEN -notmatch '^[a-zA-Z0-9_-]+$') { throw 'Invalid Jellyfin session token format.' }
$headers = @{
    Authorization = 'MediaBrowser Client="JellyCloudSmoke", Device="Smoke test", DeviceId="jellycloud-smoke", Version="1.0", Token="' +
        $env:JELLYCLOUD_TEST_TOKEN + '"'
}
$catalog = Invoke-RestMethod "$base/JellyCloud/Catalog" -Headers $headers -TimeoutSec 30
$native = @($catalog | Where-Object native)
$unported = @($catalog | Where-Object { -not $_.native } | Sort-Object name)
"Phisher catalog: $($catalog.Count) extensions, $($native.Count) native ports, $($unported.Count) without a port."

$config = Invoke-RestMethod "$base/Plugins/35df82a7-a15b-422c-8893-e631254c3b11/Configuration" -Headers $headers -TimeoutSec 30
$channel = (Invoke-RestMethod "$base/Channels" -Headers $headers -TimeoutSec 30).Items |
    Where-Object Name -eq JellyCloud | Select-Object -First 1
if (-not $channel) { throw 'The JellyCloud channel is unavailable. Enable at least one provider before running playback checks.' }
$channelItems = "$base/Channels/$($channel.Id)/Items"

function Get-FolderItems([string]$FolderId) {
    (Invoke-RestMethod "${channelItems}?folderId=$FolderId" -Headers $headers -TimeoutSec 30).Items
}

function Find-Item($Items, [string]$Name) {
    $item = $Items | Where-Object { $_.Name -like $Name } | Select-Object -First 1
    if (-not $item) { throw "Channel item missing: $Name" }
    $item
}

$rootItems = (Invoke-RestMethod $channelItems -Headers $headers -TimeoutSec 30).Items
$cases = @(
    @{ Name = 'OneTouchTV'; Enabled = $config.EnableOneTouch; Query = 'Light to the Night'; Folder = 'Light to the Night'; Entries = @('Light to the Night*', 'Episode 1') },
    @{ Name = 'ToonTales'; Enabled = $config.EnableToonTales; Query = 'Popeye'; Folder = 'ToonTales*'; Entries = @('Popeye the Sailor', 'Spinach Packin*') }
)

$failed = $false
foreach ($case in $cases) {
    if (-not $case.Enabled) { "$($case.Name): disabled"; continue }
    try {
        $query = [uri]::EscapeDataString($case.Query)
        $reply = Invoke-WebRequest "$base/JellyCloud/Search?query=$query" -Headers $headers -TimeoutSec 30
        $results = $reply.Content | ConvertFrom-Json -AsHashtable
        if (-not ($results | Where-Object { $_.provider -eq $case.Name -and $_.name })) {
            throw 'Search returned no titled results.'
        }

        $item = Find-Item $rootItems $case.Folder
        foreach ($name in $case.Entries) { $item = Find-Item (Get-FolderItems $item.Id) $name }
        $info = Invoke-RestMethod "$base/Items/$($item.Id)/PlaybackInfo" -Headers $headers -TimeoutSec 35
        $video = $info.MediaSources.MediaStreams | Where-Object Type -eq Video | Select-Object -First 1
        if (-not $video) { throw 'Jellyfin exposed no video track.' }
        "$($case.Name): search and $($video.Codec) video track verified for $($item.Name)."
    }
    catch {
        Write-Warning "$($case.Name): $($_.Exception.Message)"
        $failed = $true
    }
}

if ($config.EnableIptv) {
    try {
        $stations = Invoke-RestMethod "$base/JellyCloud/Search?query=News" -Headers $headers -TimeoutSec 30
        if (-not ($stations | Where-Object { $_.provider -eq 'IPTV Player' -and $_.name })) {
            throw 'No matching station for the default playlist probe.'
        }
        'IPTV Player: station search verified.'
    }
    catch { Write-Warning "IPTV Player: $($_.Exception.Message)"; $failed = $true }
}
else { 'IPTV Player: disabled' }

if ($failed) { exit 1 }
