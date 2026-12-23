namespace UaLampa.Api.Options;

public sealed class SiteSourceOptions
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool RequiresUkrainianFilter { get; set; } = true;
    public bool RequiresFlareSolverr { get; set; } = false;
    public string[] Mirrors { get; set; } = [];
    public string SearchPath { get; set; } = "/index.php?do=search&subaction=search&story={query}";
    public string[] LinkXPaths { get; set; } = [];
}

public sealed class AppSourcesSection
{
    public List<SiteSourceOptions> Sites { get; set; } = [];
}