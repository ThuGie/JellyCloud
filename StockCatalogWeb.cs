using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JellyCloud;

public sealed class StockCatalogWeb(ILogger<StockCatalogWeb> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var assembly = AssemblyLoadContext.All.SelectMany(context => context.Assemblies)
                .FirstOrDefault(candidate => candidate.GetName().Name == "Jellyfin.Plugin.FileTransformation");
            var register = assembly?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")?.GetMethods()
                .SingleOrDefault(method => method.Name == "RegisterTransformation" && method.GetParameters().Length == 1
                    && method.GetParameters()[0].ParameterType.FullName == "Newtonsoft.Json.Linq.JObject");
            if (register is null)
            {
                logger.LogWarning("JellyCloud stock menu integration requires File Transformation.");
                return Task.CompletedTask;
            }
            foreach (var transform in new[] {
                ("35df82a7-a15b-422c-8893-e631254c3b12", "config.json", nameof(TransformConfig)),
                ("35df82a7-a15b-422c-8893-e631254c3b13", "index.html", nameof(TransformIndex))
            })
            {
                var json = JsonSerializer.Serialize(new { id = transform.Item1, fileNamePattern = transform.Item2,
                    callbackAssembly = typeof(StockCatalogWeb).Assembly.FullName, callbackClass = typeof(StockCatalogWeb).FullName,
                    callbackMethod = transform.Item3 });
                var payload = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [json]);
                register.Invoke(null, [payload]);
            }
        }
        catch (Exception error) { logger.LogError(error, "JellyCloud could not register its stock catalog menu."); }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public static string TransformConfig(Dictionary<string,string> payload)
    {
        var original = payload.GetValueOrDefault("contents") ?? "";
        try
        {
            if (JsonNode.Parse(original) is not JsonObject config) return original;
            var links = config["menuLinks"] as JsonArray;
            if (links is null) config["menuLinks"] = links = new JsonArray();
            const string url = "#/home?jellycloud=catalog";
            if (links.OfType<JsonObject>().Any(link => link["url"]?.ToString() == url)) return original;
            links.Add(new JsonObject { ["name"] = "Cloud catalog", ["url"] = url, ["icon"] = "cloud" });
            return config.ToJsonString();
        }
        catch (JsonException) { return original; }
    }

    public static string TransformIndex(Dictionary<string,string> payload)
    {
        var html = payload.GetValueOrDefault("contents") ?? "";
        if (html.Contains("data-jellycloud-catalog", StringComparison.Ordinal)) return html;
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return html;
        var version = typeof(Plugin).Assembly.GetName().Version!.ToString();
        html = html.Insert(end, $"<script data-jellycloud-catalog defer src=\"../JellyCloud/Web/{version}/catalog.js\"></script>");
        var head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (head < 0) return html;
        // Hide the previous home/catalog before deferred theme scripts render it.
        // Only this route is affected; the native header remains available.
        return html.Insert(head, "<style>html[data-jellycloud-catalog] .jn-root .jn-content,html[data-jellycloud-catalog] #indexPage{visibility:hidden!important}</style>"
            + "<script data-jellycloud-bootstrap>(function(){function s(){var h=location.hash.split('?'),p=new URLSearchParams(h[1]);document.documentElement.toggleAttribute('data-jellycloud-catalog',h[0]==='#/home'&&(p.get('jellycloud')==='catalog'||p.get('jellynet')==='cloud'));}s();addEventListener('hashchange',s);addEventListener('popstate',s);})();</script>");
    }
}

[ApiController]
[AllowAnonymous]
[Route("JellyCloud/Web")]
public sealed class StockCatalogAssetsController : ControllerBase
{
    [HttpGet("{version}/{asset}")]
    public IActionResult Script(string version, string asset)
    {
        if (version != typeof(Plugin).Assembly.GetName().Version!.ToString()) return NotFound();
        if (asset is not ("catalog.js" or "catalog.css")) return NotFound();
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream("JellyCloud.Web." + (asset == "catalog.js" ? "catalog-client.js" : "catalog.css"));
        if (stream is null) return NotFound();
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return File(stream, asset == "catalog.js" ? "text/javascript" : "text/css");
    }
}
