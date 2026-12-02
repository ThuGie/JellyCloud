using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

[ApiController]
[Authorize]
[Route("JellyCloud/Media")]
public sealed class CatalogMediaController(ILibraryManager library, IUserManager users, IChannelManager channels,
    IMediaSourceManager media, IMediaEncoder encoder, CloudstreamProvider providers, StreamRelay relay, CatalogIndex index) : ControllerBase
{
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private sealed record Ticket(Guid UserId, Guid ItemId, string Name, MediaSourceInfo? Source, DateTimeOffset Expires);
    private static readonly ConcurrentDictionary<string, Ticket> Tickets = new();
    private static readonly SemaphoreSlim Downloads = new(2);

    private Jellyfin.Database.Implementations.Entities.User? Account() => Guid.TryParse(
        (User.FindFirst("Jellyfin-UserId") ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier))?.Value, out var id) ? users.GetUserById(id) : null;

    private BaseItem? Item(Guid id) => Account() is { } user ? library.GetItemById<BaseItem>(id, user) : null;

    [HttpGet("{id:guid}/Episodes")]
    public async Task<IActionResult> Episodes(Guid id, CancellationToken ct)
    {
        if (Item(id) is not { IsFolder: true, ChannelId: var channel } item || channel == Guid.Empty) return NotFound();
        var result = await channels.GetChannelItemsInternal(new InternalItemsQuery(Account()) {
            ParentId = item.Id, ChannelIds = [channel], Limit = 1000, EnableTotalRecordCount = true
        }, new Progress<double>(), ct);
        return Ok(new { name = item.Name, total = result.TotalRecordCount, canDownload = Account()!.HasPermission(PermissionKind.EnableContentDownloading),
            items = result.Items.Select(child => {
                var streams = Cache.TryGetValue<MediaSourceInfo>(("probe", child.Id), out var probe) ? probe!.MediaStreams : media.GetMediaStreams(child.Id);
                var version = child.Name.EndsWith(" · Dubbed", StringComparison.Ordinal) ? "Dubbed" : child.Name.EndsWith(" · Subbed", StringComparison.Ordinal) ? "Subbed" : child.Name.EndsWith(" · Raw", StringComparison.Ordinal) ? "Raw" : "Unknown";
                return new { id = child.Id.ToString("N"), name = child.Name, isFolder = child.IsFolder, number = child.IndexNumber, season = child.ParentIndexNumber,
                    version, audioLanguages = Languages(streams, MediaStreamType.Audio), subtitleLanguages = Languages(streams, MediaStreamType.Subtitle) };
            }) });
    }

    private static string[] Languages(IEnumerable<MediaStream> streams, MediaStreamType type) => streams.Where(stream => stream.Type == type)
        .Select(stream => CatalogLanguages.Normalize(stream.Language)).OfType<string>().Distinct().Order().ToArray();

    private async Task<MediaSourceInfo> Source(BaseItem item, CancellationToken ct)
    {
        if (Cache.TryGetValue<MediaSourceInfo>(("source", item.Id), out var cached)) return cached!;
        if (Plugin.Current?.Configuration is not { } config) throw new InvalidDataException("Plugin unavailable.");
        var episode = CloudstreamReference.TryDecode(item.ExternalId, "cs-episode:", out var reference);
        var native = !episode && !CloudstreamReference.TryDecode(item.ExternalId, "cs-movie:", out reference);
        var sources = native ? (await media.GetPlaybackMediaSources(item, Account(), true, false, ct)).ToArray()
            : await CloudChannel.NativeOneTouchAsync(config, reference, episode, ct) ?? await providers.StreamsAsync(config, reference, episode, ct);
        if (sources.FirstOrDefault() is not { } source) throw new InvalidDataException("This source returned no downloadable video. Try another source.");
        // Downloads must keep redirects and DNS resolution behind the relay's
        // public-address checks, including plain MP4 sources without headers.
        if (!(Uri.TryCreate(source.Path, UriKind.Absolute, out var path) && path.IsLoopback
            && path.AbsolutePath.StartsWith("/JellyCloud/Stream/", StringComparison.Ordinal))) source = relay.Wrap(source, force: true);
        Cache.Set(("source", item.Id), source, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3) });
        return source;
    }

    [HttpPost("{id:guid}/Inspect")]
    public async Task<IActionResult> Inspect(Guid id, CancellationToken ct)
    {
        if (Item(id) is not { IsFolder: false } item) return NotFound();
        try {
            var source = await Source(item, ct);
            if (!Cache.TryGetValue<MediaSourceInfo>(("probe", id), out var probe)) {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var info = await encoder.GetMediaInfo(new MediaInfoRequest { MediaSource = source, MediaType = MediaBrowser.Model.Dlna.DlnaProfileType.Video }, timeout.Token);
                probe = new MediaSourceInfo { MediaStreams = info.MediaStreams.Concat(source.MediaStreams.Where(stream => stream.IsExternal)).ToList() };
                Cache.Set(("probe", id), probe, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) });
            }
            var audio = Languages(probe!.MediaStreams, MediaStreamType.Audio); var subtitles = Languages(probe.MediaStreams, MediaStreamType.Subtitle);
            var parent = item;
            for (var depth = 0; depth < 8 && parent is not null; depth++, parent = library.GetItemById(parent.ParentId)) {
                if (!parent.ProviderIds.TryGetValue("JellyCloudIndex", out var sourceId)) continue;
                var entry = index.Filter(Plugin.Current!.Configuration, null, null).FirstOrDefault(entry => entry.Id == sourceId);
                if (entry is not null) await index.RememberAsync([entry.Title with {
                    AudioLanguages = (entry.Title.AudioLanguages ?? []).Concat(audio).Distinct().ToArray(),
                    SubtitleLanguages = (entry.Title.SubtitleLanguages ?? []).Concat(subtitles).Distinct().ToArray() }], ct);
                break;
            }
            return Ok(new { audioLanguages = audio, subtitleLanguages = subtitles });
        } catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) {
            return Problem("The source did not provide stream languages. Try another source or retry later.", statusCode: 502);
        }
    }

    [HttpPost("{id:guid}/Download")]
    [Authorize(Policy = Policies.Download)]
    public async Task<IActionResult> Prepare(Guid id, CancellationToken ct)
    {
        if (Item(id) is not { IsFolder: false } item || Account() is not { } user) return NotFound();
        try {
            var source = item.IsFileProtocol && System.IO.File.Exists(item.Path) ? null : await Source(item, ct);
            if (source?.IsInfiniteStream == true) return Problem("Live streams cannot be downloaded as a complete file.", statusCode: 400);
            if (source?.Container == "dash") return Problem("This source uses a format that cannot be downloaded here. Choose another source.", statusCode: 502);
            foreach (var old in Tickets.Where(pair => pair.Value.Expires < DateTimeOffset.UtcNow).ToArray()) Tickets.TryRemove(old.Key, out _);
            if (Tickets.Count >= 64) return StatusCode(429);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Tickets[token] = new(user.Id, item.Id, item.Name, source, DateTimeOffset.UtcNow.AddMinutes(2));
            return Ok(new { url = "JellyCloud/Media/Download/" + token });
        } catch (Exception error) when (CloudstreamProvider.IsExpected(error, ct)) {
            return Problem("This source has no downloadable video right now. Try another source or open the item in Jellyfin.", statusCode: 502);
        }
    }

    [AllowAnonymous]
    [HttpGet("Download/{token}")]
    public async Task<IActionResult> Download(string token, CancellationToken ct)
    {
        if (!Tickets.TryRemove(token, out var ticket) || ticket.Expires < DateTimeOffset.UtcNow) return NotFound();
        var user = users.GetUserById(ticket.UserId);
        if (user is null || user.HasPermission(PermissionKind.IsDisabled) || !user.HasPermission(PermissionKind.EnableContentDownloading)
            || library.GetItemById<BaseItem>(ticket.ItemId, user) is not { } item) return Forbid();
        if (ticket.Source is null) {
            if (!item.IsFileProtocol || !System.IO.File.Exists(item.Path)) return NotFound();
            return PhysicalFile(item.Path, "application/octet-stream", Path.GetFileName(item.Path), enableRangeProcessing: true);
        }
        if (!await Downloads.WaitAsync(0, ct)) return StatusCode(429);
        try {
            var args = new ProcessStartInfo(encoder.EncoderPath) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-nostdin", "-loglevel", "error", "-protocol_whitelist", "http,https,tcp,tls,crypto",
                "-i", ticket.Source.Path, "-map", "0:v:0", "-map", "0:a?", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
                "-threads", "2", "-movflags", "+frag_keyframe+empty_moov", "-f", "mp4", "pipe:1" }) args.ArgumentList.Add(arg);
            using var process = Process.Start(args) ?? throw new IOException("Download could not start.");
            process.ErrorDataReceived += (_, _) => { }; process.BeginErrorReadLine();
            using var cancellation = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
            try {
                var block = new byte[65536];
                var read = await process.StandardOutput.BaseStream.ReadAsync(block, ct);
                if (read == 0) return Problem("The source could not produce a video download. Try another source.", statusCode: 502);
                Response.ContentType = "video/mp4";
                var name = string.Concat(ticket.Name.Where(character => !char.IsControl(character) && character is not '/' and not '\\')).Trim();
                Response.Headers.ContentDisposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileNameStar = name + ".mp4" }.ToString();
                Response.Headers.CacheControl = "private, no-store";
                await Response.Body.WriteAsync(block.AsMemory(0, read), ct);
                await process.StandardOutput.BaseStream.CopyToAsync(Response.Body, ct);
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0) HttpContext.Abort();
                return new EmptyResult();
            } finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None); } }
        } finally { Downloads.Release(); }
    }
}
