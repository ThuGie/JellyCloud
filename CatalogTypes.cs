namespace JellyCloud;
internal static class CatalogTypes
{
    internal static string Kind(string? type) => type switch {
        "Movie" or "AnimeMovie" => "Movie",
        "Live" or "LiveStream" => "Live",
        "TvSeries" or "Anime" or "AsianDrama" or "Cartoon" or "OVA" or "ONA" => "Series", _ => "Unknown"
    };
    internal static string Resolve(string? declared, bool hasEpisodes, bool hasMovieData) =>
        Kind(declared) != "Unknown" ? declared! : hasMovieData ? "Movie" : hasEpisodes ? "TvSeries" : declared ?? "Unknown";
    internal static string Kind(CloudstreamTitle title) => title.ClassificationVersion > 0 || title.MetadataChecked is null ? Kind(title.Type) : "Unknown";
    internal static string Group(IEnumerable<IndexedTitle> entries)
    {
        var all = entries.ToArray(); var verified = all.Where(entry => entry.Title.ClassificationVersion > 0).ToArray();
        var kinds = (verified.Length > 0 ? verified : all).Select(entry => Kind(entry.Title)).Where(kind => kind != "Unknown").Distinct().ToArray();
        return kinds.Length == 1 ? kinds[0] : kinds.Length > 1 ? "Mixed" : "Unknown";
    }
}
