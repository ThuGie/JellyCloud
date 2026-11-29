using System.Net;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace JellyCloud;

internal static partial class ToonTalesProvider
{
    private static readonly Uri Root = new("https://www.toontales.net/");
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    public static readonly (string Slug, string Name)[] Collections =
    [
        ("popeye-the-sailor", "Popeye the Sailor"),
        ("the-pink-panther-show", "The Pink Panther Show"),
        ("tom-and-jerry", "Tom and Jerry"),
        ("disney", "Disney"),
        ("looney-tunes", "Looney Tunes"),
        ("merrie-melodies", "Merrie Melodies")
    ];

    public static Task<ToonShort[]> SearchAsync(string term, CancellationToken ct) =>
        ListAsync(new Uri(Root, "?s=" + Uri.EscapeDataString(term)), ct);

    public static Task<ToonShort[]> BrowseAsync(string slug, CancellationToken ct) =>
        Collections.Any(collection => collection.Slug == slug)
            ? ListAsync(new Uri(Root, $"series/{slug}/"), ct)
            : Task.FromResult(Array.Empty<ToonShort>());

    public static async Task<MediaSourceInfo[]> GetMediaAsync(string slug, CancellationToken ct)
    {
        if (!ShortPath().IsMatch("/short/" + slug + "/")) return [];

        var html = await Http.GetStringAsync(new Uri(Root, $"short/{slug}/"), ct);
        foreach (Match match in PlayerFile().Matches(html))
        {
            if (!SameSiteUrl(WebUtility.HtmlDecode(match.Groups[1].Value), out var media)) continue;
            var extension = Path.GetExtension(media.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".m3u8")) continue;

            return [new MediaSourceInfo
            {
                Id = CloudChannel.MediaSourceId("toon-play:" + slug), Name = "ToonTales",
                Path = media.AbsoluteUri, Protocol = MediaProtocol.Http, IsRemote = true,
                Container = extension == ".mp4" ? "mp4" : "hls",
                SupportsDirectPlay = false, SupportsDirectStream = false, SupportsTranscoding = true
            }];
        }

        return [];
    }

    private static async Task<ToonShort[]> ListAsync(Uri address, CancellationToken ct)
    {
        var html = await Http.GetStringAsync(address, ct);
        var results = new Dictionary<string, ToonShort>(StringComparer.Ordinal);
        foreach (Match card in CardImage().Matches(html))
        {
            if (!SameSiteUrl(WebUtility.HtmlDecode(card.Groups[1].Value), out var page)) continue;
            var path = ShortPath().Match(page.AbsolutePath);
            if (!path.Success) continue;

            var title = WebUtility.HtmlDecode(ImageAlt().Match(card.Groups[2].Value).Groups[1].Value).Trim();
            if (title.Length == 0) continue;
            var poster = SameSiteUrl(WebUtility.HtmlDecode(ImageSource().Match(card.Groups[2].Value).Groups[1].Value), out var image)
                ? image.AbsoluteUri : null;
            var slug = path.Groups[1].Value;
            results.TryAdd(slug, new ToonShort(slug, title, poster));
        }

        return results.Values.ToArray();
    }

    private static bool SameSiteUrl(string value, out Uri uri)
    {
        var ok = value.Length > 0 && Uri.TryCreate(Root, value, out var candidate)
            && candidate.Scheme == "https" && candidate.IsDefaultPort && candidate.UserInfo.Length == 0
            && (candidate.Host == "toontales.net" || candidate.Host.EndsWith(".toontales.net", StringComparison.Ordinal))
            ? candidate : null;
        uri = ok!;
        return ok is not null;
    }

    [GeneratedRegex("""<a\s+href=["']([^"']+)["'][^>]*>\s*<img\s+([^>]+)>""", RegexOptions.IgnoreCase)]
    private static partial Regex CardImage();
    [GeneratedRegex("""(?:^|\s)alt=["']([^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ImageAlt();
    [GeneratedRegex("""(?:^|\s)src=["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ImageSource();
    [GeneratedRegex("""^/short/([a-z0-9-]{1,150})/?$""", RegexOptions.CultureInvariant)]
    private static partial Regex ShortPath();
    [GeneratedRegex("""\bfile\s*:\s*["']([^"']+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex PlayerFile();
}

internal sealed record ToonShort(string Slug, string Name, string? Poster);
