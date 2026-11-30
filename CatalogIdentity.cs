using System.Text.Json;
using System.Text.RegularExpressions;

namespace JellyCloud;

internal static class CatalogIdentity
{
    private static readonly string[] KnownGenres = ["Action", "Adventure", "Animation", "Comedy", "Crime", "Documentary", "Drama", "Family", "Fantasy", "History", "Horror", "Music", "Mystery", "Romance", "Science Fiction", "Thriller", "War", "Western", "Sport"];

    internal static string[] Genres(JsonElement tags) => tags.ValueKind != JsonValueKind.Array ? [] : tags.EnumerateArray()
        .Where(tag => tag.ValueKind == JsonValueKind.String).SelectMany(tag => GenresFromSection(tag.GetString())).Distinct().ToArray();

    internal static string[] GenresFromSection(string? section) => KnownGenres.Where(genre => Regex.IsMatch(section ?? "", @"\b" + Regex.Escape(genre) + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();

    internal static string ProviderKey(string key) => key.ToLowerInvariant() switch {
        "tmdb" => "Tmdb", "imdb" => "Imdb", "tvdb" => "Tvdb", "tmdbcollection" => "TmdbCollection", _ => key
    };

    internal static string? Image(string? value) => string.IsNullOrWhiteSpace(value) ? null : Regex.Replace(value, @"(https://image\.tmdb\.org/t/p/[^/]+/)/+", "$1");

    internal static string CleanName(string? name)
    {
        var cleaned = Regex.Replace(name ?? "", @"\s*[\[(](?:(?:19|20)\d{2}|(?:(?:720p|1080p|2160p|4k|uhd|hd|hdr|web-dl|bluray|dubbed|subbed|dual audio|multi audio|english|hindi|japanese|korean|tamil|telugu|german|french|org\.?)[\s,+/_-]*)+)[\])]", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    internal static int? Year(IndexedTitle item)
    {
        var match = Regex.Match(item.Title.Name ?? "", @"[\[(](?<year>(?:19|20)\d{2})[\])]\s*$");
        return item.Title.Year ?? (match.Success ? int.Parse(match.Groups["year"].Value) : null);
    }

    internal static IEnumerable<IGrouping<string, IndexedTitle>> Groups(IEnumerable<IndexedTitle> entries)
    {
        var items = entries.Where(item => item.Title is { Name.Length: > 0, Url.Length: > 0 }).ToArray();
        var parent = Enumerable.Range(0, items.Length).ToArray();
        int Root(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        void Join(int a, int b) { parent[Root(a)] = Root(b); }
        foreach (var names in Enumerable.Range(0, items.Length).GroupBy(i => CatalogIndex.Normalize(CleanName(items[i].Title.Name))))
        {
            var years = names.Select(i => Year(items[i])).OfType<int>().Distinct().ToArray();
            foreach (var versions in names.GroupBy(i => years.Length == 1 ? years[0] : Year(items[i])))
            {
                var first = versions.First();
                foreach (var next in versions.Skip(1))
                {
                    var left = items[first].Title.Ids; var right = items[next].Title.Ids;
                    if (left is not null && right is not null && left.Any(id => right.TryGetValue(id.Key, out var value) && value != id.Value)) continue;
                    Join(first, next);
                }
            }
        }
        var identities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Length; i++)
        {
            var title = items[i].Title;
            foreach (var id in title.Ids ?? [])
            {
                if (!new[] { "imdb", "tmdb", "anilist", "mal", "kitsu" }.Contains(id.Key.ToLowerInvariant()) || string.IsNullOrWhiteSpace(id.Value)) continue;
                var key = id.Key + ":" + (id.Key.Equals("tmdb", StringComparison.OrdinalIgnoreCase) ? (title.IsSeries ? "tv:" : "movie:") : "") + id.Value;
                if (identities.TryGetValue(key, out var other)) Join(i, other); else identities[key] = i;
            }
            // Unknown parenthetical text is ignored only with matching artwork, never on title alone.
            var plain = Regex.Replace(CleanName(title.Name), @"\s*[\[(][^\])\d]{1,80}[\])]\s*$", "");
            if (CatalogIndex.Normalize(plain).Length >= 8 && Uri.TryCreate(title.Poster, UriKind.Absolute, out var poster))
            {
                var artwork = poster.Host.EndsWith("tmdb.org", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(poster.AbsolutePath) : poster.GetLeftPart(UriPartial.Path);
                var key = "poster:" + artwork + ":" + CatalogIndex.Normalize(plain) + ":" + Year(items[i]);
                if (identities.TryGetValue(key, out var other)) {
                    var left = title.Ids; var right = items[other].Title.Ids;
                    if (left is null || right is null || !left.Any(id => right.TryGetValue(id.Key, out var value) && value != id.Value)) Join(i, other);
                } else identities[key] = i;
            }
        }
        return Enumerable.Range(0, items.Length).GroupBy(i => Root(i)).Select(group => group.Select(i => items[i]).GroupBy(item => items[group.Key].Id).Single());
    }
}
