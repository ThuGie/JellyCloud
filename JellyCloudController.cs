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
public sealed class JellyCloudController : ControllerBase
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
            return Ok(catalog.Select(entry => new
            {
                name = entry.GetProperty("name").GetString(),
                id = entry.GetProperty("internalName").GetString(),
                description = entry.TryGetProperty("description", out var description) ? description.GetString() : null,
                language = entry.TryGetProperty("language", out var language) ? language.GetString() : null,
                version = entry.GetProperty("version").GetInt32(),
                native = entry.GetProperty("internalName").GetString() is "IPTVPlayer" or "OneTouchTV"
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
        if (config is null || (!config.EnableOneTouch && !config.EnableIptv))
            return Problem("Enable a source and save settings to search.", statusCode: 409);

        try
        {
            var term = query.Trim();
            var results = new List<object>();
            if (config.EnableOneTouch)
            {
                var titles = await OneTouchProvider.BrowseAsync(term, cancellationToken);
                results.AddRange(titles.Select(title => new
                {
                    title.Name, group = string.Join(" · ", new[] { title.Kind, title.Year?.ToString() }.Where(value => !string.IsNullOrEmpty(value))),
                    provider = "OneTouchTV"
                }));
            }
            if (config.EnableIptv)
            {
                var stations = await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken);
                results.AddRange(stations.Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                    .Take(50).Select(item => new { item.Name, item.Group, provider = "IPTV Player" }));
            }
            return Ok(results.Take(60));
        }
        catch (Exception error) when (IsUpstreamError(error, cancellationToken) || error is ArgumentException or FormatException or CryptographicException)
        {
            return Problem("A provider could not be reached. Try again in a moment.", statusCode: 502);
        }
    }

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
