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

namespace JellyCloud {
    internal sealed record CloudstreamTitle(string Type, int ClassificationVersion, DateTimeOffset? MetadataChecked);
    internal sealed record IndexedTitle(CloudstreamTitle Title);
}
