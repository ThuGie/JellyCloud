using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;

namespace JellyCloud;

public sealed class CloudFeedBinding(ILibraryManager library) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) { BaseItem.LibraryManager = library; return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class CloudFeedFilter(ILibraryManager library) : IAsyncActionFilter
{
    internal static readonly AsyncLocal<bool> LocalFeed = new();
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var type = context.Controller.GetType();
        if (type.Namespace != "Jellyfin.Api.Controllers" || type.Name is not ("ItemsController" or "UserItemsController" or "UserLibraryController" or "TvShowsController")) {
            await next(); return;
        }
        var args = context.ActionArguments;
        if (args.TryGetValue("ids", out var ids) && ids is Guid[] { Length: > 0 }) { await next(); return; }
        foreach (var key in new[] { "parentId", "itemId", "seriesId", "seasonId", "channelId" }) {
            if (!args.TryGetValue(key, out var value) || value is not Guid id || id == Guid.Empty) continue;
            var item = library.GetItemById(id);
            if (item is Channel || item?.ChannelId != Guid.Empty && item?.ChannelId is not null) { await next(); return; }
        }
        // BaseItem's static binding can be assigned again by core startup.
        BaseItem.LibraryManager = library is CloudFeedLibraryProxy ? library : CloudFeedLibraryProxy.Wrap(library, false);
        var previous = LocalFeed.Value; LocalFeed.Value = true;
        try {
            var result = await next();
            if (result.Result is ObjectResult { Value: QueryResult<BaseItemDto> page }) {
                var visible = page.Items.Where(item => item.SourceType != "Channel").ToArray();
                page.TotalRecordCount = Math.Max(0, page.TotalRecordCount - (page.Items.Count - visible.Length)); page.Items = visible;
            } else if (result.Result is ObjectResult { Value: IEnumerable<BaseItemDto> items })
                result.Result = new ObjectResult(items.Where(item => item.SourceType != "Channel").ToArray());
        } finally { LocalFeed.Value = previous; }
    }
}

// Scope the existing native queries, preserving Jellyfin's own sorting,
// pagination, access checks and filters. No exclusion-ID lists or DTO pruning.
public class CloudFeedLibraryProxy : DispatchProxy, IDisposable
{
    private ILibraryManager target = null!;
    private bool ownsTarget;
    public static ILibraryManager Wrap(ILibraryManager target, bool ownsTarget)
    {
        var proxy = Create<ILibraryManager, CloudFeedLibraryProxy>();
        ((CloudFeedLibraryProxy)(object)proxy).target = target;
        ((CloudFeedLibraryProxy)(object)proxy).ownsTarget = ownsTarget;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (CloudFeedFilter.LocalFeed.Value && args is not null)
            foreach (var query in args.OfType<InternalItemsQuery>())
                if (query.SourceTypes.Length == 0 && query.ChannelIds.Count == 0 && query.ItemIds.Length == 0)
                {
                    // Scope by physical media folders, not virtual collection IDs.
                    if (query.TopParentIds.Length == 0 && query.ParentId == Guid.Empty)
                    {
                        CloudFeedFilter.LocalFeed.Value = false;
                        try { query.TopParentIds = target.GetVirtualFolders().Select(folder => Guid.TryParse(folder.ItemId, out var id) ? target.GetItemById(id) as CollectionFolder : null).OfType<CollectionFolder>().Where(folder => query.User is null || folder.IsVisible(query.User, false)).SelectMany(folder => folder.GetPhysicalFolders()).Select(folder => folder.Id).Distinct().ToArray(); }
                        finally { CloudFeedFilter.LocalFeed.Value = true; }
                    }
                }
        try { return method!.Invoke(target, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null) {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw;
        }
    }
    public void Dispose() { if (ownsTarget && target is IDisposable disposable) disposable.Dispose(); }
}
