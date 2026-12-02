using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace JellyCloud;

public sealed class StreamRelay(IServerApplicationHost host)
{
    internal sealed class Session(Uri root, Dictionary<string,string> headers, string local, bool rootPlaylist = false)
    {
        public Uri Root { get; } = root;
        public bool IsPlaylist(Uri uri) => (rootPlaylist && uri == Root) || Playlists.ContainsKey(uri.AbsoluteUri) || uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        public Dictionary<string,string> Headers { get; } = headers;
        public string Local { get; } = local;
        public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset Accessed { get; set; } = DateTimeOffset.UtcNow;
        public ConcurrentDictionary<string,Uri> Resources { get; } = new();
        public ConcurrentDictionary<string,bool> Playlists { get; } = new();
        public string Link(Uri uri, bool playlist = false)
        {
            if (uri.Scheme == "data") return uri.AbsoluteUri;
            if (uri.Scheme is not ("http" or "https")) throw new InvalidDataException("Unsupported stream resource.");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)).AsSpan(0,16));
            if (Resources.Count >= 16384 && !Resources.ContainsKey(key)) throw new InvalidDataException("Stream playlist is too large.");
            Resources[key] = uri;
            if (playlist) Playlists[uri.AbsoluteUri] = true;
            var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (!new[] { ".m3u8", ".ts", ".m4s", ".mp4", ".aac", ".mp3", ".vtt", ".webvtt", ".key" }.Contains(extension)) extension = ".ts";
            if (playlist) extension = ".m3u8";
            return Local + "/" + key + "/file" + extension;
        }
    }
    private readonly ConcurrentDictionary<string,Session> sessions = new();
    private readonly object gate = new();
    internal MediaSourceInfo Wrap(MediaSourceInfo source, bool force = false)
    {
        if (source.Container == "dash") return source;
        if (!force && source.RequiredHttpHeaders.Count == 0 && source.Container != "hls") return source;
        source = JsonSerializer.Deserialize<MediaSourceInfo>(JsonSerializer.Serialize(source))!;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var root = new Uri(source.Path);
        var local = host.GetLocalApiUrl("127.0.0.1", "http", host.HttpPort).TrimEnd('/') + "/JellyCloud/Stream/" + token;
        var session = new Session(root, new(source.RequiredHttpHeaders, StringComparer.OrdinalIgnoreCase), local, source.Container == "hls");
        lock (gate)
        {
            foreach (var old in sessions.Where(pair => Expired(pair.Value)).ToArray()) sessions.TryRemove(old.Key, out _);
            while (sessions.Count >= 64) sessions.TryRemove(sessions.MinBy(pair => pair.Value.Accessed).Key, out _);
            sessions[token] = session;
        }
        source.Path = session.Link(root);
        source.RequiredHttpHeaders = new Dictionary<string,string>();
        source.SupportsDirectPlay = false;
        return source;
    }
    private static bool Expired(Session session) => DateTimeOffset.UtcNow - session.Accessed > TimeSpan.FromMinutes(30) || DateTimeOffset.UtcNow - session.Created > TimeSpan.FromHours(8);
    internal Session? Get(string token)
    {
        if (!sessions.TryGetValue(token, out var session)) return null;
        if (Expired(session)) { sessions.TryRemove(token, out _); return null; }
        session.Accessed = DateTimeOffset.UtcNow;
        return session;
    }
    internal static string Rewrite(Session session, Uri origin, string playlist)
    {
        var nextPlaylist = false;
        return string.Join('\n', playlist.Split('\n').Select(line => {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) return line;
            if (trimmed.StartsWith('#')) {
                if (trimmed.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) nextPlaylist = true;
                var playlistUri = trimmed.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal) && trimmed.Contains("TYPE=AUDIO", StringComparison.Ordinal)
                    || trimmed.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.Ordinal);
                return Regex.Replace(line, "URI=\"([^\"]+)\"", match => "URI=\"" + session.Link(new Uri(origin, match.Groups[1].Value), playlistUri) + "\"");
            }
            var resource = session.Link(new Uri(origin, trimmed), nextPlaylist); nextPlaylist = false; return resource;
        }));
    }
}

[ApiController]
[AllowAnonymous]
[Route("JellyCloud/Stream/{token}/{resource}/{file}")]
public sealed class StreamRelayController(StreamRelay relay) : ControllerBase
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, MaxConnectionsPerServer = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, token) => {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
            foreach (var address in addresses.Where(StremioProvider.IsPublicAddress).OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)) {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); if (token.IsCancellationRequested) throw; }
            }
            throw new HttpRequestException("No reachable public stream host.");
        }
    }) { Timeout = TimeSpan.FromSeconds(30) };

    [HttpGet]
    [HttpHead]
    public async Task<IActionResult> Read(string token, string resource, string file, CancellationToken ct)
    {
        var session = relay.Get(token);
        if (session is null || !session.Resources.TryGetValue(resource, out var url)) return NotFound();
        var knownPlaylist = session.IsPlaylist(url);
        for (var redirects = 0; redirects < 5; redirects++)
        {
            if (url.Scheme is not ("https" or "http") || !url.IsDefaultPort || url.UserInfo.Length != 0) return BadRequest();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var header in session.Headers)
            {
                if (!url.Host.Equals(session.Root.Host, StringComparison.OrdinalIgnoreCase) && (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))) continue;
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (!request.Headers.Contains("User-Agent")) request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            if (!knownPlaylist && Request.Headers.TryGetValue("Range", out var range)) request.Headers.TryAddWithoutValidation("Range", range.ToString());
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next) { url = new Uri(url, next); continue; }
            if (!response.IsSuccessStatusCode) return StatusCode((int)response.StatusCode);
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var playlist = knownPlaylist || url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
            Response.Headers.CacheControl = "private, no-store";
            if (playlist)
            {
                if (response.Content.Headers.ContentLength > 2 * 1024 * 1024) return StatusCode(502);
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var block = new byte[8192]; int read;
                while ((read = await input.ReadAsync(block, ct)) > 0) {
                    if (buffer.Length + read > 2 * 1024 * 1024) return StatusCode(502);
                    buffer.Write(block, 0, read);
                }
                var text = Encoding.UTF8.GetString(buffer.ToArray());
                if (!text.TrimStart('\uFEFF',' ','\r','\n').StartsWith("#EXTM3U", StringComparison.Ordinal)) return StatusCode(502);
                return Content(StreamRelay.Rewrite(session, url, text), "application/vnd.apple.mpegurl", Encoding.UTF8);
            }
            Response.StatusCode = (int)response.StatusCode;
            Response.ContentType = contentType;
            if (response.Content.Headers.ContentLength is { } length) Response.ContentLength = length;
            if (response.Content.Headers.ContentRange is { } contentRange) Response.Headers.ContentRange = contentRange.ToString();
            if (response.Headers.AcceptRanges.Count > 0) Response.Headers.AcceptRanges = string.Join(',', response.Headers.AcceptRanges);
            if (!HttpMethods.IsHead(Request.Method)) await response.Content.CopyToAsync(Response.Body, ct);
            return new EmptyResult();
        }
        return StatusCode(502);
    }
}
