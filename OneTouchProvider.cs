using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

internal sealed partial class OneTouchProvider
{
    private const string Root = "https://api3.devcorp.me/";
    private static readonly byte[] Key = Convert.FromHexString("696d37326368617250617373776f72646f6664496e6974566563746f7253746d");
    private static readonly byte[] Iv = Convert.FromHexString("696d37326368617250617373776f7264");
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    })
    {
        BaseAddress = new Uri(Root), Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 256 });

    public static async Task<DramaTitle[]> BrowseAsync(string? query, CancellationToken ct)
    {
        var path = query is null ? "vod/home" : "vod/search?page=1&keyword=" + Uri.EscapeDataString(query);
        var result = await ReadAsync(path, ct);
        return (query is null ? Entries(result, "recents").Concat(Entries(result, "randomSlideShow"))
                : result.ValueKind == JsonValueKind.Array ? result.EnumerateArray().ToArray() : Entries(result, "result"))
            .Select(item => new DramaTitle(Text(item, "id2") ?? Text(item, "id") ?? "", Text(item, "title") ?? "",
                Text(item, "image"), Text(item, "type"), int.TryParse(Text(item, "year"), out var year) ? year : null))
            .Where(item => SafeId().IsMatch(item.Id) && item.Name.Length > 0)
            .DistinctBy(item => item.Id).Take(60).ToArray();
    }

    public static async Task<DramaEpisode[]> EpisodesAsync(string id, CancellationToken ct)
    {
        if (!SafeId().IsMatch(id)) return [];
        var result = await ReadAsync($"vod/{id}/detail", ct);
        return Entries(result, "episodes").Select(item => new DramaEpisode(
                Text(item, "identifier") ?? "", Text(item, "playId") ?? "",
                Text(item, "episode") ?? "", Text(result, "title"), Text(result, "image")))
            .Where(item => SafeId().IsMatch(item.ShowId) && SafeId().IsMatch(item.PlayId))
            .DistinctBy(item => item.PlayId).ToArray();
    }

    public static async Task<MediaSourceInfo[]> GetMediaAsync(string showId, string playId, CancellationToken ct)
    {
        if (!SafeId().IsMatch(showId) || !SafeId().IsMatch(playId)) return [];
        var result = await ReadAsync($"vod/{showId}/episode/{playId}", ct, cache: false);
        return Entries(result, "sources").Select((item, index) =>
        {
            var url = PublicMediaUrl(Text(item, "url"));
            if (url is null) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("headers", out var values) && values.ValueKind == JsonValueKind.Object)
            {
                foreach (var header in values.EnumerateObject())
                {
                    if ((header.Name.Equals("referer", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals("origin", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
                        && header.Value.ValueKind == JsonValueKind.String && header.Value.GetString() is { } value
                        && !value.Contains('\r') && !value.Contains('\n'))
                        headers[header.Name] = value;
                }
            }

            var hls = url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || Text(item, "type")?.Equals("hls", StringComparison.OrdinalIgnoreCase) == true;
            return new MediaSourceInfo
            {
                Id = CloudChannel.MediaSourceId($"ott-{showId}-{playId}-{index}"), Name = string.Join(" · ", new[] { "OneTouchTV", Text(item, "name"), Text(item, "quality") }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()),
                Path = url.AbsoluteUri, Protocol = MediaProtocol.Http, IsRemote = true,
                Container = hls ? "hls" : "mp4", SupportsDirectPlay = headers.Count == 0,
                SupportsDirectStream = true, SupportsTranscoding = true, RequiredHttpHeaders = headers
            };
        }).OfType<MediaSourceInfo>().ToArray();
    }

    private static async Task<JsonElement> ReadAsync(string path, CancellationToken ct, bool cache = true)
    {
        if (cache && Cache.TryGetValue<JsonElement>(path, out var current)) return current;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(cache ? 10 : 35));
        var scope = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Referrer = new Uri(Root);
        request.Headers.UserAgent.ParseAdd("JellyCloud/1.0");
        using var response = await Http.SendAsync(request, scope);
        response.EnsureSuccessStatusCode();
        var encoded = string.Concat((await response.Content.ReadAsStringAsync(scope)).Where(c => !char.IsWhiteSpace(c)))
            .Replace("-_.", "/", StringComparison.Ordinal).Replace('@', '+');
        encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
        using var aes = Aes.Create();
        aes.Key = Key;
        using var envelope = JsonDocument.Parse(aes.DecryptCbc(Convert.FromBase64String(encoded), Iv));
        if (!envelope.RootElement.TryGetProperty("result", out var data)) throw new InvalidDataException("OneTouchTV omitted its result.");
        JsonElement result;
        if (data.ValueKind == JsonValueKind.String)
        {
            using var embedded = JsonDocument.Parse(data.GetString() ?? "null");
            result = embedded.RootElement.Clone();
        }
        else result = data.Clone();
        if (cache) Cache.Set(path, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
        return result;
    }

    private static Uri? PublicMediaUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') ? uri : null;

    private static IEnumerable<JsonElement> Entries(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().ToArray() : [];

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,160}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeId();
}

internal sealed record DramaTitle(string Id, string Name, string? Image, string? Kind, int? Year);
internal sealed record DramaEpisode(string ShowId, string PlayId, string Number, string? ShowName, string? Poster);
