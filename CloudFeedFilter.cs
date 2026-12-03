using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Hosting;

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
        var previous = LocalFeed.Value; LocalFeed.Value = true;
        try { await next(); } finally { LocalFeed.Value = previous; }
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
                    query.SourceTypes = [SourceType.Library];
        try { return method!.Invoke(target, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null) {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw;
        }
    }
    public void Dispose() { if (ownsTarget && target is IDisposable disposable) disposable.Dispose(); }
}
