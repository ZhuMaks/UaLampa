using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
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

builder.Services.AddMemoryCache();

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
    client.Timeout = TimeSpan.FromSeconds(8);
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

HashSet<string> slowSourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
AppSourcesSection sourcesSection = builder.Configuration.GetSection("Sources").Get<AppSourcesSection>() ?? new AppSourcesSection();
foreach (SiteSourceOptions siteOptions in sourcesSection.Sites)
{
    SiteSourceOptions captured = siteOptions;
    if (captured.Enabled &&
        captured.Mirrors.Length > 0 &&
        captured.RequiresFlareSolverr &&
        !string.IsNullOrWhiteSpace(flareSolverrUrl))
    {
        slowSourceNames.Add(captured.Name);
    }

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

List<string> slowSourcesList = slowSourceNames.ToList();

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
        slowSources = slowSourcesList,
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
    string? mode,
    HttpContext httpContext,
    IEnumerable<IVideoSource> sources,
    IMemoryCache memoryCache,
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

    string normalizedMode = NormalizeSearchMode(mode);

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
    string cacheKey = BuildSearchCacheKey(normalizedMode, request);

    if (memoryCache.TryGetValue(cacheKey, out List<StreamItem>? cachedItems) && cachedItems != null)
    {
        List<PublicStreamItem> cachedStreams = cachedItems
            .Select(item => StreamProxyHelper.ToPublic(item, proxyBase))
            .ToList();

        return Results.Ok(new
        {
            streams = cachedStreams,
            slowSources = slowSourcesList,
            mode = normalizedMode,
            cached = true
        });
    }

    List<IVideoSource> selectedSources = SelectSourcesForMode(sources, slowSourceNames, normalizedMode);
    if (selectedSources.Count == 0)
    {
        return Results.Ok(new
        {
            streams = new List<PublicStreamItem>(),
            slowSources = slowSourcesList,
            mode = normalizedMode,
            cached = false
        });
    }

    Task<SourceSearchResult>[] tasks = selectedSources
        .Select(source => RunSourceWithTimeoutAsync(source, request, slowSourceNames.Contains(source.Name), cancellationToken))
        .ToArray();

    SourceSearchResult[] results = await Task.WhenAll(tasks);
    List<StreamItem> uniqueItems = results
        .SelectMany(result => result.Streams)
        .GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.First())
        .ToList();

    bool allSucceeded = results.All(result => result.Success);
    if (uniqueItems.Count > 0 && !cancellationToken.IsCancellationRequested)
    {
        TimeSpan cacheDuration = TimeSpan.FromMinutes(15);
        if (!allSucceeded)
        {
            cacheDuration = TimeSpan.FromMinutes(3);
        }

        memoryCache.Set(cacheKey, uniqueItems, cacheDuration);
    }

    List<PublicStreamItem> streams = uniqueItems
        .Select(item => StreamProxyHelper.ToPublic(item, proxyBase))
        .ToList();

    return Results.Ok(new
    {
        streams,
        slowSources = slowSourcesList,
        mode = normalizedMode,
        cached = false
    });
});

app.MapGet("/api/debug", async (
    string? title,
    string? original,
    string? alt,
    int? year,
    string? type,
    int? season,
    int? episode,
    string? mode,
    IEnumerable<IVideoSource> sources,
    CancellationToken cancellationToken) =>
{
    string normalizedType = "movie";
    if (string.Equals(type, "tv", StringComparison.OrdinalIgnoreCase))
    {
        normalizedType = "tv";
    }

    string normalizedMode = NormalizeSearchMode(mode);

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

    List<IVideoSource> selectedSources = SelectDebugSourcesForMode(sources, slowSourceNames, normalizedMode);
    SourceSearchResult[] results = await Task.WhenAll(
        selectedSources.Select(source => RunSourceWithTimeoutAsync(source, request, slowSourceNames.Contains(source.Name), cancellationToken)));

    return Results.Ok(new { mode = normalizedMode, slowSources = slowSourcesList, results });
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

static string NormalizeSearchMode(string? mode)
{
    if (string.Equals(mode, "fast", StringComparison.OrdinalIgnoreCase))
    {
        return "fast";
    }

    if (string.Equals(mode, "slow", StringComparison.OrdinalIgnoreCase))
    {
        return "slow";
    }

    return "all";
}

static List<IVideoSource> SelectSourcesForMode(
    IEnumerable<IVideoSource> sources,
    HashSet<string> slowSourceNames,
    string mode)
{
    List<IVideoSource> selected = new List<IVideoSource>();
    foreach (IVideoSource source in sources)
    {
        if (!source.IsEnabled)
        {
            continue;
        }

        bool isSlow = slowSourceNames.Contains(source.Name);
        if (string.Equals(mode, "fast", StringComparison.Ordinal) && isSlow)
        {
            continue;
        }

        if (string.Equals(mode, "slow", StringComparison.Ordinal) && !isSlow)
        {
            continue;
        }

        selected.Add(source);
    }

    return selected;
}

static List<IVideoSource> SelectDebugSourcesForMode(
    IEnumerable<IVideoSource> sources,
    HashSet<string> slowSourceNames,
    string mode)
{
    List<IVideoSource> selected = new List<IVideoSource>();
    foreach (IVideoSource source in sources)
    {
        bool isSlow = slowSourceNames.Contains(source.Name);
        if (string.Equals(mode, "fast", StringComparison.Ordinal) && isSlow)
        {
            continue;
        }

        if (string.Equals(mode, "slow", StringComparison.Ordinal) && !isSlow)
        {
            continue;
        }

        selected.Add(source);
    }

    return selected;
}

static string BuildSearchCacheKey(string mode, MediaRequest request)
{
    string yearPart = "";
    if (request.Year.HasValue)
    {
        yearPart = request.Year.Value.ToString();
    }

    List<string> sortedAlt = request.AlternativeTitles
        .Select(item => item.Trim().ToLowerInvariant())
        .Where(item => !string.IsNullOrWhiteSpace(item))
        .OrderBy(item => item, StringComparer.Ordinal)
        .ToList();

    return string.Join(
        "|",
        mode,
        request.MediaType,
        yearPart,
        request.Season.ToString(),
        request.Episode.ToString(),
        request.TmdbId ?? "",
        request.ImdbId ?? "",
        request.Title.Trim().ToLowerInvariant(),
        request.OriginalTitle.Trim().ToLowerInvariant(),
        string.Join(",", sortedAlt));
}

static async Task<SourceSearchResult> RunSourceWithTimeoutAsync(
    IVideoSource source,
    MediaRequest request,
    bool isSlowSource,
    CancellationToken requestToken)
{
    TimeSpan timeout = TimeSpan.FromSeconds(12);
    if (isSlowSource)
    {
        timeout = TimeSpan.FromSeconds(60);
    }

    using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
    timeoutSource.CancelAfter(timeout);

    try
    {
        return await source.SearchAsync(request, timeoutSource.Token);
    }
    catch (OperationCanceledException) when (!requestToken.IsCancellationRequested)
    {
        List<string> diagnostics = new List<string> { $"timeout after {(int)timeout.TotalSeconds}s" };
        return new SourceSearchResult(source.Name, false, new List<StreamItem>(), diagnostics);
    }
    catch (Exception ex)
    {
        List<string> diagnostics = new List<string> { $"error {ex.GetType().Name}" };
        return new SourceSearchResult(source.Name, false, new List<StreamItem>(), diagnostics);
    }
}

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