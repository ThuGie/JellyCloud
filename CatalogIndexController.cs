using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JellyCloud;

[ApiController]
[Route("JellyCloud/CatalogIndex")]
public sealed class CatalogIndexController(CatalogIndex index) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("Page")]
    public IActionResult Page()
    {
        if (Plugin.Current?.Configuration.PublicCatalog != true) return NotFound();
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("JellyCloud.Web.catalog.html")!;
        using var reader = new StreamReader(stream);
        Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src https:; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'";
        return Content(reader.ReadToEnd(), "text/html; charset=utf-8");
    }

    [AllowAnonymous]
    [HttpGet("Position/{id}")]
    public IActionResult Position(string id)
    {
        if (Plugin.Current?.Configuration is not { PublicCatalog: true } config) return NotFound();
        var position = 0;
        foreach (var item in index.Filter(config, null, null))
        {
            if (item.Id == id) return Ok(position);
            position++;
        }
        return NotFound();
    }
    [AllowAnonymous]
    [HttpGet]
    public IActionResult Browse([FromQuery] string? query, [FromQuery] string? provider, [FromQuery] int skip = 0, [FromQuery] int limit = 48)
    {
        if (Plugin.Current?.Configuration is not { PublicCatalog: true } config) return NotFound();
        if (query?.Length > 100 || provider?.Length > 100) return BadRequest();
        var selected = index.Filter(config, query, provider);
        var enabled = CloudstreamProvider.Enabled(config);
        return Ok(new
        {
            total = selected.Count(), updated = index.Snapshot.Updated, refreshing = index.Refreshing,
            providers = enabled.Select(package => index.Snapshot.Providers.FirstOrDefault(state => state.Package == package)
                ?? new IndexedProvider(package, 0, 0, "Queued for indexing", DateTimeOffset.MinValue)).Select(item => new
            {
                name = item.Package, pages = item.Pages, found = item.Found, state = item.State, updated = item.Checked
            }),
            items = index.Find(config, query, provider, skip, limit).Select(item => new
            {
                id = item.Id, name = item.Title.Name, type = item.Title.Type, year = item.Title.Year,
                poster = item.Title.Poster, provider = item.Title.Provider
            })
        });
    }
}
