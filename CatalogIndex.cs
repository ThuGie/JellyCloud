using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class CatalogIndex : BackgroundService
{
    private readonly string directory;
    private readonly CloudstreamProvider provider;
    private readonly ILogger<CatalogIndex> logger;
    private readonly SemaphoreSlim discoverySave = new(1);
    private readonly SemaphoreSlim refresh = new(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IndexedTitle> discovered = new();
    private IndexSnapshot snapshot = new([], [], null);
    private long revision;
    internal long Revision => Interlocked.Read(ref revision);
    public CatalogIndex(IApplicationPaths paths, CloudstreamProvider provider, ILogger<CatalogIndex> logger)
    {
        directory = Path.Combine(paths.DataPath, "jellycloud-catalog");
        this.provider = provider;
        this.logger = logger;
        try
        {
            var extra = Path.Combine(directory, "discovered.json");
            if (File.Exists(extra)) foreach (var item in JsonSerializer.Deserialize<IndexedTitle[]>(File.ReadAllText(extra)) ?? []) discovered[item.Id] = item;
            var path = Path.Combine(directory, "index.json");
            if (File.Exists(path)) snapshot = JsonSerializer.Deserialize<IndexSnapshot>(File.ReadAllText(path)) ?? snapshot;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            logger.LogWarning("Could not restore JellyCloud catalog ({Type}).", error.GetType().Name);
        }
    }

    internal IndexSnapshot Snapshot => Volatile.Read(ref snapshot);
    public bool Refreshing { get; private set; }

    internal IndexedTitle[] Find(Configuration config, string? query, string? package, int skip, int limit) =>
        Filter(config, query, package).Skip(Math.Max(0, skip)).Take(Math.Clamp(limit, 1, 100)).ToArray();

    internal IEnumerable<IndexedTitle> Filter(Configuration config, string? query, string? package)
    {
        var enabled = CloudstreamProvider.Enabled(config).ToHashSet(StringComparer.Ordinal);
        return discovered.Values.Concat(Snapshot.Titles).Where(item => item.Title is { Name.Length: > 0, Url.Length: > 0 }).DistinctBy(item => item.Id).Where(item => enabled.Contains(item.Title.Package))
            .Where(item => string.IsNullOrEmpty(package) || item.Title.Package == package)
            .Where(item => string.IsNullOrWhiteSpace(query) || Normalize(item.Title.Name).Contains(Normalize(query.Trim()), StringComparison.Ordinal))
            .OrderBy(item => item.Title.Name, StringComparer.OrdinalIgnoreCase);
    }

    internal static string Normalize(string value) => string.Concat(value.Normalize(System.Text.NormalizationForm.FormD)
        .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
        .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    internal async Task RememberAsync(IEnumerable<CloudstreamTitle> titles, CancellationToken ct, bool persist = true)
    {
        foreach (var title in titles)
        {
            if (string.IsNullOrWhiteSpace(title.Name) || string.IsNullOrWhiteSpace(title.Url)) continue;
            if (discovered.Count >= 100000) break;
            var id = CloudChannel.MediaSourceId(title.Package + "\n" + title.Provider + "\n" + title.Url);
            var previous = discovered.GetValueOrDefault(id) ?? Snapshot.Titles.FirstOrDefault(item => item.Id == id);
            var merged = title;
            if (previous?.Title.MetadataChecked is not null && title.MetadataChecked is null)
                merged = title with { Name = previous.Title.Name, Type = previous.Title.Type, Year = title.Year ?? previous.Title.Year,
                    Genres = (title.Genres ?? []).Concat(previous.Title.Genres ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    Overview = previous.Title.Overview, Ids = previous.Title.Ids, MetadataChecked = previous.Title.MetadataChecked, JellyfinChecked = previous.Title.JellyfinChecked,
                    Versions = previous.Title.Versions, AudioLanguages = previous.Title.AudioLanguages, SubtitleLanguages = previous.Title.SubtitleLanguages,
                    ClassificationVersion = previous.Title.ClassificationVersion, ReportedType = previous.Title.ReportedType, HasMovieVersions = previous.Title.HasMovieVersions };
            if (previous is not null) merged = merged with {
                Versions = merged.Versions ?? previous.Title.Versions,
                AudioLanguages = merged.AudioLanguages ?? previous.Title.AudioLanguages,
                SubtitleLanguages = merged.SubtitleLanguages ?? previous.Title.SubtitleLanguages };
            discovered[id] = new(id, merged, previous?.Seen ?? DateTimeOffset.UtcNow);
            Interlocked.Increment(ref revision);
        }
        if (persist) await SaveDiscoveredAsync(ct);
    }
    internal Task FlushDiscoveriesAsync(CancellationToken ct) => SaveDiscoveredAsync(ct);
    private async Task SaveDiscoveredAsync(CancellationToken ct)
    {
        await discoverySave.WaitAsync(ct);
        try {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, "discovered.tmp");
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(discovered.Values.ToArray()), ct);
            File.Move(temp, Path.Combine(directory, "discovered.json"), overwrite: true);
        } finally { discoverySave.Release(); }
    }
    internal int DiscoveredCount => discovered.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (Plugin.Current?.Configuration is { EnableCatalogIndex: true } config &&
                    (Snapshot.Updated is null || DateTimeOffset.UtcNow - Snapshot.Updated > TimeSpan.FromHours(24)
                     || CloudstreamProvider.Enabled(config).Any(package => !Snapshot.Providers.Any(state => state.Package == package))))
                    await RefreshAsync(config, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Catalog refresh failed ({Type}).", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    internal async Task RefreshAsync(Configuration config, CancellationToken ct)
    {
        if (!await refresh.WaitAsync(0, ct)) return;
        Refreshing = true;
        try
        {
            var enabled = CloudstreamProvider.Enabled(config);
            var titles = Snapshot.Titles.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var statuses = Snapshot.Providers.ToDictionary(item => item.Package, StringComparer.Ordinal);
            foreach (var package in enabled.OrderBy(package => statuses.ContainsKey(package)))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var added = 0;
                var pages = 0;
                var state = "Page limit reached";
                try
                {
                    for (var page = 1; page <= Math.Clamp(config.CatalogPagesPerProvider, 1, 200); page++)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(45));
                        var results = await provider.BrowseAsync(config, package, timeout.Token, page);
                        pages++;
                        var fresh = 0;
                        foreach (var title in results)
                        {
                            var id = CloudChannel.MediaSourceId(title.Package + "\n" + title.Provider + "\n" + title.Url);
                            if (!seen.Add(id)) continue;
                            fresh++;
                            titles[id] = new(id, title, titles.GetValueOrDefault(id)?.Seen ?? DateTimeOffset.UtcNow);
                        }
                        added += fresh;
                        if (results.Length == 0) { state = "No more browse results"; break; }
                        if (fresh == 0) { state = "Provider repeated a page"; break; }
                        await Task.Delay(300, ct);
                    }
                }
                catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct) || (error is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    state = "Provider unavailable; retaining previous entries";
                }
                statuses[package] = new(package, pages, added, state, DateTimeOffset.UtcNow);
                await SaveAsync(titles.Values.Take(250000).ToArray(), statuses.Values.ToArray(), ct);
            }
            await SaveAsync(titles.Values.Take(250000).ToArray(), statuses.Values.ToArray(), ct);
        }
        finally { Refreshing = false; refresh.Release(); }
    }

    private async Task SaveAsync(IndexedTitle[] titles, IndexedProvider[] providers, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var next = new IndexSnapshot(discovered.Values.Concat(titles).DistinctBy(item => item.Id).Take(250000).ToArray(), providers, DateTimeOffset.UtcNow);
        var temp = Path.Combine(directory, "index.tmp");
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(next), ct);
        File.Move(temp, Path.Combine(directory, "index.json"), overwrite: true);
        Volatile.Write(ref snapshot, next);
    }
}
internal sealed record IndexedTitle(string Id, CloudstreamTitle Title, DateTimeOffset Seen);
internal sealed record IndexedProvider(string Package, int Pages, int Found, string State, DateTimeOffset Checked);
internal sealed record IndexSnapshot(IndexedTitle[] Titles, IndexedProvider[] Providers, DateTimeOffset? Updated);
