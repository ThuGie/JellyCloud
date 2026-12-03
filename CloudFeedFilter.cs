using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace JellyCloud;

// Channel items are materialized in Jellyfin's database for native playback.
// Keep them out of ordinary library feeds before pagination is applied.
public sealed class CloudFeedFilter : IAsyncActionFilter, IDisposable
{
    private readonly ILibraryManager library;
    private readonly IChannelManager channels;
    private readonly SemaphoreSlim gate = new(1);
    private Guid channelId;
    private Guid[] excluded = [];
    private HashSet<Guid> excludedSet = [];
    private long revision;
    private long cachedRevision = -1;

    public CloudFeedFilter(ILibraryManager library, IChannelManager channels)
    {
        this.library = library; this.channels = channels;
        library.ItemAdded += Changed; library.ItemRemoved += Changed;
    }
    private void Changed(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item.ChannelId != Guid.Empty) Interlocked.Increment(ref revision);
    }
    public void Dispose() { library.ItemAdded -= Changed; library.ItemRemoved -= Changed; gate.Dispose(); }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var type = context.Controller.GetType();
        if (type.Namespace != "Jellyfin.Api.Controllers" || type.Name is not ("ItemsController" or "UserItemsController" or "UserLibraryController" or "TvShowsController")) {
            await next(); return;
        }
        var args = context.ActionArguments;
        // Explicit item lookups and channel navigation must keep working.
        if (args.TryGetValue("ids", out var ids) && ids is Guid[] { Length: > 0 }) { await next(); return; }
        if (channelId == Guid.Empty) {
            var available = await channels.GetChannelsInternalAsync(new MediaBrowser.Model.Channels.ChannelQuery());
            channelId = available.Items.FirstOrDefault(item => item.Name == "JellyCloud")?.Id ?? Guid.Empty;
        }
        if (channelId == Guid.Empty) { await next(); return; }
        if (args.TryGetValue("parentId", out var parent) && parent is Guid parentId && parentId != Guid.Empty) {
            var item = library.GetItemById(parentId);
            if (parentId == channelId || item?.ChannelId == channelId) { await next(); return; }
        }
        if (args.TryGetValue("channelId", out var channel) && channel is Guid explicitChannel && explicitChannel == channelId) { await next(); return; }
        await gate.WaitAsync(context.HttpContext.RequestAborted);
        try {
            var current = Interlocked.Read(ref revision);
            if (cachedRevision != current) {
                excluded = library.GetItemIds(new InternalItemsQuery { ChannelIds = [channelId], Recursive = true }).Append(channelId).Distinct().ToArray();
                excludedSet = excluded.ToHashSet();
                cachedRevision = current;
            }
        } finally { gate.Release(); }
        if (args.TryGetValue("excludeItemIds", out var old) && old is Guid[] existing)
            args["excludeItemIds"] = existing.Length == 0 ? excluded : existing.Concat(excluded).Distinct().ToArray();
        var blocked = excludedSet;
        var result = await next();
        // Some resume/latest endpoints have no exclusion parameter.
        if (result.Result is ObjectResult { Value: QueryResult<BaseItemDto> page }) {
            var visible = page.Items.Where(item => !blocked.Contains(item.Id)).ToArray();
            var removed = page.Items.Count - visible.Length;
            if (removed > 0) { page.Items = visible; page.TotalRecordCount = Math.Max(0, page.TotalRecordCount - removed); }
        } else if (result.Result is ObjectResult { Value: IEnumerable<BaseItemDto> items }) {
            result.Result = new ObjectResult(items.Where(item => !blocked.Contains(item.Id)).ToArray());
        }
    }
}
