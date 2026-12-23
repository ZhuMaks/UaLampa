using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using UaLampa.Api.Models;
using UaLampa.Api.Options;
using UaLampa.Api.Services;

namespace UaLampa.Api.Sources;

public class ConfigurableDleSource : IVideoSource
{
    private readonly HttpClient httpClient;
    private readonly HttpClient flareClient;
    private readonly SiteSourceOptions options;
    private readonly string? flareSolverrUrl;

    public ConfigurableDleSource(
        HttpClient httpClient,
        HttpClient flareClient,
        SiteSourceOptions options,
        string? flareSolverrUrl)
    {
        this.httpClient = httpClient;
        this.flareClient = flareClient;
        this.options = options;
        this.flareSolverrUrl = flareSolverrUrl;
    }

    public string Name => options.Name;
    public bool IsEnabled => options.Enabled && options.Mirrors.Length > 0;

    public async Task<SourceSearchResult> SearchAsync(MediaRequest request, CancellationToken cancellationToken)
    {
        List<string> diagnostics = new List<string>();
        List<StreamItem> collected = new List<StreamItem>();

        if (!IsEnabled)
        {
            diagnostics.Add("disabled or empty mirrors");
            return new SourceSearchResult(Name, true, collected, diagnostics);
        }

        List<string> queries = request.GetSearchQueries();
        foreach (string rawMirror in options.Mirrors)
        {
            string mirror = rawMirror.TrimEnd('/');
            foreach (string query in queries)
            {
                string searchUrl = mirror + options.SearchPath.Replace("{query}", Uri.EscapeDataString(query));
                string? searchHtml = await FetchHtmlAsync(searchUrl, mirror + "/", diagnostics, cancellationToken);
                if (string.IsNullOrWhiteSpace(searchHtml))
                {
                    continue;
                }

                List<(string Url, string Title)> matches = FindMatches(searchHtml, mirror, query);
                diagnostics.Add($"{mirror} query='{query}' matches={matches.Count}");

                foreach ((string movieUrl, string movieTitle) in matches.Take(2))
                {
                    string? movieHtml = await FetchHtmlAsync(movieUrl, searchUrl, diagnostics, cancellationToken);
                    if (string.IsNullOrWhiteSpace(movieHtml))
                    {
                        continue;
                    }

                    List<StreamItem> extracted = await ExtractStreamsAsync(movieHtml, movieUrl, movieTitle, diagnostics, cancellationToken);
                    List<StreamItem> uaOnly = UkrainianAudioFilter.FilterList(extracted, siteIsUkrainianFirst: true);
                    collected.AddRange(uaOnly);
                }

                if (collected.Count > 0)
                {
                    return new SourceSearchResult(Name, true, Deduplicate(collected), diagnostics);
                }
            }
        }

        return new SourceSearchResult(Name, true, collected, diagnostics);
    }

    protected virtual List<(string Url, string Title)> FindMatches(string html, string mirror, string query)
    {
        HtmlDocument doc = new HtmlDocument();
        doc.LoadHtml(html);

        List<HtmlNode> nodes = new List<HtmlNode>();
        foreach (string xpath in options.LinkXPaths)
        {
            HtmlNodeCollection? selected = doc.DocumentNode.SelectNodes(xpath);
            if (selected != null)
            {
                nodes.AddRange(selected);
            }
        }

        if (nodes.Count == 0)
        {
            HtmlNodeCollection? fallback = doc.DocumentNode.SelectNodes("//a[contains(@href, '.html')]");
            if (fallback != null)
            {
                nodes.AddRange(fallback);
            }
        }

        string normalizedQuery = NormalizeTitle(query);
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(string Url, string Title)> matches = new List<(string Url, string Title)>();

        foreach (HtmlNode node in nodes)
        {
            string href = node.GetAttributeValue("href", "").Trim();
            if (string.IsNullOrWhiteSpace(href) || href.StartsWith('#'))
            {
                continue;
            }

            string absoluteUrl = href;
            if (!href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                absoluteUrl = new Uri(new Uri(mirror + "/"), href).ToString();
            }

            if (!seen.Add(absoluteUrl))
            {
                continue;
            }

            string title = HtmlEntity.DeEntitize(node.InnerText).Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                HtmlNode? img = node.SelectSingleNode(".//img[@alt]");
                if (img != null)
                {
                    title = HtmlEntity.DeEntitize(img.GetAttributeValue("alt", "")).Trim();
                }
            }

            string normalizedTitle = NormalizeTitle(title);
            if (normalizedTitle.Contains(normalizedQuery, StringComparison.Ordinal))
            {
                matches.Add((absoluteUrl, title));
            }
        }

        return matches;
    }

    private async Task<List<StreamItem>> ExtractStreamsAsync(
        string html,
        string pageUrl,
        string title,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        List<StreamItem> results = new List<StreamItem>();
        string normalized = WebUtility.HtmlDecode(html).Replace(@"\/", "/");
        results.AddRange(ScanDirectMediaUrls(normalized, pageUrl, title));

        HtmlDocument doc = new HtmlDocument();
        doc.LoadHtml(html);
        HtmlNodeCollection? iframes = doc.DocumentNode.SelectNodes("//iframe[@src or @data-src]");
        if (iframes != null)
        {
            HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (HtmlNode iframe in iframes.Take(4))
            {
                string rawSrc = iframe.GetAttributeValue("src", "");
                if (string.IsNullOrWhiteSpace(rawSrc))
                {
                    rawSrc = iframe.GetAttributeValue("data-src", "");
                }

                if (rawSrc.StartsWith("//"))
                {
                    rawSrc = "https:" + rawSrc;
                }

                if (!rawSrc.StartsWith("http", StringComparison.OrdinalIgnoreCase) || !visited.Add(rawSrc))
                {
                    continue;
                }

                string? playerHtml = await FetchHtmlAsync(rawSrc, pageUrl, diagnostics, cancellationToken);
                if (!string.IsNullOrWhiteSpace(playerHtml))
                {
                    string playerNormalized = WebUtility.HtmlDecode(playerHtml).Replace(@"\/", "/");
                    results.AddRange(ScanDirectMediaUrls(playerNormalized, rawSrc, title));
                }
            }
        }

        return results;
    }

    private List<StreamItem> ScanDirectMediaUrls(string normalizedHtml, string referer, string title)
    {
        List<StreamItem> items = new List<StreamItem>();
        MatchCollection matches = Regex.Matches(
            normalizedHtml,
            @"(?:https?:)?//[^""'\s<>()\[\],;]+\.(?:m3u8|mp4)[^""'\s<>()\[\],;]*",
            RegexOptions.IgnoreCase);

        foreach (Match match in matches.Take(12))
        {
            string url = match.Value.TrimEnd('.', ',', ';');
            if (url.StartsWith("//"))
            {
                url = "https:" + url;
            }

            if (url.Contains("trailer", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string quality = DetectQuality(url);
            items.Add(new StreamItem(Name, quality, "Українська", title, url, referer, false));
        }

        return items;
    }

    private async Task<string?> FetchHtmlAsync(
        string url,
        string referer,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        if (options.RequiresFlareSolverr && !string.IsNullOrWhiteSpace(flareSolverrUrl))
        {
            return await FetchWithFlareSolverrAsync(url, diagnostics, cancellationToken);
        }

        try
        {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
            if (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refererUri))
            {
                request.Headers.Referrer = refererUri;
            }

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                diagnostics.Add($"{url} status={(int)response.StatusCode}");
                if ((int)response.StatusCode == 403 && !string.IsNullOrWhiteSpace(flareSolverrUrl))
                {
                    return await FetchWithFlareSolverrAsync(url, diagnostics, cancellationToken);
                }
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"{url} err={ex.GetType().Name}");
            return null;
        }
    }

    private async Task<string?> FetchWithFlareSolverrAsync(
        string url,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = new
            {
                cmd = "request.get",
                url,
                maxTimeout = 35000
            };

            string json = JsonSerializer.Serialize(payload);
            using StringContent content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await flareClient.PostAsync(flareSolverrUrl!.TrimEnd('/') + "/v1", content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                diagnostics.Add($"flaresolverr status={(int)response.StatusCode}");
                return null;
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("solution", out JsonElement solution) &&
                solution.TryGetProperty("response", out JsonElement htmlElement))
            {
                return htmlElement.GetString();
            }

            return null;
        }
        catch (Exception ex)
        {
            diagnostics.Add($"flaresolverr err={ex.GetType().Name}");
            return null;
        }
    }

    private static string DetectQuality(string url)
    {
        if (url.Contains("2160", StringComparison.OrdinalIgnoreCase) || url.Contains("4k", StringComparison.OrdinalIgnoreCase))
        {
            return "2160p";
        }
        if (url.Contains("1080", StringComparison.OrdinalIgnoreCase))
        {
            return "1080p";
        }
        if (url.Contains("720", StringComparison.OrdinalIgnoreCase))
        {
            return "720p";
        }
        if (url.Contains("480", StringComparison.OrdinalIgnoreCase))
        {
            return "480p";
        }
        return "Auto";
    }

    private static string NormalizeTitle(string text)
    {
        string cleaned = Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    private static List<StreamItem> Deduplicate(List<StreamItem> items)
    {
        return items
            .GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }
}