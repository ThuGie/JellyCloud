using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;

namespace JellyCloud;

public sealed class CatalogMetadata(IProviderManager providers, ILibraryManager library)
{
    internal Task<CloudstreamTitle> EnrichAsync(CloudstreamTitle title, CancellationToken ct) => title.IsSeries
        ? EnrichAsync<Series, SeriesInfo>(title, ct) : EnrichAsync<Movie, MovieInfo>(title, ct);

    private async Task<CloudstreamTitle> EnrichAsync<T, TInfo>(CloudstreamTitle title, CancellationToken ct)
        where T : BaseItem, IHasLookupInfo<TInfo>, new() where TInfo : ItemLookupInfo, new()
    {
        title = title with { Ids = CatalogIdentity.ValidIds(title.Ids) };
        var template = new T { Name = CatalogIdentity.CleanName(title.Name) };
        var options = library.GetLibraryOptions(template);
        var lookup = new TInfo { Name = template.Name, Year = title.Year,
            ProviderIds = new Dictionary<string,string>(title.Ids ?? [], StringComparer.OrdinalIgnoreCase) };
        var matches = (await providers.GetRemoteSearchResults<T,TInfo>(new RemoteSearchQuery<TInfo> {
            SearchInfo = lookup, IncludeDisabledProviders = false
        }, ct)).ToArray();
        var exact = matches.FirstOrDefault(match => title.Ids is not null && match.ProviderIds.Any(id =>
            title.Ids.TryGetValue(id.Key, out var value) && value.Equals(id.Value, StringComparison.OrdinalIgnoreCase)));
        if (exact is null)
        {
            var named = matches.Where(match => CatalogIndex.Normalize(CatalogIdentity.CleanName(match.Name ?? "")) == CatalogIndex.Normalize(template.Name)
                && (!title.Year.HasValue || match.ProductionYear == title.Year)).GroupBy(match => string.Join("|", match.ProviderIds.OrderBy(id => id.Key).Select(id => id.Key + ":" + id.Value))).ToArray();
            if (named.Length != 1) return title;
            exact = named[0].First();
        }
        lookup.ProviderIds = exact.ProviderIds;
        var result = title with { Name = exact.Name ?? title.Name, Year = exact.ProductionYear ?? title.Year,
            Poster = exact.ImageUrl ?? title.Poster, Ids = new Dictionary<string,string>(exact.ProviderIds, StringComparer.OrdinalIgnoreCase) };
        foreach (var provider in providers.GetMetadataProviders<T>(template, options).OfType<IRemoteMetadataProvider<T,TInfo>>()
            .Where(provider => provider.Name == exact.SearchProviderName))
        {
            var metadata = await provider.GetMetadata(lookup, ct);
            if (!metadata.HasMetadata || metadata.Item is null) continue;
            var item = metadata.Item;
            result = result with { Name = string.IsNullOrWhiteSpace(item.Name) ? result.Name : item.Name, Year = item.ProductionYear ?? result.Year,
                Overview = string.IsNullOrWhiteSpace(item.Overview) ? result.Overview : item.Overview,
                Genres = item.Genres.Length > 0 ? item.Genres : result.Genres,
                Ids = item.ProviderIds.Count > 0 ? new Dictionary<string,string>(item.ProviderIds, StringComparer.OrdinalIgnoreCase) : result.Ids };
            break;
        }
        return result;
    }
}
