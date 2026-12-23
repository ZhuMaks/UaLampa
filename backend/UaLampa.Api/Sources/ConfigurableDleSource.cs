using UaLampa.Api.Models;
using UaLampa.Api.Options;

namespace UaLampa.Api.Sources;

/// <summary>Базове джерело для сайтів на DLE, яке керується через SourceOptions.</summary>
public abstract class ConfigurableDleSource(HttpClient http, SourceOptions options) : IVideoSource
{
    protected HttpClient Http { get; } = http;
    protected SourceOptions Options { get; } = options;

    public string Name => Options.Name;

    public virtual Task<IReadOnlyList<StreamResult>> SearchAsync(MediaRequest request, CancellationToken ct = default)
    {
        // TODO: пошук на сайті та розбір сторінки
        return Task.FromResult<IReadOnlyList<StreamResult>>([]);
    }
}
