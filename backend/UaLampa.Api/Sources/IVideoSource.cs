using UaLampa.Api.Models;

namespace UaLampa.Api.Sources;

/// <summary>Спільний контракт для всіх джерел відео.</summary>
public interface IVideoSource
{
    string Name { get; }

    Task<IReadOnlyList<StreamResult>> SearchAsync(MediaRequest request, CancellationToken ct = default);
}
