using System.Net;
using System.Text.RegularExpressions;
using UaLampa.Api.Models;
using UaLampa.Api.Options;
using UaLampa.Api.Services;
using UaLampa.Api.Sources;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string? port = Environment.GetEnvironmentVariable("PORT");
if (string.IsNullOrWhiteSpace(port))
{
    port = "5000";
}
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

string? configuredPublicBase = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
if (string.IsNullOrWhiteSpace(configuredPublicBase))
{
    configuredPublicBase = builder.Configuration["PublicBaseUrl"];
}

string? flareSolverrUrl = Environment.GetEnvironmentVariable("FLARESOLVERR_URL");
if (string.IsNullOrWhiteSpace(flareSolverrUrl))
{
    flareSolverrUrl = builder.Configuration["FlareSolverrUrl"];
}

builder.Services.AddHttpClient("Scraper", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk-UA,uk;q=0.9,en;q=0.7");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    AllowAutoRedirect = true
});

builder.Services.AddHttpClient("FlareSolverr", client =>
{
    client.Timeout = TimeSpan.FromSeconds(45);
});

builder.Services.AddHttpClient("StreamProxy", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk-UA,uk;q=0.9,en;q=0.7");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    AllowAutoRedirect = true
});

AppSourcesSection sourcesSection = builder.Configuration.GetSection("Sources").Get<AppSourcesSection>() ?? new AppSourcesSection();
foreach (SiteSourceOptions siteOptions in sourcesSection.Sites)
{
    SiteSourceOptions captured = siteOptions;
    builder.Services.AddTransient<IVideoSource>(serviceProvider =>
    {
        IHttpClientFactory factory = serviceProvider.GetRequiredService<IHttpClientFactory>();
        return new ConfigurableDleSource(
            factory.CreateClient("Scraper"),
            factory.CreateClient("FlareSolverr"),
            captured,
            flareSolverrUrl);
    });
}

WebApplication app = builder.Build();
app.UseCors();

app.MapGet("/api/health", (IEnumerable<IVideoSource> sources) =>
{
    List<string> enabledNames = sources
        .Where(source => source.IsEnabled)
        .Select(source => source.Name)
        .ToList();

    return Results.Ok(new
    {
        status = "ok",
        enabledSources = enabledNames,
        flareSolverrEnabled = !string.IsNullOrWhiteSpace(flareSolverrUrl)
    });
});

app.MapGet("/api/search", async (
    string? title,
    string? original,
    string? alt,
    int? year,
    string? type,
    int? season,
    int? episode,
    string? tmdbId,
    string? imdbId,
    HttpContext httpContext,
    IEnumerable<IVideoSource> sources,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(original))
    {
        return Results.BadRequest(new { error = "title or original is required" });
    }

    string normalizedType = "movie";
    if (string.Equals(type, "tv", StringComparison.OrdinalIgnoreCase))
    {
        normalizedType = "tv";
    }

    MediaRequest request = new MediaRequest
    {
        Title = title ?? "",
        OriginalTitle = original ?? "",
        AlternativeTitles = ParseAlternativeTitles(alt),
        Year = year,
        MediaType = normalizedType,
        Season = Math.Max(1, season ?? 1),
        Episode = Math.Max(1, episode ?? 1),
        TmdbId = tmdbId,
        ImdbId = imdbId
    };

    string proxyBase = StreamProxyHelper.BuildBaseUrl(httpContext, configuredPublicBase);
    IEnumerable<Task<SourceSearchResult>> tasks = sources
        .Where(source => source.IsEnabled)
        .Select(source => source.SearchAsync(request, cancellationToken));

    SourceSearchResult[] results = await Task.WhenAll(tasks);
    List<PublicStreamItem> streams = results
        .SelectMany(result => result.Streams)
        .GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase)
        .Select(group => StreamProxyHelper.ToPublic(group.First(), proxyBase))
        .ToList();

    return Results.Ok(new { streams });
});

app.MapGet("/api/debug", async (
    string? title,
    string? original,
    string? alt,
    int? year,
    string? type,
    int? season,
    int? episode,
    IEnumerable<IVideoSource> sources,
    CancellationToken cancellationToken) =>
{
    string normalizedType = "movie";
    if (string.Equals(type, "tv", StringComparison.OrdinalIgnoreCase))
    {
        normalizedType = "tv";
    }

    MediaRequest request = new MediaRequest
    {
        Title = title ?? "",
        OriginalTitle = original ?? "",
        AlternativeTitles = ParseAlternativeTitles(alt),
        Year = year,
        MediaType = normalizedType,
        Season = Math.Max(1, season ?? 1),
        Episode = Math.Max(1, episode ?? 1)
    };

    SourceSearchResult[] results = await Task.WhenAll(
        sources.Select(source => source.SearchAsync(request, cancellationToken)));

    return Results.Ok(new { results });
});

app.MapGet("/api/proxy", async (
    string? url,
    string? referer,
    IHttpClientFactory factory,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(url) || !StreamProxyHelper.IsAllowedExternalUrl(url, out Uri? targetUri) || targetUri == null)
    {
        return Results.BadRequest("Invalid url");
    }

    HttpClient client = factory.CreateClient("StreamProxy");
    using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, targetUri);
    if (!string.IsNullOrWhiteSpace(referer) && StreamProxyHelper.IsAllowedExternalUrl(referer, out Uri? refererUri) && refererUri != null)
    {
        request.Headers.Referrer = refererUri;
        string origin = refererUri.GetLeftPart(UriPartial.Authority);
        request.Headers.TryAddWithoutValidation("Origin", origin);
    }

    bool targetLooksLikePlaylist = targetUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    if (!targetLooksLikePlaylist && context.Request.Headers.TryGetValue("Range", out Microsoft.Extensions.Primitives.StringValues rangeHeader))
    {
        request.Headers.TryAddWithoutValidation("Range", rangeHeader.ToString());
    }

    using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    if (!response.IsSuccessStatusCode)
    {
        Console.WriteLine($"[proxy] {(int)response.StatusCode} {targetUri}");
    }

    Uri effectiveBaseUri = targetUri;
    if (response.RequestMessage != null && response.RequestMessage.RequestUri != null)
    {
        effectiveBaseUri = response.RequestMessage.RequestUri;
    }

    string? mediaType = response.Content.Headers.ContentType?.MediaType;
    bool isPlaylist = effectiveBaseUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    if (!isPlaylist && !string.IsNullOrWhiteSpace(mediaType) && mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
    {
        isPlaylist = true;
    }

    if (response.IsSuccessStatusCode && isPlaylist)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string proxyBase = StreamProxyHelper.BuildBaseUrl(context, configuredPublicBase).TrimEnd('/');
        string proxyPrefix = $"{proxyBase}/api/proxy";
        string rewritten = RewriteM3u8Playlist(body, effectiveBaseUri, proxyPrefix, referer);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/vnd.apple.mpegurl";
        await context.Response.WriteAsync(rewritten, cancellationToken);
        return Results.Empty;
    }

    context.Response.StatusCode = (int)response.StatusCode;
    if (response.Content.Headers.ContentType != null)
    {
        context.Response.ContentType = response.Content.Headers.ContentType.ToString();
    }

    if (response.Content.Headers.ContentLength.HasValue)
    {
        context.Response.ContentLength = response.Content.Headers.ContentLength.Value;
    }

    if (response.Headers.AcceptRanges.Count > 0)
    {
        context.Response.Headers.AcceptRanges = response.Headers.AcceptRanges.ToArray();
    }

    if (response.Content.Headers.ContentRange != null)
    {
        context.Response.Headers.ContentRange = response.Content.Headers.ContentRange.ToString();
    }

    await response.Content.CopyToAsync(context.Response.Body, cancellationToken);
    return Results.Empty;
});

app.Run();

static List<string> ParseAlternativeTitles(string? rawAlt)
{
    List<string> titles = new List<string>();
    if (string.IsNullOrWhiteSpace(rawAlt))
    {
        return titles;
    }

    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    string[] parts = rawAlt.Split('|', StringSplitOptions.RemoveEmptyEntries);
    foreach (string part in parts)
    {
        string cleaned = Regex.Replace(part, @"\s+", " ").Trim();
        if (cleaned.Length < 2)
        {
            continue;
        }

        if (seen.Add(cleaned))
        {
            titles.Add(cleaned);
        }

        if (titles.Count >= 8)
        {
            break;
        }
    }

    return titles;
}

static string RewriteM3u8Playlist(string playlistContent, Uri baseUri, string proxyPrefix, string? referer)
{
    string[] lines = playlistContent.Split('\n');
    for (int i = 0; i < lines.Length; i++)
    {
        string line = lines[i].Trim();
        if (string.IsNullOrWhiteSpace(line))
        {
            lines[i] = line;
            continue;
        }

        if (line.StartsWith('#'))
        {
            if (line.Contains("URI=\"", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = Regex.Replace(
                    line,
                    "URI=\"([^\"]+)\"",
                    match =>
                    {
                        string rawAttrUri = match.Groups[1].Value;
                        string proxiedAttrUri = BuildProxySegmentUrl(proxyPrefix, baseUri, rawAttrUri, referer);
                        return $"URI=\"{proxiedAttrUri}\"";
                    },
                    RegexOptions.IgnoreCase);
            }
            else
            {
                lines[i] = line;
            }

            continue;
        }

        lines[i] = BuildProxySegmentUrl(proxyPrefix, baseUri, line, referer);
    }

    return string.Join('\n', lines);
}

static string BuildProxySegmentUrl(string proxyPrefix, Uri baseUri, string rawReference, string? referer)
{
    if (string.IsNullOrWhiteSpace(rawReference) || rawReference.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
    {
        return rawReference;
    }

    if (rawReference.StartsWith(proxyPrefix, StringComparison.OrdinalIgnoreCase))
    {
        return rawReference;
    }

    if (!Uri.TryCreate(baseUri, rawReference, out Uri? resolvedUri))
    {
        return rawReference;
    }

    if (!StreamProxyHelper.IsAllowedExternalUrl(resolvedUri.ToString(), out Uri? safeUri) || safeUri == null)
    {
        return rawReference;
    }

    string result = $"{proxyPrefix}?url={Uri.EscapeDataString(safeUri.ToString())}";
    if (!string.IsNullOrWhiteSpace(referer))
    {
        result = $"{result}&referer={Uri.EscapeDataString(referer)}";
    }

    return result;
}