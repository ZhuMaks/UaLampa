using System.Text.RegularExpressions;
using UaLampa.Api.Models;

namespace UaLampa.Api.Services;

public static class UkrainianAudioFilter
{
    private static readonly string[] BlockedVoiceTokens =
    [
        "ru", "rus", "russian", "рос", "рус", "русский", "российский",
        "eng", "english", "оригинал", "original", "sub", "subs",
        "субтитри", "субтитры", "mvo ru", "dvo ru"
    ];

    private static readonly string[] UkrainianMarkers =
    [
        "ua", "ukr", "ukrainian", "укр", "українська", "українською",
        "дубляж", "дубльовано", "цікава ідея", "ufdub", "fanvox",
        "amanogawa", "didko", "le doyen", "postmodern", "tak treba"
    ];

    public static bool IsAllowed(StreamItem item, bool siteIsUkrainianFirst)
    {
        string normalized = NormalizeForWordCheck($"{item.VoiceLabel} {item.Title}");

        foreach (string blocked in BlockedVoiceTokens)
        {
            if (ContainsWholePhrase(normalized, blocked))
            {
                return false;
            }
        }

        if (siteIsUkrainianFirst)
        {
            return true;
        }

        foreach (string marker in UkrainianMarkers)
        {
            if (ContainsWholePhrase(normalized, marker))
            {
                return true;
            }
        }

        return false;
    }

    public static List<StreamItem> FilterList(IEnumerable<StreamItem> items, bool siteIsUkrainianFirst)
    {
        List<StreamItem> filtered = new List<StreamItem>();
        foreach (StreamItem item in items)
        {
            if (IsAllowed(item, siteIsUkrainianFirst))
            {
                filtered.Add(item);
            }
        }
        return filtered;
    }

    private static string NormalizeForWordCheck(string input)
    {
        string lowered = input.ToLowerInvariant();
        string cleaned = Regex.Replace(lowered, @"[^\p{L}\p{N}]+", " ");
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        int index = text.IndexOf(phrase, StringComparison.Ordinal);
        while (index >= 0)
        {
            bool startsClean = index == 0 || text[index - 1] == ' ';
            int end = index + phrase.Length;
            bool endsClean = end == text.Length || text[end] == ' ';
            if (startsClean && endsClean)
            {
                return true;
            }
            index = text.IndexOf(phrase, index + 1, StringComparison.Ordinal);
        }
        return false;
    }
}