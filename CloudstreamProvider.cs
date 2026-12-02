using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

public sealed partial class CloudstreamProvider(CloudstreamEngine engine, Microsoft.Extensions.Logging.ILogger<CloudstreamProvider> logger)
{
    private const string Repo = "https://raw.githubusercontent.com/phisher98/cloudstream-extensions-phisher/builds/";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 16 * 1024 * 1024
    };
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly SemaphoreSlim discovery = new(4);
    private static readonly TimeSpan RpcDeadline = TimeSpan.FromSeconds(9);

    internal static string[] Enabled(Configuration config) => config.CloudstreamExtensions
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(id => PackageName().IsMatch(id) && id is not ("." or ".."))
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(100).ToArray();

    internal async Task<CloudstreamSearch> SearchAsync(Configuration config, string term, CancellationToken ct)
    {
        var enabled = Enabled(config);
        if (enabled.Length == 0) return new([], 0, 0, 0, engine.Status());
        var watch = Stopwatch.StartNew();
        using var searchTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        searchTimeout.CancelAfter(TimeSpan.FromSeconds(90));
        var scope = searchTimeout.Token;
        var host = await engine.StartAsync(string.Join('\n', enabled), scope);
        var key = ("search", host, term.ToLowerInvariant());
        if (Cache.TryGetValue<CloudstreamSearch>(key, out var cached) && cached is not null)
            return cached with { Milliseconds = watch.ElapsedMilliseconds, Engine = engine.Status() };

        var titles = new System.Collections.Concurrent.ConcurrentBag<CloudstreamTitle>();
        int succeeded = 0;
        var packages = await GetCatalogAsync(scope);
        try
        {
            await Parallel.ForEachAsync(enabled, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = scope },
                async (package, token) =>
                {
                    await discovery.WaitAsync(token);
                    try
                    {
                        var extension = await LoadAsync(host, packages, package, token);
                        var usable = false;
                        foreach (var provider in extension.Providers.Take(4))
                        {
                            try
                            {
                                var reply = await host.CallAsync("search", new { provider, plugin = extension.Path, query = term }, RpcDeadline, token);
                                usable = true;
                                foreach (var item in CloudstreamJson.Items(reply, "items").Take(20))
                                {
                                    var title = MapTitle(item, package, provider);
                                    if (title is not null) titles.Add(title);
                                }
                            }
                            catch (Exception error) when (IsExpected(error, token)) { }
                        }
                        if (usable) Interlocked.Increment(ref succeeded);
                    }
                    catch (Exception error) when (IsExpected(error, token)) { }
                    finally { discovery.Release(); }
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        var ordered = titles.DistinctBy(item => (item.Package, item.Provider, item.Url))
            .OrderBy(item => !item.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
        var result = new CloudstreamSearch(ordered, enabled.Length, succeeded, watch.ElapsedMilliseconds, engine.Status());
        if (succeeded > 0)
            Cache.Set(key, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(succeeded == enabled.Length ? 90 : 15) });
        return result;
    }

    internal async Task<object> SettingsAsync(Configuration config, string package, int? session, int? node, string? action, string? value, CancellationToken ct)
    {
        var (host, extension) = await GetExtensionAsync(config, package, ct);
        int screen;
        if (session is null)
        {
            var opened = await host.CallAsync("openSettings", new { path = extension.Path }, TimeSpan.FromSeconds(6), ct);
            screen = CloudstreamJson.Number(opened, "session") ?? throw new InvalidDataException("No settings session.");
        }
        else
        {
            screen = session.Value;
            if (!host.Screens.TryGetValue(screen, out var existing) ||
                CloudstreamJson.Text(existing, "plugin") != extension.Path) throw new InvalidDataException("Settings session expired.");
            if (action is not ("click" or "check" or "text" or "select" or "slide" or "close"))
                throw new InvalidDataException("Unsupported settings action.");
            object? typedValue = value;
            if (action == "check") typedValue = value == "true";
            if (action is "select" or "slide") typedValue = int.TryParse(value, out var number) ? number : 0;
            await host.CallAsync("uiAction", new { session = screen, node = node ?? -1, action, value = typedValue }, TimeSpan.FromSeconds(6), ct);
        }
        await Task.Delay(200, ct);
        return host.Screens.TryGetValue(screen, out var state) ? state : new { session = screen, windows = Array.Empty<object>() };
    }
    internal async Task<CloudstreamTitle[]> BrowseAsync(Configuration config, string package, CancellationToken ct, int page = 1)
    {
        var (host, extension) = await GetExtensionAsync(config, package, ct);
        var titles = new List<CloudstreamTitle>();
        foreach (var provider in extension.Providers.Take(4))
        {
            try
            {
                var payload = await host.CallAsync("mainPage", new { provider, plugin = extension.Path, page }, RpcDeadline, ct);
                foreach (var section in CloudstreamJson.Items(payload, "sections"))
                foreach (var item in CloudstreamJson.Items(section, "items").Take(300))
                {
                    var title = MapTitle(item, package, provider);
                    if (title is not null) titles.Add(title with { Genres = CatalogIdentity.GenresFromSection(CloudstreamJson.Text(section, "name")) });
                }
            }
            catch (Exception error) when (IsExpected(error, ct)) { }
        }
        return titles.DistinctBy(item => (item.Provider, item.Url)).ToArray();
    }

    internal async Task<CloudstreamTitle> ClassifyAsync(Configuration config, CloudstreamTitle title, CancellationToken ct)
    {
        if (title.MetadataChecked > DateTimeOffset.UtcNow.AddDays(-7) && title.Versions is not null && title.ClassificationVersion >= 1) return title;
        var (host, extension) = await GetExtensionAsync(config, title.Package, ct);
        var detail = await LoadTitleAsync(host, extension, new(title.Package, title.Provider, title.Url), ct);
        var declared = CloudstreamJson.Text(detail, "type");
        var hasEpisodes = CloudstreamJson.Items(detail, "episodes").Any();
        var type = CatalogTypes.Resolve(declared, hasEpisodes, CloudstreamJson.Text(detail, "dataUrl") is not null);
        var ids = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var sync = CloudstreamJson.Property(detail, "syncIds");
        if (sync.ValueKind == JsonValueKind.Object) foreach (var id in sync.EnumerateObject())
            if (id.Value.ValueKind == JsonValueKind.String && id.Value.GetString() is { Length: > 0 } value) ids[id.Name] = value;
        return title with {
            Name = CloudstreamJson.Text(detail, "name") ?? title.Name, Type = type is { Length: > 0 } ? type : title.Type,
            Year = CloudstreamJson.Number(detail, "year") ?? title.Year,
            Poster = CatalogIdentity.Image(CloudstreamJson.Text(detail, "posterUrl")) ?? title.Poster,
            Genres = CatalogIdentity.Genres(CloudstreamJson.Property(detail, "tags")),
            Overview = CloudstreamJson.Text(detail, "plot") ?? title.Overview,
            Ids = CatalogIdentity.ValidIds(ids.Count > 0 ? ids : CatalogTypes.Kind(type) == CatalogTypes.Kind(title.Type) ? title.Ids : null),
            JellyfinChecked = CatalogTypes.Kind(type) == CatalogTypes.Kind(title.Type) ? title.JellyfinChecked : null,
            MetadataChecked = DateTimeOffset.UtcNow,
            ClassificationVersion = 1, ReportedType = declared, HasMovieVersions = CatalogTypes.Kind(type) == "Movie" && hasEpisodes,
            Versions = CloudstreamJson.Items(detail, "episodes").Select(item => CloudstreamJson.Text(item, "dub"))
                .OfType<string>().Where(value => value is "Dubbed" or "Subbed" or "Raw").Distinct().ToArray()
        };
    }

    internal async Task<CloudstreamEpisode[]> EpisodesAsync(Configuration config, CloudstreamReference reference, CancellationToken ct)
    {
        var (host, extension) = await GetExtensionAsync(config, reference.Package, ct);
        var result = await LoadTitleAsync(host, extension, reference, ct);
        var episodes = CloudstreamJson.Items(result, "episodes").Select(item => new CloudstreamEpisode(
            CloudstreamJson.Text(item, "data") ?? "", CloudstreamJson.Text(item, "name"),
            CloudstreamJson.Number(item, "season"), CloudstreamJson.Number(item, "episode"),
            CloudstreamJson.Text(item, "dub"), CloudstreamJson.Text(item, "posterUrl") ?? CloudstreamJson.Text(result, "posterUrl"), CloudstreamJson.Text(item, "description"))).Where(item => item.Data.Length is > 0 and <= 12000).Take(1000).ToArray();
        if (episodes.Length == 0) {
            // A failed/partial upstream load must not become a successful empty
            // Jellyfin folder. Allow the next attempt to fetch fresh details.
            Cache.Remove(("title", extension.Path, reference.Provider, reference.Value));
            throw new InvalidDataException("This source returned no episodes. Try another source or retry later.");
        }
        return episodes;
    }

    internal async Task<MediaSourceInfo[]> StreamsAsync(Configuration config, CloudstreamReference reference, bool episode, CancellationToken ct)
    {
        var (host, extension) = await GetExtensionAsync(config, reference.Package, ct);
        var data = episode ? reference.Value : CloudstreamJson.Text(await LoadTitleAsync(host, extension, reference, ct), "dataUrl");
        if (!episode && string.IsNullOrWhiteSpace(data)) {
            var detail = await LoadTitleAsync(host, extension, reference, ct);
            if (CatalogTypes.Kind(CloudstreamJson.Text(detail, "type")) == "Movie")
                data = CloudstreamJson.Items(detail, "episodes").Select(item => CloudstreamJson.Text(item, "data")).FirstOrDefault(value => value is not null);
        }
        if (string.IsNullOrWhiteSpace(data)) {
            logger.LogWarning("JellyCloud {Provider} supplied no playback data for this title.", reference.Provider);
            return [];
        }
        var payload = await host.CallAsync("loadLinks", new { provider = reference.Provider, plugin = extension.Path, data, timeoutMs = 18000 },
            TimeSpan.FromSeconds(21), ct);
        var results = new List<MediaSourceInfo>();
        var extracted = CloudstreamJson.Items(payload, "links").Take(24).ToArray();
        var subtitles = new List<MediaBrowser.Model.Entities.MediaStream>();
        foreach (var subtitle in CloudstreamJson.Items(payload, "subtitles").Take(50)) {
            if (!Uri.TryCreate(CloudstreamJson.Text(subtitle, "url"), UriKind.Absolute, out var subtitleUrl)
                || !await StremioProvider.IsPublicMediaAsync(subtitleUrl, ct)) continue;
            subtitles.Add(new() { Index = subtitles.Count, Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle,
                IsExternal = true, Path = subtitleUrl.AbsoluteUri, Language = CatalogLanguages.Normalize(CloudstreamJson.Text(subtitle, "lang")),
                Title = CloudstreamJson.Text(subtitle, "lang"), Codec = Path.GetExtension(subtitleUrl.AbsolutePath).TrimStart('.') is "srt" ? "srt" : "vtt" });
        }
        logger.LogInformation("JellyCloud {Provider} extracted {Count} playback links ({Kinds}).", reference.Provider, extracted.Length,
            string.Join(", ", extracted.Select(link => CloudstreamJson.Text(link, "type") ?? "inferred").Distinct()));
        foreach (var link in extracted)
        {
            if (CloudstreamJson.Property(link, "drm").ValueKind == JsonValueKind.Object ||
                !Uri.TryCreate(CloudstreamJson.Text(link, "url"), UriKind.Absolute, out var url) ||
                url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0 || !url.IsDefaultPort
                || !await StremioProvider.IsPublicMediaAsync(url, ct)) continue;

            var kind = CloudstreamJson.Text(link, "type");
            var extensionName = Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
            var container = kind switch
            {
                "M3U8" => "hls",
                "DASH" => "dash",
                "VIDEO" or "INFER_TYPE" or null => extensionName switch { ".mp4" => "mp4", ".m3u8" => "hls", ".mkv" => "mkv", ".webm" => "webm", _ => "mp4" },
                _ => null
            };
            if (container is null) continue;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (CloudstreamJson.Text(link, "referer") is { Length: > 0 } referer && !referer.Contains('\r') && !referer.Contains('\n'))
                headers["Referer"] = referer;
            var upstream = CloudstreamJson.Property(link, "headers");
            if (upstream.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in upstream.EnumerateObject())
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(field.Name, "^[A-Za-z0-9!#$%&'*+.^_`|~-]+$")
                        && !new[] { "Host", "Connection", "Content-Length", "Transfer-Encoding", "Upgrade", "Proxy-Authorization" }.Contains(field.Name, StringComparer.OrdinalIgnoreCase)
                        && field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() is { Length: <= 8192 } value
                        && !value.Contains('\r') && !value.Contains('\n'))
                        headers[field.Name] = value;
                }
            }
            results.Add(new MediaSourceInfo
            {
                Id = CloudChannel.MediaSourceId($"{reference.Package}|{reference.Provider}|{reference.Value}|{results.Count}"),
                Name = CloudstreamJson.Text(link, "name") ?? reference.Provider,
                Path = url.AbsoluteUri, Protocol = MediaProtocol.Http, IsRemote = true, Container = container,
                IsInfiniteStream = !episode && CatalogTypes.Kind(CloudstreamJson.Text(await LoadTitleAsync(host, extension, reference, ct), "type")) == "Live",
                SupportsDirectPlay = false, SupportsDirectStream = true, SupportsTranscoding = true,
                RequiredHttpHeaders = headers, MediaStreams = subtitles
            });
        }
        return results.DistinctBy(source => source.Path).ToArray();
    }

    private async Task<(EngineProcess Host, CloudstreamExtension Extension)> GetExtensionAsync(Configuration config, string package, CancellationToken ct)
    {
        var enabled = Enabled(config);
        if (!enabled.Contains(package, StringComparer.Ordinal)) throw new InvalidDataException("Cloudstream extension is disabled.");
        var host = await engine.StartAsync(string.Join('\n', enabled), ct);
        return (host, await LoadAsync(host, await GetCatalogAsync(ct), package, ct));
    }

    private static async Task<JsonElement> LoadTitleAsync(EngineProcess host, CloudstreamExtension extension, CloudstreamReference reference, CancellationToken ct)
    {
        var key = ("title", extension.Path, reference.Provider, reference.Value);
        if (Cache.TryGetValue<JsonElement>(key, out var cached) && cached.ValueKind == JsonValueKind.Object) return cached;
        var detail = await host.CallAsync("load", new { provider = reference.Provider, plugin = extension.Path, url = reference.Value }, TimeSpan.FromSeconds(13), ct);
        if (detail.GetRawText().Length <= 2 * 1024 * 1024)
            Cache.Set(key, detail, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2) });
        return detail;
    }

    private async Task<CloudstreamExtension> LoadAsync(EngineProcess host, Dictionary<string, CloudstreamPackage> packages, string package, CancellationToken ct)
    {
        if (!packages.TryGetValue(package, out var entry)) throw new InvalidDataException("Cloudstream extension is not in the verified catalog.");
        var key = package + ":" + entry.Hash;
        var job = host.Extensions.GetOrAdd(key, _ => new Lazy<Task<CloudstreamExtension>>(() => DownloadAndLoadAsync(host, entry)));
        try { return await job.Value.WaitAsync(ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            host.Extensions.TryRemove(new KeyValuePair<string, Lazy<Task<CloudstreamExtension>>>(key, job));
            throw;
        }
    }

    private async Task<CloudstreamExtension> DownloadAndLoadAsync(EngineProcess host, CloudstreamPackage entry)
    {
        Directory.CreateDirectory(engine.Packages);
        var path = Path.Combine(engine.Packages, $"{entry.Id}-{entry.Hash[..16]}.cs3");
        if (!File.Exists(path) || !entry.Hash.Equals(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), StringComparison.OrdinalIgnoreCase))
        {
            var bytes = await Http.GetByteArrayAsync(entry.Url);
            if (!entry.Hash.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Phisher package checksum did not match.");
            var scratch = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(scratch, bytes);
                File.Move(scratch, path, overwrite: true);
            }
            finally { File.Delete(scratch); }
        }

        var result = await host.CallAsync("loadPlugin", new { path, url = entry.Url }, TimeSpan.FromSeconds(18), CancellationToken.None);
        var providers = CloudstreamJson.Items(result, "providers").Select(item => CloudstreamJson.Text(item, "name"))
            .OfType<string>().Where(name => name.Length is > 0 and <= 160).Distinct(StringComparer.Ordinal).ToArray();
        return new(path, providers);
    }

    private static async Task<Dictionary<string, CloudstreamPackage>> GetCatalogAsync(CancellationToken ct)
    {
        if (Cache.TryGetValue<Dictionary<string, CloudstreamPackage>>("phisher", out var cached) && cached is not null) return cached;
        using var doc = JsonDocument.Parse(await Http.GetByteArrayAsync(Repo + "plugins.json", ct));
        var result = new Dictionary<string, CloudstreamPackage>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = CloudstreamJson.Text(item, "internalName");
            var url = CloudstreamJson.Text(item, "url");
            var hash = CloudstreamJson.Text(item, "fileHash");
            if (id is null || !PackageName().IsMatch(id) || id is "." or ".." || url != Repo + id + ".cs3"
                || hash is null || !Hash().IsMatch(hash)) continue;
            result.TryAdd(id, new(id, url, hash[7..]));
        }
        return Cache.Set("phisher", result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
    }

    private static CloudstreamTitle? MapTitle(JsonElement item, string package, string provider)
    {
        var name = CloudstreamJson.Text(item, "name");
        var url = CloudstreamJson.Text(item, "url");
        var type = CloudstreamJson.Text(item, "type") ?? "";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url) || url.Length > 5000) return null;
        var image = Uri.TryCreate(CloudstreamJson.Text(item, "posterUrl"), UriKind.Absolute, out var poster)
            && poster.Scheme == "https" && poster.UserInfo.Length == 0 ? poster.AbsoluteUri : null;
        return new(name, url, type, CloudstreamJson.Number(item, "year"), image, package, provider);
    }

    internal static bool IsExpected(Exception error, CancellationToken ct) =>
        error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException
            or NotSupportedException or TimeoutException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
        || (error is OperationCanceledException && !ct.IsCancellationRequested);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();
    [GeneratedRegex("^sha256-[A-Fa-f0-9]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hash();
}

internal sealed record CloudstreamSearch(CloudstreamTitle[] Titles, int Enabled, int Succeeded, long Milliseconds, object Engine);
internal sealed record CloudstreamTitle(string Name, string Url, string Type, int? Year, string? Poster, string Package, string Provider, string[]? Genres = null, string? Overview = null, Dictionary<string,string>? Ids = null, DateTimeOffset? MetadataChecked = null, DateTimeOffset? JellyfinChecked = null, string[]? Versions = null, string[]? AudioLanguages = null, string[]? SubtitleLanguages = null, int ClassificationVersion = 0, string? ReportedType = null, bool HasMovieVersions = false)
{
    public bool IsSeries {
        get {
            if (Url.StartsWith('{')) {
                try {
                    using var data = JsonDocument.Parse(Url);
                    var kind = CloudstreamJson.Text(data.RootElement, "type");
                    if (kind is "tv" or "series") return true;
                    if (kind is "movie") return false;
                } catch (JsonException) { }
            }
            return Type is not ("Movie" or "AnimeMovie" or "Live" or "LiveStream");
        }
    }
}
internal sealed record CloudstreamEpisode(string Data, string? Name, int? Season, int? Number, string? Dub, string? Poster, string? Overview = null);
internal sealed record CloudstreamPackage(string Id, string Url, string Hash);
internal sealed record CloudstreamExtension(string Path, string[] Providers);

internal sealed record CloudstreamReference(string Package, string Provider, string Value)
{
    public string Encode(string prefix) => prefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(this));

    public static bool TryDecode(string? raw, string prefix, out CloudstreamReference reference)
    {
        reference = null!;
        if (raw is null || !raw.StartsWith(prefix, StringComparison.Ordinal) || raw.Length > 20000) return false;
        try
        {
            reference = JsonSerializer.Deserialize<CloudstreamReference>(WebEncoders.Base64UrlDecode(raw[prefix.Length..]))!;
            return reference?.Package is { Length: > 0 and <= 100 } && reference.Provider is { Length: > 0 and <= 160 }
                && reference.Value is { Length: > 0 and <= 12000 };
        }
        catch (Exception error) when (error is FormatException or JsonException) { return false; }
    }
}

internal static class CloudstreamJson
{
    public static JsonElement Property(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;
    public static string? Text(JsonElement element, string key)
    {
        var text = Property(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
    public static int? Number(JsonElement element, string key) => Property(element, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    public static IEnumerable<JsonElement> Items(JsonElement element, string key) =>
        Property(element, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
}
