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

public sealed class CloudChannel(ILogger<CloudChannel> logger, IMediaEncoder encoder) : IChannel, IRequiresMediaInfoCallback, IHasCacheKey
{
    public string Name => "JellyCloud";
    public string Description => "Browse Cloudstream providers available in Jellyfin.";
    public string DataVersion => "3";
    public string HomePageUrl => "https://github.com/phisher98/cloudstream-extensions-phisher";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.Adult;

    public bool IsEnabledFor(string userId) => Plugin.Current?.Configuration is { } config && config.HasEnabledProvider();

    public string GetCacheKey(string? userId)
    {
        var config = Plugin.Current?.Configuration;
        return PlaylistProvider.Key($"{config?.EnableOneTouch}|{config?.EnableToonTales}|{config?.EnableIptv}|{config?.PlaylistUrl}|{config?.SavedSearches}");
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

        var searches = config.SavedSearches.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length <= 100).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        IEnumerable<ChannelItemInfo> items;
        if (string.IsNullOrEmpty(query.FolderId))
        {
            var root = new List<ChannelItemInfo>();
            if (config.EnableOneTouch) root.Add(Folder("ott", "OneTouchTV · Movies & Series"));
            if (config.EnableToonTales) root.Add(Folder("toon", "ToonTales · Cartoons"));
            if (config.EnableIptv) root.Add(Folder("provider", "IPTV Player"));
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
                        SeriesName = episode.ShowName, Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                        ContentType = ChannelMediaContentType.Episode,
                        IndexNumber = int.TryParse(episode.Number, out var number) ? number : null
                    })
                : [];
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
                    (await ToonTalesProvider.SearchAsync(term, cancellationToken)).Select(ToonItem).ToArray(), cancellationToken));
            if (config.EnableIptv && term is not null)
                providers.Add(TryProviderItems("IPTV Player", async () =>
                    (await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken))
                        .Where(station => station.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(StationItem).ToArray(),
                    cancellationToken));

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
            if (id.StartsWith("ott-play:", StringComparison.Ordinal))
            {
                var parts = id.Split(':');
                return config.EnableOneTouch && parts.Length == 3
                    ? await ProbeVideoAsync(await OneTouchProvider.GetMediaAsync(parts[1], parts[2], cancellationToken), cancellationToken) : [];
            }
            if (id.StartsWith("toon-play:", StringComparison.Ordinal))
                return config.EnableToonTales
                    ? await ProbeVideoAsync(await ToonTalesProvider.GetMediaAsync(id[10..], cancellationToken), cancellationToken) : [];

            if (!config.EnableIptv) return [];
            var station = (await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken))
                .FirstOrDefault(item => item.Id == id);
            if (station is null) return [];

            return [new MediaSourceInfo
            {
                Id = id, Name = "IPTV Player", Path = station.Url.AbsoluteUri,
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

    private async Task<MediaSourceInfo[]> ProbeVideoAsync(MediaSourceInfo[] sources, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));

        var probes = await Task.WhenAll(sources.Take(4).Select(async source =>
        {
            try
            {
                var info = await encoder.GetMediaInfo(new MediaInfoRequest
                {
                    MediaSource = source, MediaType = DlnaProfileType.Video
                }, timeout.Token);
                var video = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
                if (video is null) return null;

                source.MediaStreams = info.MediaStreams;
                source.DefaultAudioStreamIndex = info.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio)?.Index;
                source.RunTimeTicks = info.RunTimeTicks;
                source.Bitrate = info.Bitrate;
                return source;
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                (error is FfmpegException or InvalidOperationException || IsProviderError(error, ct)))
            {
                logger.LogWarning("JellyCloud could not probe {SourceName} ({ErrorType}).", source.Name, error.GetType().Name);
                return null;
            }
        }));
        return probes.OfType<MediaSourceInfo>().ToArray();
    }

    private static async Task<ChannelItemInfo[]> OneTouchItems(string? term, CancellationToken ct) =>
        (await OneTouchProvider.BrowseAsync(term, ct)).Select(title =>
        {
            var folder = Folder("ott-show-" + title.Id, title.Name);
            folder.ImageUrl = title.Image;
            folder.ProductionYear = title.Year;
            return folder;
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
        error is HttpRequestException or InvalidDataException or ArgumentException or System.Text.Json.JsonException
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
