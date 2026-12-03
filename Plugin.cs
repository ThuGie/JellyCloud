using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace JellyCloud;

public sealed class Configuration : BasePluginConfiguration
{
    public bool FallbackToLibrary { get; set; } = true;
    public bool EnableCatalogMetadata { get; set; } = true;
    public int CatalogMetadataPerDay { get; set; } = 2000;
    public bool EnableCatalogIndex { get; set; } = true;
    public bool PublicCatalog { get; set; } = true;
    public int CatalogPagesPerProvider { get; set; } = 30;
    public bool EnableOneTouch { get; set; } = true;
    public bool EnableToonTales { get; set; } = true;
    public string CloudstreamExtensions { get; set; } = "";
    public string StremioAddonUrls { get; set; } = "";
    public bool HasEnabledProvider() => EnableOneTouch || EnableToonTales || EnableIptv || GetStremioAddons().Length > 0 || CloudstreamProvider.Enabled(this).Length > 0;

    internal Uri[] GetStremioAddons() => StremioAddonUrls
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(StremioProvider.Manifest).OfType<Uri>().Distinct().Take(8).ToArray();
    public bool EnableIptv { get; set; }
    public string PlaylistUrl { get; set; } = "";
    public string SavedSearches { get; set; } = "";
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        var library = services.LastOrDefault(service => service.ServiceType == typeof(MediaBrowser.Controller.Library.ILibraryManager));
        if (library is not null) {
            services.Remove(library);
            services.Add(new ServiceDescriptor(library.ServiceType, provider => {
                var target = library.ImplementationInstance ?? library.ImplementationFactory?.Invoke(provider)
                    ?? ActivatorUtilities.CreateInstance(provider, library.ImplementationType!);
                return CloudFeedLibraryProxy.Wrap((MediaBrowser.Controller.Library.ILibraryManager)target, library.ImplementationType is not null);
            }, library.Lifetime));
        }
        services.AddSingleton<CloudFeedFilter>();
        services.AddHostedService<CloudFeedBinding>();
        services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options => options.Filters.AddService<CloudFeedFilter>());
        services.AddHostedService<StockCatalogWeb>();
        services.AddSingleton<CloudstreamEngine>();
        services.AddSingleton<CloudstreamProvider>();
        services.AddSingleton<StreamRelay>();
        services.AddSingleton<CatalogIndex>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<CatalogIndex>());
        services.AddSingleton<CatalogMetadata>();
        services.AddHostedService<CatalogEnricher>();
        services.AddSingleton<IChannel, CloudChannel>();
    }
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => Current = this;

    public override Guid Id => new("35df82a7-a15b-422c-8893-e631254c3b11");
    public override string Name => "JellyCloud";
    public override string Description => "Browse native Cloudstream provider ports in Jellyfin.";
    public static Plugin? Current { get; private set; }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new() { Name = "JellyCloudCatalog", EmbeddedResourcePath = "JellyCloud.Web.catalog.html", EnableInMainMenu = true, DisplayName = "Browse catalog", MenuIcon = "movie" };
        yield return new() { Name = "JellyCloudOpen", EmbeddedResourcePath = "JellyCloud.Web.open.html" };
        yield return new() { Name = "JellyCloud", EmbeddedResourcePath = "JellyCloud.Web.settings.html", EnableInMainMenu = true, DisplayName = "JellyCloud", MenuIcon = "cloud" };
    }
}
