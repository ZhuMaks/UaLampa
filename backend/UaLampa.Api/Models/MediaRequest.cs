using System.Text.RegularExpressions;

namespace UaLampa.Api.Models;

public class MediaRequest
{
    public string Title { get; set; } = "";
    public string OriginalTitle { get; set; } = "";
    public List<string> AlternativeTitles { get; set; } = new List<string>();
    public int? Year { get; set; }
    public string MediaType { get; set; } = "movie";
    public int Season { get; set; } = 1;
    public int Episode { get; set; } = 1;
    public string? TmdbId { get; set; }
    public string? ImdbId { get; set; }

    public List<string> GetSearchQueries()
    {
        List<string> queries = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

        AddIfUnique(queries, seen, Title);

        foreach (string altTitle in AlternativeTitles)
        {
            if (HasCyrillic(altTitle))
            {
                AddIfUnique(queries, seen, altTitle);
            }
        }

        AddIfUnique(queries, seen, OriginalTitle);

        foreach (string altTitle in AlternativeTitles)
        {
            if (!HasCyrillic(altTitle))
            {
                AddIfUnique(queries, seen, altTitle);
            }
        }

        return queries.Take(5).ToList();
    }

    private static void AddIfUnique(List<string> target, HashSet<string> seen, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        string cleaned = Regex.Replace(rawValue, @"\s+", " ").Trim();
        if (cleaned.Length < 2)
        {
            return;
        }

        string key = Regex.Replace(cleaned.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (seen.Add(key))
        {
            target.Add(cleaned);
        }
    }

    private static bool HasCyrillic(string value)
    {
        return Regex.IsMatch(value, @"\p{IsCyrillic}");
    }
}