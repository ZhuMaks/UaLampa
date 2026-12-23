namespace UaLampa.Api.Models;

/// <summary>Що шукаємо: дані, які плагін надсилає з картки фільму чи серіалу.</summary>
public class MediaRequest
{
    public string Title { get; set; } = "";
    public string? OriginalTitle { get; set; }
    public int? Year { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
}
