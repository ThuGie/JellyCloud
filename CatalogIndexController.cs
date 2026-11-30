using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JellyCloud;

[ApiController]
[Authorize]
[Route("JellyCloud/CatalogIndex")]
public sealed class CatalogIndexController(CatalogIndex index, CloudstreamProvider cloudstream) : ControllerBase
{

    [HttpGet("Position/{id}")]
    public IActionResult Position(string id)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        var position = 0;
        foreach (var item in index.Filter(config, null, null))
        {
            if (item.Id == id) return Ok(position);
            position++;
        }
        return NotFound();
    }

    private static string NameKey(IndexedTitle item) => CatalogIndex.Normalize(
        System.Text.RegularExpressions.Regex.Replace(item.Title.Name, @"\s*\((?:19|20)\d{2}\)\s*$", ""))
        + "|" + (item.Title.IsSeries ? "Series" : "Movie");

    private static int? Year(IndexedTitle item)
    {
        var match = System.Text.RegularExpressions.Regex.Match(item.Title.Name, @"\((?<year>(?:19|20)\d{2})\)\s*$");
        return item.Title.Year ?? (match.Success ? int.Parse(match.Groups["year"].Value) : null);
    }

    private static IEnumerable<IGrouping<string, IndexedTitle>> Groups(IEnumerable<IndexedTitle> items) =>
        items.GroupBy(NameKey).SelectMany(group => {
            var years = group.Select(Year).OfType<int>().Distinct().ToArray();
            return group.GroupBy(item => CloudChannel.MediaSourceId(group.Key + "|" + (years.Length == 1 ? years[0] : Year(item))));
        });

    private object Describe(IGrouping<string, IndexedTitle> group)
    {
        var first = group.First();
        var sources = group.DistinctBy(item => item.Title.Package + "\n" + item.Title.Provider + "\n" + item.Title.Url).ToArray();
        return new { id = group.Key, name = first.Title.Name, type = first.Title.IsSeries ? "Series" : "Movie", year = group.Select(Year).FirstOrDefault(year => year.HasValue),
            poster = sources.Select(item => item.Title.Poster).FirstOrDefault(poster => !string.IsNullOrEmpty(poster)),
            provider = string.Join(", ", sources.Select(item => item.Title.Provider).Distinct()),
            sources = sources.Select(item => new { id = item.Id, provider = item.Title.Provider, package = item.Title.Package }) };
    }

    [HttpGet("Title/{id}")]
    public IActionResult Title(string id)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        var group = Groups(index.Filter(config, null, null)).FirstOrDefault(group => group.Key == id || group.Any(item => item.Id == id));
        return group is null ? NotFound() : Ok(Describe(group));
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search([FromQuery] string query, CancellationToken ct)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        if (string.IsNullOrWhiteSpace(query) || query.Length is < 2 or > 100) return BadRequest();
        try { await index.RememberAsync((await cloudstream.SearchAsync(config, query.Trim(), ct)).Titles, ct); }
        catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) { }
        return Browse(query, null, null, 0, 100);
    }

    [HttpGet]
    public IActionResult Browse([FromQuery] string? query, [FromQuery] string? provider, [FromQuery] string? media, [FromQuery] int skip = 0, [FromQuery] int limit = 48)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        if (query?.Length > 100 || provider?.Length > 100) return BadRequest();
        var selected = Groups(index.Filter(config, query, provider)
            .Where(item => string.IsNullOrEmpty(media) || (item.Title.IsSeries ? "Series" : "Movie") == media)).ToArray();
        var enabled = CloudstreamProvider.Enabled(config);
        return Ok(new
        {
            total = selected.Length, updated = index.Snapshot.Updated, refreshing = index.Refreshing,
            providers = enabled.Select(package => index.Snapshot.Providers.FirstOrDefault(state => state.Package == package)
                ?? new IndexedProvider(package, 0, 0, "Queued for indexing", DateTimeOffset.MinValue)).Select(item => new
            {
                name = item.Package, pages = item.Pages, found = item.Found, state = item.State, updated = item.Checked
            }),
            items = selected.Skip(Math.Max(0, skip)).Take(Math.Clamp(limit, 1, 100)).Select(Describe)
        });
    }
}
