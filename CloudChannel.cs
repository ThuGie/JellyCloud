using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class CloudChannel(ILogger<CloudChannel> logger) : IChannel, IRequiresMediaInfoCallback, IHasCacheKey
{
    public string Name => "JellyCloud";
    public string Description => "Browse Cloudstream providers available in Jellyfin.";
    public string DataVersion => "2";
    public string HomePageUrl => "https://github.com/phisher98/cloudstream-extensions-phisher";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.Adult;

    public bool IsEnabledFor(string userId) => Plugin.Current?.Configuration is { } config && (config.EnableOneTouch || config.EnableIptv);

    public string GetCacheKey(string? userId)
    {
        var config = Plugin.Current?.Configuration;
        return PlaylistProvider.Key($"{config?.EnableOneTouch}|{config?.EnableIptv}|{config?.PlaylistUrl}|{config?.SavedSearches}");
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
        if (config is null || (!config.EnableOneTouch && !config.EnableIptv))
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };

        var searches = config.SavedSearches.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length <= 100).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        IEnumerable<ChannelItemInfo> items;
        if (string.IsNullOrEmpty(query.FolderId))
        {
            var root = new List<ChannelItemInfo>();
            if (config.EnableOneTouch) root.Add(Folder("ott", "OneTouchTV · Movies & Series"));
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
        else if (query.FolderId == "ott" || query.FolderId.StartsWith("search-", StringComparison.Ordinal))
        {
            var term = searches.FirstOrDefault(value => query.FolderId == "search-" + PlaylistProvider.Key(value));
            var found = new List<ChannelItemInfo>();
            if (config.EnableOneTouch && (query.FolderId == "ott" || term is not null))
            {
                foreach (var title in await OneTouchProvider.BrowseAsync(term, cancellationToken))
                {
                    var folder = Folder("ott-show-" + title.Id, title.Name);
                    folder.ImageUrl = title.Image;
                    folder.ProductionYear = title.Year;
                    found.Add(folder);
                }
            }
            if (config.EnableIptv && term is not null)
            {
                var stations = await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken);
                found.AddRange(stations.Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(StationItem));
            }
            items = found;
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
        if (config is null || (!config.EnableOneTouch && !config.EnableIptv)) return [];

        try
        {
            if (id.StartsWith("ott-play:", StringComparison.Ordinal))
            {
                var parts = id.Split(':');
                return config.EnableOneTouch && parts.Length == 3
                    ? await OneTouchProvider.GetMediaAsync(parts[1], parts[2], cancellationToken) : [];
            }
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
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or ArgumentException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or FormatException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("JellyCloud could not load playback information ({ErrorType}).", error.GetType().Name);
            return [];
        }
    }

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
