using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class CatalogEnricher(CatalogIndex index, CloudstreamProvider sources, CatalogMetadata metadata, ILogger<CatalogEnricher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (Plugin.Current?.Configuration is not { EnableCatalogIndex: true, EnableCatalogMetadata: true } config)
            { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); continue; }
            var items = index.Filter(config, null, null).ToArray();
            var budget = Math.Clamp(config.CatalogMetadataPerDay, 0, 10000) - items.Count(item => item.Title.JellyfinChecked > DateTimeOffset.UtcNow.AddDays(-1));
            var candidates = items.Where(item => item.Title.ClassificationVersion < 1 || item.Title.Versions is null || item.Title.JellyfinChecked is null || item.Title.JellyfinChecked < DateTimeOffset.UtcNow.AddDays(-30))
                .GroupBy(item => item.Title.Package).SelectMany(group => group.OrderByDescending(item => item.Title.Year).Take(1)).Take(Math.Min(32, Math.Max(0, budget))).ToArray();
            foreach (var candidate in candidates)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var title = candidate.Title;
                try { title = await sources.ClassifyAsync(config, title, timeout.Token); }
                catch (Exception error) when (CloudstreamProvider.IsExpected(error, stoppingToken))
                { logger.LogDebug("Catalog metadata unavailable for {Provider} ({Type}).", title.Provider, error.GetType().Name); }
                using var metadataTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                metadataTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                try { title = await metadata.EnrichAsync(title, metadataTimeout.Token); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested && (CloudstreamProvider.IsExpected(error, stoppingToken) || error is ArgumentException))
                { logger.LogDebug("Jellyfin metadata lookup unavailable ({Type}).", error.GetType().Name); }
                await index.RememberAsync([title with { JellyfinChecked = DateTimeOffset.UtcNow }], stoppingToken, persist: false);
                await Task.Delay(500, stoppingToken);
            }
            if (candidates.Length > 0) await index.FlushDiscoveriesAsync(stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(candidates.Length == 0 ? 120 : 5), stoppingToken);
        }
    }
}
