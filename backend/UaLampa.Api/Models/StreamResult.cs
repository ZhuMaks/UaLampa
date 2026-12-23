namespace UaLampa.Api.Models;

public sealed record StreamItem(
    string Source,
    string Quality,
    string VoiceLabel,
    string Title,
    string Url,
    string? Referer = null,
    bool NeedsProxy = false);

public sealed record PublicStreamItem(
    string Source,
    string Quality,
    string VoiceLabel,
    string Title,
    string Url);

public sealed record SourceSearchResult(
    string Source,
    bool Success,
    List<StreamItem> Streams,
    List<string> Diagnostics,
    string? Error = null);