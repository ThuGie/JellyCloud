using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

internal sealed partial class StremioProvider
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = ConnectPublicAsync
    })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 128 });

    public static Uri? Manifest(string value) => TryWebUri(value, true, out var uri)
        && uri.AbsolutePath.EndsWith("/manifest.json", StringComparison.Ordinal)
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public static async Task<AddonCatalog[]> GetCatalogsAsync(Uri manifest, CancellationToken ct)
    {
        var root = await FetchAsync(manifest, ct, cache: true);
        var name = Text(root, "name") ?? "Stremio Add-on";
        return Array(root, "catalogs").Select(entry =>
        {
            var extras = Array(entry, "extra").ToArray();
            return new AddonCatalog(Text(entry, "type") ?? "", Text(entry, "id") ?? "",
                Text(entry, "name") ?? name,
                extras.Any(e => Text(e, "name") == "search"),
                extras.All(e => !True(e, "isRequired")),
                extras.All(e => !True(e, "isRequired") || Text(e, "name") == "search"));
        }).Where(entry => IsType(entry.Type) && IsSegment(entry.Id)).Take(20).ToArray();
    }

    public static async Task<AddonTitle[]> SearchAsync(Uri manifest, string term, CancellationToken ct)
    {
        var catalogs = await GetCatalogsAsync(manifest, ct);
        var matches = await Task.WhenAll(catalogs.Where(catalog => catalog.IsSearchable)
            .Select(catalog => ReadCatalogAsync(manifest, catalog, term, ct)));
        return matches.SelectMany(items => items).DistinctBy(item => (item.Type, item.Id)).Take(60).ToArray();
    }

    public static async Task<AddonTitle[]> BrowseAsync(Uri manifest, string type, string id, CancellationToken ct)
    {
        var catalog = (await GetCatalogsAsync(manifest, ct)).FirstOrDefault(item => item.Type == type && item.Id == id && item.CanBrowse);
        return catalog is null ? [] : await ReadCatalogAsync(manifest, catalog, null, ct);
    }

    public static async Task<AddonEpisode[]> EpisodesAsync(Uri manifest, string id, CancellationToken ct)
    {
        if (!IsSegment(id)) return [];
        var reply = await FetchAsync(Endpoint(manifest, "meta", "series", id), ct, cache: true);
        return Array(Property(reply, "meta"), "videos").Select(video => new AddonEpisode(
            Text(video, "id") ?? "", Text(video, "title") ?? "Episode", Number(video, "season"), Number(video, "episode"), Text(video, "thumbnail") ?? Text(Property(reply, "meta"), "poster")))
            .Where(video => IsSegment(video.Id)).Take(1000).ToArray();
    }

    public static async Task<MediaSourceInfo[]> StreamsAsync(Uri manifest, string type, string id, CancellationToken ct)
    {
        if (!IsType(type) || !IsSegment(id)) return [];
        var reply = await FetchAsync(Endpoint(manifest, "stream", type, id), ct, cache: false);
        var sources = new List<MediaSourceInfo>();
        foreach (var stream in Array(reply, "streams").Take(12))
        {
            if (!TryWebUri(Text(stream, "url"), false, out var uri)) continue;
            var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp4" or ".m3u8" or ".mkv" or ".webm")) continue;
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address))) continue;

            var proxyHeaders = Property(Property(Property(stream, "behaviorHints"), "proxyHeaders"), "request");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (proxyHeaders.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in proxyHeaders.EnumerateObject())
                {
                    if ((field.Name.Equals("referer", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("origin", StringComparison.OrdinalIgnoreCase)
                        || field.Name.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
                        && field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { } value
                        && !value.Contains('\r') && !value.Contains('\n'))
                        headers[field.Name] = value;
                }
            }
            sources.Add(new MediaSourceInfo
            {
                Id = CloudChannel.MediaSourceId("st:" + type + ":" + id + ":" + sources.Count + ":" + uri.Host), Name = Text(stream, "name") ?? "Stremio Add-on",
                Path = uri.AbsoluteUri, Protocol = MediaProtocol.Http, IsRemote = true,
                Container = extension == ".m3u8" ? "hls" : extension[1..],
                SupportsDirectPlay = headers.Count == 0, SupportsDirectStream = true, SupportsTranscoding = true,
                RequiredHttpHeaders = headers
            });
        }
        return sources.DistinctBy(source => source.Id).ToArray();
    }

    private static async Task<AddonTitle[]> ReadCatalogAsync(Uri manifest, AddonCatalog catalog, string? term, CancellationToken ct)
    {
        var extra = term is not null && catalog.AcceptsSearch ? "search=" + Uri.EscapeDataString(term) : null;
        var result = await FetchAsync(Endpoint(manifest, "catalog", catalog.Type, catalog.Id, extra), ct, cache: true);
        return Array(result, "metas").Select(item => new AddonTitle(Text(item, "id") ?? "",
                Text(item, "type") ?? catalog.Type, Text(item, "name") ?? "", Text(item, "poster"), Text(item, "releaseInfo")))
            .Where(item => IsType(item.Type) && IsSegment(item.Id) && item.Name.Length > 0)
            .Where(item => term is null || extra is not null || item.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Take(60).ToArray();
    }

    private static Uri Endpoint(Uri manifest, string resource, string type, string id, string? extra = null)
    {
        var route = $"{resource}/{type}/{Uri.EscapeDataString(id)}";
        return new Uri(manifest, extra is null ? route + ".json" : route + "/" + extra + ".json");
    }

    private static async Task<JsonElement> FetchAsync(Uri uri, CancellationToken ct, bool cache)
    {
        if (cache && Cache.TryGetValue<JsonElement>(uri, out var existing)) return existing;
        using var json = JsonDocument.Parse(await Http.GetByteArrayAsync(uri, ct));
        var root = json.RootElement.Clone();
        if (cache) Cache.Set(uri, root, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
        return root;
    }

    private static bool TryWebUri(string? value, bool httpsOnly, out Uri uri)
    {
        var result = Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.UserInfo.Length == 0
            && parsed.IsDefaultPort && parsed.HostNameType == UriHostNameType.Dns && parsed.Host.Contains('.')
            && (parsed.Scheme == "https" || (!httpsOnly && parsed.Scheme == "http")) ? parsed : null;
        uri = result!;
        return result is not null;
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        foreach (var address in addresses.Where(IsPublicAddress))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Add-on host is unavailable on a public address.");
    }

    internal static async Task<bool> IsPublicMediaAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch (SocketException) { return false; }
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16) return (bytes[0] & 0xe0) == 0x20
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8);
        return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224
            && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
            && !(bytes[0] == 169 && bytes[1] == 254)
            && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            && !(bytes[0] == 192 && bytes[1] is 0 or 168)
            && !(bytes[0] == 198 && bytes[1] is 18 or 19);
    }

    private static bool IsSegment(string value) => value is not ("." or "..") && Segment().IsMatch(value);
    private static bool IsType(string type) => type is "movie" or "series";
    private static JsonElement Property(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value) ? value : default;
    private static IEnumerable<JsonElement> Array(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().ToArray() : [];
    private static string? Text(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool True(JsonElement entry, string key) => Property(entry, key).ValueKind == JsonValueKind.True;
    private static int? Number(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    [GeneratedRegex("^[A-Za-z0-9_:.-]{1,180}$", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();
}

internal sealed record AddonCatalog(string Type, string Id, string Name, bool AcceptsSearch, bool CanBrowse, bool CanSearch)
{
    public bool IsSearchable => CanSearch && (AcceptsSearch || CanBrowse);
}
internal sealed record AddonTitle(string Id, string Type, string Name, string? Poster, string? Year);
internal sealed record AddonEpisode(string Id, string Name, int? Season, int? Number, string? Poster);
