#requires -Version 7
param([ValidateRange(1,16)][int]$ThrottleLimit = 8)

$ErrorActionPreference = 'Stop'
$repo = 'https://raw.githubusercontent.com/phisher98/cloudstream-extensions-phisher/builds/'
$catalog = Invoke-RestMethod ($repo + 'plugins.json') -TimeoutSec 30

$report = $catalog | ForEach-Object -ThrottleLimit $ThrottleLimit -Parallel {
    $entry = $_
    $repo = $using:repo
    $client = $null
    $archive = $null
    $name = $entry.internalName
    try {
        $url = [uri]$entry.url
        if (-not $url.AbsoluteUri.StartsWith($repo, [StringComparison]::Ordinal) -or
            -not $url.AbsolutePath.EndsWith('.cs3', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Unexpected package URL.'
        }
        $client = [Net.Http.HttpClient]::new([Net.Http.HttpClientHandler]@{ AllowAutoRedirect = $false })
        $client.MaxResponseContentBufferSize = 16MB
        $client.Timeout = [TimeSpan]::FromSeconds(25)
        [byte[]]$bytes = $client.GetByteArrayAsync($url).GetAwaiter().GetResult()
        if ($entry.fileHash -like 'sha256-*') {
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
            if ($hash -ne $entry.fileHash.Substring(7)) { throw 'Catalog checksum mismatch.' }
        }

        $archive = [IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($bytes))
        $dex = $archive.GetEntry('classes.dex')
        if (-not $dex -or $dex.Length -gt 16MB) { throw 'No readable primary DEX.' }
        $input = $dex.Open()
        $buffer = [IO.MemoryStream]::new()
        try { $input.CopyTo($buffer); $symbols = [Text.Encoding]::ASCII.GetString($buffer.ToArray()) }
        finally { $input.Dispose(); $buffer.Dispose() }
        if (-not $symbols.StartsWith("dex`n", [StringComparison]::Ordinal)) { throw 'Invalid DEX header.' }

        $markers = @(
            if ($symbols -match '(?i)m3u8|application/x-mpegurl') { 'HLS' }
            if ($symbols -match '(?i)\.mp4|video/mp4') { 'MP4' }
            if ($symbols -match '(?i)torrent|magnet:') { 'Torrent' }
            if ($symbols -match '(?i)jsoup|selectFirst|org/jsoup') { 'HTML selectors' }
            if ($symbols -match '(?i)jackson|gson|kotlinx/serialization|org/json') { 'JSON' }
            if ($symbols -match '(?i)WebViewResolver|android/webkit/WebView') { 'WebView' }
            if ($symbols -match '(?i)registerMainAPI|registerExtractorAPI') { 'Cloudstream API' }
            if ($symbols -match '(?i)androidx/fragment|registerSettings|android/content/SharedPreferences') { 'Android settings' }
        )
        [pscustomobject]@{ Package = $name; Version = $entry.version; Signals = ($markers -join ', '); Error = $null }
    }
    catch { [pscustomobject]@{ Package = $name; Version = $entry.version; Signals = ''; Error = $_.Exception.Message } }
    finally {
        if ($archive) { $archive.Dispose() }
        if ($client) { $client.Dispose() }
    }
}

$report | Sort-Object Package
