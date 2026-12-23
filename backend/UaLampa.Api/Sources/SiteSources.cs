using UaLampa.Api.Options;

namespace UaLampa.Api.Sources;

public class ExampleSource : ConfigurableDleSource
{
    public ExampleSource(
        HttpClient httpClient,
        HttpClient flareClient,
        SiteSourceOptions options,
        string? flareSolverrUrl)
        : base(httpClient, flareClient, options, flareSolverrUrl)
    {
    }
}