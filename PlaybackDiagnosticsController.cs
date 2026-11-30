using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JellyCloud;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("JellyCloud/Diagnostics")]
public sealed class PlaybackDiagnosticsController(CloudstreamProvider providers, ILibraryManager library, IMediaEncoder encoder) : ControllerBase
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };

    [HttpPost("Playback/{id:guid}")]
    public async Task<IActionResult> Playback(Guid id, CancellationToken ct)
    {
        var item = library.GetItemById(id);
        if (item is null || Plugin.Current?.Configuration is not { } config) return NotFound();
        var episode = CloudstreamReference.TryDecode(item.ExternalId, "cs-episode:", out var reference);
        if (!episode && !CloudstreamReference.TryDecode(item.ExternalId, "cs-movie:", out reference)) return BadRequest();
        var sources = await providers.StreamsAsync(config, reference, episode, ct);
        var reports = await Task.WhenAll(sources.Take(4).Select(async source => {
            var status = 0; string? contentType = null; string? probeError = null; var streams = 0;
            try {
                var url = new Uri(source.Path);
                if (await StremioProvider.IsPublicMediaAsync(url, ct)) {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    foreach (var header in source.RequiredHttpHeaders) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    status = (int)response.StatusCode; contentType = response.Content.Headers.ContentType?.MediaType;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var info = await encoder.GetMediaInfo(new MediaInfoRequest { MediaSource = source, MediaType = DlnaProfileType.Video }, timeout.Token);
                streams = info.MediaStreams.Count;
            } catch (Exception error) when (!ct.IsCancellationRequested) {
                probeError = System.Text.RegularExpressions.Regex.Replace(error.Message, @"https?://[^\s]+", "[upstream]");
            }
            return new { source.Name, host = new Uri(source.Path).Host, source.Container, headers = source.RequiredHttpHeaders.Keys.ToArray(), httpStatus = status, contentType, streams, probeError };
        }));
        return Ok(new { item.Name, resolved = sources.Length, sources = reports });
    }
}
