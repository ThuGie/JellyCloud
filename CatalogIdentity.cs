using System.Text.Json;
using System.Text.RegularExpressions;

namespace JellyCloud;

internal static class CatalogIdentity
{
    internal static string Normalize(string value) => string.Concat(value.Normalize(System.Text.NormalizationForm.FormD)
        .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
        .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    internal static Dictionary<string, string> ValidIds(Dictionary<string, string>? ids)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids ?? []) {
            var key = id.Key.ToLowerInvariant(); var value = id.Value?.Trim();
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (key == "imdb") {
                if (!Regex.IsMatch(value, @"^tt[0-9]{7,10}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
                value = value.ToLowerInvariant();
            } else if (key is "tmdb" or "tvdb" or "mal" or "anilist" or "kitsu" or "anidb" or "simkl") {
                if (!long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) || number <= 0) continue;
                value = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            result[key] = value;
        }
        return result;
    }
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
        var componentIds = items.Select(item => ValidIds(item.Title.Ids)
            .Where(id => id.Key is "imdb" or "tmdb" or "tvdb" or "mal" or "anilist" or "kitsu" or "anidb" or "simkl")
            .ToDictionary(id => id.Key, id => id.Value, StringComparer.OrdinalIgnoreCase)).ToArray();
        for (var i = 0; i < items.Length; i++)
            if (componentIds[i].TryGetValue("tmdb", out var tmdb)) componentIds[i]["tmdb"] = (items[i].Title.IsSeries ? "tv:" : "movie:") + tmdb;
        int Root(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        void Join(int a, int b) {
            a = Root(a); b = Root(b); if (a == b) return;
            // Check the whole component, not only one pair: an alias with a
            // missing ID must not bridge two conflicting identities.
            if (componentIds[a].Any(id => componentIds[b].TryGetValue(id.Key, out var value) && value != id.Value)) return;
            parent[b] = a;
            foreach (var id in componentIds[b]) componentIds[a].TryAdd(id.Key, id.Value);
        }
        foreach (var names in Enumerable.Range(0, items.Length).GroupBy(i => Normalize(CleanName(items[i].Title.Name))))
        {
            var years = names.Select(i => Year(items[i])).OfType<int>().Distinct().ToArray();
            foreach (var versions in names.GroupBy(i => years.Length == 1 ? years[0] : Year(items[i])))
            {
                var first = versions.First();
                foreach (var next in versions.Skip(1))
                {
                    Join(first, next);
                }
            }
        }
        var identities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Length; i++)
        {
            var title = items[i].Title;
            foreach (var id in ValidIds(title.Ids))
            {
                if (!new[] { "imdb", "tmdb", "anilist", "mal", "kitsu" }.Contains(id.Key.ToLowerInvariant()) || string.IsNullOrWhiteSpace(id.Value)) continue;
                var key = id.Key + ":" + (id.Key.Equals("tmdb", StringComparison.OrdinalIgnoreCase) ? (title.IsSeries ? "tv:" : "movie:") : "") + id.Value;
                if (identities.TryGetValue(key, out var other)) Join(i, other); else identities[key] = i;
            }
            // Unknown parenthetical text is ignored only with matching artwork, never on title alone.
            var plain = Regex.Replace(CleanName(title.Name), @"\s*[\[(][^\])\d]{1,80}[\])]\s*$", "");
            if (Normalize(plain).Length >= 8 && Uri.TryCreate(title.Poster, UriKind.Absolute, out var poster))
            {
                var artwork = poster.Host.EndsWith("tmdb.org", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(poster.AbsolutePath) : poster.GetLeftPart(UriPartial.Path);
                var key = "poster:" + artwork + ":" + Normalize(plain) + ":" + Year(items[i]);
                if (identities.TryGetValue(key, out var other)) {
                    Join(i, other);
                } else identities[key] = i;
            }
        }
        return Enumerable.Range(0, items.Length).GroupBy(i => Root(i)).Select(group => group.Select(i => items[i]).GroupBy(item => items[group.Key].Id).Single());
    }
}
