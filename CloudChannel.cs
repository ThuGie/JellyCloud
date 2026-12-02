using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class CloudChannel(ILogger<CloudChannel> logger, IMediaEncoder encoder, CloudstreamProvider cloudstream, CatalogIndex catalogIndex, StreamRelay relay) : IChannel, IRequiresMediaInfoCallback, IHasCacheKey
{
    public string Name => "JellyCloud";
    public string Description => "Browse Cloudstream providers available in Jellyfin.";
    public string DataVersion => "12";
    public string HomePageUrl => "https://github.com/phisher98/cloudstream-extensions-phisher";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.Adult;

    public bool IsEnabledFor(string userId) => Plugin.Current?.Configuration is { } config && config.HasEnabledProvider();

    public string GetCacheKey(string? userId)
    {
        var config = Plugin.Current?.Configuration;
        return PlaylistProvider.Key($"{config?.EnableOneTouch}|{config?.EnableToonTales}|{config?.EnableIptv}|{config?.PlaylistUrl}|{config?.SavedSearches}|{config?.StremioAddonUrls}|{config?.CloudstreamExtensions}|{catalogIndex.Snapshot.Updated:O}|{catalogIndex.DiscoveredCount}");
    }

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip, ChannelMediaContentType.Episode, ChannelMediaContentType.Movie]
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse());

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var config = Plugin.Current?.Configuration;
        if (config is null || !config.HasEnabledProvider())
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };

        var addons = config.GetStremioAddons();
        var searches = config.SavedSearches.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length <= 100).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        IEnumerable<ChannelItemInfo> items;
        if (string.IsNullOrEmpty(query.FolderId))
        {
            var root = new List<ChannelItemInfo>();
            if (config.EnableOneTouch) root.Add(Folder("ott", "OneTouchTV · Movies & Series"));
            if (config.EnableToonTales) root.Add(Folder("toon", "ToonTales · Cartoons"));
            if (config.EnableIptv) root.Add(Folder("provider", "IPTV Player"));
            if (addons.Length > 0) root.Add(Folder("stremio", "Stremio Add-ons"));
            if (CloudstreamProvider.Enabled(config).Length > 0) root.Add(Folder("cs", "Cloudstream Extensions"));
            root.Add(Folder("indexed", "Indexed catalog"));
            root.AddRange(searches.Select(value => Folder("search-" + PlaylistProvider.Key(value), value)));
            items = root;
        }
        else if (query.FolderId.StartsWith("ott-show-", StringComparison.Ordinal))
        {
            items = config.EnableOneTouch
                ? (await OneTouchProvider.EpisodesAsync(query.FolderId[9..], cancellationToken))
                    .Select(episode => new ChannelItemInfo
                    {
                        Id = $"ott-play:{episode.ShowId}:{episode.PlayId}",
                        Name = episode.Number.Length > 0 ? $"Episode {episode.Number}" : "Play",
                        ImageUrl = episode.Poster, SeriesName = episode.ShowName, Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                        ContentType = ChannelMediaContentType.Episode,
                        IndexNumber = int.TryParse(episode.Number, out var number) ? number : null
                    })
                : [];
        }
        else if (query.FolderId.StartsWith("indexed-open:", StringComparison.Ordinal))
        {
            var entry = catalogIndex.Filter(config, null, null).FirstOrDefault(item => item.Id == query.FolderId[13..]);
            items = entry is null ? [] : [CloudstreamItem(entry.Title)];
        }
        else if (query.FolderId == "indexed")
        {
            items = catalogIndex.Filter(config, null, null).Select(entry => {
                var item = CloudstreamItem(entry.Title);
                item.ProviderIds["JellyCloudIndex"] = entry.Id;
                return item;
            });
        }
        else if (query.FolderId == "cs")
        {
            items = CloudstreamProvider.Enabled(config).Select(package => Folder("cs-provider:" + package, package));
        }
        else if (query.FolderId.StartsWith("cs-provider:", StringComparison.Ordinal))
        {
            items = (await cloudstream.BrowseAsync(config, query.FolderId[12..], cancellationToken)).Select(CloudstreamItem);
        }
        else if (CloudstreamReference.TryDecode(query.FolderId, "cs-show:", out var cloudShow))
        {
            var movie = catalogIndex.Filter(config, null, null).Any(entry => entry.Title.Package == cloudShow.Package && entry.Title.Provider == cloudShow.Provider && entry.Title.Url == cloudShow.Value && entry.Title.HasMovieVersions);
            var episodes = await EpisodesWithArtworkAsync(config, cloudShow, cancellationToken);
            if (episodes.Length <= 50) items = episodes.Select(episode => CloudEpisode(cloudShow, episode, movie));
            else items = episodes.GroupBy(episode => (Season: episode.Season ?? 1, episode.Dub))
                .OrderBy(group => group.Key.Season).ThenBy(group => group.Key.Dub)
                .SelectMany(group => group.Chunk(50).Select((chunk, page) => {
                    var selection = JsonSerializer.Serialize(new EpisodeSelection(cloudShow.Value, group.Key.Season, group.Key.Dub, page * 50));
                    var name = "Season " + group.Key.Season + (string.IsNullOrWhiteSpace(group.Key.Dub) ? "" : " · " + group.Key.Dub)
                        + (group.Count() > 50 ? $" · Episodes {page * 50 + 1}–{page * 50 + chunk.Length}" : "");
                    var folder = Folder(new CloudstreamReference(cloudShow.Package, cloudShow.Provider, selection).Encode("cs-season:"), name);
                    folder.ImageUrl = CatalogIdentity.Image(chunk.FirstOrDefault()?.Poster);
                    return folder;
                }));
        }
        else if (CloudstreamReference.TryDecode(query.FolderId, "cs-season:", out var season))
        {
            var selection = JsonSerializer.Deserialize<EpisodeSelection>(season.Value) ?? throw new InvalidDataException("Invalid episode folder.");
            var show = new CloudstreamReference(season.Package, season.Provider, selection.Url);
            var movie = catalogIndex.Filter(config, null, null).Any(entry => entry.Title.Package == show.Package && entry.Title.Provider == show.Provider && entry.Title.Url == show.Value && entry.Title.HasMovieVersions);
            items = (await EpisodesWithArtworkAsync(config, show, cancellationToken))
                .Where(episode => (episode.Season ?? 1) == selection.Season && episode.Dub == selection.Dub)
                .Skip(Math.Max(0, selection.Offset)).Take(50).Select(episode => CloudEpisode(show, episode, movie));
        }
        else if (query.FolderId == "stremio")
        {
            var catalogs = addons.Select(addon => TryProviderItems("Stremio Add-on", async () =>
                (await StremioProvider.GetCatalogsAsync(addon, cancellationToken)).Where(catalog => catalog.CanBrowse)
                    .Select(catalog => Folder(AddonRef("st-cat", addon, catalog.Type, catalog.Id), catalog.Name)).ToArray(),
                cancellationToken));
            items = (await Task.WhenAll(catalogs)).SelectMany(results => results);
        }
        else if (TryAddonRef(query.FolderId, "st-cat", addons, out var origin, out var kind, out var catalogId))
        {
            items = (await StremioProvider.BrowseAsync(origin, kind, catalogId, cancellationToken))
                .Select(title => AddonItem(origin, title));
        }
        else if (TryAddonRef(query.FolderId, "st-show", addons, out var showOrigin, out _, out var showId))
        {
            items = (await StremioProvider.EpisodesAsync(showOrigin, showId, cancellationToken)).Select(episode =>
                new ChannelItemInfo
                {
                    Id = AddonRef("st-play", showOrigin, "series", episode.Id), Name = episode.Name,
                    Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Episode,
                    ImageUrl = episode.Poster, IndexNumber = episode.Number, ParentIndexNumber = episode.Season
                });
        }
        else if (query.FolderId == "toon")
        {
            items = config.EnableToonTales
                ? ToonTalesProvider.Collections.Select(collection => Folder("toon-series:" + collection.Slug, collection.Name))
                : [];
        }
        else if (query.FolderId.StartsWith("toon-series:", StringComparison.Ordinal))
        {
            items = config.EnableToonTales
                ? (await ToonTalesProvider.BrowseAsync(query.FolderId[12..], cancellationToken)).Select(ToonItem)
                : [];
        }
        else if (query.FolderId == "ott")
        {
            items = config.EnableOneTouch ? await OneTouchItems(null, cancellationToken) : [];
        }
        else if (query.FolderId.StartsWith("search-", StringComparison.Ordinal))
        {
            var term = searches.FirstOrDefault(value => query.FolderId == "search-" + PlaylistProvider.Key(value));
            var providers = new List<Task<ChannelItemInfo[]>>();
            if (config.EnableOneTouch && term is not null)
                providers.Add(TryProviderItems("OneTouchTV", () => OneTouchItems(term, cancellationToken), cancellationToken));
            if (config.EnableToonTales && term is not null)
                providers.Add(TryProviderItems("ToonTales", async () =>
                    ToonTalesProvider.Collections.Where(collection => collection.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                        .Select(collection => Folder("toon-series:" + collection.Slug, collection.Name))
                        .Concat((await ToonTalesProvider.SearchAsync(term, cancellationToken)).Select(ToonItem)).ToArray(), cancellationToken));
            if (config.EnableIptv && term is not null)
                providers.Add(TryProviderItems("IPTV Player", async () =>
                    (await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken))
                        .Where(station => station.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(StationItem).ToArray(),
                    cancellationToken));

            if (term is not null)
            {
                if (CloudstreamProvider.Enabled(config).Length > 0)
                    providers.Add(TryProviderItems("Cloudstream", async () =>
                        (await cloudstream.SearchAsync(config, term, cancellationToken)).Titles.Select(CloudstreamItem).ToArray(),
                        cancellationToken));
                foreach (var addon in addons)
                {
                    providers.Add(TryProviderItems("Stremio Add-on", async () =>
                        (await StremioProvider.SearchAsync(addon, term, cancellationToken))
                            .Select(title => AddonItem(addon, title)).ToArray(), cancellationToken));
                }
            }

            items = (await Task.WhenAll(providers)).SelectMany(matches => matches)
                .OrderBy(item => !item.Name.StartsWith(term ?? "", StringComparison.OrdinalIgnoreCase))
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
        }
        else if (config.EnableIptv)
        {
            var stations = await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken);
            if (query.FolderId == "provider")
            {
                items = stations.Select(item => item.Group).Distinct().Order(StringComparer.OrdinalIgnoreCase)
                    .Select(group => Folder("group-" + PlaylistProvider.Key(group), group));
            }
            else
            {
                items = stations.Where(item => query.FolderId == "group-" + PlaylistProvider.Key(item.Group)).Select(StationItem);
            }
        }
        else items = [];

        var all = items.ToArray();
        return new ChannelItemResult
        {
            Items = all.Skip(Math.Max(0, query.StartIndex ?? 0)).Take(Math.Max(0, query.Limit ?? all.Length)).ToArray(),
            TotalRecordCount = all.Length
        };
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var config = Plugin.Current?.Configuration;
        if (config is null || !config.HasEnabledProvider()) return [];

        try
        {
            var cloudEpisode = CloudstreamReference.TryDecode(id, "cs-episode:", out var cloudTitle);
            if (cloudEpisode || CloudstreamReference.TryDecode(id, "cs-movie:", out cloudTitle))
            {
                var native = await NativeOneTouchAsync(config, cloudTitle, cloudEpisode, cancellationToken);
                var streams = native ?? await cloudstream.StreamsAsync(config, cloudTitle, cloudEpisode, cancellationToken);
                if (streams.Length == 0 && cloudEpisode)
                    streams = await EpisodeFallbackAsync(config, cloudTitle, cancellationToken);
                return await ProbeVideoAsync(streams, cancellationToken);
            }

            if (id.StartsWith("ott-movie:", StringComparison.Ordinal))
            {
                if (!config.EnableOneTouch) return [];
                var movie = (await OneTouchProvider.EpisodesAsync(id[10..], cancellationToken)).FirstOrDefault();
                return movie is null ? []
                    : await ProbeVideoAsync(await OneTouchProvider.GetMediaAsync(movie.ShowId, movie.PlayId, cancellationToken), cancellationToken);
            }
            if (id.StartsWith("ott-play:", StringComparison.Ordinal))
            {
                var parts = id.Split(':');
                return config.EnableOneTouch && parts.Length == 3
                    ? await ProbeVideoAsync(await OneTouchProvider.GetMediaAsync(parts[1], parts[2], cancellationToken), cancellationToken) : [];
            }
            if (id.StartsWith("toon-play:", StringComparison.Ordinal))
                return config.EnableToonTales
                    ? await ProbeVideoAsync(await ToonTalesProvider.GetMediaAsync(id[10..], cancellationToken), cancellationToken) : [];

            var addons = config.GetStremioAddons();
            if (TryAddonRef(id, "st-play", addons, out var origin, out var kind, out var videoId))
            {
                var probes = new[] { origin }.Concat(addons.Where(addon => addon != origin))
                    .Select(addon => ReadAddonStreams(addon, kind, videoId, cancellationToken));
                var results = (await Task.WhenAll(probes)).SelectMany(result => result).DistinctBy(source => source.Id).ToArray();
                return await ProbeVideoAsync(results, cancellationToken);
            }

            if (!config.EnableIptv) return [];
            var station = (await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken))
                .FirstOrDefault(item => item.Id == id);
            if (station is null) return [];

            return [new MediaSourceInfo
            {
                Id = MediaSourceId(id), Name = "IPTV Player", Path = station.Url.AbsoluteUri,
                Protocol = MediaProtocol.Http, IsRemote = true, IsInfiniteStream = true,
                SupportsDirectPlay = station.Headers.Count == 0, SupportsDirectStream = true,
                SupportsTranscoding = true, RequiredHttpHeaders = station.Headers,
                Container = station.Url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "hls" : null
            }];
        }
        catch (Exception error) when (IsProviderError(error, cancellationToken))
        {
            logger.LogWarning("JellyCloud could not load playback information ({ErrorType}).", error.GetType().Name);
            return [];
        }
    }

    internal static async Task<MediaSourceInfo[]?> NativeOneTouchAsync(Configuration config, CloudstreamReference reference, bool episode, CancellationToken ct)
    {
        if (reference.Package != "OneTouchTV" || (!config.EnableOneTouch && !CloudstreamProvider.Enabled(config).Contains("OneTouchTV"))
            || !Uri.TryCreate(reference.Value, UriKind.Absolute, out var url) || url.Host != "api3.devcorp.me") return null;
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 4 && parts[0] == "vod" && parts[2] == "episode")
            return await OneTouchProvider.GetMediaAsync(parts[1], parts[3], ct);
        if (!episode && parts.Length >= 3 && parts[0] == "vod" && parts[2] == "detail") {
            var first = (await OneTouchProvider.EpisodesAsync(parts[1], ct)).FirstOrDefault();
            return first is null ? [] : await OneTouchProvider.GetMediaAsync(first.ShowId, first.PlayId, ct);
        }
        return null;
    }

    private async Task<MediaSourceInfo[]> EpisodeFallbackAsync(Configuration config, CloudstreamReference reference, CancellationToken ct)
    {
        if (!Uri.TryCreate(reference.Value, UriKind.Absolute, out var episodeUrl)) return [];
        var path = Uri.UnescapeDataString(episodeUrl.AbsolutePath);
        var match = System.Text.RegularExpressions.Regex.Match(path, @"/(?:staffel|season)-?(?<season>\d+)/(?:episode|ep)-?(?<episode>\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || match.Groups["season"].Value != "1") return [];
        var parent = CatalogIndex.Normalize(path[..match.Index].Replace("/stream/", "/", StringComparison.OrdinalIgnoreCase));
        var original = catalogIndex.Filter(config, null, reference.Package).FirstOrDefault(item => item.Title.Provider == reference.Provider
            && Uri.TryCreate(item.Title.Url, UriKind.Absolute, out var sourceUrl) && sourceUrl.Host == episodeUrl.Host
            && CatalogIndex.Normalize(Uri.UnescapeDataString(sourceUrl.AbsolutePath).Replace("/stream/", "/", StringComparison.OrdinalIgnoreCase)) == parent);
        if (original is null) return [];
        var alternatives = CatalogIdentity.Groups(catalogIndex.Filter(config, null, null)).FirstOrDefault(group => group.Any(item => item.Id == original.Id));
        var target = alternatives?.FirstOrDefault(item => item.Title.Package == "OneTouchTV");
        if (target is null || !Uri.TryCreate(target.Title.Url, UriKind.Absolute, out var targetUrl) || targetUrl.Host != "api3.devcorp.me") return [];
        var segments = targetUrl.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || segments[0] != "vod") return [];
        var episode = (await OneTouchProvider.EpisodesAsync(segments[1], ct)).FirstOrDefault(item => item.Number == match.Groups["episode"].Value);
        if (episode is null) return [];
        logger.LogInformation("JellyCloud trying OneTouchTV for the matching season-one episode after {Provider} returned no links.", reference.Provider);
        return await OneTouchProvider.GetMediaAsync(episode.ShowId, episode.PlayId, ct);
    }

    internal static string MediaSourceId(string identity) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16)).ToString("N");

    private async Task<CloudstreamEpisode[]> EpisodesWithArtworkAsync(Configuration config, CloudstreamReference show, CancellationToken ct)
    {
        var episodes = await cloudstream.EpisodesAsync(config, show, ct);
        var poster = catalogIndex.Filter(config, null, show.Package).FirstOrDefault(item => item.Title.Provider == show.Provider && item.Title.Url == show.Value)?.Title.Poster;
        return episodes.Select(episode => string.IsNullOrWhiteSpace(episode.Poster) ? episode with { Poster = poster } : episode).ToArray();
    }

    private sealed record EpisodeSelection(string Url, int Season, string? Dub, int Offset);
    private static ChannelItemInfo CloudEpisode(CloudstreamReference show, CloudstreamEpisode episode, bool movie = false) => new()
    {
        Id = new CloudstreamReference(show.Package, show.Provider, episode.Data).Encode("cs-episode:"),
        Name = (episode.Name ?? (episode.Number is { } number ? $"Episode {number}" : "Episode"))
            + (episode.Dub is { Length: > 0 } dub ? $" · {dub}" : ""),
        Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video, ContentType = movie ? ChannelMediaContentType.Movie : ChannelMediaContentType.Episode,
        ImageUrl = CatalogIdentity.Image(episode.Poster), Overview = episode.Overview,
        IndexNumber = movie ? null : episode.Number, ParentIndexNumber = movie ? null : episode.Season
    };

    private static ChannelItemInfo CloudstreamItem(CloudstreamTitle title)
    {
        var reference = new CloudstreamReference(title.Package, title.Provider, title.Url);
        var item = title.IsSeries || title.HasMovieVersions
            ? Folder(reference.Encode("cs-show:"), title.Name)
            : new ChannelItemInfo
            {
                Id = reference.Encode("cs-movie:"), Name = title.Name, Type = ChannelItemType.Media,
                MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Movie
            };
        item.ImageUrl = CatalogIdentity.Image(title.Poster);
        item.ProductionYear = title.Year;
        item.Overview = title.Overview;
        item.Genres = (title.Genres ?? []).ToList();
        if (title.Ids is not null) foreach (var id in title.Ids) item.ProviderIds[CatalogIdentity.ProviderKey(id.Key)] = id.Value;
        return item;
    }

    private static string AddonRef(string prefix, Uri addon, string type, string id) =>
        $"{prefix}|{PlaylistProvider.Key(addon.AbsoluteUri)}|{type}|{id}";

    private static bool TryAddonRef(string value, string prefix, Uri[] addons, out Uri origin, out string type, out string id)
    {
        var parts = value.Split('|', 4);
        var match = parts.Length == 4 && parts[0] == prefix
            ? addons.FirstOrDefault(addon => PlaylistProvider.Key(addon.AbsoluteUri) == parts[1]) : null;
        origin = match!;
        type = match is not null ? parts[2] : "";
        id = match is not null ? parts[3] : "";
        return match is not null;
    }

    private static ChannelItemInfo AddonItem(Uri addon, AddonTitle title)
    {
        var item = title.Type == "series"
            ? Folder(AddonRef("st-show", addon, title.Type, title.Id), title.Name)
            : new ChannelItemInfo
            {
                Id = AddonRef("st-play", addon, title.Type, title.Id), Name = title.Name,
                Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Movie
            };
        if (Uri.TryCreate(title.Poster, UriKind.Absolute, out var image) && image.Scheme == "https")
            item.ImageUrl = image.AbsoluteUri;
        if (int.TryParse(title.Year, out var year)) item.ProductionYear = year;
        return item;
    }

    private async Task<MediaSourceInfo[]> ReadAddonStreams(Uri addon, string type, string id, CancellationToken ct)
    {
        try { return await StremioProvider.StreamsAsync(addon, type, id, ct); }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) { return []; }
        catch (Exception error) when (IsProviderError(error, ct))
        {
            logger.LogWarning("JellyCloud could not read Stremio streams ({ErrorType}).", error.GetType().Name);
            return [];
        }
    }

    private async Task<MediaSourceInfo[]> ProbeVideoAsync(MediaSourceInfo[] sources, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        foreach (var batch in sources.Take(24).Chunk(4))
        {
            if (timeout.IsCancellationRequested) break;
            var probes = await Task.WhenAll(batch.Select(async original =>
            {
                var source = relay.Wrap(original);
                return await ProbeSourceAsync(source);
            }));
            var valid = probes.OfType<MediaSourceInfo>().ToArray();
            if (valid.Length > 0) return valid;
        }
        return [];

        async Task<MediaSourceInfo?> ProbeSourceAsync(MediaSourceInfo source)
        {
            try
            {
                using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                probeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var info = await encoder.GetMediaInfo(new MediaInfoRequest
                {
                    MediaSource = source, MediaType = DlnaProfileType.Video
                }, probeTimeout.Token);
                var video = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
                if (video is null) return null;

                source.MediaStreams = info.MediaStreams;
                source.DefaultAudioStreamIndex = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio)?.Index;
                source.RunTimeTicks = info.RunTimeTicks;
                var audioBitrate = info.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio)
                    .Sum(stream => stream.BitRate ?? 128000);
                var videoBitrate = video.BitRate is >= 100000 and <= 100000000 ? video.BitRate.Value
                    : Math.Clamp((video.Width ?? 1280) * (video.Height ?? 720) * 4, 1000000, 16000000);
                video.BitRate = videoBitrate;
                source.Bitrate = videoBitrate + audioBitrate;
                source.FallbackMaxStreamingBitrate = source.Bitrate;
                return source;
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                (error is FfmpegException or InvalidOperationException || IsProviderError(error, ct)))
            {
                logger.LogWarning("JellyCloud could not probe {SourceName} ({ErrorType}).", source.Name, error.GetType().Name);
                return null;
            }
        }
    }

    private static async Task<ChannelItemInfo[]> OneTouchItems(string? term, CancellationToken ct) =>
        (await OneTouchProvider.BrowseAsync(term, ct)).Select(title =>
        {
            var item = string.Equals(title.Kind, "movie", StringComparison.OrdinalIgnoreCase)
                ? new ChannelItemInfo
                {
                    Id = "ott-movie:" + title.Id, Name = title.Name,
                    Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Movie
                }
                : Folder("ott-show-" + title.Id, title.Name);
            item.ImageUrl = title.Image;
            item.ProductionYear = title.Year;
            return item;
        }).ToArray();

    private async Task<ChannelItemInfo[]> TryProviderItems(string name, Func<Task<ChannelItemInfo[]>> load, CancellationToken ct)
    {
        try { return await load(); }
        catch (Exception error) when (IsProviderError(error, ct))
        {
            logger.LogWarning("JellyCloud search provider {Provider} failed ({ErrorType}).", name, error.GetType().Name);
            return [];
        }
    }

    private static bool IsProviderError(Exception error, CancellationToken ct) =>
        CloudstreamProvider.IsExpected(error, ct)
        || error is HttpRequestException or InvalidDataException or ArgumentException or System.Text.Json.JsonException
            or System.Security.Cryptography.CryptographicException or FormatException
        || (error is OperationCanceledException && !ct.IsCancellationRequested);

    private static ChannelItemInfo ToonItem(ToonShort item) => new()
    {
        Id = "toon-play:" + item.Slug, Name = item.Name, ImageUrl = item.Poster,
        Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
        ContentType = ChannelMediaContentType.Movie
    };

    private static ChannelItemInfo StationItem(Station item) => new()
    {
        Id = item.Id, Name = item.Name, ImageUrl = item.Logo,
        Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
        ContentType = ChannelMediaContentType.Clip, IsLiveStream = true
    };

    private static ChannelItemInfo Folder(string id, string name) => new()
    {
        Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container
    };
}
