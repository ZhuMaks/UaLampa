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
    private const int MaxConcurrentPlayerRequests = 4;

    private static readonly string[] ExtraTitlePenalties =
    [
        "el camino", "ель каміно", "эль камино", "міні епізоди", "мини эпизоды",
        "трейлер", "тизер", "документальний", "фільм про"
    ];

    private static readonly string[] KnownPlayerHosts =
    [
        "ashdi.vip", "tortuga.wtf", "tortuga.tw", "zetvideo.net", "hdvbua.pro"
    ];

    private readonly HttpClient httpClient;
    private readonly HttpClient flareClient;
    private readonly SiteSourceOptions options;
    private readonly string? flareSolverrUrl;
    private string? lastFlareCookieHeader;
    private string? lastFlareUserAgent;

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
        if (options.RequiresFlareSolverr && queries.Count > 4)
        {
            queries = queries.Take(4).ToList();
        }

        HashSet<string> visitedMovieUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawMirror in options.Mirrors)
        {
            string mirror = rawMirror.TrimEnd('/');
            foreach (string query in queries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string searchUrl = mirror + options.SearchPath.Replace("{query}", Uri.EscapeDataString(query));
                string? searchHtml = await FetchHtmlAsync(searchUrl, mirror + "/", diagnostics, cancellationToken);
                if (string.IsNullOrWhiteSpace(searchHtml))
                {
                    continue;
                }

                List<(string Url, string Title, int Score)> matches = FindMatches(searchHtml, mirror, query, request);
                diagnostics.Add($"{mirror} query='{query}' matches={matches.Count}");

                List<(string Url, string Title, int Score)> pendingMatches = new List<(string Url, string Title, int Score)>();
                foreach ((string movieUrl, string movieTitle, int score) in matches.Take(2))
                {
                    if (!visitedMovieUrls.Add(movieUrl))
                    {
                        diagnostics.Add($"skip duplicate url={movieUrl}");
                        continue;
                    }

                    pendingMatches.Add((movieUrl, movieTitle, score));
                }

                if (!options.RequiresFlareSolverr && pendingMatches.Count > 1)
                {
                    Task<(List<StreamItem> Streams, List<string> Diagnostics)>[] matchTasks = pendingMatches
                        .Select(match => FetchAndExtractMatchAsync(match.Url, match.Title, match.Score, searchUrl, request, cancellationToken))
                        .ToArray();

                    (List<StreamItem> Streams, List<string> Diagnostics)[] matchResults = await Task.WhenAll(matchTasks);
                    foreach ((List<StreamItem> Streams, List<string> Diagnostics) matchResult in matchResults)
                    {
                        diagnostics.AddRange(matchResult.Diagnostics);
                        collected.AddRange(matchResult.Streams);
                    }
                }
                else
                {
                    foreach ((string movieUrl, string movieTitle, int score) in pendingMatches)
                    {
                        (List<StreamItem> Streams, List<string> Diagnostics) matchResult = await FetchAndExtractMatchAsync(
                            movieUrl,
                            movieTitle,
                            score,
                            searchUrl,
                            request,
                            cancellationToken);

                        diagnostics.AddRange(matchResult.Diagnostics);
                        collected.AddRange(matchResult.Streams);

                        if (options.RequiresFlareSolverr && collected.Count > 0)
                        {
                            break;
                        }
                    }
                }

                if (collected.Count > 0)
                {
                    return new SourceSearchResult(Name, true, Deduplicate(collected), diagnostics);
                }
            }
        }

        return new SourceSearchResult(Name, true, collected, diagnostics);
    }

    private async Task<(List<StreamItem> Streams, List<string> Diagnostics)> FetchAndExtractMatchAsync(
        string movieUrl,
        string movieTitle,
        int score,
        string searchUrl,
        MediaRequest request,
        CancellationToken cancellationToken)
    {
        List<string> localDiagnostics = new List<string>();
        string? movieHtml = await FetchHtmlAsync(movieUrl, searchUrl, localDiagnostics, cancellationToken);
        if (string.IsNullOrWhiteSpace(movieHtml))
        {
            localDiagnostics.Add($"pick score={score} url={movieUrl} html=empty");
            return (new List<StreamItem>(), localDiagnostics);
        }

        List<StreamItem> extracted = await ExtractStreamsAsync(movieHtml, movieUrl, movieTitle, request, localDiagnostics, cancellationToken);
        List<StreamItem> uaOnly = UkrainianAudioFilter.FilterList(extracted, siteIsUkrainianFirst: true);
        localDiagnostics.Add($"pick score={score} url={movieUrl} extracted={extracted.Count} ua={uaOnly.Count}");
        return (uaOnly, localDiagnostics);
    }

    protected virtual List<(string Url, string Title, int Score)> FindMatches(
        string html,
        string mirror,
        string query,
        MediaRequest request)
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
        Dictionary<string, (string Title, int Score)> bestByUrl = new Dictionary<string, (string Title, int Score)>(StringComparer.OrdinalIgnoreCase);

        foreach (HtmlNode node in nodes)
        {
            string href = node.GetAttributeValue("href", "").Trim();
            if (string.IsNullOrWhiteSpace(href) || href.StartsWith('#') || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string absoluteUrl = href;
            if (!href.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(new Uri(mirror + "/"), href, out Uri? built))
                {
                    continue;
                }
                absoluteUrl = built.ToString();
            }

            string rawText = HtmlEntity.DeEntitize(node.InnerText);
            string cleanTitle = ExtractCleanTitle(node, rawText);
            if (string.IsNullOrWhiteSpace(cleanTitle))
            {
                continue;
            }

            int score = ScoreCandidate(cleanTitle, rawText, absoluteUrl, normalizedQuery, request);
            if (score < 40)
            {
                continue;
            }

            if (!bestByUrl.TryGetValue(absoluteUrl, out (string Title, int Score) existing) || score > existing.Score)
            {
                bestByUrl[absoluteUrl] = (cleanTitle, score);
            }
        }

        return bestByUrl
            .Select(entry => (entry.Key, entry.Value.Title, entry.Value.Score))
            .OrderByDescending(item => item.Score)
            .ToList();
    }

    private static string ExtractCleanTitle(HtmlNode node, string rawText)
    {
        string[] titleSelectors =
        [
            ".//div[contains(@class, 'title')]",
            ".//span[contains(@class, 'title')]",
            ".//h2",
            ".//h3",
            ".//h4"
        ];

        foreach (string selector in titleSelectors)
        {
            HtmlNode? titleNode = node.SelectSingleNode(selector);
            if (titleNode != null)
            {
                string cleaned = NormalizeWhitespace(HtmlEntity.DeEntitize(titleNode.InnerText));
                if (!string.IsNullOrWhiteSpace(cleaned) && !IsMetadataBadge(cleaned))
                {
                    return cleaned;
                }
            }
        }

        string[] lines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            string cleaned = NormalizeWhitespace(line);
            if (string.IsNullOrWhiteSpace(cleaned) || IsMetadataBadge(cleaned))
            {
                continue;
            }
            return cleaned;
        }

        HtmlNode? img = node.SelectSingleNode(".//img[@alt]");
        if (img != null)
        {
            return NormalizeWhitespace(HtmlEntity.DeEntitize(img.GetAttributeValue("alt", "")));
        }

        return "";
    }

    private static bool IsMetadataBadge(string line)
    {
        if (Regex.IsMatch(line, @"^\d+\s*сезон\b", RegexOptions.IgnoreCase))
        {
            return true;
        }
        if (Regex.IsMatch(line, @"^\d+\s*сер[іи]я\b", RegexOptions.IgnoreCase))
        {
            return true;
        }
        if (Regex.IsMatch(line, @"^\d{3,4}[pр]$", RegexOptions.IgnoreCase))
        {
            return true;
        }
        if (Regex.IsMatch(line, @"^\d+([.,]\d+)?$"))
        {
            return true;
        }
        if (Regex.IsMatch(line, @"^(HD|FHD|FullHD|CAMRip|WEB-DL|BDRip)$", RegexOptions.IgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static int ScoreCandidate(
        string cleanTitle,
        string rawText,
        string url,
        string normalizedQuery,
        MediaRequest request)
    {
        string normalizedFullTitle = NormalizeTitle(cleanTitle);
        string strippedForCompare = Regex.Replace(cleanTitle, @"[\(\[]\s*(?:сезон|season)\s*\d+\s*[\)\]]", "", RegexOptions.IgnoreCase);
        strippedForCompare = Regex.Replace(strippedForCompare, @"[\(\[]\s*(?:19|20)\d{2}\s*[\)\]]", "");

        string[] segments = strippedForCompare.Split(['/', '|'], StringSplitOptions.RemoveEmptyEntries);
        int score = 0;
        bool matchedTitle = false;

        foreach (string segment in segments)
        {
            string normalizedSegment = NormalizeTitle(segment);
            if (string.IsNullOrWhiteSpace(normalizedSegment))
            {
                continue;
            }

            if (string.Equals(normalizedSegment, normalizedQuery, StringComparison.Ordinal))
            {
                score = Math.Max(score, 100);
                matchedTitle = true;
            }
            else if (normalizedSegment.Contains(normalizedQuery, StringComparison.Ordinal))
            {
                int partial = 45;
                if (normalizedSegment.Length > normalizedQuery.Length + 6)
                {
                    partial = partial - 15;
                }
                score = Math.Max(score, partial);
                matchedTitle = true;
            }
        }

        if (!matchedTitle)
        {
            if (normalizedFullTitle.Contains(normalizedQuery, StringComparison.Ordinal))
            {
                score = 35;
                matchedTitle = true;
            }
            else
            {
                return -100;
            }
        }

        foreach (string penaltyWord in ExtraTitlePenalties)
        {
            if (normalizedFullTitle.Contains(penaltyWord, StringComparison.Ordinal) &&
                !normalizedQuery.Contains(penaltyWord, StringComparison.Ordinal))
            {
                score = score - 90;
            }
        }

        int? explicitSeason = TryExtractExplicitSeason(cleanTitle, url);
        if (explicitSeason.HasValue)
        {
            if (string.Equals(request.MediaType, "tv", StringComparison.OrdinalIgnoreCase))
            {
                if (explicitSeason.Value == request.Season)
                {
                    score = score + 80;
                }
                else
                {
                    score = score - 200;
                }
            }
            else
            {
                score = score - 100;
            }
        }

        string lowerUrl = url.ToLowerInvariant();
        if (string.Equals(request.MediaType, "tv", StringComparison.OrdinalIgnoreCase))
        {
            if (lowerUrl.Contains("/serial") || lowerUrl.Contains("/series"))
            {
                score = score + 15;
            }
            else if (lowerUrl.Contains("/film") || lowerUrl.Contains("/movie"))
            {
                score = score - 50;
            }
        }

        if (request.Year.HasValue)
        {
            MatchCollection yearMatches = Regex.Matches(rawText, @"\b(19\d{2}|20\d{2})\b");
            if (yearMatches.Count > 0)
            {
                bool exactYearFound = false;
                bool closeYearFound = false;

                foreach (Match yearMatch in yearMatches)
                {
                    if (int.TryParse(yearMatch.Groups[1].Value, out int foundYear))
                    {
                        if (foundYear == request.Year.Value)
                        {
                            exactYearFound = true;
                            break;
                        }
                        if (Math.Abs(foundYear - request.Year.Value) <= 1)
                        {
                            closeYearFound = true;
                        }
                    }
                }

                if (exactYearFound)
                {
                    score = score + 30;
                }
                else if (!closeYearFound)
                {
                    score = score - 35;
                }
            }
        }

        return score;
    }

    private static int? TryExtractExplicitSeason(string title, string url)
    {
        Match titleMatch = Regex.Match(
            title,
            @"(?:[\(\[]\s*(?:сезон|season)\s*(\d{1,2})\s*[\)\]]|[\(\[]\s*(\d{1,2})\s*(?:сезон|season)\s*[\)\]]|[-–—]\s*(?:сезон|season)\s*(\d{1,2})\s*$)",
            RegexOptions.IgnoreCase);

        if (titleMatch.Success)
        {
            for (int i = 1; i <= 3; i++)
            {
                if (titleMatch.Groups[i].Success && int.TryParse(titleMatch.Groups[i].Value, out int seasonNumber))
                {
                    return seasonNumber;
                }
            }
        }

        Match urlBeforeMatch = Regex.Match(url, @"(?:season|sezon)[-_]?(\d{1,2})(?:[^0-9]|$)", RegexOptions.IgnoreCase);
        if (urlBeforeMatch.Success && int.TryParse(urlBeforeMatch.Groups[1].Value, out int urlSeasonBefore))
        {
            return urlSeasonBefore;
        }

        Match urlAfterMatch = Regex.Match(url, @"(?:^|[^0-9])(\d{1,2})[-_](?:season|sezon)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase);
        if (urlAfterMatch.Success && int.TryParse(urlAfterMatch.Groups[1].Value, out int urlSeasonAfter))
        {
            return urlSeasonAfter;
        }

        return null;
    }

    private async Task<List<StreamItem>> ExtractStreamsAsync(
        string html,
        string pageUrl,
        string title,
        MediaRequest request,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        List<StreamItem> results = await CollectStreamsFromPageAsync(html, pageUrl, title, request, diagnostics, cancellationToken);
        bool isTv = string.Equals(request.MediaType, "tv", StringComparison.OrdinalIgnoreCase);

        if (isTv && results.Count == 0)
        {
            HtmlDocument doc = new HtmlDocument();
            doc.LoadHtml(html);
            List<string> episodePages = FindEpisodePageUrls(doc, pageUrl, request.Season, request.Episode);
            diagnostics.Add($"epPages={episodePages.Count}");

            List<string> selectedEpisodePages = episodePages.Take(2).ToList();
            if (!options.RequiresFlareSolverr && selectedEpisodePages.Count > 1)
            {
                Task<(string Url, List<StreamItem> Streams, List<string> Diagnostics, bool IsEmpty)>[] epTasks = selectedEpisodePages
                    .Select(episodeUrl => FetchAndCollectEpisodePageAsync(episodeUrl, pageUrl, title, request, cancellationToken))
                    .ToArray();

                (string Url, List<StreamItem> Streams, List<string> Diagnostics, bool IsEmpty)[] epResults = await Task.WhenAll(epTasks);
                foreach ((string Url, List<StreamItem> Streams, List<string> Diagnostics, bool IsEmpty) epResult in epResults)
                {
                    diagnostics.AddRange(epResult.Diagnostics);
                    if (epResult.IsEmpty)
                    {
                        diagnostics.Add($"epPage empty url={Shorten(epResult.Url, 120)}");
                        continue;
                    }

                    diagnostics.Add($"epPage url={Shorten(epResult.Url, 120)} raw={epResult.Streams.Count}");
                    foreach (StreamItem stream in epResult.Streams)
                    {
                        results.Add(AddEpisodeSuffixIfMissing(stream, request.Season, request.Episode));
                    }
                }
            }
            else
            {
                foreach (string episodeUrl in selectedEpisodePages)
                {
                    (string Url, List<StreamItem> Streams, List<string> Diagnostics, bool IsEmpty) epResult =
                        await FetchAndCollectEpisodePageAsync(episodeUrl, pageUrl, title, request, cancellationToken);

                    diagnostics.AddRange(epResult.Diagnostics);
                    if (epResult.IsEmpty)
                    {
                        diagnostics.Add($"epPage empty url={Shorten(epResult.Url, 120)}");
                        continue;
                    }

                    diagnostics.Add($"epPage url={Shorten(epResult.Url, 120)} raw={epResult.Streams.Count}");
                    foreach (StreamItem stream in epResult.Streams)
                    {
                        results.Add(AddEpisodeSuffixIfMissing(stream, request.Season, request.Episode));
                    }
                }
            }

            if (episodePages.Count == 0 && results.Count == 0)
            {
                List<StreamItem> ajaxStreams = await TryFetchDlePlaylistStreamsAsync(pageUrl, title, request, diagnostics, cancellationToken);
                results.AddRange(ajaxStreams);
            }
        }

        List<StreamItem> deduplicated = Deduplicate(results);
        if (isTv)
        {
            List<StreamItem> filtered = FilterByEpisode(deduplicated, request.Season, request.Episode, diagnostics);
            diagnostics.Add($"totalRaw={deduplicated.Count} ep={filtered.Count}");
            return filtered;
        }

        return deduplicated.Take(8).ToList();
    }

    private async Task<(string Url, List<StreamItem> Streams, List<string> Diagnostics, bool IsEmpty)> FetchAndCollectEpisodePageAsync(
        string episodeUrl,
        string pageUrl,
        string title,
        MediaRequest request,
        CancellationToken cancellationToken)
    {
        List<string> localDiagnostics = new List<string>();
        string? episodeHtml = await FetchHtmlAsync(episodeUrl, pageUrl, localDiagnostics, cancellationToken);
        if (string.IsNullOrWhiteSpace(episodeHtml))
        {
            return (episodeUrl, new List<StreamItem>(), localDiagnostics, true);
        }

        List<StreamItem> episodeStreams = await CollectStreamsFromPageAsync(episodeHtml, episodeUrl, title, request, localDiagnostics, cancellationToken);
        return (episodeUrl, episodeStreams, localDiagnostics, false);
    }

    private async Task<List<StreamItem>> CollectStreamsFromPageAsync(
        string html,
        string pageUrl,
        string title,
        MediaRequest request,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        List<StreamItem> results = new List<StreamItem>();
        string normalized = WebUtility.HtmlDecode(html).Replace(@"\/", "/");
        results.AddRange(ScanDirectMediaUrls(normalized, pageUrl, title));

        HtmlDocument doc = new HtmlDocument();
        doc.LoadHtml(html);

        HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        visited.Add(pageUrl);

        List<(string Url, string Label)> inlineEntries = ExtractPlaylistEntries(doc, pageUrl, visited);
        if (inlineEntries.Count > 0)
        {
            List<StreamItem> inlineStreams = await FetchPlaylistEntriesAsync(inlineEntries, pageUrl, title, request, diagnostics, "inlinePlaylist", cancellationToken);
            results.AddRange(inlineStreams);
        }

        List<string> playerUrls = ExtractPlayerUrls(doc, normalized, pageUrl, visited);
        int maxPlayers = GetMaxPlayersLimit();
        List<string> selectedPlayers = playerUrls.Take(maxPlayers).ToList();

        List<(string Url, string? Html, List<string> Diagnostics)> fetchedPlayers =
            await FetchUrlsWithLimitAsync(selectedPlayers, pageUrl, cancellationToken);

        int fetchedCount = 0;
        foreach ((string playerUrl, string? playerHtml, List<string> localDiagnostics) in fetchedPlayers)
        {
            diagnostics.AddRange(localDiagnostics);
            if (string.IsNullOrWhiteSpace(playerHtml))
            {
                diagnostics.Add($"player empty url={Shorten(playerUrl, 120)}");
                continue;
            }

            fetchedCount = fetchedCount + 1;
            string playerNormalized = WebUtility.HtmlDecode(playerHtml).Replace(@"\/", "/");
            List<StreamItem> foundInPlayer = ScanDirectMediaUrls(playerNormalized, playerUrl, title);
            diagnostics.Add($"player url={Shorten(playerUrl, 120)} raw={foundInPlayer.Count}");
            results.AddRange(foundInPlayer);
        }

        diagnostics.Add($"players={playerUrls.Count} fetched={fetchedCount} raw={results.Count}");
        return results;
    }

    private async Task<List<StreamItem>> TryFetchDlePlaylistStreamsAsync(
        string pageUrl,
        string title,
        MediaRequest request,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        List<StreamItem> results = new List<StreamItem>();
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? baseUri))
        {
            return results;
        }

        string? newsId = TryExtractNewsId(baseUri);
        if (string.IsNullOrWhiteSpace(newsId))
        {
            return results;
        }

        long unixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string origin = baseUri.GetLeftPart(UriPartial.Authority);
        string ajaxUrl = $"{origin}/engine/ajax/playlists.php?news_id={newsId}&xfield=playlist&time={unixSeconds}";

        string? rawResponse = await FetchDleAjaxAsync(ajaxUrl, pageUrl, diagnostics, cancellationToken);
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            diagnostics.Add($"dleAjax empty url={Shorten(ajaxUrl, 120)}");
            return results;
        }

        string playlistHtml = UnwrapDlePlaylistHtml(rawResponse);
        if (string.IsNullOrWhiteSpace(playlistHtml))
        {
            diagnostics.Add($"dleAjax no-html url={Shorten(ajaxUrl, 120)}");
            return results;
        }

        HtmlDocument fragmentDoc = new HtmlDocument();
        fragmentDoc.LoadHtml(playlistHtml);

        HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        visited.Add(pageUrl);
        visited.Add(ajaxUrl);

        List<(string Url, string Label)> entries = ExtractPlaylistEntries(fragmentDoc, pageUrl, visited);
        if (entries.Count > 0)
        {
            List<StreamItem> ajaxStreams = await FetchPlaylistEntriesAsync(entries, pageUrl, title, request, diagnostics, "dleAjax", cancellationToken);
            results.AddRange(ajaxStreams);
            return results;
        }

        string normalizedFragment = WebUtility.HtmlDecode(playlistHtml).Replace(@"\/", "/");
        results.AddRange(ScanDirectMediaUrls(normalizedFragment, pageUrl, title));

        List<string> fallbackPlayers = ExtractPlayerUrls(fragmentDoc, normalizedFragment, pageUrl, visited);
        diagnostics.Add($"dleAjax entries=0 fallbackPlayers={fallbackPlayers.Count}");
        diagnostics.Add($"dleAjax sample={Shorten(NormalizeWhitespace(playlistHtml), 200)}");

        List<string> selectedFallbacks = fallbackPlayers.Take(GetMaxPlayersLimit()).ToList();
        List<(string Url, string? Html, List<string> Diagnostics)> fetchedFallbacks =
            await FetchUrlsWithLimitAsync(selectedFallbacks, pageUrl, cancellationToken);

        foreach ((string playerUrl, string? playerHtml, List<string> localDiagnostics) in fetchedFallbacks)
        {
            diagnostics.AddRange(localDiagnostics);
            if (string.IsNullOrWhiteSpace(playerHtml))
            {
                continue;
            }

            string playerNormalized = WebUtility.HtmlDecode(playerHtml).Replace(@"\/", "/");
            List<StreamItem> found = ScanDirectMediaUrls(playerNormalized, playerUrl, title);
            diagnostics.Add($"dleAjaxPlayer url={Shorten(playerUrl, 120)} raw={found.Count}");
            results.AddRange(found);
        }

        return results;
    }

    private async Task<List<StreamItem>> FetchPlaylistEntriesAsync(
        List<(string Url, string Label)> entries,
        string pageUrl,
        string title,
        MediaRequest request,
        List<string> diagnostics,
        string tag,
        CancellationToken cancellationToken)
    {
        List<StreamItem> results = new List<StreamItem>();
        bool isTv = string.Equals(request.MediaType, "tv", StringComparison.OrdinalIgnoreCase);

        List<(string Url, string Label)> entriesToFetch = entries;
        bool matchedByLabel = false;
        if (isTv)
        {
            List<(string Url, string Label)> filtered = FilterPlaylistEntriesByEpisode(entries, request.Season, request.Episode, out bool anyEntryHasEpisodeLabel);
            if (anyEntryHasEpisodeLabel)
            {
                entriesToFetch = filtered;
                matchedByLabel = true;
            }
        }

        diagnostics.Add($"{tag} entries={entries.Count} selected={entriesToFetch.Count}");
        int maxPlayers = GetMaxPlayersLimit();

        List<(string Url, string Label, string VoiceLabel)> remoteEntries = new List<(string Url, string Label, string VoiceLabel)>();
        foreach ((string entryUrl, string entryLabel) in entriesToFetch.Take(maxPlayers))
        {
            string voiceLabel = "Українська";
            Match voiceMatch = Regex.Match(entryLabel, @"\[([^\]]+)\]$");
            if (voiceMatch.Success)
            {
                string parsedVoice = voiceMatch.Groups[1].Value.Trim();
                if (parsedVoice.Contains("субтитри", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                voiceLabel = parsedVoice;
            }

            if (IsDirectMediaUrl(entryUrl))
            {
                string quality = DetectQuality(entryUrl);
                bool needsProxy = entryUrl.Contains("ashdi.vip", StringComparison.OrdinalIgnoreCase);
                StreamItem directItem = new StreamItem(Name, quality, voiceLabel, title, entryUrl, pageUrl, needsProxy);
                if (isTv && matchedByLabel)
                {
                    directItem = AddEpisodeSuffixIfMissing(directItem, request.Season, request.Episode);
                }
                results.Add(directItem);
                continue;
            }

            remoteEntries.Add((entryUrl, entryLabel, voiceLabel));
        }

        List<string> remoteUrls = remoteEntries.Select(entry => entry.Url).ToList();
        List<(string Url, string? Html, List<string> Diagnostics)> fetchedEntries =
            await FetchUrlsWithLimitAsync(remoteUrls, pageUrl, cancellationToken);

        for (int i = 0; i < fetchedEntries.Count; i++)
        {
            (string entryUrl, string? playerHtml, List<string> localDiagnostics) = fetchedEntries[i];
            string entryLabel = remoteEntries[i].Label;
            string voiceLabel = remoteEntries[i].VoiceLabel;

            diagnostics.AddRange(localDiagnostics);
            if (string.IsNullOrWhiteSpace(playerHtml))
            {
                diagnostics.Add($"{tag} empty url={Shorten(entryUrl, 120)}");
                continue;
            }

            string playerNormalized = WebUtility.HtmlDecode(playerHtml).Replace(@"\/", "/");
            List<StreamItem> found = ScanDirectMediaUrls(playerNormalized, entryUrl, title);
            diagnostics.Add($"{tag} url={Shorten(entryUrl, 120)} label='{Shorten(entryLabel, 40)}' raw={found.Count}");

            foreach (StreamItem stream in found)
            {
                StreamItem withVoice = stream with { VoiceLabel = voiceLabel };
                if (isTv && matchedByLabel)
                {
                    results.Add(AddEpisodeSuffixIfMissing(withVoice, request.Season, request.Episode));
                }
                else
                {
                    results.Add(withVoice);
                }
            }
        }

        return results;
    }

    private async Task<List<(string Url, string? Html, List<string> Diagnostics)>> FetchUrlsWithLimitAsync(
        List<string> urls,
        string referer,
        CancellationToken cancellationToken)
    {
        if (urls.Count == 0)
        {
            return new List<(string Url, string? Html, List<string> Diagnostics)>();
        }

        if (urls.Count == 1)
        {
            List<string> singleDiagnostics = new List<string>();
            string? singleHtml = await FetchHtmlAsync(urls[0], referer, singleDiagnostics, cancellationToken);
            return new List<(string Url, string? Html, List<string> Diagnostics)>
            {
                (urls[0], singleHtml, singleDiagnostics)
            };
        }

        bool runSequential = options.RequiresFlareSolverr;
        if (runSequential)
        {
            bool allKnownPlayers = urls.All(IsKnownPlayerHost);
            if (allKnownPlayers)
            {
                runSequential = false;
            }
        }

        if (runSequential)
        {
            List<(string Url, string? Html, List<string> Diagnostics)> sequentialResults = new List<(string Url, string? Html, List<string> Diagnostics)>();
            foreach (string url in urls)
            {
                List<string> localDiagnostics = new List<string>();
                string? html = await FetchHtmlAsync(url, referer, localDiagnostics, cancellationToken);
                sequentialResults.Add((url, html, localDiagnostics));
            }
            return sequentialResults;
        }

        using SemaphoreSlim gate = new SemaphoreSlim(MaxConcurrentPlayerRequests, MaxConcurrentPlayerRequests);
        Task<(string Url, string? Html, List<string> Diagnostics)>[] tasks = urls
            .Select(url => FetchSingleUrlGatedAsync(url, referer, gate, cancellationToken))
            .ToArray();

        (string Url, string? Html, List<string> Diagnostics)[] completed = await Task.WhenAll(tasks);
        return completed.ToList();
    }

    private async Task<(string Url, string? Html, List<string> Diagnostics)> FetchSingleUrlGatedAsync(
        string url,
        string referer,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            List<string> localDiagnostics = new List<string>();
            string? html = await FetchHtmlAsync(url, referer, localDiagnostics, cancellationToken);
            return (url, html, localDiagnostics);
        }
        finally
        {
            gate.Release();
        }
    }

    private static List<(string Url, string Label)> ExtractPlaylistEntries(
        HtmlDocument doc,
        string pageUrl,
        HashSet<string> visited)
    {
        List<(string Url, string Label)> entries = new List<(string Url, string Label)>();
        HtmlNodeCollection? nodes = doc.DocumentNode.SelectNodes("//*[@data-file]");
        if (nodes == null)
        {
            return entries;
        }

        foreach (HtmlNode node in nodes)
        {
            string rawFile = node.GetAttributeValue("data-file", "");
            if (!TryNormalizePlayerUrl(rawFile, pageUrl, out string normalizedUrl))
            {
                continue;
            }

            if (!IsKnownPlayerOrMediaUrl(normalizedUrl))
            {
                continue;
            }

            if (!visited.Add(normalizedUrl))
            {
                continue;
            }

            string episodeText = NormalizeWhitespace(HtmlEntity.DeEntitize(node.InnerText));
            if (string.IsNullOrWhiteSpace(episodeText))
            {
                episodeText = NormalizeWhitespace(HtmlEntity.DeEntitize(node.GetAttributeValue("title", "")));
            }

            string voice = NormalizeWhitespace(HtmlEntity.DeEntitize(node.GetAttributeValue("data-voice", "")));
            string label = episodeText;
            if (!string.IsNullOrWhiteSpace(voice))
            {
                label = $"{episodeText} [{voice}]";
            }

            entries.Add((normalizedUrl, label));
        }

        return entries;
    }

    private static List<(string Url, string Label)> FilterPlaylistEntriesByEpisode(
        List<(string Url, string Label)> entries,
        int season,
        int episode,
        out bool anyEntryHasEpisodeLabel)
    {
        anyEntryHasEpisodeLabel = false;
        List<(string Url, string Label)> matched = new List<(string Url, string Label)>();

        foreach ((string url, string label) in entries)
        {
            if (TryParseEpisodeFromLabel(label, out int? parsedSeason, out int parsedEpisode))
            {
                anyEntryHasEpisodeLabel = true;
                bool seasonMatches = true;
                if (parsedSeason.HasValue && parsedSeason.Value != season)
                {
                    seasonMatches = false;
                }

                if (seasonMatches && parsedEpisode == episode)
                {
                    matched.Add((url, label));
                }
            }
        }

        return matched;
    }

    private static bool TryParseEpisodeFromLabel(string label, out int? season, out int episode)
    {
        season = null;
        episode = 0;

        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        Match seMatch = Regex.Match(label, @"(?:^|[^a-z0-9])s0*(\d{1,2})[./_\-\s]?e0*(\d{1,3})(?:$|[^a-z0-9])", RegexOptions.IgnoreCase);
        if (seMatch.Success &&
            int.TryParse(seMatch.Groups[1].Value, out int parsedSeason) &&
            int.TryParse(seMatch.Groups[2].Value, out episode))
        {
            season = parsedSeason;
            return true;
        }

        Match numBeforeMatch = Regex.Match(label, @"(?:^|[^0-9])0*(\d{1,3})\s*(?:сер[іи]я|еп[іи]зод|episode|ep\b)", RegexOptions.IgnoreCase);
        if (numBeforeMatch.Success && int.TryParse(numBeforeMatch.Groups[1].Value, out episode))
        {
            return true;
        }

        Match numAfterMatch = Regex.Match(label, @"(?:сер[іи]я|еп[іи]зод|episode|ep)\s*#?\s*0*(\d{1,3})(?:$|[^0-9])", RegexOptions.IgnoreCase);
        if (numAfterMatch.Success && int.TryParse(numAfterMatch.Groups[1].Value, out episode))
        {
            return true;
        }

        return false;
    }

    private static string UnwrapDlePlaylistHtml(string rawResponse)
    {
        string candidate = rawResponse.Trim();
        HtmlDocument wrapperDoc = new HtmlDocument();
        wrapperDoc.LoadHtml(rawResponse);
        HtmlNode? preNode = wrapperDoc.DocumentNode.SelectSingleNode("//pre");
        if (preNode != null)
        {
            candidate = HtmlEntity.DeEntitize(preNode.InnerText).Trim();
        }

        int firstBrace = candidate.IndexOf('{');
        int lastBrace = candidate.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
        {
            string jsonSlice = candidate.Substring(firstBrace, lastBrace - firstBrace + 1);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(jsonSlice);
                if (doc.RootElement.TryGetProperty("response", out JsonElement responseProp) &&
                    responseProp.ValueKind == JsonValueKind.String)
                {
                    return responseProp.GetString() ?? "";
                }

                if (doc.RootElement.TryGetProperty("html", out JsonElement htmlProp) &&
                    htmlProp.ValueKind == JsonValueKind.String)
                {
                    return htmlProp.GetString() ?? "";
                }
            }
            catch (JsonException)
            {
            }
        }

        return candidate;
    }

    private static string? TryExtractNewsId(Uri uri)
    {
        Match match = Regex.Match(uri.AbsolutePath, @"/(\d+)-[^/]+\.html$", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        return null;
    }

    private static bool IsKnownPlayerHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        string host = uri.Host;
        foreach (string knownHost in KnownPlayerHosts)
        {
            if (host.Equals(knownHost, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + knownHost, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsKnownPlayerOrMediaUrl(string url)
    {
        if (IsDirectMediaUrl(url))
        {
            return true;
        }

        return IsKnownPlayerHost(url);
    }

    private static bool IsDirectMediaUrl(string url)
    {
        string pathOnly = url.Split('?')[0];
        if (pathOnly.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            pathOnly.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private int GetMaxPlayersLimit()
    {
        if (options.RequiresFlareSolverr)
        {
            return 4;
        }

        return 10;
    }

    private static List<string> FindEpisodePageUrls(HtmlDocument doc, string pageUrl, int season, int episode)
    {
        List<string> matches = new List<string>();
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? baseUri))
        {
            return matches;
        }

        string[] segments = baseUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string seriesSlug = "";
        if (segments.Length > 0)
        {
            seriesSlug = segments[segments.Length - 1];
            if (seriesSlug.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                seriesSlug = seriesSlug.Substring(0, seriesSlug.Length - 5);
            }
        }

        HtmlNodeCollection? links = doc.DocumentNode.SelectNodes("//a[@href]");
        if (links == null)
        {
            return matches;
        }

        HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        visited.Add(pageUrl);

        foreach (HtmlNode link in links)
        {
            string rawHref = WebUtility.HtmlDecode(link.GetAttributeValue("href", "")).Trim();
            if (string.IsNullOrWhiteSpace(rawHref) || rawHref.StartsWith('#') || rawHref.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!Uri.TryCreate(baseUri, rawHref, out Uri? candidateUri))
            {
                continue;
            }

            if (!string.Equals(candidateUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string candidatePath = candidateUri.AbsolutePath;
            if (!string.IsNullOrWhiteSpace(seriesSlug) && !candidatePath.Contains(seriesSlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match epMatch = Regex.Match(
                candidatePath,
                @"season[-_]?0*(\d{1,2})[-_/]+(?:episode|ep|seriya|seria)[-_]?0*(\d{1,3})(?:/|\.html|$)",
                RegexOptions.IgnoreCase);

            if (!epMatch.Success)
            {
                continue;
            }

            if (int.TryParse(epMatch.Groups[1].Value, out int foundSeason) &&
                int.TryParse(epMatch.Groups[2].Value, out int foundEpisode) &&
                foundSeason == season &&
                foundEpisode == episode)
            {
                string cleanUrl = candidateUri.GetLeftPart(UriPartial.Path);
                if (visited.Add(cleanUrl))
                {
                    matches.Add(cleanUrl);
                }
            }
        }

        return matches;
    }

    private static StreamItem AddEpisodeSuffixIfMissing(StreamItem item, int season, int episode)
    {
        string episodeTag = $"S{season:D2}E{episode:D2}";
        if (item.Title.Contains(episodeTag, StringComparison.OrdinalIgnoreCase))
        {
            return item;
        }

        return item with { Title = $"{item.Title} • {episodeTag}" };
    }

    private static List<string> ExtractPlayerUrls(
        HtmlDocument doc,
        string normalizedHtml,
        string pageUrl,
        HashSet<string> visited)
    {
        List<string> urls = new List<string>();

        HtmlNodeCollection? iframes = doc.DocumentNode.SelectNodes("//iframe[@src or @data-src or @data-lazy-src or @data-litespeed-src]");
        if (iframes != null)
        {
            string[] attrs = ["src", "data-src", "data-lazy-src", "data-litespeed-src"];
            foreach (HtmlNode iframe in iframes)
            {
                foreach (string attr in attrs)
                {
                    string rawSrc = iframe.GetAttributeValue(attr, "");
                    if (TryNormalizePlayerUrl(rawSrc, pageUrl, out string normalizedUrl) && visited.Add(normalizedUrl))
                    {
                        urls.Add(normalizedUrl);
                    }
                }
            }
        }

        MatchCollection embeddedMatches = Regex.Matches(
            normalizedHtml,
            @"(?:https?:)?//(?:[a-z0-9-]+\.)?(?:ashdi\.vip|tortuga\.wtf|tortuga\.tw|zetvideo\.net|hdvbua\.pro)/(?:vod|serial|embed|vid)/[^""'\s<>()\[\],;\\]+",
            RegexOptions.IgnoreCase);

        foreach (Match match in embeddedMatches)
        {
            if (TryNormalizePlayerUrl(match.Value, pageUrl, out string normalizedUrl) && visited.Add(normalizedUrl))
            {
                urls.Add(normalizedUrl);
            }
        }

        return urls;
    }

    private static bool TryNormalizePlayerUrl(string rawSrc, string pageUrl, out string normalizedUrl)
    {
        normalizedUrl = "";
        if (string.IsNullOrWhiteSpace(rawSrc))
        {
            return false;
        }

        string candidate = WebUtility.HtmlDecode(rawSrc).Trim().TrimEnd('.', ',', ';', '\\');
        if (candidate.StartsWith("//", StringComparison.Ordinal))
        {
            candidate = "https:" + candidate;
        }
        else if (candidate.StartsWith("/", StringComparison.Ordinal) && Uri.TryCreate(pageUrl, UriKind.Absolute, out Uri? baseUri))
        {
            if (Uri.TryCreate(baseUri, candidate, out Uri? resolvedUri))
            {
                candidate = resolvedUri.ToString();
            }
        }

        if (!candidate.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (candidate.Contains("/trailer/", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("recaptcha", StringComparison.OrdinalIgnoreCase) ||
            candidate.Contains("challenges.cloudflare", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        normalizedUrl = candidate;
        return true;
    }

    private static List<StreamItem> FilterByEpisode(
        List<StreamItem> items,
        int season,
        int episode,
        List<string> diagnostics)
    {
        bool anyHasEpisodeTag = false;
        List<StreamItem> exactMatches = new List<StreamItem>();
        string episodeTag = $"S{season:D2}E{episode:D2}";

        foreach (StreamItem item in items)
        {
            if (TryParseEpisodeFromUrl(item.Url, out int parsedSeason, out int parsedEpisode))
            {
                anyHasEpisodeTag = true;
                if (parsedSeason == season && parsedEpisode == episode)
                {
                    string label = item.Title;
                    if (!label.Contains(episodeTag, StringComparison.OrdinalIgnoreCase))
                    {
                        label = $"{item.Title} • {episodeTag}";
                    }
                    exactMatches.Add(item with { Title = label });
                }
            }
        }

        if (anyHasEpisodeTag)
        {
            if (exactMatches.Count == 0 && items.Count > 0)
            {
                diagnostics.Add($"epFilter=0/{items.Count} want={episodeTag} sample={Shorten(items[0].Url, 120)}");
            }
            return exactMatches;
        }

        return items.Take(8).ToList();
    }

    private static bool TryParseEpisodeFromUrl(string url, out int season, out int episode)
    {
        season = 0;
        episode = 0;

        string pathOnly = url.Split('?')[0];

        Match seMatch = Regex.Match(pathOnly, @"(?:^|[^a-z0-9])s0*(\d{1,2})[./_\-\s]?e0*(\d{1,3})(?:$|[^a-z0-9])", RegexOptions.IgnoreCase);
        if (seMatch.Success &&
            int.TryParse(seMatch.Groups[1].Value, out season) &&
            int.TryParse(seMatch.Groups[2].Value, out episode))
        {
            return true;
        }

        Match xMatch = Regex.Match(pathOnly, @"(?:^|[^a-z0-9])(\d{1,2})x0*(\d{1,3})(?:$|[^a-z0-9])", RegexOptions.IgnoreCase);
        if (xMatch.Success &&
            int.TryParse(xMatch.Groups[1].Value, out season) &&
            int.TryParse(xMatch.Groups[2].Value, out episode))
        {
            return true;
        }

        Match hdvbMatch = Regex.Match(pathOnly, @"/stream/\d{4}/\d+/0*(\d{1,2})/0*(\d{1,3})/\d+(?:/|$)", RegexOptions.IgnoreCase);
        if (hdvbMatch.Success &&
            int.TryParse(hdvbMatch.Groups[1].Value, out season) &&
            int.TryParse(hdvbMatch.Groups[2].Value, out episode))
        {
            return true;
        }

        Match seasonEpisodeMatch = Regex.Match(pathOnly, @"/season[-_/]?0*(\d{1,2})/episode[-_/]?0*(\d{1,3})(?:/|$)", RegexOptions.IgnoreCase);
        if (seasonEpisodeMatch.Success &&
            int.TryParse(seasonEpisodeMatch.Groups[1].Value, out season) &&
            int.TryParse(seasonEpisodeMatch.Groups[2].Value, out episode))
        {
            return true;
        }

        return false;
    }

    private List<StreamItem> ScanDirectMediaUrls(string normalizedHtml, string referer, string title)
    {
        List<StreamItem> items = new List<StreamItem>();
        MatchCollection matches = Regex.Matches(
            normalizedHtml,
            @"(?:https?:)?//[^""'\s<>()\[\],;]+\.(?:m3u8|mp4)[^""'\s<>()\[\],;]*",
            RegexOptions.IgnoreCase);

        foreach (Match match in matches.Take(3000))
        {
            string url = match.Value.TrimEnd('.', ',', ';', '\\');
            if (url.StartsWith("//", StringComparison.Ordinal))
            {
                url = "https:" + url;
            }

            if (url.Contains("trailer", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string quality = DetectQuality(url);
            bool needsProxy = url.Contains("ashdi.vip", StringComparison.OrdinalIgnoreCase);
            items.Add(new StreamItem(Name, quality, "Українська", title, url, referer, needsProxy));
        }

        return items;
    }

    private async Task<string?> FetchDleAjaxAsync(
        string ajaxUrl,
        string referer,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, ajaxUrl);
            if (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refererUri))
            {
                request.Headers.Referrer = refererUri;
                request.Headers.TryAddWithoutValidation("Origin", refererUri.GetLeftPart(UriPartial.Authority));
            }

            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

            if (!string.IsNullOrWhiteSpace(lastFlareUserAgent))
            {
                request.Headers.UserAgent.Clear();
                request.Headers.UserAgent.ParseAdd(lastFlareUserAgent);
            }

            if (!string.IsNullOrWhiteSpace(lastFlareCookieHeader))
            {
                request.Headers.TryAddWithoutValidation("Cookie", lastFlareCookieHeader);
            }

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                diagnostics.Add($"dleAjax http={(int)response.StatusCode}");
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            diagnostics.Add($"dleAjax err={ex.GetType().Name}");
            return null;
        }
    }

    private async Task<string?> FetchHtmlAsync(
        string url,
        string referer,
        List<string> diagnostics,
        CancellationToken cancellationToken)
    {
        if (options.RequiresFlareSolverr && !string.IsNullOrWhiteSpace(flareSolverrUrl))
        {
            if (IsKnownPlayerHost(url))
            {
                string? directHtml = await FetchDirectHtmlAsync(url, referer, diagnostics, cancellationToken, fallbackToFlareOn403: false);
                if (!string.IsNullOrWhiteSpace(directHtml))
                {
                    return directHtml;
                }
            }

            return await FetchWithFlareSolverrAsync(url, diagnostics, cancellationToken);
        }

        return await FetchDirectHtmlAsync(url, referer, diagnostics, cancellationToken, fallbackToFlareOn403: true);
    }

    private async Task<string?> FetchDirectHtmlAsync(
        string url,
        string referer,
        List<string> diagnostics,
        CancellationToken cancellationToken,
        bool fallbackToFlareOn403)
    {
        try
        {
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
            if (Uri.TryCreate(referer, UriKind.Absolute, out Uri? refererUri))
            {
                request.Headers.Referrer = refererUri;
            }

            if (url.Contains("/engine/ajax/", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            }

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                diagnostics.Add($"{url} status={(int)response.StatusCode}");
                if (fallbackToFlareOn403 && (int)response.StatusCode == 403 && !string.IsNullOrWhiteSpace(flareSolverrUrl))
                {
                    return await FetchWithFlareSolverrAsync(url, diagnostics, cancellationToken);
                }
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            if (doc.RootElement.TryGetProperty("solution", out JsonElement solution))
            {
                if (solution.TryGetProperty("userAgent", out JsonElement uaElement))
                {
                    lastFlareUserAgent = uaElement.GetString();
                }

                if (solution.TryGetProperty("cookies", out JsonElement cookiesElement) && cookiesElement.ValueKind == JsonValueKind.Array)
                {
                    List<string> cookiePairs = new List<string>();
                    foreach (JsonElement cookie in cookiesElement.EnumerateArray())
                    {
                        if (cookie.TryGetProperty("name", out JsonElement nameEl) &&
                            cookie.TryGetProperty("value", out JsonElement valEl))
                        {
                            cookiePairs.Add($"{nameEl.GetString()}={valEl.GetString()}");
                        }
                    }

                    if (cookiePairs.Count > 0)
                    {
                        lastFlareCookieHeader = string.Join("; ", cookiePairs);
                    }
                }

                if (solution.TryGetProperty("response", out JsonElement htmlElement))
                {
                    return htmlElement.GetString();
                }
            }

            diagnostics.Add($"flaresolverr empty-solution url={Shorten(url, 120)}");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

    private static string NormalizeWhitespace(string text)
    {
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string NormalizeTitle(string text)
    {
        string cleaned = Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    private static string Shorten(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value.Substring(0, maxLength) + "...";
    }

    private static List<StreamItem> Deduplicate(List<StreamItem> items)
    {
        return items
            .GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }
}