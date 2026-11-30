using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

[ApiController]
[Route("JellyCloud")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class JellyCloudController(CloudstreamProvider cloudstream, CloudstreamEngine engine, CatalogIndex index) : ControllerBase
{
    private const string RawRepository = "https://raw.githubusercontent.com/phisher98/cloudstream-extensions-phisher/";
    private static readonly HttpClient Github = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    };
    private static readonly MemoryCache CatalogCache = new(new MemoryCacheOptions { });

    [HttpGet("Catalog")]
    public async Task<IActionResult> Catalog(CancellationToken cancellationToken)
    {
        try
        {
            var catalog = await GetCatalog(cancellationToken);
            var enabled = Plugin.Current is { } plugin ? CloudstreamProvider.Enabled(plugin.Configuration) : [];
            return Ok(catalog.Select(entry => new
            {
                name = entry.GetProperty("name").GetString(),
                id = entry.GetProperty("internalName").GetString(),
                description = entry.TryGetProperty("description", out var description) ? description.GetString() : null,
                language = entry.TryGetProperty("language", out var language) ? language.GetString() : null,
                version = entry.GetProperty("version").GetInt32(),
                engineEnabled = entry.GetProperty("internalName").GetString() switch
                {
                    "OneTouchTV" => Plugin.Current?.Configuration.EnableOneTouch == true,
                    "ToonTales" => Plugin.Current?.Configuration.EnableToonTales == true,
                    "IPTVPlayer" => Plugin.Current?.Configuration.EnableIptv == true,
                    _ => enabled.Contains(entry.GetProperty("internalName").GetString(), StringComparer.Ordinal)
                },
                native = entry.GetProperty("internalName").GetString() is "IPTVPlayer" or "OneTouchTV" or "ToonTales" or "StremioAddon"
            }));
        }
        catch (Exception error) when (IsUpstreamError(error, cancellationToken))
        {
            return Problem("The Phisher catalog could not be loaded. Try again in a moment.", statusCode: 502);
        }
    }

    [HttpGet("Packages/{id}")]
    public async Task<IActionResult> Inspect(string id, CancellationToken cancellationToken)
    {
        try
        {
            var catalog = await GetCatalog(cancellationToken);
            var entry = catalog.FirstOrDefault(item => item.GetProperty("internalName").GetString() == id);
            if (entry.ValueKind == JsonValueKind.Undefined) return NotFound();
            var value = entry.GetProperty("url").GetString();
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                !uri.AbsoluteUri.StartsWith(RawRepository + "builds/", StringComparison.Ordinal) ||
                !uri.AbsolutePath.EndsWith(".cs3", StringComparison.OrdinalIgnoreCase))
                return Problem("The catalog entry does not point to a Phisher package.", statusCode: 502);

            var bytes = await Github.GetByteArrayAsync(uri, cancellationToken);
            var verified = false;
            if (entry.TryGetProperty("fileHash", out var hashProperty) && hashProperty.GetString() is { } hash &&
                hash.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase))
            {
                verified = hash[7..].Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase);
                if (!verified) return Problem("The package checksum differs from the catalog. Try again after the catalog refreshes.", statusCode: 502);
            }
            using var archive = new ZipArchive(new MemoryStream(bytes));
            var manifest = archive.GetEntry("manifest.json");
            if (manifest is null || manifest.Length > 32 * 1024)
                return Problem("The package manifest is missing or exceeds 32 KB.", statusCode: 502);
            using var stream = manifest.Open();
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return Ok(new { manifest = json.RootElement.Clone(), hasDex = archive.GetEntry("classes.dex") != null, verified });
        }
        catch (Exception error) when (IsUpstreamError(error, cancellationToken))
        {
            return Problem("The package could not be inspected.", statusCode: 502);
        }
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search([FromQuery, Required, StringLength(100, MinimumLength = 2)] string query, CancellationToken cancellationToken)
    {
        var config = Plugin.Current?.Configuration;
        if (config is null || !config.HasEnabledProvider())
            return Problem("Enable a source and save settings to search.", statusCode: 409);

        var term = query.Trim();
        if (term.Length < 2) return BadRequest();

        var providers = new List<Task<TitleMatch[]?>>();
        if (config.EnableOneTouch)
            providers.Add(TrySearch(async () => (await OneTouchProvider.BrowseAsync(term, cancellationToken))
                .Select(title => new TitleMatch(title.Name, string.Join(" · ", new[] { title.Kind, title.Year?.ToString() }
                    .Where(value => !string.IsNullOrEmpty(value))), "OneTouchTV")), cancellationToken));
        if (config.EnableToonTales)
            providers.Add(TrySearch(async () => (await ToonTalesProvider.SearchAsync(term, cancellationToken))
                .Select(title => new TitleMatch(title.Name, "Cartoon", "ToonTales"))
                .Concat(ToonTalesProvider.Collections
                    .Where(collection => collection.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                    .Select(collection => new TitleMatch(collection.Name, "Cartoon collection", "ToonTales"))), cancellationToken));
        if (config.EnableIptv)
            providers.Add(TrySearch(async () => (await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken))
                .Where(station => station.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                .Select(station => new TitleMatch(station.Name, station.Group, "IPTV Player")), cancellationToken));

        foreach (var addon in config.GetStremioAddons())
            providers.Add(TrySearch(async () => (await StremioProvider.SearchAsync(addon, term, cancellationToken))
                .Select(title => new TitleMatch(title.Name, title.Type + (title.Year is null ? "" : " · " + title.Year), "Stremio Add-on")),
                cancellationToken));

        if (CloudstreamProvider.Enabled(config).Length > 0)
            providers.Add(TrySearch(async () => (await cloudstream.SearchAsync(config, term, cancellationToken)).Titles
                .Select(title => new TitleMatch(title.Name, title.Type + (title.Year is null ? "" : " · " + title.Year), title.Provider)),
                cancellationToken));

        var indexed = index.Find(config, term, null, 0, 100);
        providers.Add(Task.FromResult<TitleMatch[]?>(indexed.Select(item =>
            new TitleMatch(item.Title.Name, item.Title.Type, item.Title.Provider)).ToArray()));
        var results = await Task.WhenAll(providers);
        if (results.All(result => result is null))
            return Problem("The enabled providers could not be reached. Try again in a moment.", statusCode: 502);

        return Ok(results.OfType<TitleMatch[]>().SelectMany(matches => matches).DistinctBy(match => (match.Name, match.Provider, match.Group))
            .OrderBy(match => !match.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(match => match.Name, StringComparer.OrdinalIgnoreCase)
            .Select(match => new { name = match.Name, group = match.Group, provider = match.Provider }));
    }

    [HttpPost("Engine/Settings/{package}")]
    public async Task<IActionResult> ExtensionSettings(string package, [FromBody] ExtensionSettingsRequest request, CancellationToken ct)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        try { return Ok(await cloudstream.SettingsAsync(config, package, request.Session, request.Node, request.Action, request.Value, ct)); }
        catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct))
        {
            return Problem("This extension could not open its settings in the headless engine.", statusCode: 502);
        }
    }

    public sealed record ExtensionSettingsRequest(int? Session, int? Node, string? Action, string? Value);
    [HttpGet("Engine")]
    public IActionResult EngineStatus() => Ok(engine.Status());

    [HttpGet("Engine/Search")]
    public async Task<IActionResult> EngineSearch([FromQuery, Required, StringLength(100, MinimumLength = 2)] string query, CancellationToken ct)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        try
        {
            var result = await cloudstream.SearchAsync(config, query.Trim(), ct);
            return Ok(new
            {
                enabled = result.Enabled, succeeded = result.Succeeded, milliseconds = result.Milliseconds, engine = result.Engine,
                titles = result.Titles.Select(title => new { name = title.Name, provider = title.Provider, type = title.Type })
            });
        }
        catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct))
        {
            return Problem("The Cloudstream engine is unavailable. Check the Jellyfin logs.", statusCode: 502);
        }
    }

    private static async Task<TitleMatch[]?> TrySearch(Func<Task<IEnumerable<TitleMatch>>> search, CancellationToken ct)
    {
        try { return (await search()).Take(60).ToArray(); }
        catch (Exception error) when (IsUpstreamError(error, ct) || CloudstreamProvider.IsExpected(error, ct) || error is ArgumentException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    private sealed record TitleMatch(string Name, string Group, string Provider);

    private static async Task<JsonElement[]> GetCatalog(CancellationToken cancellationToken)
    {
        if (CatalogCache.TryGetValue<JsonElement[]>("phisher", out var current) && current is not null)
            return current;

        using var json = JsonDocument.Parse(await Github.GetByteArrayAsync(RawRepository + "builds/plugins.json", cancellationToken));
        var result = json.RootElement.EnumerateArray().Where(item =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty("internalName", out _) &&
            item.TryGetProperty("name", out _) && item.TryGetProperty("version", out _))
            .Select(item => item.Clone()).ToArray();
        CatalogCache.Set("phisher", result, TimeSpan.FromMinutes(10));
        return result;
    }

    private static bool IsUpstreamError(Exception error, CancellationToken cancellationToken) =>
        error is HttpRequestException or JsonException or InvalidDataException
        || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested);
}
