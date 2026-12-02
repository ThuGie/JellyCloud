using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;

namespace JellyCloud;

[ApiController]
[Authorize]
[Route("JellyCloud/CatalogIndex")]
public sealed class CatalogIndexController(CatalogIndex index, CloudstreamProvider cloudstream, IChannelManager channels, ILibraryManager library, IUserManager users, CatalogMetadata jellyfinMetadata) : ControllerBase
{

    private static readonly SemaphoreSlim OpenLock = new(1);

    [HttpPost("Open/{id}")]
    public async Task<IActionResult> Open(string id, CancellationToken ct)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        var entry = index.Filter(config, null, null).FirstOrDefault(item => item.Id == id);
        if (entry is null) return NotFound();
        var claim = User.FindFirst("Jellyfin-UserId") ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(claim?.Value, out var userId) || users.GetUserById(userId) is not { } user) return Unauthorized();
        // Catalog access is available to every signed-in account. Grant only this
        // plugin's channel so native item pages and playback use the same access.
        await OpenLock.WaitAsync(ct);
        try {
            var allChannels = await channels.GetChannelsInternalAsync(new ChannelQuery());
            var cloudChannel = allChannels.Items.FirstOrDefault(item => item.Name == "JellyCloud");
            if (cloudChannel is null) return NotFound();
            var enabled = user.GetPreferenceValues<string>(PreferenceKind.EnabledChannels);
            if (!user.HasPermission(PermissionKind.EnableAllChannels) && !enabled.Any(value =>
                Guid.TryParse(value, out var channelId) && channelId == cloudChannel.Id)) {
                user.SetPreference(PreferenceKind.EnabledChannels, enabled.Append(cloudChannel.Id.ToString("N")).ToArray());
                await users.UpdateUserAsync(user);
            }
        } finally { OpenLock.Release(); }
        try { await index.RememberAsync([await cloudstream.ClassifyAsync(config, entry.Title, ct)], ct); }
        catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) { }
        var enriched = index.Filter(config, null, null).FirstOrDefault(item => item.Id == entry.Id)?.Title ?? entry.Title;
        if (enriched.JellyfinChecked is null || enriched.Ids is null || string.IsNullOrWhiteSpace(enriched.Overview)) {
            using var metadataTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            metadataTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { enriched = await jellyfinMetadata.EnrichAsync(enriched, metadataTimeout.Token); }
            catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) { }
            await index.RememberAsync([enriched with { JellyfinChecked = DateTimeOffset.UtcNow }], ct);
        }
        var available = await channels.GetChannelsInternalAsync(new ChannelQuery { UserId = userId });
        var channel = available.Items.FirstOrDefault(item => item.Name == "JellyCloud");
        if (channel is null) return Forbid();
        if (enriched.IsSeries) {
            try {
                await cloudstream.EpisodesAsync(config, new(entry.Title.Package, entry.Title.Provider, entry.Title.Url), ct);
            } catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) {
                return Problem("This source could not load its episodes. Choose another source or retry later.", statusCode: 502);
            }
        }
        if (!enriched.IsSeries && config.FallbackToLibrary && enriched.Ids is not null) {
            var tmdb = enriched.Ids.FirstOrDefault(id => id.Key.Equals("tmdb", StringComparison.OrdinalIgnoreCase)).Value;
            if (!string.IsNullOrWhiteSpace(tmdb)) {
                var candidates = library.GetItemList(new InternalItemsQuery(users.GetUserById(userId)) {
                    Recursive = true, IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Movie], SearchTerm = enriched.Name, Limit = 50
                });
                var local = candidates.FirstOrDefault(item => item.ChannelId == Guid.Empty && item.ProviderIds.Any(id =>
                    id.Key.Equals("tmdb", StringComparison.OrdinalIgnoreCase) && id.Value == tmdb));
                if (local is not null) {
                    try {
                        var streams = await cloudstream.StreamsAsync(config, new(entry.Title.Package, entry.Title.Provider, entry.Title.Url), false, ct);
                        if (streams.Length == 0) return Ok(new { id = local.Id.ToString("N"), isFolder = false,
                            notice = "This provider returned no HTTP video. Opening your matching Jellyfin library copy." });
                    } catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) {
                        return Ok(new { id = local.Id.ToString("N"), isFolder = false,
                            notice = "This provider is unavailable. Opening your matching Jellyfin library copy." });
                    }
                }
            }
        }
        await OpenLock.WaitAsync(ct);
        try {
            var externalId = "indexed-open:" + entry.Id;
            var folderId = library.GetNewItemId("JellyCloud source " + entry.Id, typeof(Folder));
            if (library.GetItemById(folderId) is not Folder) {
                var folder = new Folder { Id = folderId, Name = entry.Title.Name, ExternalId = externalId,
                    ChannelId = channel.Id, ParentId = channel.Id };
                library.CreateItem(folder, channel);
            }
            var result = await channels.GetChannelItemsInternal(new InternalItemsQuery(user) {
                ParentId = folderId, ChannelIds = [channel.Id], Limit = 1, EnableTotalRecordCount = false
            }, new Progress<double>(), ct);
            var selected = result.Items.FirstOrDefault();
            if (selected is null) return Problem("This source could not open the title. Choose another source or retry later.", statusCode: 502);
            if (selected.IsFolder) {
                // Populate the native episode/season list before navigating to it.
                // Otherwise Jellyfin can show an empty database listing on the
                // first visit even though the provider has episodes.
                try {
                    var children = await channels.GetChannelItemsInternal(new InternalItemsQuery(user) {
                        ParentId = selected.Id, ChannelIds = [channel.Id], Limit = 50, EnableTotalRecordCount = true
                    }, new Progress<double>(), ct);
                    if (children.Items.Count == 0) return Problem("This source returned no available episodes. Choose another source or retry later.", statusCode: 502);
                } catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) {
                    return Problem("This source could not load its episodes. Choose another source or retry later.", statusCode: 502);
                }
            }
            var metadata = index.Filter(config, null, null).FirstOrDefault(item => item.Id == entry.Id)?.Title ?? entry.Title;
            selected.Name = CatalogIdentity.CleanName(metadata.Name);
            selected.Overview = string.IsNullOrWhiteSpace(metadata.Overview) ? selected.Overview : metadata.Overview;
            selected.ProductionYear = metadata.Year ?? selected.ProductionYear;
            if (metadata.Genres is { Length: > 0 }) selected.Genres = metadata.Genres;
            if (metadata.Ids is not null) foreach (var external in metadata.Ids) {
                var canonical = CatalogIdentity.ProviderKey(external.Key);
                selected.ProviderIds.Remove(external.Key);
                selected.ProviderIds[canonical] = external.Value;
            }
            selected.ProviderIds["JellyCloudIndex"] = entry.Id;
            var poster = CatalogIdentity.Image(metadata.Poster);
            var image = selected.GetImagePath(MediaBrowser.Model.Entities.ImageType.Primary);
            if (poster is not null && (string.IsNullOrEmpty(image) || (Uri.TryCreate(image, UriKind.Absolute, out var old) && old.Scheme is "http" or "https" && image != poster)))
                selected.SetImagePath(MediaBrowser.Model.Entities.ImageType.Primary, poster);
            selected.OnMetadataChanged();
            await selected.UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType.None, ct);
            return Ok(new { id = selected.Id.ToString("N"), isFolder = selected.IsFolder });
        } finally { OpenLock.Release(); }
    }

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

    private static IEnumerable<IGrouping<string, IndexedTitle>> Groups(IEnumerable<IndexedTitle> items) => CatalogIdentity.Groups(items);

    private object Describe(IGrouping<string, IndexedTitle> group)
    {
        var first = group.First();
        var sources = group.DistinctBy(item => item.Title.Package + "\n" + item.Title.Provider + "\n" + item.Title.Url).ToArray();
        return new { id = first.Id, name = CatalogIdentity.CleanName(first.Title.Name), type = group.Any(item => item.Title.IsSeries) ? "Series" : "Movie", year = group.Select(CatalogIdentity.Year).FirstOrDefault(year => year.HasValue),
            poster = CatalogIdentity.Image(sources.Select(item => item.Title.Poster).FirstOrDefault(poster => !string.IsNullOrEmpty(poster))),
            overview = sources.Select(item => item.Title.Overview).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)),
            genres = sources.SelectMany(item => item.Title.Genres ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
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
    public IActionResult Browse([FromQuery] string? query, [FromQuery] string? provider, [FromQuery] string? media, [FromQuery] int skip = 0, [FromQuery] int limit = 48, [FromQuery] string? genre = null, [FromQuery] string? sort = null)
    {
        if (Plugin.Current?.Configuration is not { } config) return NotFound();
        if (query?.Length > 100 || provider?.Length > 100) return BadRequest();
        var selected = Groups(index.Filter(config, query, provider))
            .Where(group => string.IsNullOrEmpty(media) || (group.Any(item => item.Title.IsSeries) ? "Series" : "Movie") == media)
            .Where(group => string.IsNullOrWhiteSpace(genre) || group.Any(item => (item.Title.Genres ?? []).Contains(genre, StringComparer.OrdinalIgnoreCase)));
        var ordered = sort switch {
            "latest" => selected.OrderByDescending(group => group.Select(CatalogIdentity.Year).Max() ?? 0).ThenBy(group => group.First().Title.Name),
            "added" => selected.OrderByDescending(group => group.Min(item => item.Seen)),
            _ => selected.OrderBy(group => group.First().Title.Name, StringComparer.OrdinalIgnoreCase)
        };
        var all = ordered.ToArray();
        var enabled = CloudstreamProvider.Enabled(config);
        return Ok(new
        {
            total = all.Length, updated = index.Snapshot.Updated, refreshing = index.Refreshing,
            genres = index.Filter(config, null, provider).SelectMany(item => item.Title.Genres ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
            metadata = new { enriched = index.Filter(config, null, provider).Count(item => item.Title.MetadataChecked is not null), enabled = config.EnableCatalogMetadata },
            providers = enabled.Select(package => index.Snapshot.Providers.FirstOrDefault(state => state.Package == package)
                ?? new IndexedProvider(package, 0, 0, "Queued for indexing", DateTimeOffset.MinValue)).Select(item => new
            {
                name = item.Package, pages = item.Pages, found = item.Found, state = item.State, updated = item.Checked
            }),
            items = all.Skip(Math.Max(0, skip)).Take(Math.Clamp(limit, 1, 100)).Select(Describe)
        });
    }
}
