using System.Net;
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
    }

    if (context.Request.Headers.TryGetValue("Range", out Microsoft.Extensions.Primitives.StringValues rangeHeader))
    {
        request.Headers.TryAddWithoutValidation("Range", rangeHeader.ToString());
    }

    using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    context.Response.StatusCode = (int)response.StatusCode;

    if (response.Content.Headers.ContentType != null)
    {
        context.Response.ContentType = response.Content.Headers.ContentType.ToString();
    }

    await response.Content.CopyToAsync(context.Response.Body, cancellationToken);
    return Results.Empty;
});

app.Run();