namespace UaLampa.Api.Models;

/// <summary>Один знайдений варіант відтворення.</summary>
public class StreamResult
{
    public string Source { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Quality { get; set; }
    public string? AudioName { get; set; }
}
