namespace UaLampa.Api.Models;

public sealed class MediaRequest
{
    public string Title { get; init; } = "";
    public string OriginalTitle { get; init; } = "";
    public int? Year { get; init; }
    public string MediaType { get; init; } = "movie";
    public int Season { get; init; } = 1;
    public int Episode { get; init; } = 1;
    public string? TmdbId { get; init; }
    public string? ImdbId { get; init; }

    public List<string> GetSearchQueries()
    {
        List<string> queries = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(Title))
        {
            string cleaned = Title.Trim();
            if (seen.Add(cleaned))
            {
                queries.Add(cleaned);
            }
        }

        if (!string.IsNullOrWhiteSpace(OriginalTitle))
        {
            string cleanedOriginal = OriginalTitle.Trim();
            if (seen.Add(cleanedOriginal))
            {
                queries.Add(cleanedOriginal);
            }
        }

        return queries;
    }
}