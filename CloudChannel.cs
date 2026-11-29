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
    public string DataVersion => "1";
    public string HomePageUrl => "https://github.com/phisher98/cloudstream-extensions-phisher";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.Adult;

    public bool IsEnabledFor(string userId) => Plugin.Current?.Configuration.EnableIptv == true;

    public string GetCacheKey(string? userId)
    {
        var config = Plugin.Current?.Configuration;
        return PlaylistProvider.Key($"{config?.EnableIptv}|{config?.PlaylistUrl}|{config?.SavedSearches}");
    }

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip]
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [];
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse());

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var config = Plugin.Current?.Configuration;
        if (config?.EnableIptv != true)
            return new ChannelItemResult { Items = [], TotalRecordCount = 0 };

        var searches = config.SavedSearches.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => value.Length <= 100).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        IEnumerable<ChannelItemInfo> items;
        if (string.IsNullOrEmpty(query.FolderId))
        {
            items = new[] { Folder("provider", "IPTV Player") }
                .Concat(searches.Select(value => Folder("search-" + PlaylistProvider.Key(value), value)));
        }
        else
        {
            var stations = await PlaylistProvider.GetAsync(config.PlaylistUrl, cancellationToken);
            if (query.FolderId == "provider")
            {
                items = stations.Select(item => item.Group).Distinct().Order(StringComparer.OrdinalIgnoreCase)
                    .Select(group => Folder("group-" + PlaylistProvider.Key(group), group));
            }
            else
            {
                var search = searches.FirstOrDefault(value => query.FolderId == "search-" + PlaylistProvider.Key(value));
                items = stations.Where(item => search is not null
                        ? item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        : query.FolderId == "group-" + PlaylistProvider.Key(item.Group))
                    .Select(item => new ChannelItemInfo
                    {
                        Id = item.Id, Name = item.Name, ImageUrl = item.Logo,
                        Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                        ContentType = ChannelMediaContentType.Clip, IsLiveStream = true
                    });
            }
        }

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
        if (config?.EnableIptv != true) return [];

        try
        {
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
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or ArgumentException
            || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("JellyCloud could not load playback information ({ErrorType}).", error.GetType().Name);
            return [];
        }
    }

    private static ChannelItemInfo Folder(string id, string name) => new()
    {
        Id = id, Name = name, Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container
    };
}
