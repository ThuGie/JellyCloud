using JellyCloud;

var cases = new[] {
    ("Movie", true, false, "Movie"),       // Dub/sub variants do not make a series.
    ("AnimeMovie", true, false, "Movie"),
    ("Movie", false, true, "Movie"),
    ("LiveStream", false, true, "Live"),
    ("TvSeries", true, false, "Series"),
    ("TvSeries", false, false, "Series"), // Declared type survives incomplete episodes.
    ("Anime", true, false, "Series"),
    ("Unknown", false, true, "Movie"),
    ("Unknown", true, false, "Series"),
    ("Unknown", false, false, "Unknown")
};
foreach (var (declared, episodes, data, expected) in cases) {
    var actual = CatalogTypes.Kind(CatalogTypes.Resolve(declared, episodes, data));
    if (actual != expected) throw new Exception($"{declared}: expected {expected}, received {actual}");
}
var movie = new IndexedTitle(new("AnimeMovie", 1, DateTimeOffset.UtcNow));
var legacy = new IndexedTitle(new("TvSeries", 0, DateTimeOffset.UtcNow));
var series = new IndexedTitle(new("TvSeries", 1, DateTimeOffset.UtcNow));
if (CatalogTypes.Group([movie, legacy]) != "Movie") throw new Exception("Legacy inferred type overrode a verified declaration.");
if (CatalogTypes.Group([movie, series]) != "Mixed") throw new Exception("Conflicting declarations were silently hidden.");
Console.WriteLine("12 classification regression checks passed.");

var source = 0;
IndexedTitle Entry(string name, Dictionary<string,string>? ids = null, int? year = 2020, string type = "Anime") =>
    new(new(type, 1, null, name, "https://provider.test/title/" + ++source, year, null, ids), "source" + source);
void Groups(int expected, params IndexedTitle[] entries) {
    var actual = CatalogIdentity.Groups(entries).Count();
    if (actual != expected) throw new Exception($"Expected {expected} identity groups, received {actual}.");
}
Groups(2, Entry("First unrelated title", new() { ["mal"] = "0", ["anilist"] = "0" }), Entry("Second unrelated title", new() { ["mal"] = "0", ["anilist"] = "0" }));
Groups(2, Entry("First title", new() { ["anilist"] = "-1" }), Entry("Second title", new() { ["anilist"] = "-1" }));
Groups(2, Entry("First title", new() { ["imdb"] = "N/A" }), Entry("Second title", new() { ["imdb"] = "N/A" }));
Groups(1, Entry("Original Japanese name", new() { ["anilist"] = "123" }), Entry("English translated name", new() { ["AniList"] = "123" }));
Groups(1, Entry("Same title", new() { ["mal"] = "0" }), Entry("Same title (Dubbed)", new() { ["mal"] = "0" }));
Groups(2, Entry("Remade title", year: 2000), Entry("Remade title", year: 2020));
Groups(2, Entry("Shared name", new() { ["Anilist"] = "1" }), Entry("Shared name", new() { ["anilist"] = "2" }));
Groups(2, Entry("Shared name", new() { ["tmdb"] = "5" }, type: "Movie"), Entry("Shared name", new() { ["tmdb"] = "5" }, type: "TvSeries"));
Groups(2, Entry("Alpha", new() { ["mal"] = "1", ["imdb"] = "tt0000001" }), Entry("Alpha", new() { ["mal"] = "1" }), Entry("Different title", new() { ["mal"] = "1", ["imdb"] = "tt0000002" }));
Groups(1, Entry("Amélie"), Entry("Amelie"));
Console.WriteLine("10 identity regression checks passed.");

namespace JellyCloud {
    internal sealed record CloudstreamTitle(string Type, int ClassificationVersion, DateTimeOffset? MetadataChecked,
        string Name = "Title", string Url = "/title", int? Year = null, string? Poster = null, Dictionary<string,string>? Ids = null)
    { public bool IsSeries => Type is not ("Movie" or "AnimeMovie" or "Live" or "LiveStream"); }
    internal sealed record IndexedTitle(CloudstreamTitle Title, string Id = "source");
}
