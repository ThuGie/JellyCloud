using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace JellyCloud;

internal sealed partial class PlaylistProvider
{
    public const string DefaultUrl = "https://raw.githubusercontent.com/phisher98/TVVVV/main/15APR2024.m3u";
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 8 });
    private static readonly SemaphoreSlim Refresh = new(1);

    public static async Task<IReadOnlyList<Station>> GetAsync(string? address, CancellationToken cancellationToken)
    {
        address = string.IsNullOrWhiteSpace(address) ? DefaultUrl : address.Trim();
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
            throw new ArgumentException("Enter an HTTPS playlist URL without embedded credentials.");

        if (Cache.TryGetValue<IReadOnlyList<Station>>(uri, out var cached) && cached is not null)
            return cached;

        await Refresh.WaitAsync(cancellationToken);
        try
        {
            if (Cache.TryGetValue(uri, out cached) && cached is not null)
                return cached;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (data.Length + read > MaximumBytes)
                    throw new InvalidDataException("The playlist exceeds 4 MB.");
                data.Write(buffer, 0, read);
            }

            var stations = Parse(Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length), uri);
            Cache.Set(uri, stations, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15), Size = 1 });
            return stations;
        }
        finally
        {
            Refresh.Release();
        }
    }

    internal static IReadOnlyList<Station> Parse(string text, Uri playlist)
    {
        using var lines = new StringReader(text.TrimStart('\uFEFF', ' ', '\r', '\n'));
        if (lines.ReadLine()?.StartsWith("#EXTM3U", StringComparison.Ordinal) != true)
            throw new InvalidDataException("The source did not return an extended M3U playlist.");

        var results = new Dictionary<string, Station>(StringComparer.Ordinal);
        string? name = null;
        var group = "Other";
        string? logo = null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (lines.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var inQuotes = false;
                var separator = -1;
                for (var i = 8; i < line.Length; i++)
                {
                    if (line[i] == '"') inQuotes = !inQuotes;
                    if (line[i] != ',' || inQuotes) continue;
                    separator = i;
                    break;
                }
                name = separator >= 0 ? line[(separator + 1)..].Trim() : null;
                var attributes = Attributes().Matches(separator >= 0 ? line[..separator] : line)
                    .GroupBy(match => match.Groups[1].Value)
                    .ToDictionary(matches => matches.Key, matches => matches.Last().Groups[2].Value);
                group = attributes.GetValueOrDefault("group-title") is { Length: > 0 } label ? label : "Other";
                logo = SafeUrl(playlist, attributes.GetValueOrDefault("tvg-logo"))?.AbsoluteUri;
                headers = new(StringComparer.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("#EXTVLCOPT:http-", StringComparison.Ordinal))
            {
                if (line.StartsWith("#EXTVLCOPT:http-referrer=", StringComparison.Ordinal)) headers["Referer"] = line["#EXTVLCOPT:http-referrer=".Length..];
                if (line.StartsWith("#EXTVLCOPT:http-user-agent=", StringComparison.Ordinal)) headers["User-Agent"] = line["#EXTVLCOPT:http-user-agent=".Length..];
            }
            else if (name is { Length: > 0 } && line.Length > 0 && line[0] != '#')
            {
                var pipe = line.IndexOf('|');
                var url = SafeUrl(playlist, pipe < 0 ? line : line[..pipe]);
                if (url is not null)
                {
                    var id = Key(name + "\n" + group + "\n" + url.AbsoluteUri);
                    results.TryAdd(id, new Station(id, name, group, logo, url, headers));
                }
                name = null;
            }
        }
        return results.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static Uri? SafeUrl(Uri root, string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(root, value, out var result)
        && result.Scheme is "https" or "http" && result.UserInfo.Length == 0 ? result : null;

    internal static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    [GeneratedRegex("""(group-title|tvg-logo)="([^"]*)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Attributes();
}

internal sealed record Station(string Id, string Name, string Group, string? Logo, Uri Url, Dictionary<string, string> Headers);
