namespace UaLampa.Api.Options;

/// <summary>Налаштування одного джерела з секції "Sources" в appsettings.json.</summary>
public class SourceOptions
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public bool Enabled { get; set; }
}
